using StreamRecorder.Core;

namespace StreamRecorder.Engine;

internal sealed record ParsedLink(string Name, string Url);

internal sealed record LinkParseResult(IReadOnlyList<ParsedLink> Links, int Duplicates, IReadOnlyList<string> Rejected);

/// <summary>Reads a pasted or imported list of "name, link" lines (spec 4.1).</summary>
internal static class LinkParser
{
    public const int MaxChars = 1024 * 1024;
    public const int MaxLines = 2000;

    private static readonly char[] TrailingSeparators = [' ', '\t', '-', ':', '|', '=', ','];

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
                rejected.Add(line);
                continue;
            }

            try
            {
                var url = match.Value;
                var identity = StreamUrl.Identity(url);
                if (!seen.Add(identity))
                {
                    duplicates++;
                    continue;
                }
                var name = line[..match.Index].TrimEnd(TrailingSeparators).Trim();
                links.Add(new ParsedLink(name.Length > 0 ? name : StreamUrl.DeriveName(url), url));
            }
            catch (UserInputException)
            {
                rejected.Add(StreamUrl.Mask(line));
            }
        }
        return new LinkParseResult(links, duplicates, rejected);
    }
}
