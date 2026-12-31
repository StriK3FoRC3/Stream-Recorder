using System.Globalization;
using System.Text.RegularExpressions;

namespace StreamRecorder.Repeats;

public sealed record MediaFile(string Path, string Dj, DateTime Started, DateTime LastWriteUtc);

/// <summary>Finds the recordings. The DJ is the name of the folder a file is in.</summary>
public static partial class LibraryScanner
{
    private static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".ts", ".webm", ".m4a", ".mp3", ".aac", ".flac", ".wav", ".ogg", ".opus",
    };

    /// <summary>All media files below root, sorted by DJ and then start time.</summary>
    public static Task<IReadOnlyList<MediaFile>> ScanAsync(string root, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<MediaFile>>(() =>
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            options.AttributesToSkip |= FileAttributes.ReparsePoint;

            var files = new List<MediaFile>();
            foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Extensions.Contains(file.Extension)) continue;
                // "<name>.part.<ext>" is a temp file of the recorder: a copy of a recording, not a set.
                if (Path.GetFileNameWithoutExtension(file.Name).EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(new MediaFile(
                    file.FullName,
                    file.Directory!.Name,
                    ParseStartTime(file.Name, file.CreationTime),
                    file.LastWriteTimeUtc));
            }
            return files
                .OrderBy(f => f.Dj, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Started)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, cancellationToken);

    /// <summary>Reads " - yyyy-MM-dd HH-mm-ss" from the end of the file name.</summary>
    public static DateTime ParseStartTime(string fileName, DateTime fallback)
    {
        Match match = StartTimeSuffix().Match(Path.GetFileNameWithoutExtension(fileName));
        return match.Success && DateTime.TryParseExact(
            match.Groups[1].Value, "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime started)
            ? started
            : fallback;
    }

    [GeneratedRegex(@" - ([0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}-[0-9]{2}-[0-9]{2})$")]
    private static partial Regex StartTimeSuffix();
}
