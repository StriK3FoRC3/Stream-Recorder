using System.Globalization;
using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

// "Find recordings": adds the recordings of the recordings folder that are not in the list. Only on request: "Remove from list" keeps the file on purpose.
public sealed partial class RecorderEngine
{
    /// <summary>A file written to this recently may still be in use (a recording, a copy that is not finished).</summary>
    private static readonly TimeSpan FindFreshAge = TimeSpan.FromMinutes(2);

    /// <summary>Asking ffmpeg for the length of one file must not hold the scan up longer than this.</summary>
    private static readonly TimeSpan FindDurationTimeout = TimeSpan.FromSeconds(10);

    internal const string FoundNote = "Found in the recordings folder";

    /// <summary>The name of a found file that names no DJ.</summary>
    private const string NoDjName = "Unknown";

    private static readonly string[] FindExtensions = [".mkv", ".mp4", ".ts"];

    /// <summary>The date and time of the file name pattern, "yyyy-MM-dd HH-mm-ss" (the values are checked afterwards).</summary>
    [GeneratedRegex(@"(?<!\d)(?<stamp>\d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2})(?!\d)")]
    private static partial Regex StampInName();

    private readonly CancellationTokenSource _findStop = new();
    private Task<int>? _find;   // under _gate: the scan that runs now

    /// <summary>A file the scan found, before its length is read.</summary>
    private sealed record FoundFile(FileInfo File, DateTime LocalStart, string ChannelText);

    /// <summary>
    /// Relocates entries whose file was moved into the recordings folder, then adds the recordings of that folder (the root and its direct subfolders)
    /// that the list does not have. Returns how many entries were relocated or added. A second call while one runs gets the same answer.
    /// Files are only read, never changed, moved or deleted.
    /// </summary>
    public Task<int> FindRecordingsAsync()
    {
        lock (_gate)
        {
            if (_stopped) return Task.FromResult(0);
            if (_find is { IsCompleted: false } running) return running;
            var task = Task.Run(() => FindRecordingsCoreAsync(_findStop.Token));
            _find = task;
            Track(task);
            return task;
        }
    }

    private async Task<int> FindRecordingsCoreAsync(CancellationToken ct)
    {
        var relocated = 0;
        try
        {
            relocated = RefreshFiles();   // entries first: the files the list lost track of are not found a second time
            var root = RecordingsFolderPath;
            HashSet<string> known, busy;
            Channel[] channels;
            lock (_gate) (known, busy, channels) = FindSnapshot();

            var files = ScanRecordingsFolder(root, known, busy, ct);
            var entries = new List<RecordingEntry>(files.Count);
            foreach (var file in files)   // one file at a time: ffmpeg is a helper here, not a load
            {
                ct.ThrowIfCancellationRequested();
                var duration = await MediaDurationAsync(file.File.FullName, ct).ConfigureAwait(false) ?? TimeSpan.Zero;
                if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
                var started = LocalToUtc(file.LocalStart);
                var (channelId, channelName, djUnknown) = ResolveChannel(file.ChannelText, channels);
                entries.Add(new RecordingEntry
                {
                    ChannelId = channelId, ChannelName = channelName, FilePath = file.File.FullName, StartedUtc = started,
                    EndedUtc = duration > TimeSpan.Zero ? started + duration : file.File.LastWriteTimeUtc,
                    DurationSeconds = duration.TotalSeconds, SizeBytes = file.File.Length,
                    Format = RecordingFormats.FromPath(file.File.FullName), Status = RecordingStatus.Completed, Note = FoundNote,
                    Found = true, DjUnknown = djUnknown,
                });
            }

            var added = 0;
            lock (_gate)
            {
                // the list may have changed while ffmpeg looked at the files: look again
                if (!_stopped && !ct.IsCancellationRequested && entries.Count > 0 && string.Equals(RecordingsFolderPath, root, StringComparison.OrdinalIgnoreCase))
                {
                    (known, busy, _) = FindSnapshot();
                    foreach (var entry in entries)
                    {
                        if (!known.Add(Path.GetFullPath(entry.FilePath)) || busy.Contains(WithoutExtension(entry.FilePath))) continue;
                        _history.Add(entry);
                        added++;
                    }
                    if (added > 0)
                    {
                        var sorted = _history.OrderByDescending(e => e.StartedUtc).ToList();   // newest first, equal times keep their order
                        _history.Clear();
                        _history.AddRange(sorted);
                        SaveHistory();
                    }
                }
            }
            if (added > 0)
            {
                AddActivity(ActivityLevel.Info, null, added == 1 ? "Found 1 recording in the recordings folder" : $"Found {added} recordings in the recordings folder");
                Fire(RecordingsChanged);
            }
            return relocated + added;
        }
        catch (OperationCanceledException)   // the engine stops
        {
            return relocated;
        }
    }

