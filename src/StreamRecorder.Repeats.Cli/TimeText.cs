using System.Globalization;

namespace StreamRecorder.Repeats.Cli;

internal static class TimeText
{
    /// <summary>Seconds as h:mm:ss.</summary>
    public static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Round(seconds));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}");
    }
}
