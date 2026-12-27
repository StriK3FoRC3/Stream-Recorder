using StreamRecorder.Core;

namespace StreamRecorder.Engine;

// Listening to a recording while it is written (spec 6.6). One stream at a time, sound only.
// Locks: _listenGate may take _gate inside, never the other way round. Events and activity entries
// are raised after the lock is released (the "after" actions).
public sealed partial class RecorderEngine
{
    private static readonly TimeSpan ListenReleaseWait = TimeSpan.FromSeconds(1);

    private readonly object _listenGate = new();
    private readonly Dictionary<Guid, RecordingTicket> _recording = [];   // under _gate: channels whose recording has data
    private readonly List<ListenSession> _listenSessions = [];            // every session of this engine
    private ListenStatus _listening = new(null, ListenState.Off, null);
    private Channel? _listenChannel;
    private ListenSession? _listenSession;   // plays the recording that runs now
    private ListenSession? _listenDrain;     // its recording ended: the sound that is queued plays out
    private ITimer? _listenTimer;            // Waiting: 60 s for the recording to come back
    private bool _listenClosed;

    public event Action<ListenStatus>? ListeningChanged;

    public ListenStatus Listening
    {
        get
        {
            lock (_listenGate) return _listening;
        }
    }

    /// <summary>Every listener started by this engine, for tests.</summary>
    internal IReadOnlyList<ListenSession> ListenSessions
    {
        get
        {
            lock (_listenGate) return [.. _listenSessions];
        }
    }

    public void StartListening(Guid channelId)
    {
        var after = new List<Action>();
        lock (_listenGate)
        {
            if (_listenClosed) return;
            Channel? channel;
            RecordingTicket? ticket = null;
            lock (_gate)
            {
                channel = _channels.Find(c => c.Id == channelId);
                if (_workers.GetValueOrDefault(channelId)?.IsRecording == true) _recording.TryGetValue(channelId, out ticket);
            }
            if (channel == null) return;
            if (_listenSession != null && _listening.ChannelId == channelId) return;   // already listening to it
            if (_listening.State != ListenState.Off) LogListening($"stopped (switched to {channel.Name})", after);
            DetachListening(after);
            if (ticket == null) FailListening(channel, "The stream is not being recorded", after);
            else StartSession(channel, ticket, after);
        }
        Run(after);
    }

    public void StopListening() => StopListening("stopped by you", null);

    private void StopListening(string reason, Guid? onlyChannel)
    {
        var after = new List<Action>();
        lock (_listenGate)
        {
            if (onlyChannel != null && _listening.ChannelId != onlyChannel) return;
            var wasOn = _listening.State != ListenState.Off;
            DetachListening(after);
            SetListening(null, ListenState.Off, null, after);
            if (wasOn) LogListening($"stopped ({reason})", after);
        }
        Run(after);
    }

    /// <summary>The engine stops: nothing starts again. Returns the tasks that end when every listener is gone.</summary>
    private Task[] CloseListening()
    {
        var after = new List<Action>();
        Task[] ending;
        lock (_listenGate)
        {
            _listenClosed = true;
            var wasOn = _listening.State != ListenState.Off;
            DetachListening(after);
            SetListening(null, ListenState.Off, null, after);
            if (wasOn) LogListening("stopped (the app was closed)", after);
            ending = [.. _listenSessions.Select(s => s.Completion)];
        }
        Run(after);
        return ending;
    }

    /// <summary>A recording with data exists now. Listening that waits for this channel continues on it.</summary>
    private void ListenRecordingStarted(Channel channel, RecordingTicket ticket)
    {
        var after = new List<Action>();
        lock (_listenGate)
        {
            if (_listenClosed || _listening is not { State: ListenState.Waiting } waiting || waiting.ChannelId != channel.Id) return;
            DetachListening(after);
            StartSession(channel, ticket, after);
        }
        Run(after);
    }

    /// <summary>
    /// A recording ended (called before its file is used for anything else). If it was listened to, the listener reads
    /// the rest and lets go of the file; this waits for that, but at most a second.
    /// </summary>
    private void ListenRecordingEnded(Channel channel, RecordingTicket ticket, StopReason stop)
    {
        lock (_gate)
        {
            if (_recording.TryGetValue(channel.Id, out var current) && current.Id == ticket.Id) _recording.Remove(channel.Id);
        }

        var after = new List<Action>();
        ListenSession? ended = null;
        lock (_listenGate)
        {
            if (_listenSession is { } session && session.RecordingId == ticket.Id)
            {
                ended = session;
                _listenSession = null;
                _listenDrain = session;   // the sound in the pipe plays out
                if (stop is StopReason.User or StopReason.Shutdown)
                {
                    SetListening(null, ListenState.Off, null, after);
                    LogListening("stopped (the recording was stopped)", after);
                }
                else
                {
                    SetListening(channel.Id, ListenState.Waiting, null, after);
                    LogListening("the recording ended, waiting for it to come back", after);
                    var timer = _time.CreateTimer(_ => ListenWaitOver(channel.Id), null, _options.ListenWait, Timeout.InfiniteTimeSpan);
                    _listenTimer?.Dispose();
                    _listenTimer = timer;
                }
            }
        }
        Run(after);

        if (ended == null) return;
        ended.RecordingEnded();
        ended.FileReleased.Wait(ListenReleaseWait);
    }