    /// <summary>Caller holds the lock. The full path of every entry, and the paths (without extension) that a running job reserves: x.ts and x.mkv are one recording.</summary>
    private (HashSet<string> Known, HashSet<string> Busy, Channel[] Channels) FindSnapshot()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _history)
        {
            string full;
            try { full = Path.GetFullPath(entry.FilePath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            known.Add(full);
            if (entry.Status is RecordingStatus.Recording or RecordingStatus.Converting || _repairs.ContainsKey(entry.Id) || _cuts.ContainsKey(entry.Id))
                busy.Add(WithoutExtension(full));
        }
        return (known, busy, [.. _channels]);
    }

    private static string WithoutExtension(string path) => Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));

    /// <summary>The recordings in the root and in its direct subfolders that qualify, oldest name first. Problems are reported as activity warnings, never thrown.</summary>
    private List<FoundFile> ScanRecordingsFolder(string root, HashSet<string> known, HashSet<string> busy, CancellationToken ct)
    {
        var found = new List<FoundFile>();
        var rootInfo = new DirectoryInfo(root);
        var folders = new List<DirectoryInfo> { rootInfo };
        try
        {
            if (!rootInfo.Exists)
            {
                AddActivity(ActivityLevel.Warning, null, $"The recordings folder was not found: {root}");
                return found;
            }
            foreach (var folder in rootInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                if (!Skip(folder) && !folder.Name.EndsWith(SilenceCutter.TempSuffix, StringComparison.OrdinalIgnoreCase)) folders.Add(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AddActivity(ActivityLevel.Warning, null, $"Could not read the recordings folder: {ex.Message}");
            if (!rootInfo.Exists) return found;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var unreadable = 0;
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in folder.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Qualifies(file, now, known, busy) is { } local)
                        found.Add(new FoundFile(file, local.Start, folder == rootInfo ? local.Prefix : folder.Name));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                unreadable++;
                _log.Warn($"Could not read the folder {folder.FullName}: {ex.Message}");
            }
        }
        if (unreadable > 0)
            AddActivity(ActivityLevel.Warning, null, unreadable == 1 ? "Could not read 1 folder of the recordings folder" : $"Could not read {unreadable} folders of the recordings folder");
        return found;
    }

    private static bool Skip(FileSystemInfo item) =>
        item.Attributes.HasFlag(FileAttributes.ReparsePoint) || item.Attributes.HasFlag(FileAttributes.Hidden) || item.Attributes.HasFlag(FileAttributes.System);

    /// <summary>The start time (local) and the text before the date when the file is a recording of this app that is not in the list yet; otherwise null.</summary>
    private static (DateTime Start, string Prefix)? Qualifies(FileInfo file, DateTime nowUtc, HashSet<string> known, HashSet<string> busy)
    {
        if (!FindExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) || Skip(file)) return null;
        if (file.Name.Contains(".part.", StringComparison.OrdinalIgnoreCase)) return null;   // the temp name of a conversion, a repair or a silence cut
        var stamp = StampInName().Match(file.Name);
        if (!stamp.Success || !DateTime.TryParseExact(stamp.Groups["stamp"].Value, "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            return null;
        try
        {
            if (known.Contains(file.FullName) || busy.Contains(WithoutExtension(file.FullName))) return null;
            if (file.Length < MinKeepBytes) return null;
            if (nowUtc - file.LastWriteTimeUtc < FindFreshAge) return null;
            if (IsOpenForWriting(file.FullName)) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;   // gone or not readable: not a file to add
        }
        var prefix = file.Name[..stamp.Index].TrimEnd();
        if (prefix.EndsWith('-')) prefix = prefix[..^1].TrimEnd();
        return (start, prefix.Length == 0 ? NoDjName : prefix);
    }

    /// <summary>True when another process holds the file open for writing (it would not let us read it).</summary>
    private static bool IsOpenForWriting(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>A stream whose name makes this folder name or file name prefix keeps its real name and Id; otherwise the text is the name and the Id is empty.</summary>
    private static (Guid Id, string Name, bool DjUnknown) ResolveChannel(string text, Channel[] channels)
    {
        var matches = Array.FindAll(channels, c => string.Equals(FileNameBuilder.SanitizeSegment(c.Name), text, StringComparison.OrdinalIgnoreCase));
        if (matches.Length == 0) return (Guid.Empty, text, false);
        // A name that names nobody: for the repeat check nobody is known, another stream with that name may be gone. The stream the file is listed
        // under is found as it always was, by the current links (it keeps its short-recording setting); the mark also knows a name that only said
        // an older link.
        var djUnknown = Array.Exists(matches, c => NamesOnlyTheLink(c.Name.Trim(), c));
        if (matches.Length > 1 && Array.Exists(matches, c => NamesOnlyTheLinkNow(c.Name.Trim(), c))) return (Guid.Empty, matches[0].Name, true);
        return (matches[0].Id, matches[0].Name, djUnknown);
    }

    /// <summary>The local time in a file name as UTC. A time that does not exist (the clock jumped forward) counts one hour later.</summary>
    private DateTime LocalToUtc(DateTime local)
    {
        var zone = _time.LocalTimeZone;
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
    }

    /// <summary>The length of a media file from "ffmpeg -i" (a few seconds at most). Null when it cannot be read.</summary>
    private async Task<TimeSpan?> MediaDurationAsync(string file, CancellationToken ct)
    {
        if (_options.MediaDuration is { } custom) return await custom(file, ct).ConfigureAwait(false);
        var ffmpeg = _tools.Ffmpeg.Path;
        if (ffmpeg == null) return null;
        var info = await ProcessRunner.RunAsync(ffmpeg, FfmpegArgs.HevcCheck(file), FindDurationTimeout, null, ct, _job).ConfigureAwait(false);   // exits with an error (no output file): fine
        return info.Started && !info.TimedOut ? MediaSummaryParser.ParseDuration(info.StdErr) : null;
    }
}
