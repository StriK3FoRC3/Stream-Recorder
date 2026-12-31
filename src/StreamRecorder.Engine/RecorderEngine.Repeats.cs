using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Repeats;

namespace StreamRecorder.Engine;

// The repeat check: how much of a recording was already played in EARLIER recordings of the same DJ (known by name). One worker, one DJ at a time,
// and a job computes the whole DJ again, so the results of a DJ belong together. The check only reads recording files.
// While ffmpeg reads a file, Windows does not let it be renamed or deleted: every action that does that first marks the recording busy (or takes
// it out of the list) under _gate and then calls StopRepeatRead. The worker looks under _gate whether a recording is free before it reads it.
public sealed partial class RecorderEngine
{
    private static readonly TimeSpan RepeatReadStopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>While a check runs, RepeatsChanged comes at most this often.</summary>
    private const int RepeatNotifyMs = 250;

    private const string NoFfmpegProblem = "FFmpeg was not found.";

    // A fingerprint is a few seconds shorter than its audio, and the noted length is not exact: this much may be missing.
    private const double WholePrintShare = 0.97, WholePrintSlackSeconds = 10;

    // The decoded sound may be this much longer than the fingerprint: a wrong sample rate is stretched by up to 9 %.
    private const double SoundStretchShare = 1.15;

    // What a video link gives a stream that was added without a name: they name nobody.
    private static readonly string[] PageWords = ["watch", "live", "videos", "embed", "popout", "video", "playlist", "shorts", "v", "streams"];

    private readonly JsonStore<RepeatsFile> _repeatStore;
    private readonly IRepeatPrints _repeatPrints;
    private readonly Dictionary<Guid, StoredRepeat> _repeats = [];   // under _gate
    private readonly List<RepeatJob> _repeatQueue = [];              // under _gate
    private readonly List<RepeatRead> _repeatReads = [];             // under _gate: the files that are read now

    /// <summary>
    /// Recordings whose check could not be done because of work on the file: checked once they are final again. True: it only waits because of
    /// "check all", and Stop drops it. Under _gate.
    /// </summary>
    private readonly Dictionary<Guid, bool> _repeatRequeue = [];

    /// <summary>The file of a recording as it was before the repair or cut that works on it now. Under _gate.</summary>
    private readonly Dictionary<Guid, FileMark?> _repeatFilesBefore = [];

    /// <summary>The threads of the comparison: a quarter of the cores, so the recorders keep the rest.</summary>
    private readonly CompareThreads _compareThreads = new(Math.Max(1, Environment.ProcessorCount / 4));

    private readonly CancellationTokenSource _repeatStop = new();
    private readonly object _repeatSaveGate = new();     // one save at a time, so an older list never lands on top of a newer one
    private readonly object _repeatNotifyGate = new();
    private RepeatJob? _repeatRunning;                    // under _gate
    private Task? _repeatWorker;                          // under _gate: the last worker that was started
    private bool _repeatWorking;                          // under _gate: it still takes jobs
    private RepeatScanCount? _repeatScan;                 // under _gate: the "check all" that runs now
    private DateTime? _repeatLastFinished;                // under _gate
    private bool _repeatNoFfmpeg;                         // under _gate: a check was asked for without ffmpeg
    private bool _repeatStoreClosed;                      // under _repeatSaveGate
    private long _repeatNotifiedAt;                       // under _repeatNotifyGate
    private bool _repeatNotifyWaiting;                    // under _repeatNotifyGate

    /// <summary>One DJ whose recordings are compared again. Everything is under _gate.</summary>
    private sealed class RepeatJob(string key)
    {
        public string Key { get; } = key;
        public bool Scan;                                  // part of "check all"
        public bool All;                                   // a recording ended: every recording of the DJ is read
        public bool Own;                                   // wanted apart from "check all": Stop does not drop it
        public readonly HashSet<Guid> Counted = [];        // recordings of "check all" that are not read yet
        public readonly HashSet<Guid> Must = [];           // read even without an earlier result
        public readonly HashSet<Guid> New = [];            // recordings that just ended
        public readonly HashSet<Guid> Waiting = [];        // what the tab shows as waiting
        public readonly HashSet<Guid> Replaced = [];       // while the job ran: the file was replaced, or the DJ's recordings changed
        public CancellationTokenSource? Cts;
    }

    private sealed class RepeatRead(Guid id, string path, CancellationTokenSource cts)
    {
        public Guid Id { get; } = id;
        public string Path { get; } = path;
        public CancellationTokenSource Cts { get; } = cts;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ForFileWork;                           // cancelled because the file is needed
    }

    private sealed class RepeatScanCount(int total)
    {
        public int Total { get; } = total;
        public int Done;
    }

    public event Action? RepeatsChanged;

    /// <summary>A NEW recording (it just ended) was checked. Raised on the worker, with no lock held and no file being read.</summary>
    internal event Action<RepeatInfo>? NewRecordingChecked;

    internal bool IsRepeatWorkerRunning
    {
        get
        {
            lock (_gate) return _repeatWorker is { IsCompleted: false };
        }
    }

    // ---- what the tab reads ----

    public IReadOnlyList<RepeatInfo> Repeats
    {
        get
        {
            var countSameTracks = Settings.RepeatCountSameTracks;
            lock (_gate)
            {
                var reading = _repeatReads.Select(r => r.Id).ToHashSet();
                var waiting = RepeatJobs().SelectMany(j => j.Waiting).ToHashSet();
                return [.. _repeats.Keys.Union(waiting).Union(reading)
                    .Select(id => RepeatInfoOf(id, reading.Contains(id), waiting.Contains(id), countSameTracks))
                    .OfType<RepeatInfo>()];
            }
        }
    }

