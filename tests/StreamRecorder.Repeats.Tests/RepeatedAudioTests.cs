using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Audio that occurs more than once: copies, loops and what counts as a repeat.</summary>
public class RepeatedAudioTests
{
    private static void NoOverlap(IReadOnlyList<Segment> segments)
    {
        for (int i = 1; i < segments.Count; i++)
            Assert.True(segments[i].AStart >= segments[i - 1].AEnd - 1e-9, $"segment {i} overlaps the one before");
    }

    // "count" noisy copies of the block, with other audio after each.
    private static uint[] Copies(uint[] block, int count, int seed) => Join(Enumerable.Range(0, count)
        .Select(i => Join(Flip(block, 0.03, seed + i), Noise(seed + 100 + i, 500)))
        .ToArray());

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void A_block_the_other_recording_holds_several_times_is_found_whole(int copies)
    {
        uint[] a = Noise(1, 4000);
        PairMatch m = Compare(a, Copies(a, copies, 20));

        Assert.True(m.FractionA >= 0.98, $"A {m.FractionA:0.00}");
        Assert.True(m.SharedSecondsB >= 0.98 * Seconds(copies * 4000), $"B {m.SharedSecondsB:0} s");
        Assert.Single(m.Segments); // one copy is enough for A
        Assert.Equal(copies, m.ReverseSegments.Count);
        NoOverlap(m.Segments);
    }

    [Fact]
    public void A_block_held_twice_and_once_is_found_both_ways()
    {
        uint[] block = Noise(1, 4000);
        PairMatch m = Compare(Copies(block, 2, 20), block);

        Assert.True(m.SharedSecondsA >= 0.98 * Seconds(8000), $"A {m.SharedSecondsA:0} s");
        Assert.True(m.FractionB >= 0.98, $"B {m.FractionB:0.00}");
        NoOverlap(m.Segments);
    }

    [Fact]
    public void A_block_both_hold_twice_is_found_both_ways()
    {
        uint[] block = Noise(1, 4000);
        PairMatch m = Compare(Copies(block, 2, 20), Copies(block, 2, 40));

        Assert.True(m.SharedSecondsA >= 0.98 * Seconds(8000), $"A {m.SharedSecondsA:0} s");
        Assert.True(m.SharedSecondsB >= 0.98 * Seconds(8000), $"B {m.SharedSecondsB:0} s");
        NoOverlap(m.Segments);
    }

    [Fact]
    public void A_second_offset_must_be_better_than_a_first_one()
    {
        uint[] a = Noise(1, 4000);
        // The first half as a good copy, then the whole block as a weak one (bit error rate about 0.23).
        uint[] b = Join(Flip(a[..2000], 0.03, 2), Noise(3, 500), Flip(a, 0.23, 4));

        Assert.Equal(2, Compare(a, b).Segments.Count); // the weak copy only counts where it is the only one
        Assert.Single(Compare(a, b, new MatchOptions { MaxExtraOffsetBer = 0.30 }).Segments);
    }

    [Fact]
    public void The_same_input_gives_the_same_result_also_in_parallel()
    {
        uint[] block = Noise(1, 3000);
        var a = new Fingerprint(Copies(block, 3, 20));
        var b = new Fingerprint(Copies(block, 2, 40));
        PairMatch first = SetMatcher.Compare(a, b);

        var again = new PairMatch[8];
        Parallel.For(0, again.Length, i => again[i] = SetMatcher.Compare(a, b));

        Assert.All(again.Append(SetMatcher.Compare(a, b)), m =>
        {
            Assert.Equal(first.Segments, m.Segments);
            Assert.Equal(first.ReverseSegments, m.ReverseSegments);
            Assert.Equal(first.SharedSecondsA, m.SharedSecondsA);
        });
    }

    [Theory]
    [InlineData(10, 0.20)]
    [InlineData(30, 0.20)]
    [InlineData(105, 0.25)]
    [InlineData(180, 0.30)]
    [InlineData(900, 0.30)]
    public void Segment_limit_goes_from_the_short_to_the_long_value(double seconds, double expected)
    {
        var options = new MatchOptions
        {
            ShortSegmentMaxBer = 0.20, LongSegmentBerSeconds = 180, LongSegmentMaxBer = 0.30,
        };

        Assert.Equal(expected, options.MaxSegmentBer(seconds), 9);
    }

    [Fact]
    public void A_noisy_segment_needs_a_limit_that_allows_it()
    {
        uint[] a = Noise(1, Items(300));
        uint[] shortPiece = a[..Items(40)];
        uint[] b = Flip(a, 0.18, 2); // bit error rate about 0.18
        uint[] c = Flip(shortPiece, 0.18, 3);
        var strictShort = new MatchOptions
        {
            ShortSegmentMaxBer = 0.10, LongSegmentBerSeconds = 180, LongSegmentMaxBer = 0.25,
        };

        Assert.NotEmpty(Compare(a, b, strictShort).Segments); // long: the limit is 0.25
        Assert.Empty(Compare(shortPiece, c, strictShort).Segments); // short: the limit is about 0.11
        Assert.NotEmpty(Compare(shortPiece, c).Segments);
        Assert.Empty(Compare(a, b, new MatchOptions { LongSegmentMaxBer = 0.10 }).Segments);
    }

