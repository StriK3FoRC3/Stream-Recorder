using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;
using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Tests;

/// <summary>
/// Stands in for the fingerprint cache and ffmpeg of the repeat check: made-up fingerprints by file name. A read can be held until the test lets it
/// go or the engine cancels it.
/// </summary>
internal sealed class FakePrints : IRepeatPrints
{
    private readonly ConcurrentDictionary<string, Fingerprint> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _running;

    public ConcurrentDictionary<string, uint[]> Audio { get; } = new();
    public ConcurrentQueue<string> Calls { get; } = new();
    public ConcurrentQueue<string> Cancelled { get; } = new();
    public HashSet<string> Failing { get; } = [];

    /// <summary>The counted sound of a file, when it is not the length of its fingerprint. Null: it was not counted.</summary>
    public ConcurrentDictionary<string, double?> Sound { get; } = new();

    /// <summary>While a file name is in here, its read does not end.</summary>
    public ConcurrentDictionary<string, TaskCompletionSource> Held { get; } = new();

    /// <summary>How long a cancelled read still holds its file (a process that is being ended).</summary>
    public TimeSpan ExitDelay { get; set; }

    /// <summary>Reads that have not ended yet, cancelled ones included.</summary>
    public int Running => Volatile.Read(ref _running);

    public int Count(string name) => Calls.Count(c => c == name);

    /// <summary>The stored fingerprint of this file is gone.</summary>
    public void Forget(string path) => _cache.TryRemove(path, out _);