    /// <summary>Caller holds the lock. Null when there is nothing to say about the recording.</summary>
    private RepeatInfo? RepeatInfoOf(Guid id, bool reading, bool waiting, bool countSameTracks)
    {
        var data = _repeats.GetValueOrDefault(id);
        var state = reading ? RepeatState.Checking : waiting ? RepeatState.Waiting : data is { Stale: false } ? data.State : RepeatState.NotChecked;
        if (state == RepeatState.NotChecked && data?.Keep != true) return null;
        var info = new RepeatInfo { RecordingId = id, State = state, Keep = data?.Keep == true };
        if (state == RepeatState.Failed) return info with { Problem = data!.Problem, CheckedUtc = data.CheckedUtc };
        if (state != RepeatState.Checked || (countSameTracks ? data!.All : data!.SameRecording) is not { } result) return info;
        return info with
        {
            Percent = result.Percent, RepeatedSeconds = result.Seconds, WithinSeconds = data.WithinSeconds, LoopSeconds = data.LoopSeconds,
            Spans = result.Spans, Origins = result.Origins, CheckedUtc = data.CheckedUtc,
        };
    }

    public RepeatScanStatus RepeatScan
    {
        get
        {
            lock (_gate)
            {
                var file = _repeatReads.Count > 0 ? Path.GetFileName(_repeatReads[^1].Path) : null;
                var problem = _repeatNoFfmpeg && _tools.Ffmpeg.Path == null ? NoFfmpegProblem : null;
                return new RepeatScanStatus(_repeatScan != null, _repeatScan?.Done ?? 0, _repeatScan?.Total ?? 0, file, _repeatLastFinished, problem);
            }
        }
    }

    public void SetRepeatKeep(Guid recordingId, bool keep)
    {
        lock (_gate)
        {
            if (!_history.Any(e => e.Id == recordingId)) return;
            var old = _repeats.GetValueOrDefault(recordingId);
            if ((old?.Keep == true) == keep) return;
            var next = (old ?? new StoredRepeat { Id = recordingId }) with { Keep = keep };
            if (!keep && next.State == RepeatState.NotChecked) _repeats.Remove(recordingId);
            else _repeats[recordingId] = next;
        }
        SaveRepeats();
        NotifyRepeats();
    }

    // ---- what starts and stops a check ----

    public void CheckRepeatsNow()
    {
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        lock (_gate)
        {
            if (_stopped || _repeatScan != null) return;
            _repeatNoFfmpeg = noFfmpeg;
            if (!noFfmpeg)
            {
                var count = 0;
                foreach (var entry in _history.OrderBy(e => e.StartedUtc))
                {
                    if (!IsFreeForRepeats(entry) || entry.FileMissing) continue;
                    var job = QueuedRepeatJob(RepeatKey(entry));
                    job.Scan = true;
                    job.Counted.Add(entry.Id);
                    job.Waiting.Add(entry.Id);
                    count++;
                }
                foreach (var id in _repeatRequeue.Keys.ToArray()) _repeatRequeue[id] = false;   // not part of this one: its Stop leaves them
                if (count > 0) _repeatScan = new RepeatScanCount(count);
                else _repeatLastFinished = _time.GetUtcNow().UtcDateTime;
                StartRepeatWorker();
            }
        }
        NotifyRepeats();
    }

    public void StopRepeatCheck()
    {
        lock (_gate)
        {
            if (_repeatScan == null) return;
            _repeatScan = null;
            if (_repeatRunning is { Scan: true } running)
            {
                EndScanPart(running);
                _ = running.Cts!.CancelAsync();   // the worker queues it again when it is wanted for something else too
            }
            foreach (var job in _repeatQueue) EndScanPart(job);
            _repeatQueue.RemoveAll(j => !j.Own);
            foreach (var id in _repeatRequeue.Where(r => r.Value).Select(r => r.Key).ToArray()) _repeatRequeue.Remove(id);
        }
        NotifyRepeats(end: true);
    }

    /// <summary>Caller holds the lock. The job is no longer part of "check all".</summary>
    private void EndScanPart(RepeatJob job)
    {
        job.Scan = false;
        job.Counted.Clear();
        job.Waiting.RemoveWhere(id => !job.Must.Contains(id) && !(_repeats.GetValueOrDefault(id) is { Stale: true }) && !(job.All && !HasCurrentResult(id)));
    }

    /// <summary>
    /// A recording is final: its DJ is checked when the setting says so, and also when an earlier check of it was stopped for work on the file.
    /// <paramref name="isNew"/>: it comes from a recording that just ended (not an old one that was repaired or cut).
    /// </summary>
    private void QueueRepeatCheck(Guid id, bool isNew)
    {
        var check = Settings.CheckRepeats;
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        lock (_gate)
        {
            var entry = _history.Find(e => e.Id == id);
            if (_stopped || entry == null || !IsFreeForRepeats(entry)) return;
            if (!_repeatRequeue.Remove(id) && !check) return;
            _repeatNoFfmpeg = noFfmpeg;
            if (!noFfmpeg)
            {
                var job = QueuedRepeatJob(RepeatKey(entry));
                job.Own = true;
                job.Must.Add(id);
                job.Waiting.Add(id);
                if (check)
                {
                    job.All = true;
                    if (isNew) job.New.Add(id);
                    foreach (var other in _history)
                        if (IsFreeForRepeats(other) && RepeatKey(other) == job.Key && !HasCurrentResult(other.Id)) job.Waiting.Add(other.Id);
                }
                StartRepeatWorker();
            }
        }
        NotifyRepeats();
    }

    /// <summary>After work on a file that ended without a new file: a check that was stopped for it is done now.</summary>
    private void RequeueRepeatCheck(Guid id)
    {
        lock (_gate)
            if (!_repeatRequeue.ContainsKey(id)) return;
        QueueRepeatCheck(id, isNew: false);
    }

    /// <summary>Caller holds the lock. This job cannot check the recording: it waits until the work on its file is done.</summary>
    private void CheckRepeatLater(RepeatJob job, Guid id)
    {
        // only "check all" asks for it, and there is no result to get back
        var scanOnly = !job.Own && _repeats.GetValueOrDefault(id) is not { State: RepeatState.Checked or RepeatState.Failed };
        if (scanOnly && !job.Scan) return;   // "check all" was stopped meanwhile
        _repeatRequeue[id] = scanOnly && _repeatRequeue.GetValueOrDefault(id, true);
    }

