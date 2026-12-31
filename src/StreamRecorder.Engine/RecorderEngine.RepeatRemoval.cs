using StreamRecorder.Core;
using StreamRecorder.Repeats;

namespace StreamRecorder.Engine;

// Removing repeats: the automatic rule for a new recording, "what would go" and "Clean up now". All three take the same walk through the
// recordings of a DJ, oldest first: a recording is judged only against earlier ones that stay, so what made it a repeat is still there afterwards.
// A file only ever goes to the Recycle Bin, and in doubt it stays. A recording whose fingerprint may not be all of it is never removed.
public sealed partial class RecorderEngine
{
    /// <summary>One removal run at a time: two could each take away what the other one counts on.</summary>
    private readonly SemaphoreSlim _repeatRemoveGate = new(1, 1);

    /// <summary>
    /// repeats.json or history.json could not be read at start, so the keep marks are not loaded. No repeat is removed in such a run:
    /// a kept recording would look like any other.
    /// </summary>
    private bool KeepMarksUnknown => _repeatStore.Held || _historyStore.Held;

    /// <summary>One DJ as it is now: the recordings that can take part, oldest first, their comparison, their fingerprints and their files.</summary>
    private sealed record DjRepeats(GroupResult Group, IReadOnlyList<RecordingEntry> Members, IReadOnlyDictionary<Guid, Fingerprint> Prints,
        IReadOnlyDictionary<Guid, FileMark> Marks);

