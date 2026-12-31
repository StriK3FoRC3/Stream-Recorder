using StreamRecorder.Core;

namespace StreamRecorder.Engine;

public sealed partial class RecorderEngine
{
    public event Action? RecordingsChanged;

    /// <summary>A recording this young is never auto-removed for a missing file (it may not exist yet).</summary>
    private static readonly TimeSpan AutoRemoveGrace = TimeSpan.FromSeconds(60);

    /// <summary>Entries whose file was missing in the last scan. An entry is only auto-removed when it is missing in two scans in a row (a hiccup of a NAS or USB disk must not wipe the list).</summary>
    private HashSet<Guid> _missingLastScan = [];

    /// <summary>Newest first.</summary>
    public IReadOnlyList<RecordingEntry> Recordings
    {
        get
        {
            lock (_gate) return [.. _history];
        }
    }

    private List<RecordingEntry> LoadHistory()
    {
        var entries = new List<RecordingEntry>();
        foreach (var stored in _historyStore.Load().Recordings ?? [])
        {
            try
            {
                entries.Add(stored.ToEntry(_paths));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _log.Warn($"Skipped a history entry with a bad path: {ex.Message}");
            }
        }
        return [.. entries.DistinctBy(e => e.Id).OrderByDescending(e => e.StartedUtc)];
    }

    /// <summary>Caller holds the lock.</summary>
    private void SaveHistory()
    {
        var file = new HistoryFile { Recordings = [.. _history.Select(e => StoredRecording.From(e, _paths))] };
        TrySave(() => _historyStore.Save(file));
    }

    /// <summary>Changes one entry and saves. Null when the entry does not exist (any more).</summary>
    private RecordingEntry? Modify(Guid id, Func<RecordingEntry, RecordingEntry> change, bool save = true)
    {
        lock (_gate)
        {
            var index = _history.FindIndex(e => e.Id == id);
            if (index < 0) return null;
            _history[index] = change(_history[index]);
            if (save) SaveHistory();
            return _history[index];
        }
    }

    private const string CrashedNote = "The app closed or crashed while recording";

    /// <summary>The note while a repair the user asked for is queued or runs.</summary>
    private const string RepairingNote = "Repairing";

    /// <summary>
    /// Spec 6.4: entries left in Recording or Converting become Interrupted when their file is at least 64 KB,
    /// otherwise they are removed (unless their drive is not attached: then they stay as Interrupted, file missing).
    /// </summary>
    private void RecoverInterrupted()
    {
        var messages = new List<(ActivityLevel Level, string Channel, string Text)>();
        lock (_gate)
        {
            var changed = false;
            for (var i = _history.Count - 1; i >= 0; i--)
            {
                var entry = _history[i];
                if (entry.Status is not (RecordingStatus.Recording or RecordingStatus.Converting)) continue;
                changed = true;

                var file = new FileInfo(entry.FilePath);
                // a conversion that finished its rename just before the crash: the converted file is the recording
                var converted = new FileInfo(Path.ChangeExtension(entry.FilePath, RecordingFormats.Extension(entry.Format)));
                if (!file.Exists && entry.Status == RecordingStatus.Converting && converted.Exists && converted.Length >= MinKeepBytes)
                {
                    _history[i] = entry with
                    {
                        Status = RecordingStatus.Completed, FilePath = converted.FullName, SizeBytes = converted.Length,
                        Format = RecordingFormats.FromPath(converted.FullName),
                    };
                }
                else if (file.Exists && file.Length >= MinKeepBytes && entry.Status == RecordingStatus.Converting && entry.EndedUtc != null
                         && string.Equals(file.Extension, RecordingFormats.Extension(entry.Format), StringComparison.OrdinalIgnoreCase))
                {
                    // a repair or a silence cut in place that did not finish: the file is replaced in one step, so it is still whole. The note says how
                    // it ended, but not the busy text of a repair by hand: nothing runs any more.
                    _history[i] = entry with
                    {
                        Status = RecordingStatus.Completed, SizeBytes = file.Length, BusyText = null,
                        Note = entry.Note == RepairingNote ? null : entry.Note,
                    };
                }
                else if (file.Exists && file.Length >= MinKeepBytes)
                {
                    var ended = file.LastWriteTimeUtc;
                    _history[i] = entry with
                    {
                        Status = RecordingStatus.Interrupted, EndedUtc = ended, SizeBytes = file.Length,
                        DurationSeconds = Math.Max(0, (ended - entry.StartedUtc).TotalSeconds),
                        Format = RecordingFormats.FromPath(entry.FilePath),
                        Note = CrashedNote,
                    };
                    messages.Add((ActivityLevel.Warning, entry.ChannelName,
                        $"A recording was interrupted ({Path.GetFileName(entry.FilePath)}). You can repair it in Recordings."));
                }
                else if (!file.Exists && DriveMissing(entry.FilePath))
                {
                    // the drive is not attached: the file may be fine, so keep the entry for a later repair
                    _history[i] = entry with
                    {
                        Status = RecordingStatus.Interrupted, EndedUtc = entry.EndedUtc ?? entry.StartedUtc, FileMissing = true,
                        Format = RecordingFormats.FromPath(entry.FilePath),
                        Note = CrashedNote,
                    };
                }
                else
                {
                    if (file.Exists) TryDelete(file.FullName);   // too small to be worth anything
                    _history.RemoveAt(i);
                }
            }
            if (changed) SaveHistory();
        }
        foreach (var (level, channel, text) in messages) AddActivity(level, channel, text);
    }