    private void ListenWaitOver(Guid channelId)
    {
        var after = new List<Action>();
        lock (_listenGate)
        {
            if (_listening is not { State: ListenState.Waiting } waiting || waiting.ChannelId != channelId) return;
            _listenTimer?.Dispose();
            _listenTimer = null;
            SetListening(null, ListenState.Off, null, after);
            LogListening("stopped (the stream did not come back)", after);
        }
        Run(after);
    }

    private void ListenFirstSound(ListenSession session)
    {
        var after = new List<Action>();
        lock (_listenGate)
        {
            if (_listenSession != session || _listening.State != ListenState.Starting) return;
            SetListening(_listening.ChannelId, ListenState.Playing, null, after);
            LogListening("first sound", after);
        }
        Run(after);
    }

    private void ListenSessionEnded(ListenSession session, string? failure)
    {
        var after = new List<Action>();
        lock (_listenGate)
        {
            if (_listenDrain == session) _listenDrain = null;
            if (_listenSession != session) return;   // stopped, switched, or its recording ended: nothing to tell
            _listenSession = null;
            if (_listenChannel is { } channel) FailListening(channel, failure ?? "The sound stopped", after);
            if (session.LastErrorLine is { } line) after.Add(() => _log.Warn($"Listening: ffmpeg said: {StreamUrl.Mask(line)}"));
        }
        Run(after);
    }

    // ---- the pieces; the caller holds _listenGate and passes the list of actions for after the lock ----

    /// <summary>Starts a listener on the recording of <paramref name="ticket"/>. State Starting, or Off with a reason.</summary>
    private void StartSession(Channel channel, RecordingTicket ticket, List<Action> after)
    {
        if (_tools.Ffmpeg.Path is not { } ffmpeg)
        {
            FailListening(channel, "FFmpeg not found", after);
            return;
        }
        ListenSession? session = null;
        session = new ListenSession(ticket.Id, ffmpeg, ticket.FilePath, ticket.StartedUtc, _job,
            _options.AudioOutput ?? (() => WaveOutAudio.Open()), () => _settings.ListenVolume, () => ListenFirstSound(session!));
        _listenSession = session;
        _listenChannel = channel;
        _listenSessions.RemoveAll(s => s.Completion.IsCompleted);   // finished ones are dropped
        _listenSessions.Add(session);
        SetListening(channel.Id, ListenState.Starting, null, after);
        after.Add(() => _log.Info($"{channel.Name}: listening started"));
        session.Start();
        Track(session.Completion);
        _ = session.Completion.ContinueWith(task => ListenSessionEnded(session, task.Result), TaskScheduler.Default);
    }

    private void FailListening(Channel channel, string reason, List<Action> after)
    {
        SetListening(channel.Id, ListenState.Off, reason, after);
        after.Add(() => AddActivity(ActivityLevel.Warning, channel.Name, $"could not listen: {reason}"));
        LogListening($"stopped ({reason})", after, channel);
    }

    /// <summary>Stops the listener, the one that plays out, and the wait. The status is not changed.</summary>
    private void DetachListening(List<Action> after)
    {
        foreach (var session in new[] { _listenSession, _listenDrain })
            if (session != null) after.Add(session.Stop);
        _listenSession = _listenDrain = null;
        _listenTimer?.Dispose();
        _listenTimer = null;
    }

    private void SetListening(Guid? channelId, ListenState state, string? detail, List<Action> after)
    {
        var status = new ListenStatus(channelId, state, detail);
        if (status == _listening) return;
        _listening = status;
        after.Add(() => Fire(ListeningChanged, status));
    }

    private void LogListening(string text, List<Action> after, Channel? channel = null)
    {
        var name = (channel ?? _listenChannel)?.Name;
        after.Add(() => _log.Info(name == null ? $"Listening {text}" : $"{name}: listening {text}"));
    }

    private static void Run(List<Action> actions)
    {
        foreach (var action in actions) action();
    }
}
