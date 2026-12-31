using System.Collections.Concurrent;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Why a running recording was stopped. Later values win when several apply.</summary>
internal enum StopReason { None, LinkChanged, DiskFull, User, Shutdown }

/// <summary>A recording the host prepared: its history entry exists and its log is open.</summary>
internal sealed record RecordingTicket(Guid Id, string FilePath, OutputFormat Format, SourceKind Kind,
    DateTime StartedUtc, RecordingLog Log)
{
    /// <summary>The recording runs on the HTTP link of the channel, not on the link the user entered.</summary>
    public bool FromAlternate { get; init; }

    /// <summary>"RTSP" or "HTTP": the link whose try failed right before this one took over. Null for the first try.</summary>
    public string? TookOverFrom { get; init; }
}

/// <summary>What a <see cref="ChannelWorker"/> needs from the engine around it. Tests use a fake.</summary>
internal interface IChannelHost
{
    AppSettings Settings { get; }
    IRecorderBackend Backend { get; }

    Task<ProbeResult> ProbeAsync(Channel channel, CancellationToken ct);

    SourceKind Classify(Channel channel);

    /// <summary>The wait until the fixed check time of a VRCDN channel. Null = not paced: interval plus jitter.</summary>
    TimeSpan? SlotWait(Channel channel);

    /// <summary>The server refused a check.</summary>
    void CheckRefused(Channel channel);

    /// <summary>The HTTP link of the same stream (VRCDN RTSP). It is tried first, the own link second. Null = none.</summary>
    string? Alternate(Channel channel);

    /// <summary>Null when a recording may start, else the reason (tool missing, folder, disk).</summary>
    string? PreFlight(SourceKind kind);

    /// <summary>Picks the file name, opens the log and adds the history entry. Throws <see cref="UserInputException"/>.</summary>
    RecordingTicket BeginRecording(Channel channel, SourceKind kind, string? title);

    void ProgressUpdated(RecordingTicket ticket, RecordingProgress progress);

    /// <summary>The one rule for "is this file worth keeping", from the file and the result of a session. EndRecording uses it too.</summary>
    bool WorthKeeping(RecordingTicket ticket, SessionResult result);

    /// <summary>The first try of a start failed and the other link follows: frees and removes its file. The entry stays.</summary>
    void DiscardTry(Channel channel, RecordingTicket ticket);

    /// <summary>Finalizes the file and the entry (spec 6.1). Returns false when nothing worth keeping was recorded.</summary>
    bool EndRecording(Channel channel, RecordingTicket ticket, SessionResult result, StopReason stop);

    void WentLive(Channel channel);

    /// <summary>A live period is over: a check found the stream not live any more.</summary>
    void LiveEnded(Channel channel);

    /// <param name="again">The first try of this recording was announced already (its data came, then it failed).</param>
    void RecordingStarted(Channel channel, RecordingTicket ticket, bool again);

    /// <summary>The first data of a recording on a link other than the one the user entered, or after the other link failed.</summary>
    void RecordingOnOtherLink(Channel channel, RecordingTicket ticket);
    void Problem(Channel channel, string message);
    void StatusChanged(ChannelStatus status);
}

/// <summary>
/// One async loop that owns everything about one channel (spec 6.1): probing, going live, recording sessions,
/// stop-by-user, failed-start backoff. UI commands arrive through a queue that wakes the loop.
/// Uses only the host, the recorder backend and a <see cref="TimeProvider"/>, so tests run it with fakes and a fake clock.
/// A channel with auto-record off is not checked by itself: only "Check now" and a manual recording (with its follow-up) check it.
/// </summary>
internal sealed class ChannelWorker
{
    public static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan QuickRecheck = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan QuickWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan GoodSession = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan[] Backoff = [.. new[] { 2, 5, 10, 20, 40, 60 }.Select(s => TimeSpan.FromSeconds(s))];
    public const int FailedStartsBeforeError = 3;

    /// <summary>"HTTP" or "RTSP", for the texts about the two links of a channel.</summary>
    public static string LinkName(string url) => url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? "HTTP" : "RTSP";

    public static string LiveOnlyDetail(string url) => $"Live on the {LinkName(url)} link only";

    private static readonly TimeSpan PublishEvery = TimeSpan.FromMilliseconds(900);