    public Task<IReadOnlyList<Guid>> FindRepeatsToRemoveAsync()
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_stopped) return Task.FromResult<IReadOnlyList<Guid>>([]);
            ct = _repeatStop.Token;
        }
        var task = Task.Run(() => FindRepeatsAsync(ct));
        Track(task);
        return task;
    }

    public Task<int> CountRepeatsToCheckAgainAsync()
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_stopped) return Task.FromResult(0);
            ct = _repeatStop.Token;
        }
        var task = Task.Run(() => CountWithoutPrintAsync(ct));
        Track(task);
        return task;
    }

    /// <summary>
    /// Checked recordings whose fingerprint is not stored (any more): it is stored under the path, so moved files have none. The walk leaves
    /// them out until they are checked again.
    /// </summary>
    private async Task<int> CountWithoutPrintAsync(CancellationToken ct)
    {
        RecordingEntry[] entries;
        lock (_gate)
            entries = [.. _history.Where(e => IsFreeForRepeats(e) && _repeats.GetValueOrDefault(e.Id) is { State: RepeatState.Checked, Stale: false })];
        var count = 0;
        try
        {
            foreach (var entry in entries)
            {
                if (!File.Exists(entry.FilePath)) continue;   // a check cannot read it either
                try
                {
                    if (await _repeatPrints.LoadCachedAsync(entry.FilePath, ct).ConfigureAwait(false) == null) count++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _log.Warn($"Could not load the fingerprint of {Path.GetFileName(entry.FilePath)}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            return 0;   // the app is closing
        }
        return count;
    }

    public Task<CleanupResult> RemoveRepeatsAsync(IReadOnlyCollection<Guid> ids)
    {
        var wanted = ids.ToHashSet();
        CancellationToken ct;
        lock (_gate)
        {
            if (_stopped) return Task.FromResult(new CleanupResult(0, wanted.Count));
            ct = _repeatStop.Token;
        }
        var task = Task.Run(async () =>
        {
            List<Guid> removed = [];
            try
            {
                await RemoveRepeatsWalkAsync(wanted, removed, automatic: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the app is closing: the rest stays
            }
            return new CleanupResult(removed.Count, wanted.Count - removed.Count);
        });
        Track(task);
        return task;
    }

    /// <summary>The automatic rule, on the repeat worker: only recordings that just ended, once, and only while both settings are on.</summary>
    private async Task RemoveNewRepeatsAsync(IReadOnlyList<RepeatInfo> newOnes)
    {
        var settings = Settings;
        if (!settings.CheckRepeats || !settings.RemoveRepeats) return;
        var ids = newOnes.Where(i => RepeatRules.MayRemove(i, settings.RepeatRemovePercent)).Select(i => i.RecordingId).ToHashSet();
        if (ids.Count == 0) return;
        try
        {
            await RemoveRepeatsWalkAsync(ids, [], automatic: true, _repeatStop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the app is closing: the recording stays
        }
        catch (Exception ex)   // must never end the worker
        {
            _log.Error($"Removing a repeat failed: {ex.Message}");
        }
    }

    private async Task<IReadOnlyList<Guid>> FindRepeatsAsync(CancellationToken ct)
    {
        List<Guid> found = [];
        if (KeepMarksUnknown) return found;
        try
        {
            string[] keys;
            lock (_gate)
                keys = [.. _history.Where(e => _repeats.GetValueOrDefault(e.Id) is { State: RepeatState.Checked, Stale: false }).Select(RepeatKey).Distinct()];
            foreach (var key in keys)
            {
                if (await LoadDjRepeatsAsync(key, ct).ConfigureAwait(false) is not { } dj) continue;
                var stay = new HashSet<Guid>();
                foreach (var entry in dj.Members)
                {
                    ct.ThrowIfCancellationRequested();
                    if (WouldRemoveRepeat(dj, entry.Id, stay)) found.Add(entry.Id);
                    else stay.Add(entry.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        return found;
    }

    /// <summary>
    /// The walk, removing what it would remove among <paramref name="ids"/>. What went is added to <paramref name="removed"/>. A recording that
    /// is not in ids, or cannot be removed, stays and counts for the later ones.
    /// </summary>
    private async Task RemoveRepeatsWalkAsync(IReadOnlySet<Guid> ids, List<Guid> removed, bool automatic, CancellationToken ct)
    {
        if (KeepMarksUnknown) return;   // the automatic rule and "Clean up now" both come through here
        await _repeatRemoveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string[] keys;
            lock (_gate) keys = [.. _history.Where(e => ids.Contains(e.Id)).Select(RepeatKey).Distinct()];
            foreach (var key in keys)
            {
                if (await LoadDjRepeatsAsync(key, ct).ConfigureAwait(false) is not { } dj) continue;
                var stay = new HashSet<Guid>();   // the earlier recordings that are not removed: the only ones that count
                foreach (var entry in dj.Members)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ids.Contains(entry.Id) && WouldRemoveRepeat(dj, entry.Id, stay) && TryRemoveRepeat(dj, entry, stay, automatic))
                        removed.Add(entry.Id);
                    else
                        stay.Add(entry.Id);
                }
            }
        }
        finally
        {
            _repeatRemoveGate.Release();
            if (removed.Count > 0)
            {
                ForgetRepeats(removed);   // once for the run: saves, tells the tab and compares the DJ again
                Fire(RecordingsChanged);
            }
        }
    }

    /// <summary>
    /// The finished, free recordings of a DJ that have a file and a stored fingerprint, compared from the fingerprints: no recording is read.
    /// Null when that fails.
    /// </summary>
    private async Task<DjRepeats?> LoadDjRepeatsAsync(string key, CancellationToken ct)
    {
        try
        {
            RecordingEntry[] entries;
            lock (_gate)
                entries = [.. _history.Where(e => RepeatKey(e) == key && IsFreeForRepeats(e) && !_cleanupRunning.Contains(e.Id))
                    .OrderBy(e => e.StartedUtc).ThenBy(e => e.Id)];
            var marks = new Dictionary<Guid, FileMark>();
            foreach (var entry in entries)
                if (SafeRecycleBin.Mark(entry.FilePath) is { } mark) marks[entry.Id] = mark;   // before the print is loaded: a later change shows
            var (group, members, prints) = await CompareRepeatsAsync([.. entries.Where(e => marks.ContainsKey(e.Id))], ct).ConfigureAwait(false);
            return new DjRepeats(group, members, prints, marks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddActivity(ActivityLevel.Warning, null, $"Could not look for repeats to remove: {ProbeText.Shorten(ex.Message, ProbeText.MaxReason)}");
            return null;
        }
    }

    /// <summary>The question of the walk for one recording: do the earlier ones that stay make it a repeat that may go?</summary>
    private bool WouldRemoveRepeat(DjRepeats dj, Guid id, IReadOnlySet<Guid> stay)
    {
        var settings = Settings;
        lock (_gate)
            if (_history.Find(e => e.Id == id) is not { } entry || !IsProvenWhole(entry, dj.Prints[id])
                || _repeats.GetValueOrDefault(id) is not { State: RepeatState.Checked, Stale: false, Keep: false } || SharesItsFile(dj, id)) return false;
        return IsRepeatToRemove(EarlierIn(dj, id, stay, settings), keep: false, settings.RepeatRemovePercent);
    }

    /// <summary>Caller holds the lock. Another entry leads to the same file: removing one would take the file from the other.</summary>
    private bool SharesItsFile(DjRepeats dj, Guid id)
    {
        var path = dj.Members.First(m => m.Id == id).FilePath;
        return _history.Any(e => e.Id != id && SamePath(e.FilePath, path)) || dj.Marks.Any(m => m.Key != id && m.Value.IsSameFile(dj.Marks[id]));
    }

    private static Coverage EarlierIn(DjRepeats dj, Guid id, IReadOnlySet<Guid> stay, AppSettings settings)
    {
        var earlier = dj.Group.EarlierCoverage(id.ToString("N"), other => stay.Contains(Guid.Parse(other)), !settings.RepeatCountSameTracks);
        // Sound that was counted but is not in the fingerprint was compared with nothing: for a removal it is new.
        var print = dj.Prints[id];
        var unseen = Math.Max(0, (print.SoundSeconds ?? 0) - print.DurationSeconds - WholePrintSlackSeconds);
        return earlier with { BaseSeconds = earlier.BaseSeconds + unseen };
    }

    /// <summary>The rule on the numbers. Asks RepeatRules.MayRemove, so the tab and the engine agree.</summary>
    internal static bool IsRepeatToRemove(Coverage earlier, bool keep, int removePercent)
    {
        var info = new RepeatInfo { State = RepeatState.Checked, Keep = keep, Percent = PercentOf(earlier), RepeatedSeconds = earlier.Seconds };
        return RepeatRules.MayRemove(info, Math.Clamp(removePercent, AppSettings.RepeatPercentLow, AppSettings.RepeatPercentHigh));
    }

    /// <summary>
    /// Moves one repeat to the Recycle Bin and takes it out of the list. Everything is looked at again: the recording must be free, checked and not
    /// kept, its file unchanged, and the earlier recordings that are still there must still make it a repeat. Whatever goes wrong, the file and the
    /// entry stay.
    /// </summary>
    private bool TryRemoveRepeat(DjRepeats dj, RecordingEntry seen, IReadOnlySet<Guid> stay, bool automatic)
    {
        string path;
        lock (_gate)
        {
            var current = _history.Find(e => e.Id == seen.Id);
            if (_stopped || current == null || !IsFreeForRepeats(current) || !SamePath(current.FilePath, seen.FilePath)
                || !IsProvenWhole(current, dj.Prints[seen.Id])   // asked again here, whatever the stored result says
                || _repeats.GetValueOrDefault(seen.Id) is not { State: RepeatState.Checked, Stale: false, Keep: false } || !_removing.Add(seen.Id))
                return false;
            path = current.FilePath;
        }

        var name = Path.GetFileName(path);
        var gone = false;
        var percent = 0d;
        try
        {
            StopRepeatRead(path);   // after _removing: no new read can start
            if (SafeRecycleBin.Mark(path) != dj.Marks[seen.Id]) return false;   // gone, or not the file that was compared
            var there = dj.Members.Where(m => stay.Contains(m.Id) && SafeRecycleBin.Mark(m.FilePath) == dj.Marks[m.Id]).ToArray();
            var settings = Settings;
            HashSet<Guid> counting;
            lock (_gate)
            {
                if (_stopped || automatic && !(settings.CheckRepeats && settings.RemoveRepeats)) return false;
                // no Stale here: ending a read of this file above marks its result so, and the numbers are looked at afresh below
                if (_repeats.GetValueOrDefault(seen.Id) is not { State: RepeatState.Checked, Keep: false } || SharesItsFile(dj, seen.Id)) return false;
                // taken out of the list meanwhile, or a stream was renamed: looked at again, who is the same DJ
                if (_history.Find(e => e.Id == seen.Id) is not { } self) return false;
                var key = RepeatKey(self);
                counting = [.. there.Where(m => IsStillThere(m) && RepeatKey(m) == key).Select(m => m.Id)];
            }
            var earlier = EarlierIn(dj, seen.Id, counting, settings);
            if (!IsRepeatToRemove(earlier, keep: false, settings.RepeatRemovePercent)) return false;
            percent = Math.Floor(PercentOf(earlier) + 0.0001);   // rounded down, like the tab

            var outcome = _recycle.MoveToBin(path);
            if (!outcome.Moved)
            {
                AddActivity(ActivityLevel.Warning, seen.ChannelName,
                    $"{name}: {percent:0} % was played before, but it could not be moved to the Recycle Bin ({outcome.Reason}). The file was kept.");
                return false;
            }
            gone = true;
        }
        catch (Exception ex)   // any doubt: the file stays
        {
            AddActivity(ActivityLevel.Warning, seen.ChannelName, $"{name}: it is a repeat, but it could not be removed ({ex.Message}). The file was kept.");
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (gone)
                {
                    _history.RemoveAll(e => e.Id == seen.Id);
                    SaveHistory();
                }
                _removing.Remove(seen.Id);   // in the same lock as the removal: no repair or cut can slip in between
            }
            if (!gone) RequeueRepeatCheck(seen.Id);
        }
        AddActivity(ActivityLevel.Info, seen.ChannelName, $"{name}: {percent:0} % was played before, moved to the Recycle Bin");
        return true;
    }

    /// <summary>Caller holds the lock. An earlier recording that is still in the list, finished, and that nothing is about to change or remove.</summary>
    private bool IsStillThere(RecordingEntry seen) =>
        _history.Find(e => e.Id == seen.Id) is { } current && IsFreeForRepeats(current) && !_cleanupRunning.Contains(current.Id)
        && SamePath(current.FilePath, seen.FilePath);
}
