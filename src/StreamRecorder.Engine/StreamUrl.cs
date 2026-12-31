using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Answers "can streamlink play this page?". null = not known yet.</summary>
internal interface IStreamlinkUrlCheck
{
    bool? CanHandle(string url);
}

/// <summary>Hides logins in links. Public: the crash log of the app uses it too.</summary>
public static class LinkMask
{
    /// <summary>
    /// Replaces "user:pass@" in every link of a text by "***@", up to the last '@' before the host. An '@' in the path stays
    /// (youtube.com/@name), except when what stands before the path can be no host: then the password holds a raw '/', '?' or '#'.
    /// Reads the text once from start to end, so a long line takes no longer than its length.
    /// </summary>
    public static string Credentials(string text)
    {
        var start = text.IndexOf("://", StringComparison.Ordinal);
        if (start < 0) return text;

        var result = new System.Text.StringBuilder(text.Length);
        var copied = 0;
        var wordEnd = 0;    // the next whitespace: a link ends there
        var lastAt = -1;    // the last '@' before it. Both are looked up once per word, not once per link
        while (start >= 0)
        {
            var from = start + 3;
            if (from >= wordEnd)
            {
                wordEnd = from;
                while (wordEnd < text.Length && !char.IsWhiteSpace(text[wordEnd])) wordEnd++;
                lastAt = from + text.AsSpan(from, wordEnd - from).LastIndexOf('@');   // from - 1 when there is none
            }

            var authority = text.AsSpan(from, wordEnd - from);
            var length = authority.IndexOfAny('/', '?', '#');
            if (length >= 0) authority = authority[..length];
            var next = from + authority.Length;

            var at = authority.LastIndexOf('@');
            var end = at >= 0 ? from + at : IsHostAndPort(authority) ? -1 : lastAt;
            if (end > from)
            {
                result.Append(text, copied, from - copied).Append("***@");
                copied = end + 1;
                next = Math.Max(next, copied);
            }
            start = text.IndexOf("://", next, StringComparison.Ordinal);
        }
        return result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>False for "user:pass": what follows the first ':' is no port. An address in brackets has more colons.</summary>
    private static bool IsHostAndPort(ReadOnlySpan<char> authority)
    {
        var colon = authority.IndexOf(':');
        if (colon < 0 || authority[0] == '[') return true;
        var port = authority[(colon + 1)..];
        return port.IsEmpty || ushort.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
    }
}

/// <summary>Validation, normalization, classification and labels for stream links (spec 4.2).</summary>
internal static partial class StreamUrl
{
    public const int MaxLength = 2000;

    private static readonly string[] AllowedSchemes = ["http", "https", "rtsp", "rtsps", "rtspt", "rtmp", "rtmps", "srt"];
    private static readonly string[] PageHosts = ["twitch.tv", "youtube.com", "youtu.be", "kick.com"];
    private static readonly string[] DirectExtensions = [".ts", ".m3u8", ".flv", ".mp4", ".mkv", ".mpd", ".aac", ".mp3", ".ogg"];

    [GeneratedRegex(@"\b(?:https?|rtsps?|rtspt|rtmps?|srt)://\S+", RegexOptions.IgnoreCase)]
    public static partial Regex UrlRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex VrcdnNameRegex();

    /// <summary>Parses and checks a link. Throws <see cref="UserInputException"/>.</summary>
    public static Uri Validate(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0)
            throw new UserInputException("Enter a link.");
        if (url.Length > MaxLength)
            throw new UserInputException("This link is too long.");
        if (url.Any(char.IsControl))
            throw new UserInputException("This link contains invalid characters.");

        var colon = url.IndexOf("://", StringComparison.Ordinal);
        var scheme = colon > 0 ? url[..colon].ToLowerInvariant() : "";
        if (!AllowedSchemes.Contains(scheme))
            throw new UserInputException("This link type is not supported.");

        // Mask() stops at whitespace, so a "user:my pass@" would show up in logs unmasked
        var authority = url[(colon + 3)..];
        var end = authority.IndexOfAny(['/', '?', '#']);
        if (end >= 0) authority = authority[..end];
        var at = authority.LastIndexOf('@');
        if (at > 0 && authority[..at].Any(char.IsWhiteSpace))
            throw new UserInputException("Write a space in the user name or password as %20.");