    private enum CommandKind { CheckNow, StartManual, Stop, DiskLow, Update, Retime, Progress, Shutdown, CheckAll, Resume }

    private sealed record Command(CommandKind Kind, Channel? Channel = null);

    private readonly IChannelHost _host;
    private readonly TimeProvider _time;
    private readonly Func<double> _jitter;
    private readonly ConcurrentQueue<Command> _commands = new();
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _signal = NewSignal();
    private Task _loop = Task.CompletedTask;

    // Owned by the loop
    private Channel _channel;
    private ChannelState _state = ChannelState.Unknown;
    private string? _detail;
    private bool _checking;
    private DateTime? _lastChecked;
    private DateTime? _liveSince;
    private DateTimeOffset? _nextCheck;   // null: no check is planned (auto-record is off)
    private DateTimeOffset? _forgetAt;    // no check is planned: when the shown answer is too old to be shown
    private bool _manualFollowUp;         // a manual start is followed up, also with auto-record off
    private bool _routine;           // the wait for _nextCheck follows the fixed time of a VRCDN channel
    private DateTimeOffset _lastPublish;
    private bool _stoppedByUser;     // until the stream was offline once (a refused check does not count)
    private bool _manualAsked;       // StartRecording came, the next probe answers it
    private bool _manualLive;        // the user wants this live period recorded
    private bool _probeStale;        // the link changed while a probe ran
    private int _failedStarts;
    private bool _announced;         // the recording that runs now had data once (RecordingStarted was called)
    private string? _goodLink;       // the link that recorded well in this live period: checked and tried first
    private DateTimeOffset _quickUntil;  // after a refused start or a dropped stream: check often for a minute

    // Written by the loop, read by others
    private volatile ChannelStatus _status;
    private volatile IRecordingSession? _session;
    private volatile RecordingProgress? _progress;

    /// <param name="firstCheckDelay">Spreads the first checks of many channels over the first seconds.</param>
    /// <param name="jitter">Returns the random share (-0.1 to 0.1) added to every check interval.</param>
    public ChannelWorker(Channel channel, IChannelHost host, TimeProvider time, TimeSpan firstCheckDelay,
        Func<double>? jitter = null, bool onSlot = false)
    {
        _channel = channel;
        _host = host;
        _time = time;
        _jitter = jitter ?? (() => (Random.Shared.NextDouble() * 2 - 1) * 0.1);
        if (channel.AutoRecord)
        {
            _nextCheck = time.GetUtcNow() + firstCheckDelay;
            _routine = onSlot;
        }
        else _detail = ChannelStatus.NotCheckedDetail;
        _status = BuildStatus();
    }

    public ChannelStatus Status => _status;

    /// <summary>True from the moment a session starts until it is finalized.</summary>
    public bool IsRecording => _session != null;

    public void Start() => _loop = Task.Run(RunAsync);

    public void CheckNow() => Post(CommandKind.CheckNow);

    /// <summary>"Check all now": only channels with auto-record on.</summary>
    public void CheckAll() => Post(CommandKind.CheckAll);

    /// <summary>Recording is possible again (master switch, disk space): a channel that is being checked is checked at once.</summary>
    public void Resume() => Post(CommandKind.Resume);
    public void Retime() => Post(CommandKind.Retime);
    public void StartRecording() => Post(CommandKind.StartManual);
    public void StopRecording() => Post(CommandKind.Stop);
    public void DiskLow() => Post(CommandKind.DiskLow);
    public void Update(Channel channel) => Post(CommandKind.Update, channel);