    public void RemoveRecording(Guid id, bool deleteFile) => RemoveRecordings([id], deleteFile);

    /// <summary>Removes several entries with one history save and one change event. Entries in use (recording, converting) are skipped.</summary>
    public void RemoveRecordings(IReadOnlyCollection<Guid> ids, bool deleteFiles)
    {
        var removed = new List<RecordingEntry>();
        lock (_gate)
        {
            foreach (var id in ids.Distinct())
            {
                var entry = _history.Find(e => e.Id == id);
                if (entry == null || entry.Status is RecordingStatus.Recording or RecordingStatus.Converting) continue;   // still in use
                _history.Remove(entry);
                removed.Add(entry);
            }
            if (removed.Count > 0) SaveHistory();
            // a file that stays after all is not a recording that just ended any more: the repeat rule must not take it by itself
            if (deleteFiles)
                foreach (var job in RepeatJobs()) job.New.ExceptWith(removed.Select(e => e.Id));
        }
        if (removed.Count == 0) return;
        if (!deleteFiles) ForgetRepeats([.. removed.Select(e => e.Id)]);
        Fire(RecordingsChanged);

        if (!deleteFiles) return;
        Track(Task.Run(() =>
        {
            var gone = new List<Guid>();   // only these lose their repeat results and keep marks
            foreach (var entry in removed)
            {
                bool moved;
                try
                {
                    StopRepeatRead(entry.FilePath);   // the entry is out of the list: no new read can start
                    moved = !File.Exists(entry.FilePath) || MoveDeletedFile(entry.FilePath);
                }
                catch (Exception ex)   // any doubt: the file stays, and so does its entry
                {
                    _log.Warn($"Could not move {Path.GetFileName(entry.FilePath)} to the Recycle Bin: {ex.Message}");
                    moved = false;
                }
                if (moved || !File.Exists(entry.FilePath))
                {
                    gone.Add(entry.Id);
                    continue;
                }
                PutBack(entry, gone);   // "No" to Windows' question, or the file is in use
                Fire(RecordingsChanged);
                AddActivity(ActivityLevel.Warning, entry.ChannelName, $"Could not move {Path.GetFileName(entry.FilePath)} to the Recycle Bin.");
            }
            ForgetRepeats(gone);
        }));
    }

    /// <summary>"Delete file": moves a file to the Recycle Bin, Windows may ask before it deletes for good. Tests pass a fake.</summary>
    internal Func<string, bool> MoveDeletedFile { get; set; } = RecycleBin.Move;

