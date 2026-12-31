namespace StreamRecorder.Engine;

/// <summary>What the server said behind a "not live" answer. VRCDN names the real reason in the body of its 401.</summary>
internal enum ProbeAnswer { Normal, NoStream, Refused }

/// <param name="Detail">Short text for the user: "Live", "HTTP 401", "RTSP 404", "No data", "Timed out".</param>
internal sealed record ProbeResult(bool IsLive, string Detail, string? Title = null, ProbeAnswer Answer = ProbeAnswer.Normal)
{
    /// <summary>HTTP only: the request ended (after redirects) on stream.vrcdn.live. Null: there was no response.</summary>
    public bool? AtVrcdn { get; init; }

    // where the request went is not part of the answer
    public bool Equals(ProbeResult? other) => other is not null
        && (IsLive, Detail, Title, Answer) == (other.IsLive, other.Detail, other.Title, other.Answer);

    public override int GetHashCode() => HashCode.Combine(IsLive, Detail, Title, Answer);
}

/// <summary>Asks one kind of source whether it is live right now. Never throws (except cancellation).</summary>
internal interface IProber
{
    Task<ProbeResult> ProbeAsync(string url, CancellationToken ct);
}

internal static class ProbeText
{
    /// <summary>Most bytes of a 401 body that a prober reads.</summary>
    public const int MaxErrorBody = 256;

    /// <summary>Longest wait for that body. The server keeps the connection open, so a prober never waits for its end.</summary>
    public static readonly TimeSpan ErrorBodyTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The answer for a 401 with this body. Only an exact VRCDN marker changes anything; the body text is never shown.
    /// </summary>
    /// <param name="prefix">"HTTP" or "RTSP".</param>
    public static ProbeResult Unauthorized(string body, string prefix) => body switch
    {
        "[bad http status code]:404" => new(false, $"{prefix} 401 (no stream)", Answer: ProbeAnswer.NoStream),
        "[bad http status code]:429" => new(false, "Server refused the check (429, too many requests)", Answer: ProbeAnswer.Refused),
        "[bad http status code]:403" => new(false, "Server refused the check (403)", Answer: ProbeAnswer.Refused),
        _ => new(false, $"{prefix} 401"),
    };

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