    /// <summary>Stops a running recording cleanly and ends the loop. Kills the session when it takes longer than the timeout.</summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        Post(CommandKind.Shutdown);
        _shutdown.Cancel();
        if (await Task.WhenAny(_loop, Task.Delay(timeout, _time)).ConfigureAwait(false) != _loop)
        {
            var session = _session;
            if (session != null) await Task.Run(session.Dispose).ConfigureAwait(false);
        }
        await _loop.ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Post(CommandKind kind, Channel? channel = null)
    {
        _commands.Enqueue(new Command(kind, channel));
        _signal.TrySetResult();
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    // ---- the loop ----

    private async Task RunAsync()
    {
        try
        {
            Publish();
            while (true)
            {
                try
                {
                    await WaitUntilDueAsync().ConfigureAwait(false);
                    await CheckAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _host.Problem(_channel, $"Unexpected error: {ex.Message}");
                    ScheduleRoutine();
                    SetState(ChannelState.Error, ProbeText.Shorten(ex.Message));
                }
            }
        }
        catch (OperationCanceledException) { }   // shutdown
    }

    private async Task WaitUntilDueAsync()
    {
        while (true)
        {
            Drain(recording: false);
            var due = _nextCheck ?? _forgetAt;
            var remaining = due - Now;
            if (remaining <= TimeSpan.Zero)
            {
                if (_nextCheck != null) return;
                Forget();
                continue;
            }
            await WaitAsync(remaining, null).ConfigureAwait(false);
        }
    }

    /// <summary>A manual start and what follows from it: the live period it records, the quick checks after a drop or a failed start.</summary>
    private bool FollowingUp => _manualAsked || (_manualFollowUp && (_manualLive || Now < _quickUntil));

    /// <summary>True while the channel is checked by itself.</summary>
    private bool Watched => _channel.AutoRecord || FollowingUp;

    /// <summary>No further check. What is shown stays for one check interval.</summary>
    private void Rest()
    {
        _nextCheck = null;
        _forgetAt = Now + Interval(jitter: false);
        _routine = false;
        _quickUntil = default;
        _manualFollowUp = false;
    }

    /// <summary>The channel is not checked (auto-record is off): nothing is known about it.</summary>
    private void Forget()
    {
        ResetLivePeriod();
        _nextCheck = null;
        _forgetAt = null;
        _routine = false;
        _quickUntil = default;
        _manualFollowUp = false;
        SetState(ChannelState.Unknown, ChannelStatus.NotCheckedDetail);
    }

    private void CheckAtOnce()
    {
        _routine = false;
        _nextCheck = Now;
        _forgetAt = null;
    }

    /// <summary>Waits until a command arrives, the time is over, or <paramref name="until"/> completes.</summary>
    private async Task WaitAsync(TimeSpan? timeout, Task? until)
    {
        var signal = _signal.Task;
        using var cts = new CancellationTokenSource();
        var delay = Task.Delay(timeout ?? Timeout.InfiniteTimeSpan, _time, cts.Token);
        await Task.WhenAny(signal, delay, until ?? signal).ConfigureAwait(false);
        cts.Cancel();
        Interlocked.Exchange(ref _signal, NewSignal());   // before the next drain, so no command is missed
    }

    private TimeSpan Interval(bool jitter = true)
    {
        var settings = _host.Settings;
        var seconds = _host.Classify(_channel) == SourceKind.Page ? settings.PageCheckSeconds : settings.DirectCheckSeconds;
        return TimeSpan.FromSeconds(seconds * (jitter ? 1 + _jitter() : 1));
    }

    /// <summary>The next ordinary check: the fixed time of a VRCDN channel, else the interval.</summary>
    private void ScheduleRoutine()
    {
        if (!Watched)
        {
            Rest();
            return;
        }
        _forgetAt = null;
        var slot = _host.SlotWait(_channel);
        _routine = slot != null;
        _nextCheck = Now + (slot ?? Interval());
    }

    /// <summary>The check interval or the list changed: a VRCDN channel that waits for its fixed time gets the new one.</summary>
    private void ApplyRetime()
    {
        if (!_routine || !(_nextCheck > Now) || _host.SlotWait(_channel) is not { } wait) return;
        _nextCheck = Now + wait;
        Publish();
    }

    /// <summary>
    /// Schedules the check that follows a check. A server may refuse for a few seconds or minutes right after it was live
    /// (401, 404, no answer), so for a minute after a refused start or a dropped stream the checks are quick.
    /// </summary>
    private void ScheduleAfterCheck()
    {
        ScheduleRoutine();
        if (_nextCheck is not { } next) return;
        var interval = _routine ? TimeSpan.FromSeconds(_host.Settings.DirectCheckSeconds) : next - Now;
        if (Now < _quickUntil && QuickRecheck < interval)
        {
            _routine = false;
            _nextCheck = Now + QuickRecheck;
        }
    }

    /// <summary>Handles queued commands. While recording it returns why the session must stop.</summary>
    private StopReason Drain(bool recording)
    {
        var stop = StopReason.None;
        while (_commands.TryDequeue(out var command))
        {
            switch (command.Kind)
            {
                case CommandKind.Retime when !recording:
                    ApplyRetime();
                    break;
                case CommandKind.CheckNow when !recording:
                case CommandKind.CheckAll when !recording && _channel.AutoRecord:
                case CommandKind.Resume when !recording && Watched:
                    CheckAtOnce();
                    break;
                case CommandKind.StartManual when !recording:
                    _manualAsked = true;
                    _manualFollowUp = true;
                    _stoppedByUser = false;   // Record takes "stopped by you" back, also when this check is refused
                    CheckAtOnce();
                    break;
                case CommandKind.Stop when recording:
                    stop = (StopReason)Math.Max((int)stop, (int)StopReason.User);
                    break;
                case CommandKind.DiskLow when recording:
                    stop = (StopReason)Math.Max((int)stop, (int)StopReason.DiskFull);
                    break;
                case CommandKind.Update:
                    stop = (StopReason)Math.Max((int)stop, (int)ApplyUpdate(command.Channel!, recording));
                    break;
                case CommandKind.Shutdown when recording:
                    stop = StopReason.Shutdown;
                    break;
                case CommandKind.Shutdown:
                    throw new OperationCanceledException();
            }
        }
        return stop;
    }

    private StopReason ApplyUpdate(Channel changed, bool recording)
    {
        var linkChanged = changed.Url != _channel.Url || changed.Recorder != _channel.Recorder;
        var autoTurnedOn = changed.AutoRecord && !_channel.AutoRecord;
        var autoTurnedOff = !changed.AutoRecord && _channel.AutoRecord;
        _channel = changed;
        if (linkChanged)
        {
            _probeStale = true;
            if (recording) return StopReason.LinkChanged;
            NewLink();
        }
        else if (autoTurnedOn && !recording)
        {
            if (_detail == ChannelStatus.NotCheckedDetail) _detail = null;
            CheckAtOnce();
        }
        else if (autoTurnedOff && !recording && !FollowingUp)
        {
            _probeStale = true;   // an automatic check that runs now is dropped too
            Forget();
        }
        return StopReason.None;
    }

    private void ResetLivePeriod()
    {
        _liveSince = null;
        _stoppedByUser = false;
        _manualAsked = false;
        _manualLive = false;
        _failedStarts = 0;
        _goodLink = null;
    }

    /// <summary>The link changed: forget the old live period and check the new link at once (not with auto-record off).</summary>
    private void NewLink()
    {
        if (!_channel.AutoRecord)
        {
            Forget();
            return;
        }
        ResetLivePeriod();
        _quickUntil = default;
        CheckAtOnce();
        SetState(ChannelState.Unknown, null);
    }

    // ---- one check ----

    /// <summary>The links of a channel in the order they are checked and tried: the HTTP form first, the own link second.</summary>
    private List<string> Links(string own, string? alternate) =>
        alternate == null ? [own] : _goodLink == own ? [own, alternate] : [alternate, own];

    private async Task CheckAsync()
    {
        var channel = _channel;
        var askBoth = Now < _quickUntil;   // right after a drop or a refused start every link counts
        _probeStale = false;
        _checking = true;
        if (_detail == ChannelStatus.NotCheckedDetail) _detail = null;
        Publish();
        var links = Links(channel.Url, _host.Alternate(channel));
        ProbeResult? ownAnswer = null;
        ProbeResult? lastAnswer = null;
        ProbeResult? live = null;
        var liveAt = -1;
        try
        {
            for (var i = 0; i < links.Count && live == null; i++)   // the second link only when the first is not live
            {
                var target = links[i] == channel.Url ? channel : channel with { Url = links[i] };
                var answer = await _host.ProbeAsync(target, _shutdown.Token).ConfigureAwait(false);
                if (answer.Answer == ProbeAnswer.Refused) _host.CheckRefused(target);
                lastAnswer = answer;
                if (links[i] == channel.Url) ownAnswer = answer;
                if (answer.IsLive)
                {
                    live = answer;
                    liveAt = i;
                }
                else if (!askBoth && answer.Answer != ProbeAnswer.Normal)
                {
                    break;   // no such stream, or the server refuses: the second link would only add load
                }
            }
        }
        finally
        {
            _checking = false;
        }
        _lastChecked = Now.UtcDateTime;
        Drain(recording: false);
        if (_probeStale)   // the answer belongs to the old link, or auto-record was switched off
        {
            Publish();
            return;
        }

        if (live == null)
        {
            OnOffline(ownAnswer ?? lastAnswer!);
            return;
        }
        // Live on the first link: it records, the second is its fallback. Live on the second only: the first is known to be down.
        ScheduleAfterCheck();
        var result = liveAt == 0 ? live : live with { Detail = LiveOnlyDetail(links[liveAt]) };
        await OnLiveAsync(result, liveAt == 0 ? links : [links[liveAt]]).ConfigureAwait(false);
    }

    private void OnOffline(ProbeResult result)
    {
        // a refused check says nothing about the stream: it is not called "not live", and the live period goes on
        // (also "stopped by you" and a manual recording)
        var refused = result.Answer == ProbeAnswer.Refused;
        var detail = _manualAsked && !refused ? "Not live right now" : result.Detail;
        if (refused) _manualAsked = false;   // the request is answered all the same
        else
        {
            if (_liveSince != null) _host.LiveEnded(_channel);
            ResetLivePeriod();
            if (Now >= _quickUntil) _manualFollowUp = false;
        }
        ScheduleAfterCheck();
        SetState(ChannelState.Offline, detail);
    }

    private async Task OnLiveAsync(ProbeResult result, List<string> links)
    {
        if (_liveSince == null)
        {
            _liveSince = Now.UtcDateTime;
            _host.WentLive(_channel);
        }
        if (_manualAsked)
        {
            _manualAsked = false;
            _manualLive = true;
        }

        var settings = _host.Settings;
        var wanted = _manualLive || (_channel.AutoRecord && settings.AutoRecordEnabled && !_stoppedByUser);
        if (!wanted)
        {
            SetState(ChannelState.Live, result.Detail);
            return;
        }

        var kind = _host.Classify(_channel);
        var problem = _host.PreFlight(kind);
        if (problem != null)
        {
            SetState(ChannelState.Error, problem);
            return;
        }
        await RecordAsync(kind, result.Title, links).ConfigureAwait(false);
    }

    // ---- one recording session ----

    /// <param name="links">The links to try, in order, one try each.</param>
    private async Task RecordAsync(SourceKind kind, string? title, List<string> links)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        RecordingTicket ticket;
        try
        {
            ticket = _host.BeginRecording(_channel, kind, title);
        }
        catch (UserInputException ex)
        {
            SetState(ChannelState.Error, ex.Message);
            return;
        }

        var own = _channel.Url;
        var startedAt = Now;
        _progress = null;
        _announced = false;
        SetState(ChannelState.Starting, null);
        StopReason stop;
        SessionResult result;
        var tried = 0;
        try
        {
            while (true)
            {
                ticket = ticket with { FromAlternate = links[tried] != own, TookOverFrom = tried == 0 ? null : LinkName(links[0]) };
                (stop, result) = await RunSessionAsync(ticket, links[tried]).ConfigureAwait(false);
                tried++;
                if (tried == links.Count || stop != StopReason.None || _host.WorthKeeping(ticket, result)) break;
                stop = Drain(recording: true);   // a stop that came while the first try ended
                if (stop != StopReason.None) break;

                // The start failed on this link, for whatever reason: the next link at once, no backoff, not a failed start.
                _host.DiscardTry(_channel, ticket);
                startedAt = Now;
                _progress = null;
                SetState(ChannelState.Starting, null);
            }
        }
        finally
        {
            ticket.Log.Dispose();   // the caller owns the log and closes it after the session
        }

        var ranFor = Now - startedAt;
        var kept = _host.EndRecording(_channel, ticket, result, stop);
        _progress = null;
        AfterSession(stop, kept, ranFor, result, links[tried - 1]);
    }

