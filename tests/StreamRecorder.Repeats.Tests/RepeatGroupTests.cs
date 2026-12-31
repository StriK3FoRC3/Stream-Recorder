using System.Collections.Concurrent;
using System.Text.Json;
using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Repeats.Tests;

/// <summary>The analysis of one DJ, as the app uses it.</summary>
public class RepeatGroupTests
{
    private static GroupSet Set(string id, int day, params uint[][] parts) =>
        new(id, new DateTime(2026, 12, day, 20, 0, 0, DateTimeKind.Utc), new Fingerprint(Join(parts)));

    private static uint[] Part(int seed, double seconds) => Noise(seed, Items(seconds));

    private static Coverage All(GroupResult result, string id) => result.EarlierCoverage(id, _ => true, false);

    // Everything included must give the numbers of the set itself.
    private static void AssertMatchesRepeat(GroupResult result)
    {
        foreach (GroupSetResult set in result.Sets)
        {
            Coverage coverage = All(result, set.Id);
            Assert.Equal(set.Repeat.FromEarlierSeconds, coverage.Seconds);
            Assert.Equal(set.DurationSeconds - set.Repeat.LoopSeconds, coverage.BaseSeconds);
            Assert.Equal(coverage.Seconds, coverage.Ranges.Sum(r => r.End - r.Start), 6);
            // Fraction is all repeated time over the same base.
            double fraction = coverage.BaseSeconds > 0 ? Math.Min(1, set.Repeat.RepeatedSeconds / coverage.BaseSeconds) : 0;
            Assert.Equal(set.Repeat.Fraction, fraction);
        }
    }

    [Fact]
    public void The_earlier_set_is_the_one_that_started_first_not_the_first_in_the_list()
    {
        uint[] audio = Part(1, 900);

        GroupResult result = RepeatGroup.Analyze([Set("new", 2, Flip(audio, 0.03, 2)), Set("old", 1, audio)]);

        GroupPair pair = Assert.Single(result.Pairs);
        Assert.Equal(("old", "new"), (pair.EarlierId, pair.LaterId));
        Assert.Equal(Verdict.SameSet, pair.Verdict);
        Assert.Equal(PairKind.SameRecording, pair.Kind);
        Assert.NotEmpty(pair.Segments);
        Assert.Equal(["new", "old"], result.Sets.Select(s => s.Id));
        Assert.Equal(RepeatLevel.Repeat, result.Sets[0].Repeat.Level);
        Assert.Equal("old", Assert.Single(result.Sets[0].Repeat.Sources).SetId);
        Assert.Equal(RepeatLevel.New, result.Sets[1].Repeat.Level);
        Assert.Equal(0, All(result, "old").Seconds);
        Assert.Equal(1, result.PairsCompared);
        AssertMatchesRepeat(result);
    }

    [Fact]
    public void With_the_same_start_the_first_in_the_list_is_the_earlier_one()
    {
        uint[] audio = Part(1, 900);

        GroupResult result = RepeatGroup.Analyze([Set("b", 1, audio), Set("a", 1, audio)]);

        Assert.Equal("b", Assert.Single(result.Pairs).EarlierId);
    }

    [Fact]
    public void The_result_is_the_same_for_every_limit_of_threads()
    {
        uint[] one = Part(1, 900), two = Part(2, 600), round = Part(3, 30), twice = Part(4, 700);
        uint[] loop = Join([.. Enumerable.Range(0, 20).Select(i => Flip(round, 0.005, 50 + i))]);
        GroupSet[] sets =
        [
            Set("A", 1, one, Part(10, 300)),
            Set("B", 2, two, Part(11, 300)),
            Set("C", 3, Flip(one, 0.03, 5), Flip(two, 0.03, 6)),
            Set("D", 4, loop, Flip(one, 0.02, 7)),
            Set("E", 5, twice, Part(12, 100), Flip(twice, 0.02, 8)),
            Set("F", 6, Flip(two, 0.02, 9), Part(13, 600)),
            Set("G", 7, Part(14, 900)),
        ];
        static string Json(GroupResult r) => JsonSerializer.Serialize(new { r.Sets, r.Pairs, r.PairsCompared });

        string expected = Json(RepeatGroup.Analyze(sets));

        foreach (int limit in (int[])[1, 2, -1])
        {
            var threads = new ConcurrentDictionary<int, bool>();
            var options = new GroupOptions { MaxDegreeOfParallelism = limit, Working = () => threads[Environment.CurrentManagedThreadId] = true };
            Assert.Equal(expected, Json(RepeatGroup.Analyze(sets, options)));
            if (limit == 1) Assert.NotEmpty(threads);
        }
    }

    /// <summary>Counts what is queued on it and runs it on the pool.</summary>
    private sealed class CountingScheduler : TaskScheduler
    {
        public int Queued;

