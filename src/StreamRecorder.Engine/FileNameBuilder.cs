using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Builds safe, unique recording paths (spec 6.5).</summary>
internal static partial class FileNameBuilder
{
    public const string DefaultPattern = "{name} - {date} {time}";
    public const int MaxSegmentLength = 100;
    public const int MaxPathLength = 240;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex(@"[<>:""/\\|?*\p{Cc}]")]
    private static partial Regex InvalidChars();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    /// <summary>Makes one path segment safe for Windows.</summary>
    public static string SanitizeSegment(string? text, int maxLength = MaxSegmentLength)
    {
        var s = InvalidChars().Replace(text ?? "", "_");
        s = Spaces().Replace(s, " ").Trim(' ', '.');
        if (Reserved.Contains(s.Split('.')[0].TrimEnd()))
            s = "_" + s;
        if (s.Length > maxLength)
        {
            var cut = maxLength;
            if (char.IsHighSurrogate(s[cut - 1])) cut--;   // keep surrogate pairs whole
            s = s[..cut].TrimEnd(' ', '.');
        }
        return s.Length == 0 ? "stream" : s;
    }

    /// <summary>
    /// A stem that ends in ".part" (any case) looks like the temp name of a conversion, repair or silence cut ("&lt;stem&gt;.part&lt;ext&gt;"),
    /// which those jobs write to and delete: such a recording could be destroyed by a job on another one. The dot becomes "_".
    /// </summary>
    public static string NotTempName(string stem) =>
        stem.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ? stem[..^5] + "_" + stem[^4..] : stem;

    /// <summary>File name without extension from a pattern. All times are local time.</summary>
    public static string ApplyPattern(string pattern, string name, string? title, DateTime localTime)
    {
        string Fill(string p) => p
            .Replace("{name}", name)
            .Replace("{date}", localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Replace("{time}", localTime.ToString("HH-mm-ss", CultureInfo.InvariantCulture))
            .Replace("{title}", title ?? "");

        var result = Fill(pattern ?? "");
        return string.IsNullOrWhiteSpace(result) ? Fill(DefaultPattern) : result;
    }

    /// <summary>
    /// Absolute path for a new recording. Stays inside <paramref name="recordingsFolder"/>, under
    /// <see cref="MaxPathLength"/> characters, and does not exist yet.
    /// </summary>
    /// <param name="exists">Replaces File.Exists, so the caller can also reserve other file names.</param>
    public static string Build(string recordingsFolder, bool folderPerChannel, string pattern, string name,
        string? title, DateTime localTime, string extension, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(recordingsFolder));
        var folder = folderPerChannel ? Path.Combine(root, SanitizeSegment(name)) : root;
        var baseName = SanitizeSegment(ApplyPattern(pattern, name, title, localTime));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;   // a drive root keeps its "\"

        // room for "folder\" + base + " (99)" + extension
        var room = MaxPathLength - folder.Length - 1 - extension.Length - 5;
        if (room < 1)
            throw new UserInputException("The recordings folder path is too long.");
        baseName = SanitizeSegment(baseName, Math.Min(baseName.Length, room));
        baseName = NotTempName(baseName);

        for (var n = 1; ; n++)
        {
            var file = n == 1 ? baseName + extension : $"{baseName} ({n}){extension}";
            var full = Path.GetFullPath(Path.Combine(folder, file));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new UserInputException("The file name points outside the recordings folder.");
            if (!exists(full)) return full;
        }
    }
}
