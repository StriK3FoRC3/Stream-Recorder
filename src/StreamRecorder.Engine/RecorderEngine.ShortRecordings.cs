using StreamRecorder.Core;

namespace StreamRecorder.Engine;

// "Remove recordings shorter than X minutes": runs by itself once a new recording is completely finished, and on request ("Clean up now").
// Only entries of the history are ever touched, never other files of the folder. The rules are in ShortRecordingPolicy.
public sealed partial class RecorderEngine
{
    /// <summary>Recordings that ended while the app ran and have not had their clean-up check yet. Under _gate.</summary>
    private readonly HashSet<Guid> _cleanupPending = [];

    /// <summary>Recordings whose file is being removed right now. A repair or a silence cut does not start on them. Under _gate.</summary>
    private readonly HashSet<Guid> _removing = [];

    /// <summary>Recordings whose clean-up check runs right now. Under _gate.</summary>
    private readonly HashSet<Guid> _cleanupRunning = [];

    /// <summary>
    /// A recording may be done now: called where a recording can become final (the end of the recorder, a conversion or repair, a silence job).
    /// Only when the entry is Completed and no job of the app works on it any more: a recording that just ended gets the clean-up check, once, and
    /// after it the repeat check; an old one that was repaired or cut gets the repeat check only.
    /// </summary>
    private void OnRecordingFinal(Guid id)
    {
        bool isNew;
        lock (_gate)
        {
            var entry = _history.Find(e => e.Id == id);
            if (entry == null) { _cleanupPending.Remove(id); return; }
            if (entry.Status is RecordingStatus.Recording or RecordingStatus.Converting || _repairs.ContainsKey(id) || _cuts.ContainsKey(id))
                return;   // a later job reports again
            isNew = _cleanupPending.Remove(id);
            if (entry.Status != RecordingStatus.Completed || _stopped) return;
            if (isNew) _cleanupRunning.Add(id);
            else if (_cleanupRunning.Contains(id)) return;   // the same end reported twice: the running check goes on to the repeat check
        }
        if (isNew) Track(Task.Run(() => AutoCleanupAsync(id)));
        else QueueRepeatCheck(id, isNew: false);
    }

    private async Task AutoCleanupAsync(Guid id)
    {
        try
        {
            RecordingEntry? entry;
            Channel? channel;
            lock (_gate)
            {
                entry = _history.Find(e => e.Id == id);
                channel = entry == null ? null : _channels.Find(c => c.Id == entry.ChannelId);
            }
            if (entry == null) return;
            // the stream was removed while it recorded: its own setting is gone with it, so the recording stays
            if (channel == null) return;
            var settings = Settings;
            var (enabled, minutes) = ShortRecordingPolicy.Resolve(settings, channel);
            if (!enabled || entry.Status != RecordingStatus.Completed) return;

            var seconds = await RealDurationAsync(entry, _findStop.Token).ConfigureAwait(false);
            if (ShortRecordingPolicy.Decide(enabled, minutes, entry.Status, busy: false, seconds) != ShortDecision.Remove) return;
            TryRemoveShort(entry, seconds!.Value, minutes, settings.ShortRecordingsToRecycleBin);
        }
        catch (OperationCanceledException)
        {
            // the app is closing: the recording stays
        }
        catch (Exception ex)
        {
            _log.Error($"Clean-up of a short recording failed: {ex.Message}");   // must never reach the recorder
        }
        finally
        {
            lock (_gate) _cleanupRunning.Remove(id);
            QueueRepeatCheck(id, isNew: true);   // does nothing for a recording that was just removed
        }
    }

    /// <summary>
    /// The length from the file and the length the recorder noted: the longer one when both are known (a .ts with a timestamp jump can make
    /// ffmpeg report far too little, and a doubt must keep the file), else the one that is known. Null when neither is known.
    /// </summary>
    private async Task<double?> RealDurationAsync(RecordingEntry entry, CancellationToken ct)
    {
        double? real = null;
        try
        {
            if (await MediaDurationAsync(entry.FilePath, ct).ConfigureAwait(false) is { } read && read > TimeSpan.Zero)
                real = read.TotalSeconds;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn($"Could not read the length of {Path.GetFileName(entry.FilePath)}: {ex.Message}");
        }
        double? noted = entry.DurationSeconds > 0 && double.IsFinite(entry.DurationSeconds) ? entry.DurationSeconds : null;
        return real is { } r && noted is { } n ? Math.Max(r, n) : real ?? noted;
    }

