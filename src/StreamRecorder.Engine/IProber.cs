namespace StreamRecorder.Engine;

/// <param name="Detail">Short text for the user: "Live", "HTTP 401", "RTSP 404", "No data", "Timed out".</param>
internal sealed record ProbeResult(bool IsLive, string Detail, string? Title = null);

/// <summary>Asks one kind of source whether it is live right now. Never throws (except cancellation).</summary>
internal interface IProber
{
    Task<ProbeResult> ProbeAsync(string url, CancellationToken ct);
}

internal static class ProbeText
{
    /// <summary>Last non-empty line, credentials masked, cut to a short text.</summary>
    public static string LastLine(string output, string fallback)
    {
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return line == null ? fallback : Shorten(StreamUrl.Mask(line));
    }

    /// <summary>For display only: control and formatting characters (line breaks, bidi marks) become spaces, then it is cut to <paramref name="max"/>.</summary>
    public static string Shorten(string text, int max = 120)
    {
        if (text.Any(IsHidden))
            text = new string([.. text.Select(c => IsHidden(c) ? ' ' : c)]);
        return text.Length <= max ? text : text[..(max - 1)] + "…";
    }

    /// <summary>Longest text from a tool (ffmpeg's error line, an exception) that goes into a note or an activity line.</summary>
    public const int MaxReason = 200;

    private static bool IsHidden(char c) =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator;
}
