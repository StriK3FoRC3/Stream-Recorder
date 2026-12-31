using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

internal sealed record ParsedLink(string Name, string Url);

internal sealed record LinkParseResult(IReadOnlyList<ParsedLink> Links, int Duplicates, IReadOnlyList<string> Rejected);

/// <summary>Reads a pasted or imported list of "name, link" lines (spec 4.1).</summary>
internal static partial class LinkParser
{
    public const int MaxChars = 1024 * 1024;
    public const int MaxLines = 2000;

    private static readonly char[] TrailingSeparators = [' ', '\t', '-', ':', '|', '=', ',', '<', '(', '['];

    /// <param name="existingUrls">Links that are already in the list (any form: they are compared by <see cref="StreamUrl.Identity"/>).</param>
    /// <exception cref="UserInputException">The text is over the size limits.</exception>
    public static LinkParseResult Parse(string text, IEnumerable<string>? existingUrls = null)
    {
        if (text.Length > MaxChars)
            throw new UserInputException("This text is too large (1 MB at most).");
        var lines = text.Split('\n');
        if (lines.Length > MaxLines)
            throw new UserInputException($"Too many lines ({MaxLines} at most).");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingUrls ?? [])
        {
            try { seen.Add(StreamUrl.Identity(existing)); }
            catch (UserInputException) { }   // a hand-edited channels.json can hold anything
        }
        var links = new List<ParsedLink>();
        var rejected = new List<string>();
        var duplicates = 0;

        foreach (var raw in lines)
        {
            var line = raw.Trim('\r', '﻿').Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var match = StreamUrl.UrlRegex().Match(line);
            if (!match.Success)
            {
                rejected.Add(MaskLine(line));   // "ftp://user:pw@host" is shown to the user too
                continue;
            }

            try
            {
                var url = TrimPunctuation(match.Value);
                var identity = StreamUrl.Identity(url);
                if (!seen.Add(identity))
                {
                    duplicates++;
                    continue;
                }
                var name = MaskLine(line[..match.Index]).TrimEnd(TrailingSeparators).Trim();   // another link with a login can stand there, and the name is shown and goes into file names
                links.Add(new ParsedLink(name.Length > 0 ? name : StreamUrl.DeriveName(url), url));
            }
            catch (UserInputException)
            {
                rejected.Add(MaskLine(line));
            }
        }
        return new LinkParseResult(links, duplicates, rejected);
    }

    // Mask() ends a link at whitespace, but a link can be refused because its password holds a space
    [GeneratedRegex(@"(?<=://)[^/?#]+@")]
    private static partial Regex CredentialsWithSpaces();

    private static string MaskLine(string line) => CredentialsWithSpaces().Replace(StreamUrl.Mask(line), "***@");

    /// <summary>Drops what stands after a link in a list or a chat message ("&lt;url&gt;", "url,"). A bracket that opens inside the link stays.</summary>
    private static string TrimPunctuation(string url)
    {
        if (url.Length > StreamUrl.MaxLength) return url;   // refused as too long anyway, and each step below reads the whole link
        while (url.Length > 0 && (url[^1] is '>' or ',' or ';' or '.' or '"' or '\''
                                  || Unopened(url, '(', ')') || Unopened(url, '[', ']') || Unopened(url, '{', '}')))
            url = url[..^1];
        return url;

        static bool Unopened(string url, char open, char close) => url[^1] == close && url.AsSpan().Count(open) < url.AsSpan().Count(close);
    }
}