    public void Hold(string name) => Held[name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release(string name)
    {
        if (Held.TryRemove(name, out var gate)) gate.TrySetResult();
    }

    public async Task<Fingerprint> GetAsync(string path, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        Calls.Enqueue(name);
        Interlocked.Increment(ref _running);
        try
        {
            if (Held.TryGetValue(name, out var gate))
            {
                try
                {
                    await gate.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    await Task.Delay(ExitDelay, CancellationToken.None);
                    Cancelled.Enqueue(name);
                    throw;
                }
            }
            lock (Failing)
                if (Failing.Contains(name)) throw new FingerprintException("The file has no audio track.");
            var length = Audio[name].Length / Fingerprint.ItemsPerSecond;
            return _cache[path] = new Fingerprint(Audio[name]) { SoundSeconds = Sound.TryGetValue(name, out var sound) ? sound : length };
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    public Task<Fingerprint?> LoadCachedAsync(string path, CancellationToken ct) => Task.FromResult(_cache.GetValueOrDefault(path));
}

/// <summary>The repeat tests compare audio and use much CPU: alone, so that the timing tests of the other classes are not disturbed.</summary>
[CollectionDefinition(nameof(RepeatEngineCollection), DisableParallelization = true)]
public class RepeatEngineCollection;

/// <summary>The repeat check of the engine: who is compared with whom, when it runs, and that it never stands in the way.</summary>
[Collection(nameof(RepeatEngineCollection))]
public partial class RepeatEngineTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/dj.live.ts";

    private static readonly Guid Dj = Guid.NewGuid();
    private static readonly Guid OtherDj = Guid.NewGuid();

    private static Task Wait(Func<bool> condition, int seconds = 30) => JsonStoreTests.WaitFor(condition, seconds);

    private static uint[] Part(int seed, double seconds) => Noise(seed, Items(seconds));

    private static RecordingEntry Entry(string file, int day, Guid? channel = null, string name = "DJ",
        RecordingStatus status = RecordingStatus.Completed) => new()
    {
        ChannelId = channel ?? Dj, ChannelName = name, FilePath = $"Recordings/{file}", Status = status, Format = OutputFormat.Mkv,
        // not longer than the shortest made-up fingerprint: a fingerprint that is much shorter than its recording is not believed
        StartedUtc = new DateTime(2026, 12, day, 20, 0, 0, DateTimeKind.Utc), DurationSeconds = 150, Note = "Stream ended",
    };

    private static void WriteHistory(EngineKit kit, params RecordingEntry[] entries)
    {
        var file = new HistoryFile
        {
            Recordings = [.. entries.Select(e => StoredRecording.From(e with { FilePath = kit.Paths.ToAbsolute(e.FilePath) }, kit.Paths))],
        };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(file, JsonStore<HistoryFile>.Options));
    }

    private static string Make(EngineKit kit, string file, byte[]? bytes = null)
    {
        var path = kit.Paths.ToAbsolute($"Recordings/{file}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes ?? MkvFixtures.Finished(100_000));
        return path;
    }

    /// <summary>A kit with these recordings in the list and on the disk.</summary>
    private static async Task<EngineKit> KitWith(FakePrints prints, RecordingEntry[] entries, IRecycleBin? bin = null,
        Func<PostProcessJob, CancellationToken, Task<PostProcessResult>>? postProcess = null, ISilenceCutter? cutter = null, Action? comparing = null)
    {
        var kit = new EngineKit(repeatPrints: prints, recycleBin: bin ?? new FakeRecycleBin(), postProcess: postProcess, silenceCutter: cutter);
        kit.RepeatComparing = comparing;
        await kit.Engine.DisposeAsync();
        WriteHistory(kit, entries);
        foreach (var entry in entries) Make(kit, Path.GetFileName(entry.FilePath));
        kit.Create().UpdateSettings(s => s with { MinFreeDiskGb = 0 });
        return kit;
    }

    private static Task Idle(RecorderEngine engine) => Wait(() => !engine.IsRepeatWorkerRunning);

    private static async Task CheckAll(RecorderEngine engine)
    {
        engine.CheckRepeatsNow();
        await Idle(engine);
    }

    private static RepeatInfo? Info(RecorderEngine engine, RecordingEntry entry) => engine.Repeats.SingleOrDefault(r => r.RecordingId == entry.Id);

    /// <summary>A, and a later B of the same DJ that plays A's 900 seconds again plus 600 new ones.</summary>
    private static (FakePrints Prints, RecordingEntry A, RecordingEntry B) Pair()
    {
        var prints = new FakePrints();
        var audio = Part(1, 900);
        prints.Audio["a.mkv"] = audio;
        prints.Audio["b.mkv"] = Join(Flip(audio, 0.03, 2), Part(3, 600));
        return (prints, Entry("a.mkv", 1), Entry("b.mkv", 2));
    }

    // ---- who is compared, and what comes out ----

    [Fact]
    public async Task A_later_recording_of_the_same_DJ_gets_the_share_that_was_played_before_and_nobody_else_does()
    {
        var (prints, a, b) = Pair();
        prints.Audio["other.mkv"] = prints.Audio["a.mkv"];   // the very same audio, another DJ, later than A
        prints.Audio["name1.mkv"] = Part(5, 900);
        prints.Audio["name2.mkv"] = Part(5, 900);
        var other = Entry("other.mkv", 3, OtherDj, "Other");
        var first = Entry("name1.mkv", 4, Guid.Empty, "Found DJ");
        var second = Entry("name2.mkv", 5, Guid.Empty, "found dj");
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b, other, first, second], bin);
        var engine = kit.Engine;

        await CheckAll(engine);

        var later = Info(engine, b)!;
        Assert.Equal(RepeatState.Checked, later.State);
        Assert.InRange(later.Percent, 55, 62);   // 900 of 1500 seconds
        Assert.InRange(later.RepeatedSeconds, 850, 905);
        var origin = Assert.Single(later.Origins);
        Assert.Equal((a.Id, a.StartedUtc, "a.mkv", true), (origin.RecordingId, origin.StartedUtc, origin.FileName, origin.SameRecording));
        var span = Assert.Single(later.Spans);
        Assert.Equal(RepeatSpanKind.Earlier, span.Kind);
        Assert.InRange(span.Start, 0, 0.05);
        Assert.InRange(span.End, 0.55, 0.62);
        Assert.NotNull(later.CheckedUtc);

        Assert.Equal((0, 0), (Info(engine, a)!.Percent, Info(engine, a)!.Origins.Count));
        Assert.Equal((0, 0), (Info(engine, other)!.Percent, Info(engine, other)!.Origins.Count));
        Assert.Equal(first.Id, Assert.Single(Info(engine, second)!.Origins).RecordingId);   // no channel: grouped by the name, without case
        Assert.Equal(0, Info(engine, first)!.Percent);
        Assert.Equal((false, 0, 0), (engine.RepeatScan.Running, engine.RepeatScan.Done, engine.RepeatScan.Total));
        Assert.NotNull(engine.RepeatScan.LastFinishedUtc);
        Assert.Empty(bin.Calls);
        Assert.All(new[] { a, b, other, first, second }, e => Assert.True(File.Exists(kit.Paths.ToAbsolute(e.FilePath))));
    }

