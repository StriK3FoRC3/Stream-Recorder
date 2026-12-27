using System.Globalization;
using System.Text.RegularExpressions;

namespace StreamRecorder.Engine;

/// <summary>Builds "1080p60 · H.264 · AAC" from ffmpeg's input stream lines. Best effort, never throws.</summary>
internal sealed partial class MediaSummaryParser
{
    [GeneratedRegex(@"Stream #\d+:\d+.*?: Video: (?<codec>[\w-]+)(?<rest>.*)")]
    private static partial Regex VideoLine();

    [GeneratedRegex(@"Stream #\d+:\d+.*?: Audio: (?<codec>[\w-]+)")]
    private static partial Regex AudioLine();

    [GeneratedRegex(@"\b(?<w>\d{2,5})x(?<h>\d{2,5})\b")]
    private static partial Regex Size();

    [GeneratedRegex(@"(?<fps>\d+(?:\.\d+)?) fps")]
    private static partial Regex Fps();

    [GeneratedRegex(@"(?<tbr>\d+(?:\.\d+)?) tbr")]
    private static partial Regex Tbr();

    [GeneratedRegex(@"Opening stream: (?<quality>\S+) \((?<type>[^)]+)\)")]
    private static partial Regex OpeningStream();

    [GeneratedRegex(@"Duration: (?<h>\d+):(?<m>\d{2}):(?<s>\d{2})(?:\.(?<f>\d+))?")]
    private static partial Regex DurationLine();

    private string? _video;
    private string? _videoCodec;
    private string? _audioCodec;
    private bool _outputSeen;

    /// <summary>The summary so far, or null when no stream line was understood.</summary>
    public string? Summary
    {
        get
        {
            var parts = new[] { _video, _videoCodec, _audioCodec }.Where(p => !string.IsNullOrEmpty(p)).ToList();
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    /// <summary>Feed every stderr line. Only the first video and audio stream of the INPUT count.</summary>
    public void Feed(string line)
    {
        try
        {
            if (line.StartsWith("Output #", StringComparison.Ordinal)) _outputSeen = true;
            if (_outputSeen) return;

            if (_videoCodec == null && VideoLine().Match(line) is { Success: true } video)
            {
                _videoCodec = VideoCodecName(video.Groups["codec"].Value);
                _video = Resolution(video.Groups["rest"].Value);
            }
            else if (_audioCodec == null && AudioLine().Match(line) is { Success: true } audio)
            {
                _audioCodec = AudioCodecName(audio.Groups["codec"].Value);
            }
        }
        catch (RegexMatchTimeoutException) { }
    }

    /// <summary>"[cli][info] Opening stream: 1080p60 (hls)" gives "1080p60 · HLS".</summary>
    public static string? FromStreamlinkLine(string line)
    {
        var match = OpeningStream().Match(line);
        return match.Success ? $"{match.Groups["quality"].Value} · {match.Groups["type"].Value.ToUpperInvariant()}" : null;
    }

    /// <summary>True when ffmpeg's stream info (stderr of "ffmpeg -i file") shows an HEVC video.</summary>
    public static bool IsHevc(string ffmpegInfo) => ffmpegInfo.Contains("Video: hevc", StringComparison.Ordinal);

    /// <summary>The "Duration: hh:mm:ss.xx" of ffmpeg's stream info (stderr of "ffmpeg -i file"). Null for "Duration: N/A" or no such line.</summary>
    public static TimeSpan? ParseDuration(string ffmpegInfo)
    {
        try
        {
            var match = DurationLine().Match(ffmpegInfo);
            if (!match.Success) return null;
            var seconds = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture) * 3600.0
                + int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) * 60
                + int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture);
            if (match.Groups["f"].Success)
                seconds += double.Parse("0." + match.Groups["f"].Value, CultureInfo.InvariantCulture);
            return TimeSpan.FromSeconds(seconds);
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static string? Resolution(string rest)
    {
        var size = Size().Match(rest);
        if (!size.Success) return null;
        var fpsMatch = Fps().Match(rest);
        if (!fpsMatch.Success) fpsMatch = Tbr().Match(rest);
        var fps = fpsMatch.Success
            ? Math.Round(double.Parse(fpsMatch.Groups[fpsMatch.Groups["fps"].Success ? "fps" : "tbr"].Value, CultureInfo.InvariantCulture))
            : 0;
        return $"{size.Groups["h"].Value}p{(fps > 0 ? fps.ToString(CultureInfo.InvariantCulture) : "")}";
    }

    private static string VideoCodecName(string codec) => codec.ToLowerInvariant() switch
    {
        "h264" => "H.264",
        "hevc" => "HEVC",
        "av1" => "AV1",
        "vp9" => "VP9",
        "vp8" => "VP8",
        "mpeg2video" => "MPEG-2",
        "mpeg4" => "MPEG-4",
        var other => other.ToUpperInvariant(),
    };

    private static string AudioCodecName(string codec) => codec.ToLowerInvariant() switch
    {
        "aac" => "AAC",
        "mp3" => "MP3",
        "opus" => "Opus",
        "vorbis" => "Vorbis",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "flac" => "FLAC",
        "mp2" => "MP2",
        var other => other.ToUpperInvariant(),
    };
}