    /// <summary>One recorder session on <paramref name="url"/>, until it ends or something stops it.</summary>
    private async Task<(StopReason Stop, SessionResult Result)> RunSessionAsync(RecordingTicket ticket, string url)
    {
        var request = new RecordingRequest(ticket.Id, url, ticket.Kind, ticket.FilePath, ticket.Format, ticket.StartedUtc, ticket.Log);
        var session = _host.Backend.Start(request, OnProgress);
        _session = session;

        var stop = StopReason.None;
        try
        {
            while (!session.Completion.IsCompleted)
            {
                stop = (StopReason)Math.Max((int)stop, (int)Drain(recording: true));
                if (stop != StopReason.None)
                {
                    SetState(ChannelState.Stopping, null);
                    await session.StopAsync().ConfigureAwait(false);
                    break;
                }
                HandleProgress(ticket);
                await WaitAsync(null, session.Completion).ConfigureAwait(false);
            }
            return (stop, await session.Completion.ConfigureAwait(false));
        }
        finally
        {
            _session = null;
            session.Dispose();
        }
    }

    private void OnProgress(RecordingProgress progress)
    {
        _progress = progress;
        Post(CommandKind.Progress);
    }

    private void HandleProgress(RecordingTicket ticket)
    {
        if (_progress is not { } progress) return;
        _host.ProgressUpdated(ticket, progress);
        if (_state == ChannelState.Starting && progress.Bytes > 0)
        {
            SetState(ChannelState.Recording, null);
            _host.RecordingStarted(_channel, ticket, again: _announced);
            _announced = true;
            if (ticket.FromAlternate || ticket.TookOverFrom != null) _host.RecordingOnOtherLink(_channel, ticket);
        }
        else if (Now - _lastPublish >= PublishEvery)
        {
            Publish();
        }
    }