    [Fact]
    public async Task Repeats_inside_a_recording_are_not_in_the_percent_and_both_ways_of_counting_are_ready()
    {
        var prints = new FakePrints();
        uint[] replay = Part(1, 900), tracks = Part(2, 300), twice = Part(4, 900);   // a repeat inside one set counts from 10 minutes apart
        prints.Audio["recording.mkv"] = replay;
        prints.Audio["tracks.mkv"] = Join(tracks, Part(3, 900));
        prints.Audio["new.mkv"] = Join(Flip(replay, 0.03, 4), Flip(tracks, 0.03, 5), twice, Flip(twice, 0.03, 6));
        var recording = Entry("recording.mkv", 1);
        var mixed = Entry("tracks.mkv", 2);
        var latest = Entry("new.mkv", 3);
        await using var kit = await KitWith(prints, [recording, mixed, latest]);
        var engine = kit.Engine;
        await CheckAll(engine);
        var calls = prints.Calls.Count;
        var changes = 0;
        engine.RepeatsChanged += () => Interlocked.Increment(ref changes);

        var all = Info(engine, latest)!;
        Assert.InRange(all.Percent, 37, 43);              // 1200 of 3000 seconds: the second playing of "twice" is not part of it
        Assert.InRange(all.WithinSeconds, 800, 910);
        Assert.Contains(all.Spans, s => s.Kind == RepeatSpanKind.Within);
        Assert.Equal([recording.Id, mixed.Id], all.Origins.Select(o => o.RecordingId));   // biggest first
        var spans = all.Spans.OrderBy(s => s.Start).ToArray();
        for (var i = 1; i < spans.Length; i++) Assert.True(spans[i].Start >= spans[i - 1].End - 1e-9, "spans overlap");
        Assert.All(spans, s => Assert.True(s.Start >= 0 && s.End <= 1 && s.End > s.Start));

        engine.UpdateSettings(s => s with { RepeatCountSameTracks = false });

        var same = Info(engine, latest)!;
        Assert.InRange(same.Percent, 27, 33);             // only the replayed recording: 900 of 3000
        Assert.Equal(recording.Id, Assert.Single(same.Origins).RecordingId);
        Assert.Equal(all.WithinSeconds, same.WithinSeconds);
        Assert.Equal(1, changes);

        engine.UpdateSettings(s => s with { RepeatCountSameTracks = true });
        Assert.Equal(all.Percent, Info(engine, latest)!.Percent);
        Assert.Equal(calls, prints.Calls.Count);          // nothing was read again
    }

    // ---- when it runs ----

    private sealed class Rig : IAsyncDisposable
    {
        public FakeRecycleBin Bin { get; } = new();
        public FakePrints Prints { get; } = new();
        public ConcurrentQueue<RepeatInfo> NewOnes { get; } = new();
        public EngineKit Kit { get; }
        public RecorderEngine Engine => Kit.Engine;

        public Rig(bool check, double seconds = 3600, Func<AppSettings, AppSettings>? more = null, RecordingEntry? old = null)
        {
            Kit = new EngineKit(recycleBin: Bin, repeatPrints: Prints);
            Kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(seconds));
            Kit.Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (old != null)
            {
                WriteHistory(Kit, old);
                Make(Kit, Path.GetFileName(old.FilePath));
            }
            Kit.Create();
            Engine.NewRecordingChecked += NewOnes.Enqueue;
            Engine.UpdateSettings(s => (more ?? (x => x))(s with { MinFreeDiskGb = 0, CheckRepeats = check }));
        }

        /// <summary>A recording of a live stream that just ended.</summary>
        public async Task<RecordingEntry> RecordAndEnd(Action<string>? beforeEnd = null)
        {
            Kit.Live = true;
            var channel = Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
            await Engine.StartAsync();
            await Wait(() => Kit.Backend.Sessions.Length == 1);
            var session = Kit.Backend.Sessions[0];
            var bytes = MkvFixtures.Finished();
            File.WriteAllBytes(session.Request.FilePath, bytes);
            Prints.Audio[Path.GetFileName(session.Request.FilePath)] = Part(1, 900);
            session.Feed(bytes.Length, TimeSpan.FromSeconds(8));
            await Wait(() => Engine.GetStatus(channel.Id).State == ChannelState.Recording);
            beforeEnd?.Invoke(session.Request.FilePath);
            Kit.Live = false;
            session.End(SessionEnd.StreamEnded);
            return Engine.Recordings.Single(e => e.ChannelId == channel.Id);
        }

