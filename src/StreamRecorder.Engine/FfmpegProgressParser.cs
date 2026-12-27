using System.Globalization;

namespace StreamRecorder.Engine;

/// <param name="TotalSize">Bytes written so far, null when ffmpeg said N/A.</param>
internal sealed record FfmpegProgress(long? TotalSize, TimeSpan? Duration, double? BitrateKbps, bool Ended);

/// <summary>Reads the "-progress pipe:1" output: key=value lines, a block ends with progress=continue|end.</summary>
internal sealed class FfmpegProgressParser
{
    private long? _size;
    private TimeSpan? _duration;
    private double? _bitrate;

    /// <summary>Feed one stdout line. Returns a snapshot when a block is complete, otherwise null. Never throws.</summary>
    public FfmpegProgress? Feed(string line)
    {
        var eq = line.IndexOf('=');
        if (eq <= 0) return null;
        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();

        switch (key)
        {
            case "total_size":
                _size = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null;
                break;
            case "out_time_us":   // microseconds; ffmpeg's out_time_ms is the same number
                _duration = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var us)
                    ? TimeSpan.FromTicks(us * 10) : null;
                break;
            case "bitrate":
                _bitrate = ParseBitrate(value);
                break;
            case "progress":
                var result = new FfmpegProgress(_size, _duration, _bitrate, value == "end");
                _size = null;
                _duration = null;
                _bitrate = null;
                return result;
        }
        return null;
    }

    /// <summary>"5823.4kbits/s" gives 5823.4. N/A gives null.</summary>
    internal static double? ParseBitrate(string value)
    {
        const string unit = "kbits/s";
        if (!value.EndsWith(unit, StringComparison.Ordinal)) return null;
        return double.TryParse(value[..^unit.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var kbps) ? kbps : null;
    }
}