    private void AfterSession(StopReason stop, bool kept, TimeSpan ranFor, SessionResult result, string link)
    {
        switch (stop)
        {
            case StopReason.Shutdown:
                throw new OperationCanceledException();
            case StopReason.User:
                _stoppedByUser = true;
                _manualLive = false;
                _manualFollowUp = false;   // the manual recording is over
                ScheduleRoutine();
                SetState(ChannelState.Live, "Stopped by you");
                break;
            case StopReason.DiskFull:
                ScheduleRoutine();
                SetState(ChannelState.Error, "Disk almost full");
                break;
            case StopReason.LinkChanged:
                NewLink();
                break;
            case StopReason.None when kept:
                if (ranFor >= GoodSession)
                {
                    _failedStarts = 0;
                    _goodLink = link;
                }
                _quickUntil = Now + QuickWindow;
                if (!Watched)   // auto-record was switched off during the recording
                {
                    Forget();
                    break;
                }
                _routine = false;
                _nextCheck = Now + RecheckDelay;
                SetState(ChannelState.Live, "Recording ended, checking again");
                break;
            default:
                OnFailedStart(result);
                break;
        }
    }

    /// <summary>Backoff 2, 5, 10, 20, 40, then 60 s. From the third failure in a row the state is Error.</summary>
    private void OnFailedStart(SessionResult result)
    {
        _failedStarts++;
        _quickUntil = Now + QuickWindow;
        if (Watched)
        {
            _routine = false;
            _nextCheck = Now + Backoff[Math.Min(_failedStarts, Backoff.Length) - 1];
        }
        else Rest();
        var error = result.LastError ?? (result.Bytes == 0 ? "No data received" : "Recording was too short");
        if (_failedStarts < FailedStartsBeforeError)
        {
            SetState(ChannelState.Live, $"Could not start recording: {error}");
            return;
        }
        SetState(ChannelState.Error, error);
        if (_failedStarts == FailedStartsBeforeError)
            _host.Problem(_channel, $"Recording does not start: {error}");
    }

    // ---- status ----

    private void SetState(ChannelState state, string? detail)
    {
        _state = state;
        _detail = detail;
        Publish();
    }

    private void Publish()
    {
        _lastPublish = Now;
        _status = BuildStatus();
        _host.StatusChanged(_status);
    }

    private ChannelStatus BuildStatus()
    {
        var busy = _state is ChannelState.Starting or ChannelState.Recording or ChannelState.Stopping;
        return new ChannelStatus(_channel.Id, _state, _checking, _detail, _lastChecked, _liveSince,
            busy ? null : _nextCheck?.UtcDateTime,
            _state is ChannelState.Recording or ChannelState.Stopping ? _progress : null);
    }
}
