using System.Collections.Concurrent;
using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Tests;

/// <summary>
/// The repeat check while the app is used: results after a file was replaced, the threads of the comparison, the calls of the UI thread, stop, and
/// numbers worked out by hand.
/// </summary>
public partial class RepeatEngineTests
{
    /// <summary>A cut that replaces the file with a shorter one.</summary>
    private static FakeCutter Cutting() => new() { Answer = _ => new SilenceCutResult(SilenceCutKind.Cut, null, 600, 300, 90_000, 1) };

    /// <summary>Recordings of one DJ with 2 hours each and nothing in common: comparing them takes a while.</summary>
    private static (FakePrints Prints, RecordingEntry[] Entries) BigDj()
    {
        var prints = new FakePrints();
        var entries = new RecordingEntry[60];
        for (var i = 0; i < entries.Length; i++)
        {
            prints.Audio[$"r{i}.mkv"] = Part(1000 + i, 7200);
            entries[i] = Entry($"r{i}.mkv", 1) with { StartedUtc = new DateTime(2026, 1, 1, 20, 0, 0, DateTimeKind.Utc).AddDays(i) };
        }
        return (prints, entries);
    }

    // ---- a file that a repair or a cut replaced ----

    /// <summary>"Check new recordings" is off (the default), and no check runs.</summary>
    [Theory]
    [InlineData(true)]    // the recording that was cut itself
    [InlineData(false)]   // the later one that has it as origin
    public async Task A_result_is_not_shown_as_current_after_the_file_it_was_made_from_was_cut(bool self)
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b], cutter: Cutting());
        var engine = kit.Engine;
        await CheckAll(engine);
        Assert.InRange(Info(engine, b)!.Percent, 55, 62);

        // the audio that both had is cut away
        var target = self ? b : a;
        prints.Audio[self ? "b.mkv" : "a.mkv"] = Part(self ? 31 : 32, 300);
        await engine.CutSilenceAsync(target.Id);
        await Idle(engine);
        Assert.Equal(300, engine.Recordings.Single(r => r.Id == target.Id).DurationSeconds);

        // either checked again (0 %) or not shown
        Assert.False(Info(engine, b) is { State: RepeatState.Checked, Percent: > 50 },
            $"still {Info(engine, b)?.Percent:0.0} % after the cut, prints read: {string.Join(",", prints.Calls)}");
        Assert.Equal((RepeatState.Checked, 0d), (Info(engine, b)!.State, Info(engine, b)!.Percent));
    }

    [Fact]
    public async Task A_repaired_file_is_checked_again_also_after_a_failed_check()
    {
        var (prints, a, b) = Pair();
        prints.Failing.Add("b.mkv");
        await using var kit = await KitWith(prints, [a, b], postProcess: new RepairProbe().Run);
        var engine = kit.Engine;
        await CheckAll(engine);
        Assert.Equal(RepeatState.Failed, Info(engine, b)!.State);
        engine.SetRepeatKeep(b.Id, true);
        lock (prints.Failing) prints.Failing.Clear();

        await engine.RepairRecordingAsync(b.Id);
        await Idle(engine);

        var info = Info(engine, b)!;
        Assert.Equal((RepeatState.Checked, true), (info.State, info.Keep));
        Assert.InRange(info.Percent, 55, 62);
    }

    [Theory]
    [InlineData(true)]    // a repair that fails
    [InlineData(false)]   // a cut that finds nothing to cut
    public async Task A_repair_or_cut_that_changes_nothing_keeps_the_result(bool repair)
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b], postProcess: repair ? new RepairProbe { Fail = true }.Run : null, cutter: new FakeCutter());
        var engine = kit.Engine;
        await CheckAll(engine);
        var percent = Info(engine, b)!.Percent;
        var calls = prints.Calls.Count;

        await (repair ? engine.RepairRecordingAsync(a.Id) : engine.CutSilenceAsync(a.Id));
        await Idle(engine);

        Assert.Equal((RepeatState.Checked, percent), (Info(engine, b)!.State, Info(engine, b)!.Percent));
        Assert.Equal(calls, prints.Calls.Count);
    }

    [Fact]
    public async Task A_file_that_is_replaced_while_its_DJ_is_compared_is_compared_again()
    {
        var (prints, a, b) = Pair();
        using var compares = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        await using var kit = await KitWith(prints, [a, b], cutter: Cutting(), comparing: () =>
        {
            compares.Set();
            go.Wait(TimeSpan.FromSeconds(60));
        });
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => compares.IsSet);   // both are read, and there is no result yet

        prints.Audio["a.mkv"] = Part(32, 300);
        await engine.CutSilenceAsync(a.Id);
        prints.Hold("a.mkv");
        go.Set();
        await Wait(() => prints.Count("a.mkv") == 2);

        Assert.Equal(RepeatState.Waiting, Info(engine, b)!.State);   // not the number of the old A
        prints.Release("a.mkv");
        await Idle(engine);
        Assert.Equal((RepeatState.Checked, 0d), (Info(engine, b)!.State, Info(engine, b)!.Percent));
    }

    // ---- the threads of the comparison ----

    [Fact]
    public async Task The_comparison_runs_on_a_few_low_priority_threads_of_its_own()
    {
        var limit = Math.Max(1, Environment.ProcessorCount / 4);
        var prints = new FakePrints();
        var entries = Enumerable.Range(0, 8).Select(i => Entry($"r{i}.mkv", 1 + i)).ToArray();
        for (var i = 0; i < 8; i++) prints.Audio[$"r{i}.mkv"] = Part(40 + i, 200);
        var threads = new ConcurrentDictionary<Thread, (bool Pool, ThreadPriority Priority)>();
        var pieces = 0;
        await using var kit = await KitWith(prints, entries, comparing: () =>
        {
            var thread = Thread.CurrentThread;
            threads[thread] = (thread.IsThreadPoolThread, thread.Priority);
            Interlocked.Increment(ref pieces);
        });
        var engine = kit.Engine;

        await CheckAll(engine);
        Assert.Equal(28 + 8, pieces);   // every pair and every set
        engine.CheckRepeatsNow();
        await engine.FindRepeatsToRemoveAsync();   // the walk of a removal compares too, here next to a check
        await Idle(engine);

        Assert.Equal(3 * (28 + 8), pieces);
        Assert.All(threads.Values, t => Assert.Equal((false, ThreadPriority.BelowNormal), t));
        Assert.InRange(threads.Count, 1, limit);
        await engine.StopAsync(TimeSpan.FromSeconds(10));
        Assert.All(threads.Keys, t => Assert.True(t.Join(TimeSpan.FromSeconds(10)), "a comparison thread did not end"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Several_parallel_loops_at_once_share_the_comparison_threads(int limit)
    {
        var scheduler = new CompareThreads(limit);
        var threads = new ConcurrentDictionary<Thread, bool>();
        var done = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = limit, TaskScheduler = scheduler };
        Task Start(Action work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler);

        var runs = Enumerable.Range(0, 4).Select(_ => Start(() => Parallel.For(0, 200, options, _ =>
        {
            threads[Thread.CurrentThread] = true;
            Interlocked.Increment(ref done);
        }))).ToArray();
        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(800, done);
        Assert.InRange(threads.Count, 1, limit);
        scheduler.Close();
        Assert.All(threads.Keys, t => Assert.True(t.Join(TimeSpan.FromSeconds(10)), "a comparison thread did not end"));
        await Start(() => done++).WaitAsync(TimeSpan.FromSeconds(30));   // what still comes is done all the same
        Assert.Equal(801, done);
    }

    // ---- the UI thread ----

    /// <summary>The Recordings page calls these on the UI thread: they must come back at once, also when ffmpeg is slow to let go.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repair_and_cut_do_not_hold_the_calling_thread_while_a_read_ends(bool repair)
    {
        var (prints, a, b) = Pair();
        prints.ExitDelay = TimeSpan.FromSeconds(3);
        prints.Hold("b.mkv");
        await using var kit = await KitWith(prints, [a, b], postProcess: new RepairProbe().Run, cutter: new FakeCutter());
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("b.mkv") == 1 && prints.Running == 1);
        prints.Held.TryRemove("b.mkv", out _);

        var watch = Stopwatch.StartNew();
        var work = repair ? engine.RepairRecordingAsync(b.Id) : engine.CutSilenceAsync(b.Id);   // the window is frozen until this returns a task
        var blocked = watch.Elapsed;
        await work;

        Assert.True(blocked < TimeSpan.FromSeconds(1), $"the calling thread was blocked for {blocked.TotalSeconds:0.0} s");
        Assert.Contains("b.mkv", prints.Cancelled);
    }

    // ---- stop ----

    [Fact]
    public async Task Stop_drops_a_check_that_only_waits_because_of_the_stopped_check_all()
    {
        var (prints, a, b) = Pair();
        prints.Audio["c.mkv"] = Part(7, 200);
        var c = Entry("c.mkv", 3, OtherDj, "Other");
        prints.Hold("b.mkv");
        prints.Hold("c.mkv");
        var cutter = new FakeCutter { Gate = new TaskCompletionSource() };
        await using var kit = await KitWith(prints, [a, b, c], cutter: cutter);
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("b.mkv") == 1);
        var cut = engine.CutSilenceAsync(b.Id);   // ends the read of B
        await Wait(() => prints.Count("c.mkv") == 1);   // the DJ of A and B is done, "check all" still runs

        engine.StopRepeatCheck();
        cutter.Gate.SetResult();
        await cut;
        await Idle(engine);

        Assert.Equal(1, prints.Count("b.mkv"));
        Assert.Null(Info(engine, b));
    }

    [Fact]
    public async Task Stop_in_the_middle_of_a_big_comparison_is_quick_and_says_nothing()
    {
        var (prints, entries) = BigDj();
        var pieces = 0;
        await using var kit = await KitWith(prints, entries, comparing: () => Interlocked.Increment(ref pieces));
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => Volatile.Read(ref pieces) > 4);
        Assert.True(engine.RepeatScan.Running);

        var watch = Stopwatch.StartNew();
        engine.StopRepeatCheck();
        await Idle(engine);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
        Assert.Empty(engine.Repeats);
        Assert.DoesNotContain(engine.Activity, x => x.Level == ActivityLevel.Warning);
    }

    [Fact]
    public async Task Closing_in_the_middle_of_a_big_comparison_is_quick_and_leaves_no_worker()
    {
        var (prints, entries) = BigDj();
        var pieces = 0;
        await using var kit = await KitWith(prints, entries, comparing: () => Interlocked.Increment(ref pieces));
        var engine = kit.Engine;
        engine.CheckRepeatsNow();
        await Wait(() => Volatile.Read(ref pieces) > 4);

        var watch = Stopwatch.StartNew();
        await engine.StopAsync(TimeSpan.FromSeconds(20));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
        Assert.False(engine.IsRepeatWorkerRunning);
    }

    [Fact]
    public async Task Random_actions_during_checks_leave_no_wrong_state()
    {
        for (var round = 0; round < 12; round++)
        {
            var random = new Random(round);
            var prints = new FakePrints();
            var shared = Part(1, 400);
            var entries = Enumerable.Range(0, 8).Select(i => Entry($"r{i}.mkv", 1 + i, i % 2 == 0 ? Dj : OtherDj, i % 2 == 0 ? "DJ" : "Other")).ToArray();
            for (var i = 0; i < 8; i++) prints.Audio[$"r{i}.mkv"] = Join(Flip(shared, 0.02, 60 + i), Part(70 + i, 200));
            var probe = new RepairProbe();
            await using var kit = await KitWith(prints, entries, postProcess: probe.Run, cutter: new FakeCutter());
            var engine = kit.Engine;
            var tasks = new List<Task>();
            for (var step = 0; step < 40; step++)
            {
                var entry = entries[random.Next(8)];
                switch (random.Next(7))
                {
                    case 0: engine.CheckRepeatsNow(); break;
                    case 1: engine.StopRepeatCheck(); break;
                    case 2: tasks.Add(Task.Run(() => engine.RepairRecordingAsync(entry.Id))); break;
                    case 3: tasks.Add(Task.Run(() => engine.CutSilenceAsync(entry.Id))); break;
                    case 4: if (random.Next(5) == 0) engine.RemoveRecording(entry.Id, deleteFile: false); break;
                    case 5: engine.SetRepeatKeep(entry.Id, random.Next(2) == 0); break;
                    case 6: engine.UpdateSettings(s => s with { CheckRepeats = random.Next(2) == 0 }); break;
                }
                await Task.Delay(random.Next(12));
            }
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
            await Idle(engine);
            Assert.DoesNotContain(engine.Repeats, r => r.State is RepeatState.Waiting or RepeatState.Checking);
            Assert.False(engine.RepeatScan.Running);
            await CheckAll(engine);
            foreach (var group in engine.Recordings.GroupBy(e => e.ChannelId))
            {
                var ordered = group.OrderBy(e => e.StartedUtc).ToArray();
                for (var i = 0; i < ordered.Length; i++)
                {
                    var info = Info(engine, ordered[i])!;
                    Assert.Equal(RepeatState.Checked, info.State);
                    if (i == 0) Assert.Equal(0, info.Percent);
                    else Assert.InRange(info.Percent, 60, 72);
                    Assert.All(info.Origins, o => Assert.Contains(ordered[..ordered.ToList().FindIndex(e => e.Id == info.RecordingId)], e => e.Id == o.RecordingId));
                }
            }
        }
    }

    // ---- numbers ----

    private static double SpanShare(RepeatInfo info, RepeatSpanKind kind) => info.Spans.Where(s => s.Kind == kind).Sum(s => s.End - s.Start);

    [Fact]
    public async Task Percent_seconds_and_spans_agree_with_a_calculation_by_hand()
    {
        var prints = new FakePrints();
        uint[] x = Part(1, 900), round = Part(2, 30), own = Part(3, 600), twice = Part(4, 700);
        var loop = Join([.. Enumerable.Range(0, 20).Select(i => Flip(round, 0.005, 50 + i))]);   // 600 s waiting loop
        prints.Audio["a.mkv"] = Join(x, Part(5, 300));
        prints.Audio["b.mkv"] = Join(loop, Flip(x, 0.02, 6), own, Flip(x, 0.02, 7), twice, Part(8, 100), Flip(twice, 0.02, 9));
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2);
        await using var kit = await KitWith(prints, [a, b]);
        await CheckAll(kit.Engine);
        var info = Info(kit.Engine, b)!;

        // 600 loop + 900 x + 600 own + 900 x + 700 + 100 + 700 = 4500; without the loop 3900; earlier 1800
        Assert.InRange(info.LoopSeconds, 570, 630);
        Assert.InRange(info.RepeatedSeconds, 1740, 1830);
        Assert.InRange(info.Percent, 100 * 1740 / 3930d, 100 * 1830 / 3870d);
        var duration = Seconds(prints.Audio["b.mkv"].Length);
        Assert.Equal(info.RepeatedSeconds, SpanShare(info, RepeatSpanKind.Earlier) * duration, 3);
        Assert.Equal(info.LoopSeconds, SpanShare(info, RepeatSpanKind.Loop) * duration, 3);
        Assert.Equal(info.Percent, 100 * SpanShare(info, RepeatSpanKind.Earlier) / (1 - SpanShare(info, RepeatSpanKind.Loop)), 3);
        Assert.InRange(SpanShare(info, RepeatSpanKind.Within) * duration, 650, 730);   // only "twice": the second x is Earlier
        var spans = info.Spans.OrderBy(s => s.Start).ToArray();
        for (var i = 1; i < spans.Length; i++) Assert.True(spans[i].Start >= spans[i - 1].End - 1e-9);
        Assert.Equal(info.Spans, spans);
        Assert.Equal(0, Info(kit.Engine, a)!.Percent);
    }

    [Fact]
    public async Task Of_two_recordings_with_the_same_start_exactly_one_is_the_original()
    {
        var prints = new FakePrints();
        var x = Part(1, 900);
        prints.Audio["s1.mkv"] = Flip(x, 0.02, 2);
        prints.Audio["s2.mkv"] = Flip(x, 0.02, 3);
        var s1 = Entry("s1.mkv", 1);
        var s2 = Entry("s2.mkv", 1);
        await using var kit = await KitWith(prints, [s1, s2]);
        var engine = kit.Engine;
        await CheckAll(engine);

        var first = new[] { s1, s2 }.ToDictionary(e => e.Id, e => Info(engine, e)!.Percent);
        var percents = first.Values.Order().ToArray();
        Assert.Equal(0, percents[0]);
        Assert.InRange(percents[1], 95, 100);

        await CheckAll(engine);
        Assert.All(first, p => Assert.Equal(p.Value, engine.Repeats.Single(r => r.RecordingId == p.Key).Percent));
    }
}