    [Fact]
    public void A_short_noisy_match_needs_the_same_dj()
    {
        uint[] a = Noise(1, Items(40));
        uint[] b = Flip(a, 0.18, 2); // bit error rate about 0.18
        var options = new MatchOptions();

        Assert.NotEmpty(Compare(a, b, options).Segments);
        Assert.Empty(Compare(a, b, options.ForCrossDj()).Segments);
        // A long match is kept between DJs too.
        uint[] c = Noise(3, Items(300));
        Assert.NotEmpty(Compare(c, Flip(c, 0.18, 4), options.ForCrossDj()).Segments);
    }

    [Theory]
    [InlineData(30, 0.23, 0.14)]
    [InlineData(45, 0.30, 0.14)]
    [InlineData(600, 0.30, 0.25)]
    public void Default_segment_limits(double seconds, double sameDj, double crossDj)
    {
        Assert.Equal(sameDj, new MatchOptions().MaxSegmentBer(seconds), 9);
        Assert.Equal(crossDj, new MatchOptions().ForCrossDj().MaxSegmentBer(seconds), 9);
    }

    // A 40 s block, 20 times, each time with a little decoding noise.
    private static uint[] Looped()
    {
        uint[] block = Noise(1, Items(40));
        return Join(Enumerable.Range(0, 20).Select(i => Flip(block, 0.005, 10 + i)).ToArray());
    }

    [Fact]
    public void A_loop_is_found_from_the_first_round_on()
    {
        uint[] loop = Looped();
        uint[] x = Join(loop, Noise(2, Items(1200)));

        Loop found = Assert.Single(SetMatcher.FindLoops(new Fingerprint(x)));

        Assert.Equal(0, found.Start, 6);
        Assert.InRange(found.End, Seconds(loop.Length) - 12, Seconds(loop.Length) + 12);
        Assert.InRange(found.LagSeconds, 39, 41);
    }

    [Fact]
    public void Ordinary_audio_and_one_replayed_stretch_are_not_loops()
    {
        Assert.Empty(SetMatcher.FindLoops(new Fingerprint(Noise(1, Items(1800)))));

        uint[] block = Noise(1, Items(200));
        uint[] x = Join(block, Noise(2, Items(200)), block, Noise(3, Items(200)));
        Assert.Empty(SetMatcher.FindLoops(new Fingerprint(x))); // 200 s again after 400 s
        Assert.Empty(SetMatcher.FindLoops(new Fingerprint([])));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(39)]
    public void A_loop_of_any_round_and_length_is_found_from_start_to_end(double period)
    {
        uint[] block = Noise(1, Items(period));
        foreach (int length in (int[])[300, 900, 3600])
        {
            int rounds = Items(length) / block.Length + 1;
            uint[] x = Join(Enumerable.Range(0, rounds).Select(i => Flip(block, 0.005, 10 + i)).ToArray())[..Items(length)];

            Loop found = Assert.Single(SetMatcher.FindLoops(new Fingerprint(x)));

            Assert.InRange(found.Start, 0, Seconds(96));
            Assert.InRange(found.End, Seconds(x.Length) - Seconds(96), Seconds(x.Length));
        }
    }

    [Fact]
    public void A_block_played_twice_back_to_back_is_no_loop()
    {
        uint[] block = Noise(1, Items(200));
        uint[] x = Join(block, Flip(block, 0.005, 2), Noise(3, Items(600)));

        Assert.Empty(SetMatcher.FindLoops(new Fingerprint(x)));
    }

    [Fact]
    public void A_loop_after_ten_minutes_is_found_with_its_start()
    {
        uint[] before = Noise(1, Items(600)), block = Noise(2, Items(10));
        uint[] loop = Join(Enumerable.Range(0, 60).Select(i => Flip(block, 0.005, 10 + i)).ToArray());
        uint[] x = Join(before, loop, Noise(3, Items(600)));

        Loop found = Assert.Single(SetMatcher.FindLoops(new Fingerprint(x)));

        Assert.InRange(found.Start, Seconds(before.Length) - Seconds(96), Seconds(before.Length) + Seconds(96));
        Assert.InRange(found.End, Seconds(before.Length + loop.Length) - Seconds(96),
            Seconds(before.Length + loop.Length) + Seconds(96));
    }

