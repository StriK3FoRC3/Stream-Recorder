using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>One recording session of a test with everything it reported.</summary>
internal sealed class TestRun : IDisposable
{
    private readonly List<RecordingProgress> _progress = [];
    private readonly RecordingLog _log;

    public TestRun(RecordingLog log) => _log = log;

    public IRecordingSession Session { get; set; } = null!;
    public RecordingLog Log => _log;
    public Task<SessionResult> Completion => Session.Completion;

    public void Add(RecordingProgress progress)
    {
        lock (_progress) _progress.Add(progress);
    }

    public List<RecordingProgress> Progress
    {
        get { lock (_progress) return [.. _progress]; }
    }

    public RecordingProgress? Last => Progress.LastOrDefault();

    public void Dispose()
    {
        Session.Dispose();
        _log.Dispose();
    }
}

/// <summary>A temp app folder, a job object and short timeouts for recorder tests.</summary>
internal sealed class RecorderKit : IDisposable
{
    private readonly List<TestRun> _runs = [];

    public TempDir Dir { get; } = new();
    public AppPaths Paths { get; }
    public FileLog Log { get; }
    public ChildProcessJob Job { get; } = new();
    public RecorderTimeouts Timeouts { get; set; } = new(
        TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(200),
        ReconnectDelayMax: 1);   // the real 15 s would make every test that ends a stream wait 26 s

    public RecorderKit()
    {
        Paths = new AppPaths(Dir.Path);
        Log = new FileLog(Paths);
    }

    /// <summary>Starts the real backend: ffmpeg for Direct, streamlink (the real tool path) for Page.</summary>
    public TestRun Start(string url, string file, OutputFormat format = OutputFormat.Mkv, SourceKind kind = SourceKind.Direct)
    {
        var backend = new RecorderBackend(Paths, () => TestTools.Ffmpeg, () => TestTools.Streamlink, Job, Timeouts);
        return Run(url, file, format, kind, (request, run) => backend.Start(request, run.Add));
    }

    /// <summary>Starts a StreamlinkRecorder that runs <paramref name="standIn"/> instead of streamlink.</summary>
    public TestRun StartStandIn(string standIn, string file) =>
        Run("https://twitch.tv/standin", file, OutputFormat.Mkv, SourceKind.Page, (request, run) =>
        {
            var recorder = new StreamlinkRecorder(Paths, standIn, TestTools.Ffmpeg, request, Timeouts, Job, run.Add);
            recorder.Start();
            return recorder;
        });

    private TestRun Run(string url, string file, OutputFormat format, SourceKind kind,
        Func<RecordingRequest, TestRun, IRecordingSession> start)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var run = new TestRun(Log.OpenRecording("test"));
        var request = new RecordingRequest(Guid.NewGuid(), url, kind, file, format, DateTime.UtcNow, run.Log);
        run.Session = start(request, run);
        _runs.Add(run);
        return run;
    }

    public void Dispose()
    {
        foreach (var run in _runs) run.Dispose();
        Job.Dispose();
        Dir.Dispose();
    }
}
