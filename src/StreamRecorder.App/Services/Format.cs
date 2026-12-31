using System.Globalization;

namespace StreamRecorder.App.Services;

/// <summary>Text formatting shared by the pages.</summary>
public static class Format
{
    public static string Size(long bytes)
    {
        double v = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (v >= 1000 && i < units.Length - 1) { v /= 1024; i++; }
        if (i == 0) return $"{bytes} B";
        return v.ToString(v >= 100 ? "0" : "0.0", CultureInfo.CurrentCulture) + " " + units[i];
    }

    /// <summary>1:23:45, or 23:45 under an hour.</summary>
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>A length that is set in seconds: "45 s" under one minute, otherwise minutes ("2 min", "1.5 min").</summary>
    public static string Seconds(double seconds) =>
        seconds < 60
            ? seconds.ToString("0", CultureInfo.CurrentCulture) + " s"
            : (seconds / 60).ToString("0.#", CultureInfo.CurrentCulture) + " min";

    /// <summary>"64 %". Rounded down, so a value never looks as if it had reached a limit that it has not.</summary>
    public static string Percent(double percent) => Math.Floor(percent + 0.0001).ToString("0", CultureInfo.CurrentCulture) + " %";

    public static string Bitrate(double kbps) =>
        kbps >= 1000 ? (kbps / 1000).ToString("0.0", CultureInfo.CurrentCulture) + " Mb/s" : kbps.ToString("0", CultureInfo.CurrentCulture) + " kb/s";

    /// <summary>Shortens a long path in the middle, keeping the start and the file or folder name at the end.</summary>
    public static string MiddleEllipsis(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var tail = (maxLength - 1) * 2 / 3;
        var head = maxLength - 1 - tail;
        return text[..head] + "…" + text[^tail..];
    }

    /// <summary>"just now", "5 min ago", "3 h ago", "2 d ago".</summary>
    public static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 48) return $"{(int)d.TotalHours} h ago";
        return $"{(int)d.TotalDays} d ago";
    }
}
