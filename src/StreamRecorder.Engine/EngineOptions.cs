using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Replaceable parts of the engine. The defaults are the real ones; tests swap in fakes.</summary>
internal sealed class EngineOptions
{
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Null = look in the app folder (and the PATH).</summary>
    public ToolLocator? Locator { get; init; }

    /// <summary>Null = the real ffmpeg/streamlink recorders.</summary>
    public IRecorderBackend? Backend { get; init; }

    public RecorderTimeouts? RecorderTimeouts { get; init; }

    /// <summary>Null = the real probers.</summary>
    public Func<Channel, AppSettings, CancellationToken, Task<ProbeResult>>? Probe { get; init; }

    /// <summary>The HTTP link of the same stream, checked and tried before the own link (VRCDN RTSP to HTTP), or null. Tests map local addresses.</summary>
    public Func<string, string?> Alternate { get; init; } = StreamUrl.VrcdnAlternate;

    /// <summary>Free bytes of the drive that holds the given folder. Null = ask Windows.</summary>
    public Func<string, long?>? FreeDiskBytes { get; init; }

    /// <summary>The first checks of all channels start at random times within this span.</summary>
    public TimeSpan FirstCheckSpread { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Random share added to every check interval (0.1 = plus or minus 10 %).</summary>
    public double Jitter { get; init; } = 0.1;

    /// <summary>Opens the sound output for listening. Null = the real sound device (waveOut). Tests pass a fake: never the real device.</summary>
    public Func<IAudioOutput>? AudioOutput { get; init; }

    /// <summary>How long listening waits for the recording of the same channel to come back.</summary>
    public TimeSpan ListenWait { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan DiskCheckInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Null = conversions and repairs run ffmpeg. Tests pass a fake that answers for a job without any tool.</summary>
    public Func<PostProcessJob, CancellationToken, Task<PostProcessResult>>? PostProcessRunner { get; init; }

    /// <summary>Null = the real silence cutter (ffmpeg). Tests pass a fake.</summary>
    public ISilenceCutter? SilenceCutter { get; init; }

    /// <summary>Length of a media file for "Find recordings". Null = ask ffmpeg (ffmpeg -i). A null answer means unknown. Tests pass a fake.</summary>
    public Func<string, CancellationToken, Task<TimeSpan?>>? MediaDuration { get; init; }

    /// <summary>Null = the real Recycle Bin. Tests pass a fake: a test must never touch the user's bin by accident.</summary>
    public IRecycleBin? RecycleBin { get; init; }

    /// <summary>The fingerprints of the repeat check. Null = the cache in data\repeat-cache and ffmpeg. Tests pass a fake.</summary>
    public IRepeatPrints? RepeatPrints { get; init; }

    /// <summary>Tests only: told for every ffmpeg of the repeat check whether it is in the job of the child processes.</summary>
    public Action<bool>? RepeatProcessStarted { get; init; }

    /// <summary>Tests only: called on the thread that does a piece of the comparison of the repeat check, before it.</summary>
    public Action? RepeatComparing { get; init; }
}