        public ValueTask DisposeAsync() => Kit.DisposeAsync();
    }

    [Fact]
    public async Task A_finished_recording_is_checked_and_reported_as_new_only_when_the_setting_is_on()
    {
        await using (var off = new Rig(check: false))
        {
            await off.RecordAndEnd();
            await Wait(() => off.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);
            await Task.Delay(700);
            Assert.Empty(off.Prints.Calls);
            Assert.Empty(off.Engine.Repeats);
            Assert.Empty(off.NewOnes);
        }

        await using var rig = new Rig(check: true);
        var entry = await rig.RecordAndEnd(file => Assert.Empty(rig.Prints.Calls));   // not while it records
        await Wait(() => rig.NewOnes.Count == 1);
        await Idle(rig.Engine);

        var info = Assert.Single(rig.NewOnes);
        Assert.Equal((entry.Id, RepeatState.Checked), (info.RecordingId, info.State));
        Assert.Equal(RepeatState.Checked, Assert.Single(rig.Engine.Repeats).State);
        Assert.Single(rig.Prints.Calls);
        Assert.Empty(rig.Bin.Calls);
    }

    [Fact]
    public async Task A_short_recording_that_the_clean_up_removes_is_not_checked()
    {
        await using var rig = new Rig(check: true, seconds: 90, more: s => s with { RemoveShortRecordings = true });

        await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings.Count == 0);
        await Task.Delay(500);

        Assert.Empty(rig.Prints.Calls);
        Assert.Empty(rig.Engine.Repeats);
        Assert.Empty(rig.NewOnes);
        Assert.Single(rig.Bin.Calls);   // the clean-up of short recordings, not the repeat check
    }

    [Fact]
    public async Task An_old_recording_that_was_repaired_is_checked_but_is_not_new()
    {
        var (prints, a, b) = Pair();
        var probe = new RepairProbe();
        await using var kit = await KitWith(prints, [a, b], postProcess: probe.Run);
        var engine = kit.Engine;
        var newOnes = new ConcurrentQueue<RepeatInfo>();
        engine.NewRecordingChecked += newOnes.Enqueue;
        engine.UpdateSettings(s => s with { CheckRepeats = true });
        Assert.Empty(prints.Calls);   // switching it on starts nothing

        await engine.RepairRecordingAsync(b.Id);
        await Wait(() => Info(engine, b) is { State: RepeatState.Checked });
        await Idle(engine);

        Assert.InRange(Info(engine, b)!.Percent, 55, 62);
        Assert.Empty(newOnes);
    }

    [Fact]
    public async Task Busy_recordings_are_not_read()
    {
        var prints = new FakePrints();
        foreach (var name in new[] { "done", "converting", "repairing", "recording" }) prints.Audio[$"{name}.mkv"] = Part(1, 200);
        var probe = new RepairProbe { Gate = new TaskCompletionSource() };
        var done = Entry("done.mkv", 1);
        var repairing = Entry("repairing.mkv", 3);
        await using var kit = await KitWith(prints, [done, repairing], postProcess: probe.Run);
        var engine = kit.Engine;
        var repair = engine.RepairRecordingAsync(repairing.Id);
        kit.Live = true;
        var channel = engine.AddChannel("Live", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        File.WriteAllBytes(kit.Backend.Sessions[0].Request.FilePath, MkvFixtures.Finished());
        Assert.Contains(engine.Recordings, e => e.Status == RecordingStatus.Recording && e.ChannelId == channel.Id);

        await CheckAll(engine);

        Assert.Equal(["done.mkv"], prints.Calls.ToArray());
        probe.Gate.SetResult();
        await repair;
        kit.Live = false;
    }

    // ---- never in the way of work on a file ----

    [Fact]
    public async Task A_repair_waits_until_the_read_has_really_ended_and_the_recording_is_checked_afterwards()
    {
        var (prints, a, b) = Pair();
        prints.ExitDelay = TimeSpan.FromMilliseconds(400);
        prints.Hold("b.mkv");
        var atRepair = new ConcurrentQueue<(int Running, bool Cancelled)>();
        var probe = new RepairProbe();
        await using var kit = await KitWith(prints, [a, b], postProcess: (job, ct) =>
        {
            atRepair.Enqueue((prints.Running, prints.Cancelled.Contains("b.mkv")));
            return probe.Run(job, ct);
        });
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("b.mkv") == 1 && prints.Running == 1);
        Assert.Equal(RepeatState.Checking, Info(engine, b)!.State);
        Assert.Equal("b.mkv", engine.RepeatScan.CurrentFile);
        prints.Held.TryRemove("b.mkv", out _);   // only the first read is held

        var repair = engine.RepairRecordingAsync(b.Id);
        await repair;
        await Wait(() => Info(engine, b) is { State: RepeatState.Checked });
        await Idle(engine);

        Assert.Equal((0, true), Assert.Single(atRepair));   // nothing read the file when the repair started
        Assert.Equal(2, prints.Count("b.mkv"));             // read again, although "check after recording" is off
        Assert.InRange(Info(engine, b)!.Percent, 55, 62);
        Assert.DoesNotContain(engine.Activity, x => x.Message.Contains("could not check"));
    }

    [Fact]
    public async Task A_silence_cut_stops_the_read_first()
    {
        var (prints, a, b) = Pair();
        prints.Hold("a.mkv");
        prints.ExitDelay = TimeSpan.FromMilliseconds(400);
        var atCut = new ConcurrentQueue<bool>();
        var cutter = new FakeCutter
        {
            Answer = _ => { atCut.Enqueue(prints.Cancelled.Contains("a.mkv")); return new SilenceCutResult(SilenceCutKind.NothingToCut); },
        };
        await using var kit = await KitWith(prints, [a, b], cutter: cutter);
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => prints.Running >= 1 && prints.Count("a.mkv") == 1);
        prints.Held.TryRemove("a.mkv", out _);

        await engine.CutSilenceAsync(a.Id);
        await Wait(() => Info(engine, b) is { State: RepeatState.Checked, Percent: > 50 });
        await Idle(engine);

        Assert.True(Assert.Single(atCut));   // the read had ended when the cut began
        Assert.Equal(2, prints.Count("a.mkv"));
    }

    [Fact]
    public async Task A_removal_stops_the_read_before_the_file_goes()
    {
        var (prints, a, b) = Pair();
        prints.ExitDelay = TimeSpan.FromMilliseconds(400);
        prints.Hold("b.mkv");
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        kit.MediaDuration = (file, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(Path.GetFileName(file) == "b.mkv" ? 30 : 900));
        await kit.Engine.DisposeAsync();
        WriteHistory(kit, a, b with { DurationSeconds = 30 });   // short by the list and by the file
        var engine = kit.Create();
        engine.UpdateSettings(s => s with { ShortRecordingsToRecycleBin = false });
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("b.mkv") == 1 && prints.Running == 1);

        var result = await engine.RemoveShortRecordingsAsync([b.Id]);

        Assert.Equal(new CleanupResult(1, 0), result);
        Assert.Equal(0, prints.Running);
        Assert.Contains("b.mkv", prints.Cancelled);
        await Idle(engine);
        Assert.Null(Info(engine, b));
        Assert.Equal(RepeatState.Checked, Info(engine, a)!.State);
        Assert.Empty(bin.Calls);
    }

    [Fact]
    public async Task Taking_a_recording_out_of_the_list_cancels_its_read()
    {
        var (prints, a, b) = Pair();
        prints.Hold("b.mkv");
        await using var kit = await KitWith(prints, [a, b]);
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("b.mkv") == 1);

        engine.RemoveRecording(b.Id, deleteFile: false);
        await Idle(engine);

        Assert.Contains("b.mkv", prints.Cancelled);
        Assert.Null(Info(engine, b));
        Assert.True(File.Exists(kit.Paths.ToAbsolute(b.FilePath)));
    }

    // ---- problems, stop, counting ----

    [Fact]
    public async Task A_file_that_cannot_be_read_is_Failed_and_the_others_go_on()
    {
        var (prints, a, b) = Pair();
        prints.Audio["bad.mkv"] = Part(9, 200);
        prints.Failing.Add("bad.mkv");
        var bad = Entry("bad.mkv", 3);
        await using var kit = await KitWith(prints, [a, b, bad]);
        var engine = kit.Engine;

        await CheckAll(engine);

        var failed = Info(engine, bad)!;
        Assert.Equal(RepeatState.Failed, failed.State);
        Assert.Equal("The file has no audio track.", failed.Problem);
        Assert.InRange(Info(engine, b)!.Percent, 55, 62);
        Assert.Contains(engine.Activity, x => x.Level == ActivityLevel.Warning && x.Message.Contains("bad.mkv"));
    }

    [Fact]
    public async Task Without_FFmpeg_nothing_runs_and_the_problem_is_said()
    {
        var prints = new FakePrints();
        await using var kit = new EngineKit(fakeTools: false, repeatPrints: prints);
        await kit.Engine.DisposeAsync();
        var a = Entry("a.mkv", 1);
        WriteHistory(kit, a);
        Make(kit, "a.mkv");
        var engine = kit.Create();
        Assert.Null(engine.RepeatScan.Problem);
        var changes = 0;
        engine.RepeatsChanged += () => Interlocked.Increment(ref changes);

        engine.CheckRepeatsNow();

        Assert.Equal("FFmpeg was not found.", engine.RepeatScan.Problem);
        Assert.False(engine.RepeatScan.Running);
        Assert.False(engine.IsRepeatWorkerRunning);
        Assert.Empty(prints.Calls);
        Assert.Empty(engine.Repeats);
        Assert.True(changes > 0);
    }

    [Fact]
    public async Task Check_all_counts_its_recordings_runs_once_and_Stop_keeps_what_is_finished()
    {
        var (prints, a, b) = Pair();
        prints.Audio["c.mkv"] = Part(7, 200);
        prints.Audio["d.mkv"] = Part(8, 200);
        var c = Entry("c.mkv", 3, OtherDj, "Other");
        var d = Entry("d.mkv", 4, OtherDj, "Other");
        await using var kit = await KitWith(prints, [a, b, c, d]);
        var engine = kit.Engine;
        prints.Hold("d.mkv");

        engine.CheckRepeatsNow();
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("d.mkv") == 1 && engine.RepeatScan.Done == 3);
        Assert.Equal((true, 4), (engine.RepeatScan.Running, engine.RepeatScan.Total));
        Assert.Equal(RepeatState.Checked, Info(engine, b)!.State);
        Assert.Equal(RepeatState.Waiting, Info(engine, c)!.State);
        Assert.Equal(RepeatState.Checking, Info(engine, d)!.State);

        engine.StopRepeatCheck();
        Assert.Equal((false, 0, 0), (engine.RepeatScan.Running, engine.RepeatScan.Done, engine.RepeatScan.Total));
        await Idle(engine);

        Assert.Contains("d.mkv", prints.Cancelled);
        Assert.Equal(RepeatState.Checked, Info(engine, a)!.State);
        Assert.InRange(Info(engine, b)!.Percent, 55, 62);
        Assert.Null(Info(engine, c));   // not checked
        Assert.Null(Info(engine, d));
        Assert.Equal(1, prints.Count("a.mkv"));

        prints.Held.Clear();
        await CheckAll(engine);
        Assert.Equal(RepeatState.Checked, Info(engine, d)!.State);
        Assert.Equal((false, 0, 0), (engine.RepeatScan.Running, engine.RepeatScan.Done, engine.RepeatScan.Total));
        Assert.DoesNotContain(engine.Activity, x => x.Message.Contains("could not check"));
    }

    [Fact]
    public async Task Stop_does_not_drop_the_check_of_a_recording_that_just_ended()
    {
        var old = Entry("old.mkv", 1, OtherDj, "Other");
        await using var rig = new Rig(check: true, old: old);
        var engine = rig.Engine;
        var prints = rig.Prints;
        prints.Audio["old.mkv"] = Part(2, 200);
        prints.Hold("old.mkv");
        await engine.RepairRecordingAsync(old.Id);   // fails with the empty ffmpeg; the check of the other DJ now keeps the worker busy
        await Wait(() => prints.Count("old.mkv") == 1);
        var name = "";
        var entry = await rig.RecordAndEnd(file =>
        {
            name = Path.GetFileName(file);
            prints.Hold(name);
        });
        await Wait(() => Info(engine, entry) is { State: RepeatState.Waiting });

        engine.CheckRepeatsNow();                    // "check all" takes over the waiting check of the new recording
        prints.Release("old.mkv");
        await Wait(() => prints.Count(name) == 1);
        engine.StopRepeatCheck();                    // cancels it
        await Wait(() => prints.Cancelled.Contains(name));
        prints.Release(name);
        await Wait(() => rig.NewOnes.Count == 1);    // and it is done all the same
        await Idle(engine);

        Assert.Equal(entry.Id, Assert.Single(rig.NewOnes).RecordingId);
        Assert.False(engine.RepeatScan.Running);
        Assert.Equal(2, prints.Count(name));
    }

    // ---- removing, keeping, storing ----

    [Fact]
    public async Task Removing_a_recording_drops_its_entry_and_lowers_the_percent_of_one_that_had_it_as_origin()
    {
        var (prints, a, b) = Pair();
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        var engine = kit.Engine;
        await CheckAll(engine);
        Assert.InRange(Info(engine, b)!.Percent, 55, 62);

        engine.RemoveRecording(a.Id, deleteFile: false);
        await Idle(engine);

        Assert.Null(Info(engine, a));
        var left = Info(engine, b)!;
        Assert.Equal((RepeatState.Checked, 0d, 0), (left.State, left.Percent, left.Origins.Count));
        Assert.Empty(bin.Calls);
        await engine.DisposeAsync();
        Assert.DoesNotContain(a.Id.ToString(), kit.Read("repeats.json"));
    }

    [Fact]
    public async Task Results_and_keep_marks_survive_a_restart_and_a_new_check()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        var engine = kit.Engine;

        engine.SetRepeatKeep(a.Id, true);               // before any check
        engine.SetRepeatKeep(Guid.NewGuid(), true);     // unknown: nothing happens
        var only = Assert.Single(engine.Repeats);
        Assert.Equal((a.Id, RepeatState.NotChecked, true), (only.RecordingId, only.State, only.Keep));
        engine.SetRepeatKeep(b.Id, true);
        await CheckAll(engine);
        Assert.True(Info(engine, a)!.Keep);
        Assert.True(Info(engine, b)!.Keep);
        engine.SetRepeatKeep(a.Id, false);
        var percent = Info(engine, b)!.Percent;
        var calls = prints.Calls.Count;
        await engine.DisposeAsync();

        var again = kit.Create();

        Assert.False(again.IsRepeatWorkerRunning);
        Assert.Equal(calls, prints.Calls.Count);       // the start runs nothing
        var loaded = Info(again, b)!;
        Assert.Equal((RepeatState.Checked, percent, true), (loaded.State, loaded.Percent, loaded.Keep));
        Assert.Equal(a.Id, Assert.Single(loaded.Origins).RecordingId);
        Assert.Single(loaded.Spans);
        Assert.False(Info(again, a)!.Keep);
        again.UpdateSettings(s => s with { RepeatCountSameTracks = false });
        Assert.Equal(percent, Info(again, b)!.Percent);
    }

    [Fact]
    public async Task Entries_that_are_not_in_the_list_are_dropped_and_a_broken_file_does_not_stop_the_app()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        await CheckAll(kit.Engine);
        await kit.Engine.DisposeAsync();

        WriteHistory(kit, b);   // A is gone from the list while the app is closed
        var engine = kit.Create();
        Assert.Null(Info(engine, a));
        Assert.Null(Info(engine, b));   // its origin is gone: the old number does not hold
        await engine.DisposeAsync();
        Assert.DoesNotContain($"\"Id\": \"{a.Id}\"", kit.Read("repeats.json"));

        File.WriteAllText(Path.Combine(kit.Paths.Data, "repeats.json"), "{ this is not json");
        engine = kit.Create();
        Assert.Empty(engine.Repeats);
        Assert.NotEmpty(Directory.GetFiles(kit.Paths.Data, "repeats.corrupt-*.json"));
        await CheckAll(engine);
        Assert.Equal(RepeatState.Checked, Info(engine, b)!.State);
        await engine.DisposeAsync();

        File.WriteAllText(Path.Combine(kit.Paths.Data, "repeats.json"),
            $$"""{ "Recordings": [ null, { "Id": "{{b.Id}}", "State": "Checked", "Keep": true }, { "Id": "{{Guid.NewGuid()}}", "Keep": true } ] }""");
        engine = kit.Create();
        var half = Assert.Single(engine.Repeats);   // "Checked" without a result is not believed
        Assert.Equal((b.Id, RepeatState.NotChecked, true), (half.RecordingId, half.State, half.Keep));
    }

    [Fact]
    public async Task The_cached_comparison_needs_no_new_read()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        var engine = kit.Engine;
        Assert.Null(await engine.CompareCachedRepeatsAsync(b.Id, default));   // nothing stored yet
        await CheckAll(engine);
        var calls = prints.Calls.Count;

        var (group, members) = (await engine.CompareCachedRepeatsAsync(b.Id, default))!.Value;

        Assert.Equal([a.Id, b.Id], members.Select(m => m.Id));
        Assert.InRange(group.EarlierCoverage(b.Id.ToString("N"), _ => true, false).Seconds, 850, 905);
        Assert.Equal(calls, prints.Calls.Count);
        Assert.Null(await engine.CompareCachedRepeatsAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Closing_during_a_check_ends_quickly_and_leaves_nothing_running()
    {
        var (prints, a, b) = Pair();
        prints.Hold("a.mkv");
        prints.Hold("b.mkv");
        await using var kit = await KitWith(prints, [a, b]);
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => prints.Running == 2);   // "check all" reads two at a time

        var watch = Stopwatch.StartNew();
        await engine.StopAsync(TimeSpan.FromSeconds(20));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"StopAsync took {watch.Elapsed}");
        Assert.False(engine.IsRepeatWorkerRunning);
        Assert.Equal(0, prints.Running);
        Assert.Equal(2, prints.Cancelled.Count);
        engine.CheckRepeatsNow();
        Assert.False(engine.IsRepeatWorkerRunning);
    }

    // ---- with the real ffmpeg ----

    [FfmpegFact]
    [Trait("Category", "Integration")]
    public async Task The_real_ffmpeg_finds_the_repeat_keeps_its_fingerprints_and_runs_in_the_job()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var folder = Path.Combine(dir.Path, "Recordings");
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "first.mkv");
        var second = Path.Combine(folder, "second.mkv");
        // noise from a fixed seed, so no stretch comes twice by itself; the second holds the first and then other noise
        await Ffmpeg("-f", "lavfi", "-i", "anoisesrc=r=11025:d=420:c=pink:seed=11", "-c:a", "flac", first);
        await Ffmpeg("-i", first, "-f", "lavfi", "-i", "anoisesrc=r=11025:d=240:c=pink:seed=22",
            "-filter_complex", "[0:a][1:a]concat=n=2:v=0:a=1", "-c:a", "flac", second);
        var a = Entry("first.mkv", 1);
        var b = Entry("second.mkv", 2);
        paths.EnsureCreated();
        var history = new HistoryFile { Recordings = [StoredRecording.From(a with { FilePath = first }, paths), StoredRecording.From(b with { FilePath = second }, paths)] };
        File.WriteAllText(Path.Combine(paths.Data, "history.json"), JsonSerializer.Serialize(history, JsonStore<HistoryFile>.Options));
        var inJob = new ConcurrentQueue<bool>();
        var bin = new FakeRecycleBin();

        await using var engine = new RecorderEngine(paths, new EngineOptions
        {
            Locator = new ToolLocator(new AppPaths(AppContext.BaseDirectory), pathVariable: "", walkUp: true), RecycleBin = bin, RepeatProcessStarted = inJob.Enqueue,
        });
        engine.CheckRepeatsNow();
        await Wait(() => !engine.IsRepeatWorkerRunning, 180);

        var later = engine.Repeats.Single(r => r.RecordingId == b.Id);
        Assert.Equal(RepeatState.Checked, later.State);
        Assert.InRange(later.Percent, 55, 70);   // 420 of 660 seconds
        Assert.Equal(a.Id, Assert.Single(later.Origins).RecordingId);
        Assert.Equal(0, engine.Repeats.Single(r => r.RecordingId == a.Id).Percent);
        var cache = Path.Combine(paths.Data, "repeat-cache");
        Assert.Equal(2, Directory.GetFiles(cache, "*.fp").Length);
        Assert.Empty(Directory.GetFiles(cache, "*.tmp"));
        Assert.Equal([true, true], inJob.ToArray());

        engine.CheckRepeatsNow();   // from the cache: no ffmpeg
        await Wait(() => !engine.IsRepeatWorkerRunning, 180);
        Assert.Equal(2, inJob.Count);
        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(first) && File.Exists(second));
    }

    private static async Task Ffmpeg(params string[] args)
    {
        var start = new ProcessStartInfo(TestTools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. args]) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }
}