    // Set 2 is the later one. Everything runs through the real searches.
    private static SetRepeat Score(uint[] earlier, uint[] later)
    {
        PairMatch m = Compare(earlier, later);
        var pair = new PairResult(1, 2, true, m.Verdict, m.SharedSecondsA, m.SharedSecondsB, m.FractionA, m.FractionB,
            m.SameOrder, m.MeanBitError, m.Segments) { ReverseSegments = m.ReverseSegments };
        SetInfo Set(int id, int items) =>
            new(id, "DJ", "x", "x", new DateTime(2026, 12, id), Seconds(items), SetStatus.Ok, null);
        var print = new Fingerprint(later);

        return RepeatAnalyzer.Analyze(
            [Set(1, earlier.Length), Set(2, later.Length)], [pair],
            new Dictionary<int, IReadOnlyList<Segment>> { [2] = SetMatcher.FindSelfRepeats(print) },
            loops: new Dictionary<int, IReadOnlyList<Loop>> { [2] = SetMatcher.FindLoops(print) })[2];
    }

    [Fact]
    public void A_set_of_half_loop_and_half_new_audio_is_new()
    {
        uint[] loop = Looped();
        SetRepeat r = Score(Noise(5, loop.Length), Join(loop, Noise(6, loop.Length)));

        Assert.Equal(RepeatLevel.New, r.Level);
        Assert.InRange(r.LoopSeconds, Seconds(loop.Length) - 12, Seconds(loop.Length) + 12);
        Assert.True(r.RepeatedSeconds < 15, $"repeated {r.RepeatedSeconds:0} s");
    }

    [Fact]
    public void A_set_of_half_loop_and_half_replay_is_a_repeat()
    {
        uint[] loop = Looped();
        uint[] old = Noise(5, loop.Length);
        SetRepeat r = Score(old, Join(loop, Flip(old, 0.03, 7)));

        Assert.Equal(RepeatLevel.Repeat, r.Level);
        Assert.True(r.Fraction >= 0.95, $"{r.Fraction:0.00}");
        Assert.Equal(RangeKind.Loop, r.Ranges[0].Kind);
    }

    [Fact]
    public void Loops_are_taken_out_and_pairs_without_a_verdict_do_not_count()
    {
        SetInfo Set(int id) => new(id, "DJ", "x", "x", new DateTime(2026, 12, id), 1000, SetStatus.Ok, null);
        PairResult Pair(int a, Verdict verdict, double start, double end) =>
            new(a, 3, true, verdict, 0, 0, 0, 0, true, 0, [])
            {
                ReverseSegments = [new Segment(0, end - start, start, end, 0.05)],
            };

        SetRepeat r = RepeatAnalyzer.Analyze(
            [Set(1), Set(2), Set(3)],
            [Pair(1, Verdict.PartialOverlap, 200, 600), Pair(2, Verdict.None, 700, 1000)],
            new Dictionary<int, IReadOnlyList<Segment>> { [3] = [new Segment(900, 1000, 100, 200, 0.05)] },
            loops: new Dictionary<int, IReadOnlyList<Loop>> { [3] = [new Loop(0, 300, 40)] })[3];

        Assert.Equal(300, r.LoopSeconds, 6);
        Assert.Equal(300, r.FromEarlierSeconds, 6);
        Assert.Equal(100, r.WithinSetSeconds, 6);
        Assert.Equal(400.0 / 700, r.Fraction, 6);
        Assert.Equal(RepeatLevel.MostlyRepeat, r.Level);
        Assert.Equal([new RepeatSource(1, 300, PairKind.SameTracks)], r.Sources);
        Assert.Equal(
            [
                new RepeatRange(0, 300, RangeKind.Loop),
                new RepeatRange(300, 600, RangeKind.Earlier),
                new RepeatRange(900, 1000, RangeKind.Within),
            ],
            r.Ranges);
    }

    [Fact]
    public void Self_segments_point_to_the_first_playing_and_are_in_the_report()
    {
        var set = new SetInfo(1, "DJ", "x", "x", new DateTime(2026, 12, 1), 3000, SetStatus.Ok, null);
        SetRepeat r = RepeatAnalyzer.Analyze(
            [set], [],
            new Dictionary<int, IReadOnlyList<Segment>>
            {
                // 100..400 played again at 1000, and that one again at 2000.
                [1] = [new Segment(2000, 2300, 1000, 1300, 0.02), new Segment(1000, 1300, 100, 400, 0.02)],
            },
            loops: new Dictionary<int, IReadOnlyList<Loop>> { [1] = [new Loop(2500, 2700, 40)] })[1];

        Assert.Equal([new SelfSegment(1000, 1300, 100, 400), new SelfSegment(2000, 2300, 100, 400)], r.SelfSegments);

        string json = JsonReport.Serialize(
            new ScanReport(DateTime.UtcNow, "x", new MatchOptions(), [set with { Repeat = r }], [], []));
        foreach (string part in (string[])
                 ["\"loopSeconds\": 200", "\"kind\": \"loop\"", "\"selfSegments\"", "\"firstStart\": 100",
                  "\"firstEnd\": 400", "\"loops\"", "\"lagSeconds\": 40"])
            Assert.Contains(part, json);
        Assert.Equal(json, JsonReport.Serialize(JsonReport.Deserialize(json)));
    }
}