    /// <summary>
    /// Removes one finished recording and its entry. The entry is looked up again first: it must still be Completed and no job may work on it.
    /// The Recycle Bin goes through <see cref="IRecycleBin"/>, which never deletes for good. Whatever goes wrong, the file and the entry stay.
    /// </summary>
    private bool TryRemoveShort(RecordingEntry seen, double seconds, int minutes, bool toBin)
    {
        string path;
        lock (_gate)
        {
            var current = _history.Find(e => e.Id == seen.Id);
            if (current == null || current.Status != RecordingStatus.Completed || _repairs.ContainsKey(current.Id) || _cuts.ContainsKey(current.Id)
                || !SamePath(current.FilePath, seen.FilePath) || _stopped || !_removing.Add(current.Id))
                return false;
            path = current.FilePath;
        }

        var name = Path.GetFileName(path);
        var gone = false;
        try
        {
            StopRepeatRead(path);   // after _removing: no new read can start
            if (!File.Exists(path)) return false;
            if (toBin)
            {
                var outcome = _recycle.MoveToBin(path);
                if (!outcome.Moved)
                {
                    AddActivity(ActivityLevel.Warning, seen.ChannelName, $"{name}: shorter than {minutes} min, but it could not be moved to the Recycle Bin ({outcome.Reason}). The file was kept.");
                    return false;
                }
            }
            else
            {
                File.Delete(path);
            }
            gone = true;
        }
        catch (Exception ex)   // any doubt: the file stays
        {
            AddActivity(ActivityLevel.Warning, seen.ChannelName, $"{name}: shorter than {minutes} min, but it could not be removed ({ex.Message}). The file was kept.");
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
            if (gone) ForgetRepeats([seen.Id]);
            else RequeueRepeatCheck(seen.Id);
        }
        AddActivity(ActivityLevel.Info, seen.ChannelName,
            $"{name}: {Display.Duration(TimeSpan.FromSeconds(seconds))}, shorter than {minutes} min, {(toBin ? "moved to the Recycle Bin" : "deleted")}");
        Fire(RecordingsChanged);
        return true;
    }

    // ---- Clean up now ----

    public async Task<IReadOnlyList<ShortRecording>> FindShortRecordingsAsync()
    {
        var found = new List<ShortRecording>();
        try
        {
            var ct = _findStop.Token;
            RecordingEntry[] entries;
            Channel[] channels;
            lock (_gate)
            {
                entries = [.. _history.Where(e => e.Status == RecordingStatus.Completed && !_repairs.ContainsKey(e.Id) && !_cuts.ContainsKey(e.Id))];
                channels = [.. _channels];
            }
            var settings = Settings;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var (enabled, minutes) = ShortRecordingPolicy.ResolveForSweep(settings, channels.FirstOrDefault(c => c.Id == entry.ChannelId));
                if (!enabled || !File.Exists(entry.FilePath)) continue;
                var seconds = await RealDurationAsync(entry, ct).ConfigureAwait(false);
                if (ShortRecordingPolicy.Decide(enabled, minutes, entry.Status, busy: false, seconds) == ShortDecision.Remove)
                    found.Add(new ShortRecording(entry.Id, entry.ChannelId, entry.ChannelName, Path.GetFileName(entry.FilePath), seconds!.Value));
            }
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        return found;
    }

    public async Task<CleanupResult> RemoveShortRecordingsAsync(IReadOnlyCollection<Guid> ids)
    {
        int removed = 0, skipped = 0;
        try
        {
            var ct = _findStop.Token;
            foreach (var id in ids.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                RecordingEntry? entry;
                Channel? channel;
                lock (_gate)
                {
                    entry = _history.Find(e => e.Id == id);
                    channel = entry == null ? null : _channels.Find(c => c.Id == entry.ChannelId);
                }
                if (entry == null) { skipped++; continue; }
                var settings = Settings;
                var (enabled, minutes) = ShortRecordingPolicy.ResolveForSweep(settings, channel);
                var seconds = await RealDurationAsync(entry, ct).ConfigureAwait(false);   // looked at again: the file may have changed since the list was shown
                if (ShortRecordingPolicy.Decide(enabled, minutes, entry.Status, busy: false, seconds) == ShortDecision.Remove
                    && TryRemoveShort(entry, seconds!.Value, minutes, settings.ShortRecordingsToRecycleBin))
                    removed++;
                else
                    skipped++;
            }
        }
        catch (OperationCanceledException)
        {
            skipped += Math.Max(0, ids.Distinct().Count() - removed - skipped);
        }
        return new CleanupResult(removed, skipped);
    }
}