        protected override void QueueTask(Task task)
        {
            Interlocked.Increment(ref Queued);
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    [Fact]
    public void Every_parallel_part_runs_on_the_scheduler_that_is_given()
    {
        var scheduler = new CountingScheduler();
        var inside = new ConcurrentQueue<bool>();
        var options = new GroupOptions
        {
            MaxDegreeOfParallelism = 2, Scheduler = scheduler, Working = () => inside.Enqueue(TaskScheduler.Current == scheduler),
        };

        RepeatGroup.Analyze([Set("A", 1, Part(1, 300)), Set("B", 2, Part(2, 300)), Set("C", 3, Part(3, 300))], options);

        Assert.Equal(6, inside.Count);   // 3 pairs and 3 sets
        Assert.All(inside, Assert.True);
        Assert.True(scheduler.Queued > 0);
    }

    [Fact]
    public void A_source_left_out_lowers_the_value()
    {
        uint[] one = Part(1, 600), two = Part(2, 600);
        GroupResult result = RepeatGroup.Analyze(
        [
            Set("A", 1, one, Part(10, 600)),
            Set("B", 2, two, Part(11, 600)),
            Set("C", 3, Flip(one, 0.03, 3), Flip(two, 0.03, 4)),
        ]);

        Coverage all = All(result, "C");
        Coverage withoutA = result.EarlierCoverage("C", id => id != "A", false);
        Coverage nothing = result.EarlierCoverage("C", _ => false, false);

        Assert.InRange(all.Seconds, 1100, 1200);
        Assert.InRange(withoutA.Seconds, 500, 620);
        Assert.All(withoutA.Ranges, r => Assert.True(r.Start > 550, $"range {r.Start:0}-{r.End:0} is from A"));
        Assert.Equal(0, nothing.Seconds);
        Assert.Empty(nothing.Ranges);
        Assert.Equal(all.BaseSeconds, nothing.BaseSeconds);
        AssertMatchesRepeat(result);
    }

    [Fact]
    public void A_repeat_of_a_repeat_is_covered_by_both_and_counted_once()
    {
        uint[] a = Part(1, 900), extra = Part(2, 600);
        uint[] b = Join(Flip(a, 0.02, 3), extra);
        GroupResult result = RepeatGroup.Analyze([Set("A", 1, a), Set("B", 2, b), Set("C", 3, Flip(b, 0.02, 4))]);

        double all = All(result, "C").Seconds;
        double fromA = result.EarlierCoverage("C", id => id == "A", false).Seconds;
        double fromB = result.EarlierCoverage("C", id => id == "B", false).Seconds;

        Assert.InRange(fromA, 850, 920);
        Assert.InRange(fromB, 1450, 1500);
        Assert.InRange(all, fromB, 1500); // not the sum of both
        Assert.InRange(All(result, "B").Seconds, 850, 920);
        AssertMatchesRepeat(result);
    }

    [Fact]
    public void Same_recording_only_drops_the_same_tracks()
    {
        uint[] replay = Part(1, 900), tracks = Part(2, 300);
        GroupResult result = RepeatGroup.Analyze(
        [
            Set("recording", 1, replay),
            Set("tracks", 2, tracks, Part(3, 900)),
            Set("new", 3, Flip(replay, 0.03, 4), Flip(tracks, 0.03, 5)),
        ]);
        Assert.Equal(PairKind.SameRecording, result.Pairs.Single(p => p.EarlierId == "recording").Kind);
        Assert.Equal(PairKind.SameTracks, result.Pairs.Single(p => p.EarlierId == "tracks").Kind);

        double both = result.EarlierCoverage("new", _ => true, false).Seconds;
        double recordingOnly = result.EarlierCoverage("new", _ => true, true).Seconds;

        Assert.InRange(both, 1150, 1200);
        Assert.InRange(recordingOnly, 850, 920);
        Assert.Equal(0, result.EarlierCoverage("new", id => id == "tracks", true).Seconds);
    }

    [Fact]
    public void Loops_and_repeats_inside_the_set_are_not_counted()
    {
        uint[] block = Part(1, 7);
        uint[] loop = Join(Enumerable.Range(0, 58).Select(i => Flip(block, 0.005, 20 + i)).ToArray()); // about 400 s
        uint[] audio = Part(2, 900);
        GroupResult result = RepeatGroup.Analyze(
        [
            Set("A", 1, loop, audio),
            // The audio of A, and then once more.
            Set("B", 2, loop, Flip(audio, 0.02, 3), Flip(audio, 0.02, 4)),
        ]);

        GroupSetResult b = result.Sets[1];
        Coverage coverage = All(result, "B");

        Assert.NotEmpty(b.Repeat.Loops);
        Assert.NotEmpty(b.Repeat.SelfSegments);
        Assert.InRange(b.Repeat.LoopSeconds, 370, 420);
        Assert.InRange(coverage.BaseSeconds, 1780, 1830);
        Assert.All(coverage.Ranges, r => Assert.True(r.Start >= 370, $"range {r.Start:0}-{r.End:0} is in the loop"));
        Assert.Equal(0, All(result, "A").Seconds);
        AssertMatchesRepeat(result);
    }

    [Fact]
    public void Bad_input_is_refused()
    {
        uint[] audio = Part(1, 300);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Assert.Throws<ArgumentException>(() => RepeatGroup.Analyze([Set("A", 1, audio), Set("A", 2, audio)]));
        Assert.Throws<ArgumentException>(() => All(RepeatGroup.Analyze([Set("A", 1, audio)]), "B"));
        Assert.ThrowsAny<OperationCanceledException>(
            () => RepeatGroup.Analyze([Set("A", 1, audio), Set("B", 2, audio)], cancellationToken: cancel.Token));
        Assert.Empty(RepeatGroup.Analyze([]).Sets);
    }
}
