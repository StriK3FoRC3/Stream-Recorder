using System.Collections.Concurrent;
using StreamRecorder.Core;
using StreamRecorder.Engine;
using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Tests;

/// <summary>Removing repeats: it can cost a recording, so in every doubt the file stays.</summary>
public partial class RepeatEngineTests
{
    /// <summary>Earlier recordings of one stream; then a new recording of that stream ends. Both settings are on.</summary>
    private sealed class AutoRig : IAsyncDisposable
    {
        public FakeRecycleBin Bin { get; } = new();
        public FakePrints Prints { get; } = new();
        public ConcurrentQueue<RepeatInfo> NewOnes { get; } = new();
        public EngineKit Kit { get; }
        public RecorderEngine Engine => Kit.Engine;
        public List<RecordingEntry> Earlier { get; } = [];
        public string NewPath { get; private set; } = "";
        private readonly Channel _channel;

        public AutoRig(bool otherDj, params uint[][] earlier)
        {
            Kit = new EngineKit(recycleBin: Bin, repeatPrints: Prints);
            _channel = Kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
            Kit.Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            for (var i = 0; i < earlier.Length; i++)
            {
                var name = $"old{i}.mkv";
                Prints.Audio[name] = earlier[i];
                Earlier.Add(Entry(name, 1, otherDj ? OtherDj : _channel.Id, otherDj ? "Other" : "DJ") with { StartedUtc = new DateTime(2020, 1, i + 1, 20, 0, 0, DateTimeKind.Utc) });
                Make(Kit, name);
            }
            WriteHistory(Kit, [.. Earlier]);
            Kit.Create();
            Engine.NewRecordingChecked += NewOnes.Enqueue;
            Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0, CheckRepeats = true, RemoveRepeats = true });
        }

        public async Task RecordAndEnd(uint[] audio, Action<Guid>? beforeEnd = null)
        {
            Kit.Live = true;
            await Engine.StartAsync();
            await Wait(() => Kit.Backend.Sessions.Length == 1);
            var session = Kit.Backend.Sessions[0];
            var bytes = MkvFixtures.Finished();
            NewPath = session.Request.FilePath;
            File.WriteAllBytes(NewPath, bytes);
            Prints.Audio[Path.GetFileName(NewPath)] = audio;
            session.Feed(bytes.Length, TimeSpan.FromSeconds(8));
            await Wait(() => Engine.GetStatus(_channel.Id).State == ChannelState.Recording);
            beforeEnd?.Invoke(Engine.Recordings.Single(e => e.FilePath == NewPath).Id);
            Kit.Live = false;
            session.End(SessionEnd.StreamEnded);
        }

        /// <summary>The new recording was checked and whatever follows from it is done.</summary>
        public async Task Checked()
        {
            await Wait(() => NewOnes.Count == 1);
            await Idle(Engine);
        }

        public void AssertNothingRemoved()
        {
            Assert.Empty(Bin.Calls);
            Assert.True(File.Exists(NewPath));
            Assert.Equal(Earlier.Count + 1, Engine.Recordings.Count);
        }

        public ValueTask DisposeAsync() => Kit.DisposeAsync();
    }

    /// <summary>A bin that lets the test look, or change something, at the moment a file is about to go.</summary>
    private sealed class WatchingBin(Action<string> before) : IRecycleBin
    {
        public FakeRecycleBin Inner { get; } = new();

        public RecycleOutcome MoveToBin(string path)
        {
            before(path);
            return Inner.MoveToBin(path);
        }
    }

    private static uint[] Again(uint[] audio, int seed = 2) => Flip(audio, 0.03, seed);

    private static string FullPath(EngineKit kit, RecordingEntry entry) => kit.Paths.ToAbsolute(entry.FilePath);

    private static void Limit(RecorderEngine engine, int percent) => engine.UpdateSettings(s => s with { RepeatRemovePercent = percent });

    // ---- the automatic rule ----

    [Fact]
    public async Task A_new_repeat_goes_to_the_bin_and_older_recordings_stay_even_when_they_are_repeats()
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(false, a, Again(a, 7));
        var changes = 0;
        rig.Engine.RecordingsChanged += () => Interlocked.Increment(ref changes);
        var before = 0;

        await rig.RecordAndEnd(Join(Again(a), Part(3, 60)), _ => before = changes);   // 900 of 960 seconds
        await rig.Checked();

        var info = Assert.Single(rig.NewOnes);
        Assert.InRange(info.Percent, 90, 96);
        Assert.Equal([rig.NewPath], rig.Bin.Calls.ToArray());
        Assert.False(File.Exists(rig.NewPath));
        Assert.Equal(rig.Earlier.Select(e => e.Id).Order(), rig.Engine.Recordings.Select(e => e.Id).Order());
        Assert.All(rig.Earlier, e => Assert.True(File.Exists(FullPath(rig.Kit, e))));
        Assert.DoesNotContain(rig.Engine.Repeats, r => r.RecordingId == info.RecordingId);
        var said = Assert.Single(rig.Engine.Activity, x => x.Message.Contains("played before"));
        Assert.Equal(ActivityLevel.Info, said.Level);
        Assert.Matches($"^{Path.GetFileName(rig.NewPath)}: 9[0-6] % was played before, moved to the Recycle Bin$", said.Message);
        Assert.True(changes > before);
    }

    [Fact]
    public async Task With_a_held_repeats_file_a_new_repeat_is_not_removed_by_itself()
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(false, a);
        await rig.Engine.DisposeAsync();
        using (new FileStream(Path.Combine(rig.Kit.Paths.Data, "repeats.json"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            rig.Kit.Create();
        rig.Engine.NewRecordingChecked += rig.NewOnes.Enqueue;

        await rig.RecordAndEnd(Again(a));
        await rig.Checked();

        Assert.InRange(Assert.Single(rig.NewOnes).Percent, 90, 100);
        rig.AssertNothingRemoved();
    }

    [Fact]
    public async Task A_new_recording_just_below_the_limit_stays()
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(false, a);

        await rig.RecordAndEnd(Join(Again(a), Part(3, 150)));   // 900 of 1050 seconds
        await rig.Checked();

        Assert.InRange(Assert.Single(rig.NewOnes).Percent, 82, 89);
        rig.AssertNothingRemoved();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task With_one_of_the_two_settings_off_nothing_is_removed(bool check, bool remove)
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(false, a);
        rig.Engine.UpdateSettings(s => s with { CheckRepeats = check, RemoveRepeats = remove });

        await rig.RecordAndEnd(Again(a));
        if (check) await rig.Checked();
        else
        {
            await Wait(() => rig.Engine.Recordings.All(e => e.Status == RecordingStatus.Completed));
            await Task.Delay(700);
            await Idle(rig.Engine);
        }

        rig.AssertNothingRemoved();
    }

    [Fact]
    public async Task A_kept_recording_stays()
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(false, a);

        await rig.RecordAndEnd(Again(a), id => rig.Engine.SetRepeatKeep(id, true));
        await rig.Checked();

        Assert.True(Assert.Single(rig.NewOnes).Percent > 95);
        rig.AssertNothingRemoved();
    }

    [Fact]
    public async Task A_new_recording_that_only_repeats_itself_stays()
    {
        var twice = Part(4, 900);
        await using var rig = new AutoRig(false, Part(9, 600));
        Limit(rig.Engine, 50);

        await rig.RecordAndEnd(Join(twice, Again(twice)));
        await rig.Checked();

        var info = Assert.Single(rig.NewOnes);
        Assert.InRange(info.WithinSeconds, 800, 910);
        Assert.Equal(0, info.Percent);
        rig.AssertNothingRemoved();
    }

    [Fact]
    public async Task A_new_recording_that_matches_only_another_DJ_stays()
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(true, a);
        Limit(rig.Engine, 50);

        await rig.RecordAndEnd(Again(a));
        await rig.Checked();

        rig.AssertNothingRemoved();
    }

    [Theory]
    [InlineData(true, true, true)]     // the same tracks in a new mix count
    [InlineData(true, false, false)]   // they do not
    [InlineData(false, false, true)]   // the very same audio always does
    public async Task Same_tracks_only_count_when_the_setting_says_so(bool onlyTracks, bool countSameTracks, bool removed)
    {
        var whole = Part(1, 900);
        var track = Part(2, 300);
        await using var rig = new AutoRig(false, onlyTracks ? Join(track, Part(3, 900)) : whole);
        rig.Engine.UpdateSettings(s => s with { RepeatCountSameTracks = countSameTracks });

        await rig.RecordAndEnd(onlyTracks ? Join(Again(track), Part(5, 15)) : Again(whole));
        await rig.Checked();

        if (removed) Assert.Equal([rig.NewPath], rig.Bin.Calls.ToArray());
        else rig.AssertNothingRemoved();
    }

    [Fact]
    public async Task A_repaired_old_recording_that_is_a_repeat_is_not_removed_by_itself()
    {
        var a = Part(1, 900);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = a;
        prints.Audio["b.mkv"] = Again(a);
        var old = Entry("a.mkv", 1);
        var repaired = Entry("b.mkv", 2);
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [old, repaired], bin, postProcess: new RepairProbe().Run);
        var engine = kit.Engine;
        engine.UpdateSettings(s => s with { CheckRepeats = true, RemoveRepeats = true });

        await engine.RepairRecordingAsync(repaired.Id);
        await Wait(() => Info(engine, repaired) is { State: RepeatState.Checked });
        await Idle(engine);

        Assert.True(Info(engine, repaired)!.Percent > 95);
        Assert.Empty(bin.Calls);
        Assert.Equal(2, engine.Recordings.Count);
    }

    // ---- the limit ----

    [Theory]
    [InlineData(900, 1000, false, 90, true)]     // exactly at the limit
    [InlineData(899.9, 1000, false, 90, false)]
    [InlineData(180, 180, false, 90, true)]      // exactly MinSeconds
    [InlineData(179.9, 179.9, false, 90, false)]
    [InlineData(0, 0, false, 50, false)]         // nothing but waiting loop
    [InlineData(1000, 1000, true, 50, false)]    // kept
    [InlineData(499, 1000, false, 10, false)]    // the limit is never below 50
    [InlineData(500, 1000, false, 10, true)]
    [InlineData(999, 1000, false, 200, false)]   // and never above 100
    [InlineData(1000, 1000, false, 200, true)]
    public void The_limit_of_the_removal(double seconds, double baseSeconds, bool keep, int limit, bool remove) =>
        Assert.Equal(remove, RecorderEngine.IsRepeatToRemove(new Coverage(seconds, baseSeconds, []), keep, limit));

    [Theory]
    [InlineData(165, false)]
    [InlineData(230, true)]
    public async Task A_recording_needs_three_minutes_that_were_played_before(int seconds, bool removed)
    {
        var a = Part(1, 900);
        await using var rig = new AutoRig(false, a);

        await rig.RecordAndEnd(Again(a[..Items(seconds)]));
        await rig.Checked();

        if (removed) Assert.Equal([rig.NewPath], rig.Bin.Calls.ToArray());
        else rig.AssertNothingRemoved();
    }

    // ---- the walk ----

    [Fact]
    public async Task A_recording_is_judged_only_against_earlier_ones_that_stay()
    {
        uint[] set = Part(1, 900), more = Part(2, 600);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Join(Again(set), more);   // 60 % of it is in A
        prints.Audio["c.mkv"] = Again(more, 3);           // all of it is in B, nothing in A
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2);
        var c = Entry("c.mkv", 3);
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b, c], bin);
        var engine = kit.Engine;
        Limit(engine, 50);
        await CheckAll(engine);
        Assert.True(Info(engine, c)!.Percent > 95);
        var reads = prints.Calls.Count;

        Assert.Equal([b.Id], await engine.FindRepeatsToRemoveAsync());
        Assert.Empty(bin.Calls);                  // finding changes nothing
        Assert.Equal(3, engine.Recordings.Count);
        Assert.Equal(reads, prints.Calls.Count);  // and reads nothing
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);

        Assert.Equal(new CleanupResult(1, 2), await engine.RemoveRepeatsAsync([a.Id, b.Id, c.Id]));
        await Idle(engine);

        Assert.Equal([FullPath(kit, b)], bin.Calls.ToArray());
        Assert.Equal(1, changes);
        Assert.Equal(0, Info(engine, c)!.Percent);   // compared again, without B
        Assert.Equal([a.Id, c.Id], engine.Recordings.Select(e => e.Id).Order().OrderBy(id => id == c.Id));
        Assert.Empty(await engine.FindRepeatsToRemoveAsync());
    }

    [Fact]
    public async Task Of_three_times_the_same_the_oldest_stays_and_a_single_recording_is_never_removed()
    {
        var set = Part(1, 900);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        prints.Audio["c.mkv"] = Again(set, 3);
        prints.Audio["single.mkv"] = Join(Part(5, 900), Part(5, 900));
        prints.Audio["short.mkv"] = Part(6, 600);
        prints.Audio["long.mkv"] = Join(Again(prints.Audio["short.mkv"]), Part(7, 900));   // the newer one holds all of the older one
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2);
        var c = Entry("c.mkv", 3);
        var single = Entry("single.mkv", 4, Guid.NewGuid(), "Single");
        var dj = Guid.NewGuid();
        var older = Entry("short.mkv", 5, dj, "Longer");
        var newer = Entry("long.mkv", 6, dj, "Longer");
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b, c, single, older, newer], bin);
        var engine = kit.Engine;
        Limit(engine, 50);
        await CheckAll(engine);

        var found = await engine.FindRepeatsToRemoveAsync();
        Assert.Equal(new[] { b.Id, c.Id }.Order(), found.Order());

        Assert.Equal(new CleanupResult(2, 0), await engine.RemoveRepeatsAsync(found));
        Assert.Equal(new[] { a.Id, single.Id, older.Id, newer.Id }.Order(), engine.Recordings.Select(e => e.Id).Order());
    }

    [Fact]
    public async Task Whatever_is_removed_was_played_before_in_recordings_that_stay()
    {
        var random = new Random(20261229);
        var prints = new FakePrints();
        var groups = new List<List<(RecordingEntry Entry, int[] Pieces)>>();
        var pieces = new List<uint[]>();
        var flips = 100;
        for (var g = 0; g < 24; g++)
        {
            var pool = Enumerable.Range(0, 4).Select(_ =>
            {
                pieces.Add(Part(1000 + pieces.Count, random.Next(200, 320)));
                return pieces.Count - 1;
            }).ToArray();
            var dj = Guid.NewGuid();
            var group = new List<(RecordingEntry, int[])>();
            for (var r = 0; r < random.Next(1, 7); r++)
            {
                var name = $"g{g}r{r}.mkv";
                var used = pool.OrderBy(_ => random.Next()).Take(random.Next(1, 4)).ToArray();
                prints.Audio[name] = Join([.. used.Select(p => Flip(pieces[p], 0.03, flips++))]);
                group.Add((Entry(name, r + 1, dj, $"DJ {g}"), used));
            }
            groups.Add(group);
        }
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [.. groups.SelectMany(g => g.Select(r => r.Entry))], bin);
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => !engine.IsRepeatWorkerRunning, 300);

        double Seconds(IEnumerable<int> of) => of.Sum(p => pieces[p].Length / Fingerprint.ItemsPerSecond);
        int removedTotal = 0, keptRepeats = 0;
        foreach (var group in groups)
        {
            var limit = new[] { 50, 70, 90 }[random.Next(3)];
            Limit(engine, limit);
            var mine = group.Select(r => r.Entry.Id).ToHashSet();
            var kept = group.Where(_ => random.Next(8) == 0).Select(r => r.Entry.Id).ToHashSet();
            foreach (var id in kept) engine.SetRepeatKeep(id, true);
            var found = (await engine.FindRepeatsToRemoveAsync()).Where(mine.Contains).ToList();
            var ids = random.Next(2) == 0 ? found : [.. mine.Where(_ => random.Next(3) > 0)];

            var result = await engine.RemoveRepeatsAsync(ids);
            await Wait(() => !engine.IsRepeatWorkerRunning, 120);

            var stayed = engine.Recordings.Select(e => e.Id).ToHashSet();
            var removed = group.Where(r => !stayed.Contains(r.Entry.Id)).ToList();
            Assert.Equal(new CleanupResult(removed.Count, ids.Count - removed.Count), result);
            Assert.All(removed, r => Assert.Contains(r.Entry.Id, ids));
            Assert.All(removed, r => Assert.DoesNotContain(r.Entry.Id, kept));
            if (ids == found) Assert.Equal(found.Order(), removed.Select(r => r.Entry.Id).Order());
            if (group.Count > 0) Assert.Contains(group[0].Entry.Id, stayed);   // the oldest

            for (var i = 0; i < group.Count; i++)
            {
                var before = group.Take(i).Where(r => stayed.Contains(r.Entry.Id)).SelectMany(r => r.Pieces).ToHashSet();
                var again = Seconds(group[i].Pieces.Where(before.Contains));
                if (stayed.Contains(group[i].Entry.Id))
                {
                    if (group.Take(i).SelectMany(r => r.Pieces).Intersect(group[i].Pieces).Any()) keptRepeats++;
                    continue;
                }
                removedTotal++;
                // the edges of a match are a few seconds wide
                Assert.True(again >= limit / 100.0 * Seconds(group[i].Pieces) - 30, $"{group[i].Entry.FilePath}: only {again:0} s are in what stayed");
                Assert.True(again >= RepeatRules.MinSeconds - 1, $"{group[i].Entry.FilePath}: only {again:0} s");
            }
        }

        Assert.True(removedTotal >= 10, $"only {removedTotal} removals: the test says too little");
        Assert.True(keptRepeats >= 5, $"only {keptRepeats} repeats stayed");
        Assert.Equal(removedTotal, bin.Calls.Count);
    }

    // ---- clean up now: everything is looked at again ----

    [Fact]
    public async Task Removing_looks_at_everything_again()
    {
        var prints = new FakePrints();
        var pairs = new List<(RecordingEntry A, RecordingEntry B)>();
        for (var i = 0; i < 6; i++)
        {
            var set = Part(10 + i, 900);
            prints.Audio[$"a{i}.mkv"] = set;
            prints.Audio[$"b{i}.mkv"] = Join(Again(set), Part(30 + i, 60));
            var dj = Guid.NewGuid();
            pairs.Add((Entry($"a{i}.mkv", 1, dj, $"DJ {i}"), Entry($"b{i}.mkv", 2, dj, $"DJ {i}")));
        }
        var bin = new FakeRecycleBin();
        var probe = new RepairProbe { Gate = new TaskCompletionSource() };
        await using var kit = await KitWith(prints, [.. pairs.SelectMany(p => new[] { p.A, p.B })], bin, postProcess: probe.Run);
        var engine = kit.Engine;
        await CheckAll(engine);
        var found = await engine.FindRepeatsToRemoveAsync();
        Assert.Equal(pairs.Select(p => p.B.Id).Order(), found.Order());

        Limit(engine, 96);                                   // the setting changed: none of them is enough any more
        Assert.Equal(new CleanupResult(0, 6), await engine.RemoveRepeatsAsync(found));
        Limit(engine, 90);

        engine.SetRepeatKeep(pairs[0].B.Id, true);           // kept meanwhile
        File.Delete(FullPath(kit, pairs[1].B));              // its own file is gone
        var repair = engine.RepairRecordingAsync(pairs[2].B.Id);   // busy
        File.Delete(FullPath(kit, pairs[3].A));              // what it was a repeat of is gone
        var ids = new[] { pairs[0].B.Id, pairs[1].B.Id, pairs[2].B.Id, pairs[3].B.Id, pairs[5].B.Id, pairs[5].A.Id, Guid.NewGuid(), pairs[5].B.Id };

        var result = await engine.RemoveRepeatsAsync(ids);

        Assert.Equal(new CleanupResult(1, 6), result);       // pairs[4] is removable, but was not asked for
        Assert.Equal([FullPath(kit, pairs[5].B)], bin.Calls.ToArray());
        Assert.Equal(11, engine.Recordings.Count);
        probe.Gate.SetResult();
        await repair;
        await Idle(engine);
    }

    [Fact]
    public async Task A_recording_without_a_stored_fingerprint_is_neither_removed_nor_a_source()
    {
        var (prints, a, b) = Pair();
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        var engine = kit.Engine;
        Limit(engine, 50);
        await CheckAll(engine);
        var reads = prints.Calls.Count;

        prints.Forget(FullPath(kit, a));
        Assert.Empty(await engine.FindRepeatsToRemoveAsync());
        Assert.Equal(new CleanupResult(0, 1), await engine.RemoveRepeatsAsync([b.Id]));

        Assert.Equal(reads, prints.Calls.Count);
        Assert.Empty(bin.Calls);
    }

    [Theory]
    [InlineData(false, "could not be moved to the Recycle Bin (the Recycle Bin cannot take it). The file was kept.")]
    [InlineData(true, "could not be removed (boom). The file was kept.")]
    public async Task When_the_bin_refuses_the_file_and_the_entry_stay(bool throws, string said)
    {
        var (prints, a, b) = Pair();
        var bin = new FakeRecycleBin { Moves = false, Throws = throws };
        await using var kit = await KitWith(prints, [a, b], bin);
        var engine = kit.Engine;
        Limit(engine, 50);
        await CheckAll(engine);

        Assert.Equal(new CleanupResult(0, 1), await engine.RemoveRepeatsAsync([b.Id]));

        Assert.Single(bin.Calls);
        Assert.True(File.Exists(FullPath(kit, b)));
        Assert.Equal(2, engine.Recordings.Count);
        var warning = Assert.Single(engine.Activity, x => x.Level == ActivityLevel.Warning && x.Message.Contains("b.mkv"));
        Assert.EndsWith(said, warning.Message);
        Assert.Equal(RepeatState.Checked, Info(engine, b)!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_source_that_goes_or_changes_during_the_run_no_longer_counts(bool deleted)
    {
        var set = Part(1, 900);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        prints.Audio["c.mkv"] = Again(set, 3);
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2);
        var c = Entry("c.mkv", 3);
        var source = "";
        var bin = new WatchingBin(_ =>
        {
            if (deleted) File.Delete(source);
            else File.AppendAllText(source, "more");
        });
        await using var kit = await KitWith(prints, [a, b, c], bin);
        source = FullPath(kit, a);
        var engine = kit.Engine;
        await CheckAll(engine);

        var result = await engine.RemoveRepeatsAsync([b.Id, c.Id]);

        Assert.Equal(new CleanupResult(1, 1), result);       // B goes, and then nothing that stays holds what C has
        Assert.Equal([FullPath(kit, b)], bin.Inner.Calls.ToArray());
        Assert.True(File.Exists(FullPath(kit, c)));
    }

    [Fact]
    public async Task Two_entries_of_one_file_are_not_a_repeat_to_remove()
    {
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = Part(1, 900);
        var first = Entry("a.mkv", 1);
        var second = Entry("a.mkv", 2);
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [first, second], bin);
        var engine = kit.Engine;
        await CheckAll(engine);
        Assert.True(Info(engine, second)!.Percent > 95);

        Assert.Empty(await engine.FindRepeatsToRemoveAsync());
        Assert.Equal(new CleanupResult(0, 2), await engine.RemoveRepeatsAsync([first.Id, second.Id]));

        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(FullPath(kit, first)));
    }

    [Fact]
    public async Task A_read_of_the_file_is_ended_before_the_bin_is_asked()
    {
        var (prints, a, b) = Pair();
        prints.ExitDelay = TimeSpan.FromMilliseconds(400);
        var atBin = new ConcurrentQueue<(int Running, bool Cancelled)>();
        var bin = new WatchingBin(_ => atBin.Enqueue((prints.Running, prints.Cancelled.Contains("b.mkv"))));
        await using var kit = await KitWith(prints, [a, b], bin);
        var engine = kit.Engine;
        Limit(engine, 50);
        await CheckAll(engine);
        prints.Hold("b.mkv");
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("b.mkv") == 2 && prints.Running == 1);

        var result = await engine.RemoveRepeatsAsync([b.Id]);

        Assert.Equal(new CleanupResult(1, 0), result);
        Assert.Equal((0, true), Assert.Single(atBin));
        await Idle(engine);
        Assert.Null(Info(engine, b));
        Assert.Equal(2, prints.Count("b.mkv"));
    }
}
