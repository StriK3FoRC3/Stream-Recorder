using StreamRecorder.Core;

namespace StreamRecorder.Engine;

internal enum SessionEnd { StreamEnded, Stopped, Stalled, Failed }

/// <param name="LastError">Last error line of the tool (masked), null after a clean end or stop.</param>
/// <param name="Bytes">Size of the output when the session ended.</param>
/// <param name="Reconnects">How many times the recorder lost the connection and got it back in the same file.</param>
/// <param name="DataDuration">
/// For a recorder that goes by the clock: how long until the output stopped growing, without the wait at the end. This is what is noted as the
/// length of the recording. Null: <paramref name="Duration"/> is.
/// </param>
internal sealed record SessionResult(SessionEnd End, string? LastError, int? ExitCode, long Bytes, TimeSpan Duration, int Reconnects = 0,
    TimeSpan? DataDuration = null);

/// <summary>The waits of a recording session. Tests pass short ones.</summary>
/// <param name="StartWindow">No data at all after this long: the session ends as Stalled.</param>
/// <param name="Stall">The output stopped growing for this long: the session ends as Stalled.</param>
/// <param name="StopWait">After a stop that somebody asked for (the user, the disk guard, a changed link, the app closing) the process may take this long before it is killed.</param>
/// <param name="Tick">How often progress is reported and the watchdog looks.</param>
/// <param name="ReconnectDelayMax">ffmpeg connects again to a cut http(s) stream after 0, 1, 3, 7, 15 s, and gives up when the next wait would be longer than this (seconds).</param>
/// <param name="StallStopWait">
/// Like <paramref name="StopWait"/>, but after the stall watchdog asked for the stop. ffmpeg ignores "q" while it tries to connect
/// again to a cut stream and ends only when it gives up by itself; a kill before that leaves a Matroska file without a seek index.
/// Measured with ffmpeg 9.1 and the real arguments: a server that refuses the connection gives up 48 s after the cut, a server that
/// accepts and stays silent 102 s after the cut (0+1+3+7+15 s of waiting plus 5 times the 15 s read timeout). The watchdog fires at
/// 45 s, so 57 s is the longest wait that is needed; 70 s leaves a margin. Null = the same as <paramref name="StopWait"/>.
/// </param>
internal sealed record RecorderTimeouts(TimeSpan StartWindow, TimeSpan Stall, TimeSpan StopWait, TimeSpan Tick,
    int ReconnectDelayMax = 15, TimeSpan? StallStopWait = null)
{
    public static RecorderTimeouts Default { get; } = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1),
        StallStopWait: TimeSpan.FromSeconds(70));

    /// <summary>How long a stop that the stall watchdog asked for may take before the process is killed.</summary>
    public TimeSpan StallStopWaitOrDefault => StallStopWait ?? StopWait;
}

/// <param name="Url">The link as stored. ffmpeg rewrites rtspt:// itself.</param>
/// <param name="Kind">Direct: ffmpeg opens the URL. Page: streamlink resolves it.</param>
/// <param name="FilePath">Output file. Use <see cref="RecordingFormats.Extension"/> for the extension.</param>
/// <param name="Log">Receives the tool's output. The caller owns it and disposes it after the session.</param>
internal sealed record RecordingRequest(Guid RecordingId, string Url, SourceKind Kind, string FilePath,
    OutputFormat Format, DateTime StartedUtc, RecordingLog Log);

/// <summary>One running (or already failed) recording.</summary>
internal interface IRecordingSession : IDisposable
{
    /// <summary>Completes once, when the recording is over. Never faults.</summary>
    Task<SessionResult> Completion { get; }

    /// <summary>Stops cleanly and returns when the session is over. The result is Stopped.</summary>
    Task StopAsync();
}

/// <summary>Starts recording sessions. The real one runs ffmpeg or streamlink; tests use fakes.</summary>
internal interface IRecorderBackend
{
    /// <summary>Never throws: a tool that cannot start gives a session that is already Failed.
    /// <paramref name="onProgress"/> is called about once per tick on a background thread.</summary>
    IRecordingSession Start(RecordingRequest request, Action<RecordingProgress> onProgress);
}

/// <summary>Which file the recorders write and what is left to do afterwards (spec 6.2, 6.3, 6.4).</summary>
internal static class RecordingFormats
{
    /// <summary>With the dot. Streamlink always writes .ts; ffmpeg writes .mkv except for the Ts setting.</summary>
    public static string Extension(SourceKind kind, OutputFormat format) =>
        kind == SourceKind.Page || format == OutputFormat.Ts ? ".ts" : ".mkv";

    public static string Extension(OutputFormat format) => format switch
    {
        OutputFormat.Mp4 => ".mp4",
        OutputFormat.Ts => ".ts",
        _ => ".mkv",
    };

    /// <summary>The format a file has, judged by its extension.</summary>
    public static OutputFormat FromPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" => OutputFormat.Mp4,
        ".ts" => OutputFormat.Ts,
        _ => OutputFormat.Mkv,
    };

    /// <summary>True when the recorded file must go through the PostProcessQueue to reach the setting.</summary>
    public static bool NeedsConversion(SourceKind kind, OutputFormat format) =>
        format == OutputFormat.Mp4 || (kind == SourceKind.Page && format == OutputFormat.Mkv);
}
