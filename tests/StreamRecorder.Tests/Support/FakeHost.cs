using System.Collections.Concurrent;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

internal sealed record EndedRecording(RecordingTicket Ticket, SessionResult Result, StopReason Stop, bool Kept);

/// <summary>A recording session the test steers by hand.</summary>
internal sealed class FakeSession(RecordingRequest request, Action<RecordingProgress> onProgress, DateTimeOffset startedAt)
    : IRecordingSession
{
    private readonly TaskCompletionSource<SessionResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _bytes;
    private TimeSpan _duration;

    public RecordingRequest Request { get; } = request;
    public DateTimeOffset StartedAt { get; } = startedAt;
    public int StopCalls;
    public bool Disposed;
    public TimeSpan? DataDuration;

    public Task<SessionResult> Completion => _done.Task;

    /// <summary>The recorder reports progress.</summary>
    public void Feed(long bytes, TimeSpan duration)
    {
        _bytes = bytes;
        _duration = duration;
        onProgress(new RecordingProgress(Request.RecordingId, Request.FilePath, Request.StartedUtc, duration, bytes, 1000, "test"));
    }

    public void End(SessionEnd end, string? error = null) =>
        _done.TrySetResult(new SessionResult(end, error, null, _bytes, _duration, DataDuration: DataDuration));

    public Task StopAsync()
    {
        Interlocked.Increment(ref StopCalls);
        End(SessionEnd.Stopped);
        return _done.Task;
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeBackend(TimeProvider time) : IRecorderBackend
{
    private readonly ConcurrentQueue<FakeSession> _sessions = new();
    private int _started;

    public FakeSession[] Sessions => [.. _sessions];

    /// <summary>Called for every new session with its index. Tests end sessions here to simulate failed starts.</summary>
    public Action<FakeSession, int>? OnStart { get; set; }

    public IRecordingSession Start(RecordingRequest request, Action<RecordingProgress> onProgress)
    {
        var session = new FakeSession(request, onProgress, time.GetUtcNow());
        var index = Interlocked.Increment(ref _started) - 1;
        OnStart?.Invoke(session, index);
        _sessions.Enqueue(session);   // visible only after OnStart: a session that is listed but not yet ended is really running
        return session;
    }
}

/// <summary>The engine side of a ChannelWorker, faked. The prober answers whatever <see cref="Live"/> says.</summary>
internal sealed class FakeHost : IChannelHost, IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FileLog _fileLog;
    private readonly ConcurrentQueue<string> _probed = new();
    private readonly ConcurrentQueue<RecordingTicket> _tickets = new();
    private readonly ConcurrentQueue<EndedRecording> _ended = new();
    private readonly ConcurrentQueue<ChannelStatus> _statuses = new();
    private readonly ConcurrentQueue<string> _problems = new();
    private readonly ConcurrentQueue<RecordingTicket> _discarded = new();
    private readonly ConcurrentQueue<RecordingTicket> _otherLink = new();
    private int _wentLive;
    private int _liveEnded;
    private int _started;
    private int _startedAgain;

    public FakeHost(TimeProvider time)
    {
        _fileLog = new FileLog(new AppPaths(_dir.Path), time);
        Backend = new FakeBackend(time);
    }

    // the check times the worker tests are written for, not the app's defaults
    public AppSettings Settings { get; set; } = new() { DirectCheckSeconds = 30, PageCheckSeconds = 60 };
    public FakeBackend Backend { get; }
    IRecorderBackend IChannelHost.Backend => Backend;

    public bool Live { get; set; }

    /// <summary>The HTTP link of every channel (null = none). It is checked like any link, but answers <see cref="AlternateLive"/>.</summary>
    public string? AlternateUrl { get; set; }
    public bool AlternateLive { get; set; }

    /// <summary>The kind of the "not live" answer of the own link and of the alternate.</summary>
    public ProbeAnswer Answer { get; set; }
    public ProbeAnswer AlternateAnswer { get; set; }
    public string? PreFlightError { get; set; }

    public string[] Probed => [.. _probed];
    public RecordingTicket[] Tickets => [.. _tickets];
    public EndedRecording[] Ended => [.. _ended];
    public ChannelStatus[] Statuses => [.. _statuses];
    public string[] Problems => [.. _problems];
    public RecordingTicket[] Discarded => [.. _discarded];
    public RecordingTicket[] OtherLink => [.. _otherLink];
    public int WentLiveCount => _wentLive;
    public int LiveEndedCount => _liveEnded;
    public int StartedCount => _started;
    public int StartedAgainCount => _startedAgain;

    /// <summary>The wait until the fixed check time (null = not paced), as the engine answers it.</summary>
    public Func<TimeSpan?>? Slot { get; set; }

    public int RefusedCount;

    public TimeSpan? SlotWait(Channel channel) => Slot?.Invoke();

    public void CheckRefused(Channel channel) => Interlocked.Increment(ref RefusedCount);

    public Task<ProbeResult> ProbeAsync(Channel channel, CancellationToken ct)
    {
        _probed.Enqueue(channel.Url);
        var alternate = channel.Url == AlternateUrl;
        var live = alternate ? AlternateLive : Live;
        var answer = alternate ? AlternateAnswer : Answer;
        var body = answer switch
        {
            ProbeAnswer.NoStream => "[bad http status code]:404",
            ProbeAnswer.Refused => "[bad http status code]:429",
            _ => "",
        };
        return Task.FromResult(live ? new ProbeResult(true, "Live", "A title") : ProbeText.Unauthorized(body, "HTTP"));
    }

    public SourceKind Classify(Channel channel) => SourceKind.Direct;

    public string? Alternate(Channel channel) => AlternateUrl;

    public string? PreFlight(SourceKind kind) => PreFlightError;

    public RecordingTicket BeginRecording(Channel channel, SourceKind kind, string? title)
    {
        var path = _dir.Combine($"{channel.Name}-{_tickets.Count + 1}.mkv");
        var ticket = new RecordingTicket(Guid.NewGuid(), path, OutputFormat.Mkv, kind, DateTime.UtcNow, _fileLog.OpenRecording(channel.Name));
        _tickets.Enqueue(ticket);
        return ticket;
    }

    public void ProgressUpdated(RecordingTicket ticket, RecordingProgress progress) { }

    public bool WorthKeeping(RecordingTicket ticket, SessionResult result) =>
        result.Bytes >= 64 * 1024 && result.Duration >= TimeSpan.FromSeconds(2);

    public void DiscardTry(Channel channel, RecordingTicket ticket) => _discarded.Enqueue(ticket);

    public bool EndRecording(Channel channel, RecordingTicket ticket, SessionResult result, StopReason stop)
    {
        var kept = WorthKeeping(ticket, result);
        _ended.Enqueue(new EndedRecording(ticket, result, stop, kept));
        return kept;
    }

    public void WentLive(Channel channel) => Interlocked.Increment(ref _wentLive);
    public void LiveEnded(Channel channel) => Interlocked.Increment(ref _liveEnded);
    public void RecordingStarted(Channel channel, RecordingTicket ticket, bool again)
    {
        Interlocked.Increment(ref _started);
        if (again) Interlocked.Increment(ref _startedAgain);
    }

    public void RecordingOnOtherLink(Channel channel, RecordingTicket ticket) => _otherLink.Enqueue(ticket);
    public void Problem(Channel channel, string message) => _problems.Enqueue(message);
    public void StatusChanged(ChannelStatus status) => _statuses.Enqueue(status);

    public void Dispose() => _dir.Dispose();
}