    /// <summary>
    /// Ends a running read of this file and waits (a few seconds at most) until its ffmpeg has exited: Windows cannot rename or delete a file
    /// that is read. The caller marks the recording busy, or takes it out of the list, under _gate first, so no new read starts. Never call it
    /// with a lock held.
    /// </summary>
    internal void StopRepeatRead(string path)
    {
        Task[] ending;
        lock (_gate)
        {
            // somebody works on the file: it is not a recording that just ended any more
            foreach (var job in RepeatJobs()) job.New.RemoveWhere(id => _history.Any(e => e.Id == id && SamePath(e.FilePath, path)));
            var reads = _repeatReads.Where(r => SamePath(r.Path, path)).ToArray();
            foreach (var read in reads)
            {
                read.ForFileWork = true;
                _ = read.Cts.CancelAsync();
            }
            ending = [.. reads.Select(r => r.Done.Task)];
        }
        if (ending.Length > 0 && !Task.WaitAll(ending, RepeatReadStopTimeout))
            _log.Warn($"The repeat check did not let go of {Path.GetFileName(path)} in time");
    }

    /// <summary>
    /// Queues a repair or a cut once no repeat read holds its file. The recording is marked busy already, so no new read can start. "Repair" and
    /// "Cut silence" are called on the UI thread: when the file is read right now, the wait for it happens in the background.
    /// </summary>
    private void EnqueueOnFreeFile(PostProcessJob job)
    {
        bool reading;
        lock (_gate) reading = _repeatReads.Any(r => SamePath(r.Path, job.SourcePath));
        if (reading) Track(Task.Run(Enqueue));
        else Enqueue();

        void Enqueue()
        {
            StopRepeatRead(job.SourcePath);   // the job replaces the file (and a conversion after a cut deletes it)
            var before = SafeRecycleBin.Mark(job.SourcePath);
            lock (_gate) _repeatFilesBefore[job.RecordingId] = before;
            _post.Enqueue(job);
        }
    }

    /// <summary>
    /// After a repair or a cut, before its caller is told: when the file is not the one from before, the results that were computed from it no longer
    /// hold, whether new recordings are checked or not. They are hidden and their DJ is compared again.
    /// </summary>
    private void ForgetReplacedRepeats(Guid id)
    {
        FileMark? before;
        string? path;
        lock (_gate)
        {
            if (!_repeatFilesBefore.Remove(id, out before)) return;
            path = _history.Find(e => e.Id == id)?.FilePath;
        }
        if (path == null || SafeRecycleBin.Mark(path) == before) return;   // removed (ForgetRepeats does that), or nothing changed

        var noFfmpeg = _tools.Ffmpeg.Path == null;
        var changed = false;
        lock (_gate)
        {
            _repeatRunning?.Replaced.Add(id);   // it may have read the old file: StoreRepeats looks at this
            foreach (var data in _repeats.Values.Where(d => d.Id == id ? d.State != RepeatState.NotChecked : HasOrigin(d, o => o == id)).ToArray())
            {
                RedoRepeat(data, noFfmpeg);
                changed = true;
            }
            StartRepeatWorker();
        }
        if (!changed) return;
        SaveRepeats();
        NotifyRepeats();
    }

    /// <summary>Caller holds the lock. The result no longer holds: it is not shown, and its DJ is compared again.</summary>
    private void RedoRepeat(StoredRepeat data, bool noFfmpeg)
    {
        _repeats[data.Id] = data with { Stale = true };
        var entry = _history.Find(e => e.Id == data.Id);
        if (entry == null || _stopped || noFfmpeg) return;
        var job = QueuedRepeatJob(RepeatKey(entry));
        job.Own = true;
        job.Waiting.Add(data.Id);
        if (data.State == RepeatState.Failed) job.Must.Add(data.Id);   // only a result that is Checked is read again by itself
    }

    /// <summary>Recordings left the list: their results go, and a DJ that had one of them as origin is compared again.</summary>
    private void ForgetRepeats(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        var changed = false;
        lock (_gate)
        {
            var gone = ids.ToHashSet();
            foreach (var id in gone)
            {
                changed |= _repeats.Remove(id);
                _repeatRequeue.Remove(id);
            }
            foreach (var read in _repeatReads.Where(r => gone.Contains(r.Id))) _ = read.Cts.CancelAsync();
            foreach (var job in RepeatJobs())
            {
                if (_repeatScan != null) _repeatScan.Done += job.Counted.Count(gone.Contains);
                job.Counted.ExceptWith(gone);
                job.Must.ExceptWith(gone);
                job.New.ExceptWith(gone);
                job.Waiting.ExceptWith(gone);
            }

            foreach (var data in _repeats.Values.Where(d => HasOrigin(d, gone.Contains)).ToArray())
            {
                RedoRepeat(data, noFfmpeg);
                changed = true;
            }
            StartRepeatWorker();
        }
        if (!changed) return;
        SaveRepeats();
        NotifyRepeats();
    }

    private static bool HasOrigin(StoredRepeat data, Func<Guid, bool> match) =>
        (data.All?.Origins.Any(o => match(o.RecordingId)) ?? false) || (data.SameRecording?.Origins.Any(o => match(o.RecordingId)) ?? false);

    // ---- the worker ----

    /// <summary>
    /// Caller holds the lock. The DJ of a recording is known by name: the current name of its stream, else the name it was recorded with. So a stream
    /// that was deleted and added again is still the same DJ. A recording without a name is a group of its own: it is compared with nothing. A name
    /// that only says where the link leads ("watch", the server) can fit two people: then only the recordings of one stream are compared. A found file
    /// under such a name (<see cref="RecordingEntry.DjUnknown"/>) is a group of its own: the stream it is listed under may not be the one that made it.
    /// </summary>
    private string RepeatKey(RecordingEntry entry)
    {
        if (entry.DjUnknown) return "id:" + entry.Id.ToString("N");
        var channel = _channels.Find(c => c.Id == entry.ChannelId);
        var name = (channel?.Name ?? entry.ChannelName ?? "").Trim();
        if (name.Length == 0 || channel == null && name.Equals(NoDjName, StringComparison.OrdinalIgnoreCase)) return "id:" + entry.Id.ToString("N");
        if (NamesNobody(name, channel))
            return entry.ChannelId == Guid.Empty ? "id:" + entry.Id.ToString("N") : "stream:" + entry.ChannelId.ToString("N");
        return "name:" + name.ToUpperInvariant();
    }

