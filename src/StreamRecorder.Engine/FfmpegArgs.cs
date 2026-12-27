using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Argument lists for every ffmpeg call (spec 6.2, 6.4). Always "-c copy", never re-encode.</summary>
internal static class FfmpegArgs
{
    public const int RecordTimeoutSeconds = 15;
    public const int ProbeTimeoutSeconds = 8;

    /// <summary>Network timeouts and transport per link type. rtspt:// is rtsp over TCP.</summary>
    public static List<string> InputOptions(string url, int timeoutSeconds)
    {
        var micros = (timeoutSeconds * 1_000_000L).ToString();
        var scheme = url.Split("://")[0].ToLowerInvariant();
        return scheme switch
        {
            "rtsp" or "rtsps" or "rtspt" => ["-rtsp_transport", "tcp", "-timeout", micros],
            "http" or "https" or "rtmp" or "rtmps" or "srt" => ["-rw_timeout", micros],
            _ => [],
        };
    }

    /// <summary>
    /// Lets one ffmpeg process connect again to the same http(s) stream after a cut (reset or silence), same output file.
    /// Waits 0, 1, 3, 7 and 15 s between the tries, so it gives up about 26 s after the cut when the server answers at once with an error,
    /// 48 s when the connection is refused and 102 s when the server accepts and stays silent (every try then waits for the 15 s read
    /// timeout). It ignores "q" until it gives up. Measured with the bundled ffmpeg (spec 6.2).
    /// No reconnect_at_eof and no reconnect_on_*: a start on a dead link still fails at once and the other link takes over.
    /// </summary>
    public static List<string> ReconnectOptions(string url, int delayMaxSeconds) =>
        url.Split("://")[0].ToLowerInvariant() is "http" or "https"
            ? ["-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", delayMaxSeconds.ToString()]
            : [];

    /// <summary>Records a stream. Mkv and Mp4 settings both record to Matroska; Ts records MPEG-TS.</summary>
    public static List<string> Record(string url, string outputFile, OutputFormat format, int reconnectDelayMax = 15)
    {
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "info", "-progress", "pipe:1", "-stats_period", "1"];
        args.AddRange(InputOptions(url, RecordTimeoutSeconds));
        args.AddRange(ReconnectOptions(url, reconnectDelayMax));
        args.AddRange(["-fflags", "+genpts", "-i", StreamUrl.ToFfmpegUrl(url),
            "-map", "0:v?", "-map", "0:a?", "-c", "copy",
            "-f", format == OutputFormat.Ts ? "mpegts" : "matroska", outputFile]);
        return args;
    }

    /// <summary>
    /// Decodes the first audio track of a recording that arrives on stdin to raw PCM (s16le, 48000 Hz, stereo) on stdout.
    /// Listening only, never written to a file. A short probe so the sound starts quickly.
    /// </summary>
    public static List<string> Listen(ListenContainer container) =>
        ["-hide_banner", "-loglevel", "error", "-probesize", "1000000", "-analyzeduration", "1000000",
         "-f", container == ListenContainer.Matroska ? "matroska" : "mpegts", "-i", "pipe:0",
         "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "2", "-ar", "48000", "-f", "s16le", "-flush_packets", "1", "pipe:1"];

    /// <summary>Opens the stream for half a second. Exit code 0 means it is live.</summary>
    public static List<string> Probe(string url)
    {
        List<string> args = ["-hide_banner", "-loglevel", "error"];
        args.AddRange(InputOptions(url, ProbeTimeoutSeconds));
        args.AddRange(["-i", StreamUrl.ToFfmpegUrl(url), "-t", "0.5", "-map", "0", "-c", "copy", "-f", "null", "-"]);
        return args;
    }

    public static List<string> ConvertToMp4(string source, string destination, bool hevc)
    {
        List<string> args = ["-hide_banner", "-loglevel", "warning", "-y", "-i", source, "-map", "0:v?", "-map", "0:a?", "-c", "copy",
            "-movflags", "+faststart"];
        if (hevc) args.AddRange(["-tag:v", "hvc1"]);   // Apple players need this tag
        args.Add(destination);
        return args;
    }

    /// <summary>Copies the video and audio streams (data streams break Matroska) into the container of the destination (.ts to .mkv, or a repair).</summary>
    public static List<string> Remux(string source, string destination) =>
        ["-hide_banner", "-loglevel", "warning", "-y", "-i", source, "-map", "0:v?", "-map", "0:a?", "-c", "copy", destination];

    /// <summary>
    /// Decodes about the first minute of the first sound track to nowhere (-xerror: the first decode error ends it with a non-zero exit code).
    /// Only the exit code is looked at, never the text.
    /// </summary>
    public static List<string> AudioDecodeCheck(string file) =>
        ["-hide_banner", "-v", "error", "-xerror", "-t", "60", "-i", file, "-map", "0:a:0", "-f", "null", "-"];

    /// <summary>Prints the stream info (and fails because there is no output; that is fine).</summary>
    public static List<string> HevcCheck(string source) => ["-hide_banner", "-i", source];
}