    /// <summary>The file of a removed entry is still there: the entry goes back to its place, newest first.</summary>
    private void PutBack(RecordingEntry entry, List<Guid> gone)
    {
        lock (_gate)
        {
            // "Find recordings" may have listed the file again meanwhile: the old entry knows more, it takes that place
            var twins = _history.Where(e => SamePath(e.FilePath, entry.FilePath)).ToList();
            if (twins.Any(e => e.Status is RecordingStatus.Recording or RecordingStatus.Converting)) return;
            foreach (var twin in twins)
            {
                _history.Remove(twin);
                gone.Add(twin.Id);
            }
            var at = _history.FindIndex(e => e.StartedUtc < entry.StartedUtc);
            _history.Insert(at < 0 ? _history.Count : at, entry);
            SaveHistory();
        }
    }

    /// <summary>A repair that is in the queue or running. <paramref name="Automatic"/>: the app started it, the user did not ask.</summary>
    private sealed record RepairState(TaskCompletionSource Done, RecordingStatus Previous, bool Automatic, string FilePath, string? NoteBefore);

    /// <summary>The start of the note of an entry whose automatic repair failed. The next start does not try that file again; "Repair" in the menu does.</summary>
    private const string RepairFailedNote = "The seek index could not be rebuilt";

    /// <summary>
    /// True when a repair of this file failed before: by itself ("The seek index could not be rebuilt: ..."), inside a silence cut
    /// ("Silence not cut: the seek index could not be rebuilt: ...") or by hand ("Repair failed: ...").
    /// </summary>
    private static bool RepairFailedBefore(string? note) =>
        note != null && (note.Contains(RepairFailedNote, StringComparison.OrdinalIgnoreCase)
            || note.StartsWith("Repair failed", StringComparison.Ordinal));

    public Task RepairRecordingAsync(Guid id) => StartRepair(id, automatic: false);

    /// <summary>
    /// Queues a repair job for one entry. Does nothing for an entry that is recording, converting or repairing already, and never
    /// queues a second job for the same file. A manual repair says why it cannot run; an automatic one only writes the app log.
    /// The task ends when the job has reported.
    /// </summary>
    private Task StartRepair(Guid id, bool automatic)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingEntry? entry;
        string? problem = null;
        lock (_gate)
        {
            entry = _history.Find(e => e.Id == id);
            if (entry == null || entry.Status is RecordingStatus.Recording or RecordingStatus.Converting) return Task.CompletedTask;
            if (_stopped || _removing.Contains(id) || _repairs.ContainsKey(id) || _repairs.Values.Any(r => SamePath(r.FilePath, entry.FilePath)))
                return Task.CompletedTask;
            if (!File.Exists(entry.FilePath)) problem = "the file is missing";
            else if (_tools.Ffmpeg.Path == null) problem = "FFmpeg not found";
            else
            {
                _repairs[id] = new RepairState(done, entry.Status, automatic, entry.FilePath, entry.Note);
                // an automatic repair keeps the note: it says how the recording ended
                _history[_history.IndexOf(entry)] = entry with { Status = RecordingStatus.Converting, Note = automatic ? entry.Note : RepairingNote };
                SaveHistory();
            }
        }
        if (problem != null)
        {
            if (automatic) _log.Info($"{entry.ChannelName}: {Path.GetFileName(entry.FilePath)} was not repaired by itself: {problem}");
            else AddActivity(ActivityLevel.Warning, entry.ChannelName, $"Repair failed: {problem}");
            return Task.CompletedTask;
        }

        Fire(RecordingsChanged);
        EnqueueOnFreeFile(new PostProcessJob(id, entry.FilePath, RecordingFormats.FromPath(entry.FilePath), Repair: true));
        return done.Task;
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// At start: every kept recording whose .mkv ffmpeg never finished (killed, crashed) gets a repair job. They run one after
    /// another at low priority. Recordings still in use are not touched, and neither is a file whose automatic repair failed before.
    /// </summary>
    internal void RepairUnfinishedRecordings()
    {
        if (_tools.Ffmpeg.Path == null) return;
        RecordingEntry[] candidates;
        lock (_gate)
        {
            candidates = [.. _history.Where(e => e.Status is RecordingStatus.Completed or RecordingStatus.Interrupted
                && !e.FileMissing && !_repairs.ContainsKey(e.Id)
                && string.Equals(Path.GetExtension(e.FilePath), ".mkv", StringComparison.OrdinalIgnoreCase)
                && !RepairFailedBefore(e.Note))];
        }
        foreach (var entry in candidates)   // the disk is read outside the lock: a NAS or USB disk can be slow
        {
            lock (_gate)
                if (_stopped) return;
            if (MatroskaCheck.Inspect(entry.FilePath) == MatroskaState.Unfinished) StartRepair(entry.Id, automatic: true);
        }
    }

