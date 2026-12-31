using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>An engine in a temp app folder with fake tools, a fake prober and a fake recorder.</summary>
internal sealed class EngineKit : IAsyncDisposable
{
    private readonly TimeProvider _time;
    private readonly Func<PostProcessJob, CancellationToken, Task<PostProcessResult>>? _postProcess;
    private readonly ISilenceCutter? _cutter;
    private readonly IRecycleBin _recycle;
    private readonly IRepeatPrints? _prints;

    public TempDir Dir { get; } = new();
    public AppPaths Paths { get; }
    public FakeBackend Backend { get; }

    /// <summary>The sound output of listening: a fake, never the real device.</summary>
    public FakeAudio Audio { get; } = new();

    /// <summary>What the fake prober answers.</summary>
    public bool Live { get; set; }

    /// <summary>What the fake disk reports as free.</summary>
    public long FreeBytes { get; set; } = long.MaxValue;

    /// <summary>What "Find recordings" reads as the length of a file (null = the real ffmpeg, which cannot work with the fake ffmpeg.exe).</summary>
    public Func<string, CancellationToken, Task<TimeSpan?>>? MediaDuration { get; set; }

    /// <summary>Called on the threads of the repeat comparison, before each piece of it. Set it before <see cref="Create"/>.</summary>
    public Action? RepeatComparing { get; set; }

    public RecorderEngine Engine { get; private set; }

    /// <summary>When set, answers the checks instead of <see cref="Live"/>.</summary>
    public Func<Channel, ProbeResult>? Answer { get; set; }

    /// <param name="postProcess">Answers conversions and repairs instead of ffmpeg (null = the real queue runs the fake, empty ffmpeg.exe).</param>
    /// <param name="silenceCutter">Cuts the silence of a silence job instead of ffmpeg (null = the real cutter, which cannot work with the fake ffmpeg.exe).</param>
    /// <param name="recycleBin">The Recycle Bin. Never null: a test must not touch the real one (a fake that refuses everything when none is given).</param>
    /// <param name="repeatPrints">The fingerprints of the repeat check (null = the real cache and ffmpeg, which cannot work with the fake ffmpeg.exe).</param>
    public EngineKit(bool fakeTools = true, TimeProvider? time = null,
        Func<PostProcessJob, CancellationToken, Task<PostProcessResult>>? postProcess = null,
        ISilenceCutter? silenceCutter = null, IRecycleBin? recycleBin = null, IRepeatPrints? repeatPrints = null)
    {
        _prints = repeatPrints;
        _time = time ?? TimeProvider.System;
        _postProcess = postProcess;
        _cutter = silenceCutter;
        _recycle = recycleBin ?? new FakeRecycleBin { Moves = false };
        Paths = new AppPaths(Dir.Path);
        if (fakeTools) WriteFakeTools(Paths);
        Backend = new FakeBackend(_time);
        Engine = Create();
    }

    /// <summary>Empty files are enough: the engine only needs to find them, and a failing --version is fine.</summary>
    public static void WriteFakeTools(AppPaths paths)
    {
        foreach (var relative in new[] { @"tools\ffmpeg\ffmpeg.exe", @"tools\streamlink\bin\streamlink.exe" })
        {
            var file = Path.Combine(paths.Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, []);
        }
    }

    /// <summary>A new engine on the same folder (after the old one was disposed or "crashed").</summary>
    public RecorderEngine Create() => Engine = new RecorderEngine(Paths, new EngineOptions
    {
        Time = _time,
        Locator = new ToolLocator(Paths, pathVariable: "", walkUp: false),
        Backend = Backend,
        AudioOutput = Audio.Open,
        Probe = (channel, _, _) => Task.FromResult(Answer != null ? Answer(channel) : Live ? new ProbeResult(true, "Live") : new ProbeResult(false, "HTTP 401")),
        FreeDiskBytes = _ => FreeBytes,
        PostProcessRunner = _postProcess,
        SilenceCutter = _cutter,
        RecycleBin = _recycle,
        RepeatPrints = _prints,
        RepeatComparing = RepeatComparing,
        MediaDuration = MediaDuration,
        FirstCheckSpread = TimeSpan.Zero,
        Jitter = 0,
    });

    public string Read(string file) => File.ReadAllText(Path.Combine(Paths.Data, file));

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Dir.Dispose();
    }
}