        if (!Uri.TryCreate(RewriteScheme(url), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            throw new UserInputException("This is not a valid link.");

        // ffmpeg reads srt options from the query: only the outgoing "caller" mode, never a listener or rendezvous
        if (scheme == "srt" && SrtModes(url).Any(m => m != "caller"))
            throw new UserInputException("Only SRT links in caller mode are supported.");
        return uri;
    }

    /// <summary>
    /// Every "mode" value in the query of an srt link. Read like ffmpeg does: everything after the first '?',
    /// raw, no unescaping, a '#' is not special.
    /// </summary>
    private static IEnumerable<string> SrtModes(string url)
    {
        var query = url.IndexOf('?');
        if (query < 0) yield break;
        foreach (var pair in url[(query + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            if (key.Trim().Equals("mode", StringComparison.OrdinalIgnoreCase))
                yield return eq < 0 ? "" : pair[(eq + 1)..];
        }
    }

    /// <summary>
    /// The VRCDN HTTP MPEG-TS link of the same stream for an rtsp:// or rtspt:// VRCDN link, else null.
    /// Built from the fixed host and the checked name only. Never throws.
    /// </summary>
    public static string? VrcdnAlternate(string url)
    {
        try
        {
            var uri = Validate(url);   // rtspt is rtsp here, rtsps stays rtsps
            if (uri.Scheme != "rtsp" || !uri.Host.Equals("stream.vrcdn.live", StringComparison.OrdinalIgnoreCase)) return null;
            if (url.Contains('@') || uri.UserInfo.Length > 0 || uri.Port is not (-1 or 554)) return null;
            if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || url.Contains('?') || url.Contains('#')) return null;

            var path = uri.AbsolutePath;
            if (!path.StartsWith("/live/", StringComparison.Ordinal)) return null;
            var name = path[6..];
            if (name.EndsWith('/')) name = name[..^1];
            if (!VrcdnNameRegex().IsMatch(name)) return null;

            // the path as written, not as Uri cleaned it (no "..", ".", "\", %-escapes)
            var rest = url.Trim()[(url.Trim().IndexOf("://", StringComparison.Ordinal) + 3)..];
            var rawPath = rest[Math.Max(rest.IndexOf('/'), 0)..];
            if (rawPath != $"/live/{name}" && rawPath != $"/live/{name}/") return null;

            var alternate = $"https://stream.vrcdn.live/live/{name}.live.ts";
            Validate(alternate);
            return alternate;
        }
        catch (UserInputException)
        {
            return null;
        }
    }

    /// <summary>Lower-case scheme and host, rtspt as rtsp, no trailing slash, no fragment.</summary>
    public static string Normalize(string url)
    {
        var uri = Validate(url);
        var defaultPort = (uri.Scheme == "rtsp" && uri.Port == 554) || (uri.Scheme == "rtsps" && uri.Port == 322);
        var port = uri.IsDefaultPort || defaultPort ? "" : ":" + uri.Port;
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{(uri.UserInfo.Length > 0 ? uri.UserInfo + "@" : "")}{uri.Host.ToLowerInvariant()}{port}{path}{uri.Query}";
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YoutubeIdRegex();

    /// <summary>
    /// What identifies the STREAM behind a link, for the duplicate check only (never for playing or classifying). Starts from
    /// <see cref="Normalize"/> and merges the known alternate forms of the same stream: VRCDN rtsp/rtspt and its .live.ts link,
    /// http and https of the same link (default ports), a leading www./m. on Twitch, Kick and YouTube, the query of a Twitch or
    /// Kick channel page, and the YouTube video and channel link forms. Anything unusual keeps its normalized form: when unsure,
    /// two links are different. Compare identities without case (a YouTube video id has its capitals escaped, so it still
    /// differs in case). Throws <see cref="UserInputException"/> like Normalize.
    /// </summary>
    public static string Identity(string url)
    {
        var normalized = Normalize(url);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0) return normalized;
        var host = uri.Host.ToLowerInvariant();

        if (host == "stream.vrcdn.live")
            return VrcdnName(url) is { } vrcdn ? $"https://stream.vrcdn.live/live/{vrcdn.ToLowerInvariant()}.live.ts" : normalized;

        if (uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort) return normalized;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var domain in new[] { "twitch.tv", "kick.com", "youtube.com" })
            if (host == domain || host == "www." + domain || host == "m." + domain)
            {
                host = domain;
                if (domain != "youtube.com")
                {
                    // a channel page: the query (tracking, referrer) does not change the stream
                    if (segments.Length == 1) return $"https://{host}/{segments[0]}";
                }
                else if (YoutubeIdentity(uri, segments) is { } youtube) return youtube;
                break;
            }
        if (host == "youtu.be" && segments.Length == 1 && YoutubeIdRegex().IsMatch(segments[0]))
            return "youtube-video:" + EscapeCase(segments[0]);

        return $"https://{host}{uri.AbsolutePath.TrimEnd('/')}{uri.Query}";
    }

    /// <summary>The name of a plain VRCDN link (rtsp/rtspt <c>/live/name</c>, or http/https <c>/live/name.live.ts</c>), else null.</summary>
    private static string? VrcdnName(string url)
    {
        try
        {
            if (VrcdnAlternate(url) is { } alternate)   // keeps its own strict checks
                return alternate["https://stream.vrcdn.live/live/".Length..^".live.ts".Length];

            var uri = Validate(url);
            if (uri.Scheme is not ("http" or "https") || !uri.Host.Equals("stream.vrcdn.live", StringComparison.OrdinalIgnoreCase)) return null;
            if (url.Contains('@') || uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return null;
            if (url.Contains('?') || url.Contains('#')) return null;

            // the path as written, not as Uri cleaned it
            var trimmed = url.Trim();
            var rest = trimmed[(trimmed.IndexOf("://", StringComparison.Ordinal) + 3)..];
            var rawPath = rest[Math.Max(rest.IndexOf('/'), 0)..];
            if (!rawPath.StartsWith("/live/", StringComparison.Ordinal) || !rawPath.EndsWith(".live.ts", StringComparison.Ordinal)) return null;
            var name = rawPath["/live/".Length..^".live.ts".Length];
            return VrcdnNameRegex().IsMatch(name) ? name : null;
        }
        catch (UserInputException)
        {
            return null;
        }
    }

    /// <summary>Video: watch?v=id, /live/id (youtu.be is handled by the caller). Channel: /@name with an optional /live or /streams.</summary>
    private static string? YoutubeIdentity(Uri uri, string[] segments)
    {
        if (segments.Length == 1 && segments[0] == "watch")
        {
            // the id must be the only "v" in the query; a missing or odd id keeps the link as it is
            var ids = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p.StartsWith("v=", StringComparison.Ordinal)).Select(p => p[2..]).ToList();
            return ids.Count == 1 && YoutubeIdRegex().IsMatch(ids[0]) ? "youtube-video:" + EscapeCase(ids[0]) : null;
        }
        if (segments.Length == 2 && segments[0] == "live" && YoutubeIdRegex().IsMatch(segments[1]))
            return "youtube-video:" + EscapeCase(segments[1]);
        if (segments.Length is 1 or 2 && segments[0].Length > 1 && segments[0][0] == '@'
            && (segments.Length == 1 || segments[1] is "live" or "streams"))
            return "youtube-channel:" + segments[0].ToLowerInvariant();
        return null;
    }

    /// <summary>Each capital becomes '^' plus its lower-case letter, so a case-insensitive comparison still tells ids apart by case.</summary>
    private static string EscapeCase(string id) => string.Concat(id.Select(c => char.IsUpper(c) ? "^" + char.ToLowerInvariant(c) : c.ToString()));

    /// <summary>The URL to hand to ffmpeg: like the user's link, but rtspt:// becomes rtsp://.</summary>
    public static string ToFfmpegUrl(string url) => RewriteScheme(url.Trim());

    private static string RewriteScheme(string url) =>
        url.StartsWith("rtspt://", StringComparison.OrdinalIgnoreCase) ? "rtsp://" + url[8..] : url;

    public static SourceKind Classify(string url, RecorderChoice recorder, IStreamlinkUrlCheck? streamlink = null)
    {
        if (recorder == RecorderChoice.Ffmpeg) return SourceKind.Direct;
        if (recorder == RecorderChoice.Streamlink) return SourceKind.Page;

        var uri = Validate(url);
        if (uri.Scheme is not ("http" or "https")) return SourceKind.Direct;
        if (PageHosts.Any(h => HostIs(uri.Host, h))) return SourceKind.Page;

        var path = uri.AbsolutePath.ToLowerInvariant();
        if (DirectExtensions.Any(path.EndsWith) || uri.Host.EndsWith("vrcdn.live", StringComparison.OrdinalIgnoreCase))
            return SourceKind.Direct;

        return streamlink?.CanHandle(Normalize(url)) == true ? SourceKind.Page : SourceKind.Direct;
    }

    /// <summary>Cheap description for the UI. Never throws.</summary>
    public static LinkInfo Describe(string url, RecorderChoice recorder, IStreamlinkUrlCheck? streamlink = null)
    {
        try
        {
            var uri = Validate(url);
            if (recorder == RecorderChoice.Streamlink && uri.Scheme is not ("http" or "https"))
                throw new UserInputException("Streamlink only works with http and https links.");
            var kind = Classify(url, recorder, streamlink);
            return new LinkInfo(true, null, Label(url), kind, kind == SourceKind.Page ? "Streamlink" : "FFmpeg");
        }
        catch (UserInputException ex)
        {
            return new LinkInfo(false, ex.Message, "", SourceKind.Direct, "FFmpeg");
        }
    }

    public static string Label(string url)
    {
        var uri = Validate(url);
        var host = uri.Host.ToLowerInvariant();
        if (host.EndsWith("vrcdn.live"))
            return uri.Scheme.StartsWith("rtsp") ? "VRCDN · RTSP" : "VRCDN · MPEG-TS";
        if (HostIs(host, "twitch.tv")) return "Twitch";
        if (HostIs(host, "youtube.com") || HostIs(host, "youtu.be")) return "YouTube";
        if (HostIs(host, "kick.com")) return "Kick";
        return $"{host} · {uri.Scheme.ToUpperInvariant()}";
    }

    /// <summary>Name for a link without a name (spec 4.1).</summary>
    public static string DeriveName(string url)
    {
        var uri = Validate(url);
        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToList();
        string? name = null;
        if (host.EndsWith("vrcdn.live"))
        {
            name = segments.LastOrDefault();
            if (name != null && name.EndsWith(".live.ts", StringComparison.OrdinalIgnoreCase))
                name = name[..^8];
        }
        else if (PageHosts.Any(h => HostIs(host, h)))
        {
            // youtube.com/channel/<id>, /c/<name>, /user/<name>: the name is the second segment
            if (segments.Count > 1 && segments[0] is "channel" or "c" or "user")
                segments.RemoveAt(0);
            name = segments.FirstOrDefault()?.TrimStart('@');
        }
        return string.IsNullOrWhiteSpace(name) ? uri.Host : name;
    }

    /// <summary>Replaces "user:pass@" in every link of a text by "***@".</summary>
    public static string Mask(string text) => LinkMask.Credentials(text);

    // Twitch and Kick: a second part like this is a page of the channel in the first part.
    private static readonly string[] ChannelSubPages = ["videos", "clips", "about", "schedule"];

    /// <summary>True when the name is only the first part of a longer link of a video site ("embed", "popout"): a kind of page, not a person. A channel's own sub page (twitch.tv/name/videos) is not one.</summary>
    public static bool IsKindOfPage(Uri link, string name)
    {
        if (!PageHosts.Any(h => HostIs(link.Host, h))) return false;
        var segments = link.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 && (HostIs(link.Host, "twitch.tv") || HostIs(link.Host, "kick.com"))
            && ChannelSubPages.Contains(segments[1], StringComparer.OrdinalIgnoreCase)) return false;
        // On Twitch and Kick the query of a channel page is only tracking. On YouTube it can say what is played.
        return segments.Length > 0 && (segments.Length > 1 || link.Query.Length > 0 && HostIs(link.Host, "youtube.com"))
            && !segments[0].StartsWith('@') && Uri.UnescapeDataString(segments[0]).Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HostIs(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