    /// <summary>Caller holds the lock.</summary>
    private bool NamesNobody(string name, Channel? channel)
    {
        if (channel != null) return NamesOnlyTheLink(name, channel);
        if (PageWords.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        // the stream is gone and its link is not known. A stream with exactly this name says more than the look of the name.
        var same = _channels.FindAll(c => c.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        if (same.Count > 0) return same.Exists(c => NamesOnlyTheLink(name, c));
        // else: does the name look like a server?
        return Uri.CheckHostName(name) switch
        {
            UriHostNameType.IPv4 or UriHostNameType.IPv6 => true,
            UriHostNameType.Dns => name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || name.LastIndexOf('.') is var dot && dot > 0 && name.Length - dot > 2 && name[(dot + 1)..].All(char.IsAsciiLetter),
            _ => false,
        };
    }

    /// <summary>The name of a stream says no more than where its link leads: the server, or a kind of page.</summary>
    private static bool NamesOnlyTheLink(string name, Channel channel) => channel.NameIsOnlyLink || NamesOnlyTheLinkNow(name, channel);

    /// <summary>The same for the current link only: <see cref="Channel.NameIsOnlyLink"/> is not looked at.</summary>
    private static bool NamesOnlyTheLinkNow(string name, Channel channel) =>
        PageWords.Contains(name, StringComparer.OrdinalIgnoreCase)
        || Uri.TryCreate(channel.Url, UriKind.Absolute, out var link)
            && (name.Equals(link.Host, StringComparison.OrdinalIgnoreCase) || StreamUrl.IsKindOfPage(link, name));

    // ---- the streams changed ----

    /// <summary>Caller holds the lock. The DJ of every recording, taken before the streams are changed.</summary>
    private string[] RepeatKeys() => [.. _history.Select(RepeatKey)];

    /// <summary>
    /// Caller holds the lock, and held it since <paramref name="before"/> was taken. A new, renamed or removed stream can move recordings to another DJ:
    /// the results of both DJs no longer hold, and checks that wait go with their recording. False when nobody moved.
    /// </summary>
    private bool RegroupRepeats(string[] before, bool noFfmpeg)
    {
        var moved = new Dictionary<Guid, string>();   // recording → its new DJ
        var changed = new HashSet<string>();
        for (var i = 0; i < before.Length; i++)
        {
            var key = RepeatKey(_history[i]);
            if (key == before[i]) continue;
            moved[_history[i].Id] = key;
            changed.Add(before[i]);
            changed.Add(key);
        }
        if (moved.Count == 0) return false;

        foreach (var job in RepeatJobs().ToArray())
            foreach (var (id, key) in moved)
            {
                if (job.Key == key || !(job.Must.Contains(id) || job.New.Contains(id) || job.Waiting.Contains(id) || job.Counted.Contains(id))) continue;
                var target = QueuedRepeatJob(key);
                if (job.Must.Remove(id)) target.Must.Add(id);
                if (job.New.Remove(id)) target.New.Add(id);
                if (job.Waiting.Remove(id)) target.Waiting.Add(id);
                if (job.Counted.Remove(id))
                {
                    target.Counted.Add(id);
                    target.Scan = true;
                }
                target.All |= job.All;
                target.Own |= job.Own;
            }

        foreach (var entry in _history.Where(e => changed.Contains(RepeatKey(e))))
        {
            _repeatRunning?.Replaced.Add(entry.Id);   // it may compare the old group: StoreRepeats looks at this
            if (_repeats.GetValueOrDefault(entry.Id) is { State: not RepeatState.NotChecked } data) RedoRepeat(data, noFfmpeg);
        }
        StartRepeatWorker();
        return true;
    }

    // ---- is the fingerprint the whole recording? ----

    /// <summary>
    /// False when the fingerprint holds only a part of the recording. ffmpeg can end with 0 and give only the start (a second sound track, a jump in
    /// the times, the 24 hour cap), and the recording would look like a repeat from start to end. An unknown length is not judged here.
    /// </summary>
    internal static bool IsWholeRepeatPrint(RecordingEntry entry, Fingerprint print) =>
        Fingerprinter.Warning(print) == null && !IsShortOf(print, entry.DurationSeconds) && !HoldsMoreSound(print);

    private static bool IsShortOf(Fingerprint print, double noted) =>
        noted > 0 && print.DurationSeconds < WholePrintShare * noted - WholePrintSlackSeconds;

    // When the times of a stream start again, the noted length is as short as the fingerprint. The decoded sound is not.
    private static bool HoldsMoreSound(Fingerprint print) =>
        print.SoundSeconds > SoundStretchShare * print.DurationSeconds + WholePrintSlackSeconds;

    /// <summary>What a removal asks for: the length is known, the sound was counted, and the fingerprint is all of it.</summary>
    private static bool IsProvenWhole(RecordingEntry entry, Fingerprint print) =>
        entry.DurationSeconds > 0 && print.SoundSeconds != null && !IsFoundTs(entry) && IsWholeRepeatPrint(entry, print);

    // A found .ts has no length but the one in the file. A sender that came back can hide new sound from that and from the count.
    private static bool IsFoundTs(RecordingEntry entry) => RepeatRules.IsFoundTs(entry);

    private void SetRepeatPartial(RecordingEntry seen, Fingerprint print)
    {
        RecordingEntry? entry;
        lock (_gate)
        {
            entry = _history.Find(e => e.Id == seen.Id);
            // work on the file has started: the next check looks at what comes out of it
            if (entry == null || !IsFreeForRepeats(entry) || !SamePath(entry.FilePath, seen.FilePath) || IsWholeRepeatPrint(entry, print)) return;
        }

        var length = IsShortOf(print, entry.DurationSeconds) ? entry.DurationSeconds : HoldsMoreSound(print) ? print.SoundSeconds!.Value : 0;
        var problem = length > print.DurationSeconds && length < 1e9
            ? $"Only the first {Time(print.DurationSeconds)} of {Time(length)} could be read."
            : Fingerprinter.Warning(print) ?? "The recording could not be read to the end.";
        if (!SetRepeatFailed(null, entry, new FingerprintException(problem))) return;
        SaveRepeats();
        NotifyRepeats();

        static string Time(double seconds) => Display.Duration(TimeSpan.FromSeconds(seconds));
    }

    /// <summary>Caller holds the lock. Finished, and no job of the app works on it.</summary>
    private bool IsFreeForRepeats(RecordingEntry entry) =>
        entry.Status == RecordingStatus.Completed && !_repairs.ContainsKey(entry.Id) && !_cuts.ContainsKey(entry.Id) && !_removing.Contains(entry.Id);

    private bool HasCurrentResult(Guid id) => _repeats.GetValueOrDefault(id) is { State: RepeatState.Checked, Stale: false };

    /// <summary>Caller holds the lock.</summary>
    private IEnumerable<RepeatJob> RepeatJobs() => _repeatRunning == null ? _repeatQueue : _repeatQueue.Prepend(_repeatRunning);

    /// <summary>Caller holds the lock. The waiting job of a DJ, or a new one at the end of the queue.</summary>
    private RepeatJob QueuedRepeatJob(string key)
    {
        var job = _repeatQueue.Find(j => j.Key == key);
        if (job == null) _repeatQueue.Add(job = new RepeatJob(key));
        return job;
    }

    /// <summary>Caller holds the lock.</summary>
    private void StartRepeatWorker()
    {
        if (_repeatWorking || _stopped || _repeatQueue.Count == 0) return;
        _repeatWorking = true;
        _repeatWorker = Task.Run(RepeatWorkAsync);
        Track(_repeatWorker);
    }

    private async Task RepeatWorkAsync()
    {
        while (true)
        {
            RepeatJob job;
            CancellationTokenSource cts;
            lock (_gate)
            {
                if (_stopped || _repeatQueue.Count == 0)
                {
                    _repeatWorking = false;
                    break;
                }
                job = _repeatQueue[0];
                _repeatQueue.RemoveAt(0);
                job.Cts = cts = CancellationTokenSource.CreateLinkedTokenSource(_repeatStop.Token);
                _repeatRunning = job;
            }
            NotifyRepeats();

            List<RepeatInfo> newOnes = [];
            var stopped = false;
            try
            {
                newOnes = await RunRepeatJobAsync(job, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                stopped = true;
            }
            catch (Exception ex)   // must never end the worker or reach the recorder
            {
                AddActivity(ActivityLevel.Warning, null, $"The repeat check failed: {ProbeText.Shorten(ex.Message, ProbeText.MaxReason)}");
            }

            var scanDone = false;
            lock (_gate)
            {
                _repeatRunning = null;
                cts.Dispose();
                job.Cts = null;
                if (stopped && job.Own && !_stopped)
                {
                    // "check all" was stopped, but this DJ is wanted anyway: again, with what was asked in the meantime
                    var again = QueuedRepeatJob(job.Key);
                    again.Own = true;
                    again.All |= job.All;
                    again.Must.UnionWith(job.Must);
                    again.New.UnionWith(job.New);
                    again.Waiting.UnionWith(job.Waiting);
                }
                if (_repeatScan != null)
                {
                    _repeatScan.Done += job.Counted.Count;
                    if (!_stopped && !_repeatQueue.Any(j => j.Scan))
                    {
                        _repeatScan = null;
                        _repeatLastFinished = _time.GetUtcNow().UtcDateTime;
                        scanDone = true;
                    }
                }
            }
            SaveRepeats();
            NotifyRepeats(end: scanDone);
            foreach (var info in newOnes) OnNewRecordingChecked(info);
            await RemoveNewRepeatsAsync(newOnes).ConfigureAwait(false);   // here, so no other check reads a file meanwhile
        }
        NotifyRepeats(end: true);
    }

    /// <summary>The hook for what is done with a new repeat. Runs on the worker, so no other check reads a file meanwhile.</summary>
    private void OnNewRecordingChecked(RepeatInfo info) => Fire(NewRecordingChecked, info);

    /// <summary>One DJ: fingerprints (made where they are missing), compare, store. Returns the results of the recordings that just ended.</summary>
    private async Task<List<RepeatInfo>> RunRepeatJobAsync(RepeatJob job, CancellationToken ct)
    {
        List<RecordingEntry> members = [];
        bool scan;
        lock (_gate)
        {
            scan = job.Scan;
            foreach (var entry in _history.OrderBy(e => e.StartedUtc).ThenBy(e => e.Id))
            {
                if (RepeatKey(entry) != job.Key) continue;
                var wanted = job.Scan || job.All || job.Must.Contains(entry.Id) || _repeats.GetValueOrDefault(entry.Id)?.State == RepeatState.Checked;
                if (!wanted) continue;
                if (entry.Status == RecordingStatus.Completed) members.Add(entry);
                else if (entry.Status == RecordingStatus.Converting && (_repeats.ContainsKey(entry.Id) || job.Counted.Contains(entry.Id)))
                    CheckRepeatLater(job, entry.Id);   // being repaired or cut: compared once that is done
            }
        }

        var read = new ConcurrentDictionary<Guid, bool>();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = scan ? 2 : 1, CancellationToken = ct };
        await Parallel.ForEachAsync(members, parallel, async (entry, token) =>
        {
            if (await ReadRepeatPrintAsync(job, entry, token).ConfigureAwait(false)) read[entry.Id] = true;
        }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var (group, used, _) = await CompareRepeatsAsync([.. members.Where(m => read.ContainsKey(m.Id))], ct).ConfigureAwait(false);
        return StoreRepeats(job, group, used, ct);
    }

    /// <summary>Makes sure the fingerprint of one recording is there. False when it cannot be had now: busy, gone, failed or cancelled.</summary>
    private async Task<bool> ReadRepeatPrintAsync(RepeatJob job, RecordingEntry seen, CancellationToken ct)
    {
        var exists = File.Exists(seen.FilePath);   // outside the lock: a NAS or USB disk can be slow
        RepeatRead? read = null;
        lock (_gate)
        {
            // looked at right before the read: a repair, a cut or a removal that comes later cancels it
            var entry = _history.Find(e => e.Id == seen.Id);
            if (entry != null && exists && IsFreeForRepeats(entry) && SamePath(entry.FilePath, seen.FilePath))
            {
                read = new RepeatRead(entry.Id, entry.FilePath, CancellationTokenSource.CreateLinkedTokenSource(ct));
                _repeatReads.Add(read);
            }
            else
            {
                if (entry != null && exists) CheckRepeatLater(job, seen.Id);
                job.New.Remove(seen.Id);
                job.Waiting.Remove(seen.Id);
                CountRepeatRead(job, seen.Id);
            }
        }
        NotifyRepeats();
        if (read == null) return false;

        Exception? failure = null;
        var cancelled = false;
        try
        {
            await _repeatPrints.GetAsync(read.Path, read.Cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            lock (_gate)
            {
                cancelled = failure != null && read.Cts.IsCancellationRequested;
                if (cancelled && read.ForFileWork && _history.Any(e => e.Id == read.Id))
                {
                    // not a failure: not checked yet, and again once the recording is final. Its old result no longer holds.
                    CheckRepeatLater(job, read.Id);
                    if (_repeats.GetValueOrDefault(read.Id) is { } data)
                        _repeats[read.Id] = data with { State = data.State == RepeatState.Failed ? RepeatState.NotChecked : data.State, Stale = true };
                    job.Waiting.Remove(read.Id);
                }
                _repeatReads.Remove(read);
                CountRepeatRead(job, read.Id);
            }
            read.Cts.Dispose();
            read.Done.TrySetResult();   // the file is free: who waits in StopRepeatRead goes on
        }

        if (failure != null && !cancelled) SetRepeatFailed(job, seen, failure);
        ct.ThrowIfCancellationRequested();
        NotifyRepeats();
        return failure == null;
    }

    /// <summary>Caller holds the lock.</summary>
    private void CountRepeatRead(RepeatJob job, Guid id)
    {
        if (job.Counted.Remove(id) && _repeatScan != null) _repeatScan.Done++;
    }

    /// <summary>True when this was not known yet: it is said in the activity once.</summary>
    private bool SetRepeatFailed(RepeatJob? job, RecordingEntry entry, Exception ex)
    {
        var reason = ProbeText.Shorten(ex.Message, ProbeText.MaxReason);
        var problem = ex is FingerprintException ? reason : $"Could not read the file: {reason}";
        bool say;
        lock (_gate)
        {
            job?.Waiting.Remove(entry.Id);
            job?.New.Remove(entry.Id);
            if (!_history.Any(e => e.Id == entry.Id)) return false;
            var old = _repeats.GetValueOrDefault(entry.Id);
            say = old?.State != RepeatState.Failed || old.Problem != problem;   // said once, not at every check
            _repeats[entry.Id] = new StoredRepeat
            {
                Id = entry.Id, Keep = old?.Keep == true, State = RepeatState.Failed, Problem = problem, CheckedUtc = _time.GetUtcNow().UtcDateTime,
            };
        }
        if (say) AddActivity(ActivityLevel.Warning, entry.ChannelName, $"{Path.GetFileName(entry.FilePath)}: could not check for repeats. {problem}");
        return say;
    }

    /// <summary>
    /// The comparison of these recordings from the stored fingerprints only: ffmpeg is never started. One without a fingerprint is left out, and so is
    /// one whose fingerprint is not the whole recording (it is Failed then). Every group is built here.
    /// </summary>
    private async Task<(GroupResult Group, IReadOnlyList<RecordingEntry> Members, IReadOnlyDictionary<Guid, Fingerprint> Prints)> CompareRepeatsAsync(
        IReadOnlyList<RecordingEntry> entries, CancellationToken ct)
    {
        var sets = new List<GroupSet>();
        var members = new List<RecordingEntry>();
        var prints = new Dictionary<Guid, Fingerprint>();
        foreach (var entry in entries)
        {
            Fingerprint? print = null;
            try
            {
                print = await _repeatPrints.LoadCachedAsync(entry.FilePath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _log.Warn($"Could not load the fingerprint of {Path.GetFileName(entry.FilePath)}: {ex.Message}");
            }
            if (print == null) continue;
            if (!IsWholeRepeatPrint(entry, print))
            {
                SetRepeatPartial(entry, print);   // takes no part: neither judged nor a source
                continue;
            }
            sets.Add(new GroupSet(entry.Id.ToString("N"), entry.StartedUtc, print));
            members.Add(entry);
            prints[entry.Id] = print;
        }
        var options = new GroupOptions
        {
            MaxDegreeOfParallelism = _compareThreads.MaximumConcurrencyLevel, Scheduler = _compareThreads, Working = _options.RepeatComparing,
        };
        // all of it on the engine's own threads; ForceYielding: what comes after it does not stay on one of them
        var group = await Task.Factory
            .StartNew(() => RepeatGroup.Analyze(sets, options, ct), ct, TaskCreationOptions.DenyChildAttach, _compareThreads)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        return (group, members, prints);
    }

    /// <summary>
    /// The DJ of a recording compared again from the stored fingerprints, with the recordings that are there and free at this moment. The recording
    /// itself may be marked as being removed (so that nothing else starts on it). Null when it cannot take part.
    /// </summary>
    internal async Task<(GroupResult Group, IReadOnlyList<RecordingEntry> Members)?> CompareCachedRepeatsAsync(Guid id, CancellationToken ct)
    {
        RecordingEntry[] entries;
        lock (_gate)
        {
            var self = _history.Find(e => e.Id == id);
            if (self == null) return null;
            var key = RepeatKey(self);
            entries = [.. _history.Where(e => RepeatKey(e) == key
                    && (IsFreeForRepeats(e) || e.Id == id && e.Status == RecordingStatus.Completed && !_repairs.ContainsKey(id) && !_cuts.ContainsKey(id)))
                .OrderBy(e => e.StartedUtc).ThenBy(e => e.Id)];
        }
        var result = await CompareRepeatsAsync([.. entries.Where(e => File.Exists(e.FilePath))], ct).ConfigureAwait(false);
        return result.Members.Any(m => m.Id == id) ? (result.Group, result.Members) : null;
    }

    private List<RepeatInfo> StoreRepeats(RepeatJob job, GroupResult group, IReadOnlyList<RecordingEntry> used, CancellationToken ct)
    {
        var countSameTracks = Settings.RepeatCountSameTracks;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Dictionary<Guid, RecordingEntry> listed;
            lock (_gate) listed = used.Select(m => _history.Find(e => e.Id == m.Id)).OfType<RecordingEntry>().ToDictionary(e => e.Id);
            var results = group.Sets.Select(set => (Id: Guid.Parse(set.Id), Set: set)).Where(s => listed.ContainsKey(s.Id))
                .Select(s => (s.Id, s.Set.Repeat, All: RepeatResultOf(group, s.Set, listed, sameRecordingOnly: false),
                    Same: RepeatResultOf(group, s.Set, listed, sameRecordingOnly: true)))
                .ToArray();

            lock (_gate)
            {
                if (listed.Keys.Any(id => !_history.Any(e => e.Id == id))) continue;   // one was removed meanwhile: again, without it
                var now = _time.GetUtcNow().UtcDateTime;
                List<RepeatInfo> newOnes = [];
                foreach (var (id, repeat, all, same) in results)
                {
                    var entry = _history.Find(e => e.Id == id)!;
                    var old = _repeats.GetValueOrDefault(id);
                    if (!IsFreeForRepeats(entry) || !SamePath(entry.FilePath, listed[id].FilePath))
                    {
                        // work on the file started after it was read: this result would not fit the new file
                        CheckRepeatLater(job, id);
                        if (old != null) _repeats[id] = old with { Stale = true };
                        continue;
                    }
                    var data = new StoredRepeat
                    {
                        Id = id, Keep = old?.Keep == true, State = RepeatState.Checked, CheckedUtc = now, All = all, SameRecording = same,
                        WithinSeconds = repeat.WithinSetSeconds, LoopSeconds = repeat.LoopSeconds,
                    };
                    if (job.Replaced.Contains(id) || HasOrigin(data, job.Replaced.Contains))
                    {
                        // a repair or cut ended while the job ran: these may be the numbers of the old file. Again, and not shown until then.
                        data = data with { Stale = true };
                        var again = QueuedRepeatJob(RepeatKey(entry));
                        again.Own = true;
                        again.Waiting.Add(id);
                        if (job.New.Contains(id))
                        {
                            again.Must.Add(id);
                            again.New.Add(id);
                        }
                    }
                    _repeats[id] = data;
                }
                job.Waiting.Clear();
                foreach (var id in job.New)
                    if (HasCurrentResult(id) && RepeatInfoOf(id, false, false, countSameTracks) is { } info) newOnes.Add(info);
                return newOnes;
            }
        }
    }

    /// <summary>One way of counting for one recording, with only the recordings of <paramref name="listed"/> as origins.</summary>
    private static StoredRepeatResult RepeatResultOf(GroupResult group, GroupSetResult set, IReadOnlyDictionary<Guid, RecordingEntry> listed,
        bool sameRecordingOnly)
    {
        var coverage = group.EarlierCoverage(set.Id, other => listed.ContainsKey(Guid.Parse(other)), sameRecordingOnly);
        var duration = set.DurationSeconds;

        // Loop wins over Earlier (the coverage has no loops already), Earlier over Within
        var earlier = coverage.Ranges.Select(r => (r.Start, r.End)).ToList();
        var loops = set.Repeat.Ranges.Where(r => r.Kind == RangeKind.Loop).Select(r => (r.Start, r.End));
        var within = Without(Union(set.Repeat.SelfSegments.Select(s => (s.Start, s.End))), earlier);
        var spans = loops.Select(r => (Range: r, Kind: RepeatSpanKind.Loop))
            .Concat(earlier.Select(r => (Range: r, Kind: RepeatSpanKind.Earlier)))
            .Concat(within.Select(r => (Range: r, Kind: RepeatSpanKind.Within)))
            .OrderBy(s => s.Range.Start)
            .Select(s => new RepeatSpan(Share(s.Range.Start), Share(s.Range.End), s.Kind))
            .Where(s => s.End > s.Start)
            .ToList();

        var origins = set.Repeat.Sources
            .Where(s => (!sameRecordingOnly || s.Kind == PairKind.SameRecording) && listed.ContainsKey(Guid.Parse(s.SetId)))
            .OrderByDescending(s => s.Seconds)
            .Select(s => (Source: s, Entry: listed[Guid.Parse(s.SetId)]))
            .Select(s => new RepeatOrigin(s.Entry.Id, s.Entry.StartedUtc, Path.GetFileName(s.Entry.FilePath), s.Source.Seconds,
                s.Source.Kind == PairKind.SameRecording))
            .ToList();

        return new StoredRepeatResult
        {
            Percent = PercentOf(coverage), Seconds = coverage.Seconds, Spans = spans, Origins = origins,
        };

        double Share(double seconds) => duration > 0 ? Math.Clamp(seconds / duration, 0, 1) : 0;
    }

    /// <summary>0 to 100. A recording that is nothing but waiting loop has nothing to compare: 0.</summary>
    private static double PercentOf(Coverage coverage) =>
        coverage.BaseSeconds > 0 ? Math.Clamp(100 * coverage.Seconds / coverage.BaseSeconds, 0, 100) : 0;

    /// <summary>The ranges sorted and without overlaps.</summary>
    private static List<(double Start, double End)> Union(IEnumerable<(double Start, double End)> ranges)
    {
        var result = new List<(double Start, double End)>();
        foreach (var next in ranges.Where(r => r.End > r.Start).OrderBy(r => r.Start))
        {
            if (result.Count > 0 && next.Start <= result[^1].End) result[^1] = (result[^1].Start, Math.Max(result[^1].End, next.End));
            else result.Add(next);
        }
        return result;
    }

    /// <summary>The parts of <paramref name="ranges"/> that are not in <paramref name="cut"/>. Both are sorted and without overlaps.</summary>
    private static IEnumerable<(double Start, double End)> Without(IEnumerable<(double Start, double End)> ranges, IReadOnlyList<(double Start, double End)> cut)
    {
        foreach (var (start, end) in ranges)
        {
            var from = start;
            foreach (var other in cut)
            {
                if (other.End <= from || other.Start >= end) continue;
                if (other.Start > from) yield return (from, other.Start);
                from = other.End;
            }
            if (from < end) yield return (from, end);
        }
    }

    // ---- ffmpeg, store, events ----

    /// <summary>Every ffmpeg of the check goes into the job, so that it ends with the app.</summary>
    private void OnRepeatProcessStarted(Process process)
    {
        try
        {
            _job.Assign(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            if (!process.WaitForExit(500)) throw;
            return;   // it ended already: nothing to hold, and no reason to fail the file
        }
        _options.RepeatProcessStarted?.Invoke(_job.Holds(process));
    }

    /// <summary>Reads data\repeats.json. Entries of recordings that are not in the list are dropped. Nothing is checked by itself.</summary>
    private void LoadRepeats()
    {
        var listed = _history.Select(e => e.Id).ToHashSet();
        var dropped = false;
        var file = _repeatStore.Load();
        if (_repeatStore.Unreadable)
            AddActivity(ActivityLevel.Warning, null, "The repeat results could not be read. Keep marks are lost."
                + (_repeatStore.CopyKept ? " A copy of the old file is in the data folder." : ""));
        foreach (var stored in file.Recordings ?? [])
        {
            if (stored == null) continue;
            if (!listed.Contains(stored.Id))
            {
                dropped = true;
                continue;
            }
            // a file that was edited by hand can hold anything
            var all = Clean(stored.All);
            var same = Clean(stored.SameRecording);
            var state = stored.State is RepeatState.Failed || (stored.State is RepeatState.Checked && all != null && same != null)
                ? stored.State : RepeatState.NotChecked;
            var data = stored with { State = state, All = all, SameRecording = same };
            if (!InRange(data))   // not a result: not checked, and only the keep mark stays
                data = new StoredRepeat { Id = data.Id, Keep = data.Keep };
            // an origin that is gone: the numbers are too high until the DJ is checked again
            _repeats[data.Id] = HasOrigin(data, id => !listed.Contains(id)) ? data with { Stale = true } : data;
        }
        if (dropped) SaveRepeats();

        static StoredRepeatResult? Clean(StoredRepeatResult? result) => result == null ? null : result with
        {
            Spans = [.. (result.Spans ?? []).Where(s => s != null)],
            Origins = [.. (result.Origins ?? []).Where(o => o != null)],
        };

        // "1e999" is read as infinity and cannot be written back. NaN fails every comparison.
        static bool InRange(StoredRepeat data) => IsAmount(data.WithinSeconds) && IsAmount(data.LoopSeconds)
            && ResultInRange(data.All) && ResultInRange(data.SameRecording);

        static bool ResultInRange(StoredRepeatResult? result) => result == null
            || result.Percent is >= 0 and <= 100 && IsAmount(result.Seconds)
            && result.Spans.All(s => s.Start >= 0 && s.Start <= s.End && s.End <= 1) && result.Origins.All(o => IsAmount(o.Seconds));

        static bool IsAmount(double value) => value >= 0 && double.IsFinite(value);
    }

    private void SaveRepeats()
    {
        lock (_repeatSaveGate)
        {
            if (_repeatStoreClosed) return;
            RepeatsFile file;
            lock (_gate) file = new RepeatsFile { Recordings = [.. _repeats.Values] };
            TrySave(() => _repeatStore.SaveDebounced(file));
        }
    }

    private void SaveAndNotifyRepeats()
    {
        SaveRepeats();
        NotifyRepeats();
    }

    /// <summary>Raises RepeatsChanged; while a check runs not more than a few times per second. <paramref name="end"/>: at once.</summary>
    private void NotifyRepeats(bool end = false)
    {
        bool checking;
        lock (_gate) checking = _repeatWorking && !_stopped;
        var wait = 0;
        lock (_repeatNotifyGate)
        {
            var since = Environment.TickCount64 - _repeatNotifiedAt;
            if (!end && checking && since < RepeatNotifyMs)
            {
                if (_repeatNotifyWaiting) return;   // one is on its way
                _repeatNotifyWaiting = true;
                wait = (int)(RepeatNotifyMs - since);
            }
            else
            {
                _repeatNotifiedAt = Environment.TickCount64;
                _repeatNotifyWaiting = false;
            }
        }
        if (wait > 0) Track(NotifyRepeatsLaterAsync(wait, _repeatStop.Token));
        else Fire(RepeatsChanged);
    }

    private async Task NotifyRepeatsLaterAsync(int milliseconds, CancellationToken ct)
    {
        try
        {
            await Task.Delay(milliseconds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;   // the app is closing
        }
        lock (_repeatNotifyGate)
        {
            if (!_repeatNotifyWaiting) return;   // said meanwhile
            _repeatNotifyWaiting = false;
            _repeatNotifiedAt = Environment.TickCount64;
        }
        Fire(RepeatsChanged);
    }
}
