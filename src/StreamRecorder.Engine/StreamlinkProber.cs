using System.Text.Json;
using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Reads the answer of "streamlink --json".</summary>
internal static partial class StreamlinkJson
{
    [GeneratedRegex(@"[\s:]*https?://\S+")]
    private static partial Regex UrlInText();

    /// <summary>Live when "streams" has at least one entry. Never throws.</summary>
    public static ProbeResult Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ProbeResult(false, "No answer");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ProbeResult(false, "Unreadable answer");

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Object
                && streams.EnumerateObject().Any())
            {
                string? title = null;
                if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                    && meta.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
                    title = t.GetString();
                return new ProbeResult(true, "Live", string.IsNullOrWhiteSpace(title) ? null : title);
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                var text = UrlInText().Replace(error.GetString() ?? "", "").Trim();
                return new ProbeResult(false, text.Length > 0 ? ProbeText.Shorten(text) : "Not live");
            }
            return new ProbeResult(false, "No streams");
        }
        catch (JsonException)
        {
            return new ProbeResult(false, "Unreadable answer");
        }
    }
}

/// <summary>Live check for Twitch, YouTube, Kick and other page links (spec 5).</summary>
internal sealed class StreamlinkProber(AppPaths paths, Func<string?> streamlinkPath, ChildProcessJob? job = null) : IProber
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    public async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
    {
        var streamlink = streamlinkPath();
        if (streamlink == null)
            return new ProbeResult(false, "Streamlink not found");

        var result = await ProcessRunner.RunAsync(streamlink, ["--json", url], Timeout,
            StreamlinkEnvironment.Variables(paths), ct, job).ConfigureAwait(false);
        if (!result.Started) return new ProbeResult(false, "Streamlink could not start");
        if (result.TimedOut) return new ProbeResult(false, "Timed out");

        var parsed = StreamlinkJson.Parse(result.StdOut);
        return parsed.Detail is "No answer" or "Unreadable answer"
            ? new ProbeResult(false, ProbeText.LastLine(result.StdErr, parsed.Detail))
            : parsed;
    }
}
