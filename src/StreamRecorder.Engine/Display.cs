using System.Globalization;

namespace StreamRecorder.Engine;

/// <summary>Short texts for activity messages.</summary>
internal static class Display
{
    public static string Duration(TimeSpan time) =>
        $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";

    /// <summary>A stretch of time in words: "40 s", "42 min", "2 h 10 min".</summary>
    public static string Span(double seconds)
    {
        var total = (long)Math.Round(Math.Max(0, seconds));
        if (total < 60) return $"{total} s";
        var minutes = (long)Math.Round(total / 60.0);
        return minutes < 120 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";
    }

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }
}