    /// <summary>A recording list this size or bigger, with every file missing, is a moved or renamed folder and not a clean-up (see <see cref="RefreshFiles"/>).</summary>
    private const int WholeListGoneMin = 3;

    /// <summary>True while the activity has said that the whole list is missing (said once, not at every scan).</summary>
    private bool _wholeListGoneSaid;

    public void RefreshRecordingFiles() => RefreshFiles();

    /// <summary>What one entry looked like on the disk. <paramref name="MovedTo"/>: the file was not at its path but is in the current recordings folder.</summary>
    private sealed record FileSeen(Guid Id, string Path, bool Exists, long Length, bool DriveThere, string? MovedTo = null, long MovedLength = 0);

    /// <summary>
    /// Looks at the file of every entry. A missing file is first looked for in the current recordings folder (the user changed the folder and moved the files by hand);
    /// an entry whose file is found there points to it. Entries whose file is still missing are marked; the ones that stay missing in two scans in a row are removed,
    /// unless every finished entry is missing (3 or more): that is a moved or renamed folder, the entries stay marked as missing ("Remove missing" clears them).
    /// Returns how many entries were relocated.
    /// </summary>
    private int RefreshFiles()
    {
        // The disk checks run outside the lock (a NAS or USB disk can hang); the results are applied by Id afterwards.
        RecordingEntry[] snapshot;
        HashSet<Guid> busy;
        lock (_gate)
        {
            snapshot = [.. _history];
            busy = [.. _repairs.Keys, .. _cuts.Keys];
        }
        var root = RecordingsFolderPath;
        var claimed = new HashSet<string>(snapshot.Select(e => e.FilePath), StringComparer.OrdinalIgnoreCase);   // a path that an entry has already is never taken by a second one
        var found = new List<FileSeen>(snapshot.Length);
        foreach (var entry in snapshot)
        {
            var info = new FileInfo(entry.FilePath);
            var exists = info.Exists;
            var seen = new FileSeen(entry.Id, entry.FilePath, exists, exists ? info.Length : 0, exists || !DriveMissing(entry.FilePath));
            if (!exists && entry.Status is not (RecordingStatus.Recording or RecordingStatus.Converting) && !busy.Contains(entry.Id)
                && FindMoved(entry, root, claimed) is { } moved)
            {
                claimed.Add(moved.Path);
                seen = seen with { MovedTo = moved.Path, MovedLength = moved.Length };
            }
            found.Add(seen);
        }

        var changed = false;
        var relocated = 0;
        var removedCount = 0;
        HashSet<Guid> remove;
        var sayWholeListGone = false;
        int total;
        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var eligible = new HashSet<Guid>();
            foreach (var (id, path, seenExists, seenLength, driveThere, movedTo, movedLength) in found)
            {
                var i = _history.FindIndex(e => e.Id == id);
                if (i < 0) continue;
                var entry = _history[i];
                if (entry.FilePath != path) continue;   // renamed meanwhile (conversion); the next refresh looks again
                var exists = seenExists;
                var length = seenLength;
                if (movedTo != null && entry.Status is not (RecordingStatus.Recording or RecordingStatus.Converting)
                    && !_repairs.ContainsKey(id) && !_cuts.ContainsKey(id)
                    && !_history.Any(e => e.Id != id && SamePath(e.FilePath, movedTo)))
                {
                    entry = entry with { FilePath = movedTo };   // everything else about the recording stays
                    exists = true;
                    length = movedLength;
                    relocated++;
                    changed = true;
                }
                // The user deleted the file and the drive is there: drop the entry. Entries in use or just started stay (the file may not exist yet).
                // A repair replaces the file: the entry stays until it has reported (its status is Converting too, this is the second lock).
                if (!exists && driveThere
                    && entry.Status is not (RecordingStatus.Recording or RecordingStatus.Converting)
                    && !_repairs.ContainsKey(id) && !_cuts.ContainsKey(id)
                    && now - entry.StartedUtc > AutoRemoveGrace)
                    eligible.Add(id);
                var fresh = entry with { FileMissing = !exists };
                if (exists && entry.Status is RecordingStatus.Completed or RecordingStatus.Interrupted)
                    fresh = fresh with { SizeBytes = length };
                if (fresh == _history[i]) continue;
                _history[i] = fresh;
                changed = true;
            }

            // One decision for the whole scan: a list in which every finished entry is missing is not wiped. After such a scan nothing counts as "missing before".
            var finished = _history.Where(e => e.Status is RecordingStatus.Completed or RecordingStatus.Interrupted).ToList();
            total = finished.Count;
            var wholeListGone = total >= WholeListGoneMin && finished.All(e => e.FileMissing);
            if (wholeListGone) eligible.Clear();
            remove = eligible.Where(_missingLastScan.Contains).ToHashSet();
            if (remove.Count > 0)
            {
                removedCount = _history.RemoveAll(e => remove.Contains(e.Id));
                eligible.ExceptWith(remove);
                changed = true;
            }
            _missingLastScan = eligible;
            sayWholeListGone = wholeListGone && !_wholeListGoneSaid;
            _wholeListGoneSaid = wholeListGone;
            if (relocated > 0 || removedCount > 0) SaveHistory();
        }
        ForgetRepeats(remove);
        if (relocated > 0)
            AddActivity(ActivityLevel.Info, null, relocated == 1 ? "Found 1 recording in the new folder" : $"Found {relocated} recordings in the new folder");
        if (removedCount > 0)
            AddActivity(ActivityLevel.Info, null, removedCount == 1
                ? "Removed 1 recording whose file was deleted"
                : $"Removed {removedCount} recordings whose files were deleted");
        if (sayWholeListGone)
            AddActivity(ActivityLevel.Warning, null, $"None of the {total} recordings can be found. They stay in the list. " +
                "If you moved the files, use Find recordings; \"Remove missing\" clears the list.");
        if (changed) Fire(RecordingsChanged);
        return relocated;
    }

    /// <summary>
    /// The file of an entry that is gone, looked for in the current recordings folder under the same name: in a folder of the old parent folder's name,
    /// in the folder of the channel's name, and in the root. Null when the entry is already in the folder, or when nothing is there that no other entry has.
    /// </summary>
    private static (string Path, long Length)? FindMoved(RecordingEntry entry, string root, HashSet<string> claimed)
    {
        try
        {
            var name = Path.GetFileName(entry.FilePath);
            if (string.IsNullOrEmpty(name) || IsInside(entry.FilePath, root)) return null;   // inside the folder: the user deleted it
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var oldParent = Path.GetFileName(Path.GetDirectoryName(entry.FilePath));
            foreach (var folder in new[] { oldParent, FileNameBuilder.SanitizeSegment(entry.ChannelName), "" })
            {
                if (folder is "." or "..") continue;
                var candidate = Path.GetFullPath(Path.Combine(fullRoot, folder ?? "", name));
                if (!IsInside(candidate, fullRoot) || claimed.Contains(candidate)) continue;
                var info = new FileInfo(candidate);
                if (info.Exists) return (info.FullName, info.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // an unreadable folder or a path that cannot exist: the entry stays as it is
        }
        return null;
    }

    private static bool IsInside(string path, string folder)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A conversion or repair ended (on the queue's thread).</summary>
    private void OnPostProcessFinished(PostProcessResult result)
    {
        var job = result.Job;
        if (job.Silence != null)
        {
            OnSilenceFinished(result);
            OnRecordingFinal(job.RecordingId);   // after the cut (and the conversion that follows it): the true end
            return;
        }
        RepairState? repair = null;
        lock (_gate)
        {
            if (job.Repair && _repairs.Remove(job.RecordingId, out var state)) repair = state;
        }

        // after a crash the noted length is a guess (it holds the time to connect): the repaired file says it better
        var length = result.Success && repair?.NoteBefore == CrashedNote
            ? MediaDurationAsync(result.FilePath, CancellationToken.None).GetAwaiter().GetResult()   // on the queue's thread
            : null;

        var updated = Modify(job.RecordingId, entry => job.Repair
            ? AfterRepair(length > TimeSpan.Zero ? entry with { DurationSeconds = length.Value.TotalSeconds } : entry, result, repair)
            : entry with
            {
                Status = RecordingStatus.Completed, FilePath = result.FilePath, Format = result.Format,
                SizeBytes = result.SizeBytes, Note = result.Note ?? entry.Note,
            });

        if (updated != null)
        {
            var name = Path.GetFileName(result.FilePath);
            if (repair is { Automatic: true })
                ReportAutomaticRepair(updated, result, name);
            else if (result.Success)
                AddActivity(ActivityLevel.Success, updated.ChannelName, job.Repair ? $"Repaired {name}" : $"Converted to {name}");
            else
                AddActivity(result.AppExit ? ActivityLevel.Info : ActivityLevel.Warning, updated.ChannelName, $"{result.Note} ({name})");
            Fire(RecordingsChanged);
        }
        ForgetReplacedRepeats(job.RecordingId);
        repair?.Done.TrySetResult();
        OnRecordingFinal(job.RecordingId);
    }

    /// <summary>
    /// What a repair does to the entry. A repair the user asked for says "Repaired" and goes back to the old status when it fails.
    /// An automatic one keeps the note on success; on failure the entry becomes Interrupted with the reason, so "Repair" shows in the menu.
    /// A repair that the closing app cancelled leaves the entry as it was; the next start looks at the file again.
    /// </summary>
    private static RecordingEntry AfterRepair(RecordingEntry entry, PostProcessResult result, RepairState? repair)
    {
        var automatic = repair is { Automatic: true };
        var done = entry with { FilePath = result.FilePath, Format = result.Format, SizeBytes = result.SizeBytes };
        if (result.Success)
            return done with { Status = RecordingStatus.Completed, FileMissing = false, Note = automatic ? entry.Note : "Repaired" };
        // the closing app is not a failed repair, by hand or not: "Repair failed" would keep the next start from trying again
        if (result.AppExit && repair != null)
            return done with { Status = repair.Previous, Note = repair.NoteBefore };
        if (!automatic)
            return done with { Status = repair?.Previous ?? RecordingStatus.Interrupted, Note = result.Note };
        return done with { Status = RecordingStatus.Interrupted, Note = $"{RepairFailedNote}: {result.Reason ?? "unknown error"}" };
    }

    /// <summary>A repair that the app started is quiet when it works (app log only) and warns when it does not.</summary>
    private void ReportAutomaticRepair(RecordingEntry entry, PostProcessResult result, string name)
    {
        if (result.Success)
            _log.Info($"{entry.ChannelName}: Rebuilt the seek index of {name}");
        else if (!result.AppExit)
            AddActivity(ActivityLevel.Warning, entry.ChannelName,
                $"Could not rebuild the seek index of {name}: {result.Reason ?? "unknown error"}. You can try Repair in Recordings.");
    }

    // ---- cutting silence ----

    /// <summary>What the row says while the silence job runs.</summary>
    internal const string CuttingText = "Cutting silence";

    /// <summary>A silence job that is in the queue or running. <paramref name="Manual"/>: the user asked for it.</summary>
    private sealed record CutState(TaskCompletionSource Done, RecordingStatus Previous, string? NoteBefore, bool Manual);

    private bool IsStopping
    {
        get
        {
            lock (_gate) return _stopped;
        }
    }

    /// <summary>
    /// Queues the silence job of an entry that is already Converting. The job repairs an unfinished file first, analyses, cuts, and converts last
    /// (<paramref name="convert"/>). One job per recording.
    /// </summary>
    private Task QueueCut(RecordingEntry entry, OutputFormat target, bool convert, bool manual, RecordingStatus? previous = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _cuts[entry.Id] = new CutState(done, previous ?? entry.Status, entry.Note, manual);
        EnqueueOnFreeFile(new PostProcessJob(entry.Id, entry.FilePath, target, Silence: SilenceCutOptions.From(Settings), Convert: convert));
        return done.Task;
    }

    /// <summary>The user chose "Cut silence" for one recording. Uses the current silence settings, also when "Cut silence after recording" is off.</summary>
    public Task CutSilenceAsync(Guid id)
    {
        RecordingEntry? entry;
        RecordingEntry busy;
        string? problem = null;
        lock (_gate)
        {
            entry = _history.Find(e => e.Id == id);
            if (entry == null || entry.Status != RecordingStatus.Completed || _stopped) return Task.CompletedTask;
            if (_cuts.ContainsKey(id) || _repairs.ContainsKey(id) || _removing.Contains(id)) return Task.CompletedTask;
            var extension = Path.GetExtension(entry.FilePath).ToLowerInvariant();
            if (extension is not (".mkv" or ".mp4")) problem = "only MKV and MP4 recordings can be cut";
            else if (!File.Exists(entry.FilePath)) problem = "the file is missing";
            else if (_tools.Ffmpeg.Path == null) problem = "FFmpeg not found";
            busy = entry with { Status = RecordingStatus.Converting, BusyText = CuttingText };
            if (problem == null)
            {
                _history[_history.IndexOf(entry)] = busy;
                SaveHistory();
            }
        }
        if (problem != null)
        {
            AddActivity(ActivityLevel.Warning, entry.ChannelName, $"Silence not cut: {problem} ({Path.GetFileName(entry.FilePath)})");
            return Task.CompletedTask;
        }

        Fire(RecordingsChanged);
        return QueueCut(entry, RecordingFormats.FromPath(entry.FilePath), convert: false, manual: true, previous: entry.Status);
    }

    private static string? AppendNote(string? note, string? extra) =>
        string.IsNullOrWhiteSpace(extra) ? note : string.IsNullOrWhiteSpace(note) ? extra : $"{note}. {extra}";

    /// <summary>A silence job ended (on the queue's thread): update the entry, then the Recycle Bin when the whole recording is silent.</summary>
    private void OnSilenceFinished(PostProcessResult result)
    {
        var job = result.Job;
        CutState? state;
        lock (_gate) _cuts.Remove(job.RecordingId, out state);
        var cut = result.Silence;
        var name = Path.GetFileName(result.FilePath);

        // the closing app cancelled it: the file is as it was (a step that was done stays done), the next start looks at it again
        if (result.AppExit)
        {
            Modify(job.RecordingId, e => e with
            {
                FilePath = result.FilePath, Format = result.Format, SizeBytes = result.SizeBytes,
                Status = state?.Previous ?? RecordingStatus.Completed, Note = state != null ? state.NoteBefore : e.Note, BusyText = null,
                // the cut that stays done has made it shorter: the repeat check compares its fingerprint with this length
                DurationSeconds = cut is { Kind: SilenceCutKind.Cut } ? cut.NewDurationSeconds : e.DurationSeconds,
            });
            Fire(RecordingsChanged);
            ForgetReplacedRepeats(job.RecordingId);
            state?.Done.TrySetResult();
            return;
        }

        RecordingEntry? before;
        lock (_gate) before = _history.Find(e => e.Id == job.RecordingId);
        if (before == null)
        {
            state?.Done.TrySetResult();
            return;
        }

        // the whole recording is silent
        if (result.Success && cut is { Kind: SilenceCutKind.Silent })
        {
            FinishSilentRecording(before, result, job.Silence!.TrashSilent, name);
            ForgetReplacedRepeats(job.RecordingId);
            state?.Done.TrySetResult();
            return;
        }

        string? cutNote = cut?.Kind switch
        {
            SilenceCutKind.Cut => $"Silence cut: {Display.Span(cut.RemovedSeconds)} removed",
            SilenceCutKind.Failed => $"Silence not cut: {cut.Reason}",
            _ => null,
        };
        var updated = Modify(job.RecordingId, e =>
        {
            var next = e with
            {
                Status = RecordingStatus.Completed, FilePath = result.FilePath, Format = result.Format, SizeBytes = result.SizeBytes,
                FileMissing = false, BusyText = null,
                Note = AppendNote(AppendNote(e.Note, cutNote), result.Note),
            };
            return cut is { Kind: SilenceCutKind.Cut } ? next with { DurationSeconds = cut.NewDurationSeconds } : next;
        });

        if (updated != null)
        {
            var manual = state?.Manual == true;
            if (cut is { Kind: SilenceCutKind.Cut })
                AddActivity(ActivityLevel.Success, updated.ChannelName,
                    $"Cut the silence out of {name}: {Display.Span(cut.RemovedSeconds)} removed ({Display.Size(before.SizeBytes)} to {Display.Size(result.SizeBytes)})");
            else if (cut is { Kind: SilenceCutKind.Failed })
                AddActivity(ActivityLevel.Warning, updated.ChannelName, $"Silence not cut: {cut.Reason} ({name})");
            else if (manual && cut is { Kind: SilenceCutKind.NothingToCut })
                AddActivity(ActivityLevel.Info, updated.ChannelName, cut.Reason == null ? $"No silence to cut in {name}" : $"Silence not cut: {cut.Reason} ({name})");
            if (!result.Success)   // the conversion after the cut did not work
                AddActivity(ActivityLevel.Warning, updated.ChannelName, $"{result.Note} ({name})");
            Fire(RecordingsChanged);
        }
        ForgetReplacedRepeats(job.RecordingId);
        state?.Done.TrySetResult();
    }

    /// <summary>
    /// A recording that is silent from start to end. With <paramref name="trash"/> the file goes to the Recycle Bin and the entry leaves the list;
    /// the bin is only asked through <see cref="IRecycleBin"/>, which never deletes for good. Whatever goes wrong, the file and the entry stay.
    /// </summary>
    private void FinishSilentRecording(RecordingEntry before, PostProcessResult result, bool trash, string name)
    {
        var id = before.Id;
        string note;
        if (trash)
        {
            RecycleOutcome outcome;
            try
            {
                StopRepeatRead(result.FilePath);   // none should run (the entry is still busy); the file must be free
                outcome = _recycle.MoveToBin(result.FilePath);
            }
            catch (Exception ex)   // any doubt: the file stays
            {
                outcome = new RecycleOutcome(false, ex.Message);
            }

            if (outcome.Moved)
            {
                lock (_gate)
                {
                    _history.RemoveAll(e => e.Id == id);
                    SaveHistory();
                }
                ForgetRepeats([id]);
                AddActivity(ActivityLevel.Info, before.ChannelName, $"{name}: silent from start to end, moved to the Recycle Bin ({Display.Size(result.SizeBytes)})");
                Fire(RecordingsChanged);
                return;
            }
            note = "Silent from start to end (could not move to the Recycle Bin)";
            AddActivity(ActivityLevel.Warning, before.ChannelName, $"{name}: silent from start to end, but it could not be moved to the Recycle Bin ({outcome.Reason}). The file was kept.");
        }
        else
        {
            note = "Silent from start to end";
            AddActivity(ActivityLevel.Info, before.ChannelName, $"{name}: silent from start to end. The file was kept.");
        }

        Modify(id, e => e with
        {
            Status = RecordingStatus.Completed, FilePath = result.FilePath, Format = result.Format, SizeBytes = result.SizeBytes,
            FileMissing = !File.Exists(result.FilePath), BusyText = null, Note = AppendNote(AppendNote(e.Note, note), result.Note),
        });
        Fire(RecordingsChanged);
    }

    /// <summary>
    /// At start: the temp folders ("&lt;file name&gt;.cut.tmp") that a silence cut left next to known recordings are removed. Only the folders with exactly that
    /// name pattern in the folders of the history are looked at, and only the files this app puts in them are deleted.
    /// </summary>
    private void RemoveLeftoverCutFolders()
    {
        // one look per (folder, file name): "<name>.*.cut.tmp" next to a recording of the history, nothing else in the folder
        var places = _history
            .Where(e => !string.IsNullOrEmpty(Path.GetDirectoryName(e.FilePath)) && !string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(e.FilePath)))
            .Select(e => (Folder: Path.GetDirectoryName(e.FilePath)!, Stem: Path.GetFileNameWithoutExtension(e.FilePath)))
            .Distinct();
        foreach (var (folder, stem) in places)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var leftover in Directory.EnumerateDirectories(folder, stem + ".*" + SilenceCutter.TempSuffix))
                    if (SilenceCutter.RemoveTempFolder(leftover)) _log.Info($"Removed the left-over temp folder {leftover}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // a disk that is not there: nothing to clean
            }
        }
    }

    private static bool DriveMissing(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && !Directory.Exists(root);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
