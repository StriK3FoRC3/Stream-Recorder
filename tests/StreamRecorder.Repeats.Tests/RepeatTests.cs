using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

public class RepeatTests
{
    // Set id = day of the month. Every set is 1000 s long.
    private static SetInfo Set(int id, string dj = "DJ", double duration = 1000, SetStatus status = SetStatus.Ok) =>
        new(id, dj, $"{id}.mkv", $"{id}.mkv", new DateTime(2026, 12, id, 20, 0, 0), duration, status, null);

    // Set a is the earlier one. The ranges are on the timeline of set b.
    private static PairResult Pair(int a, int b, PairKind kind, params (double Start, double End)[] inB) =>
        new(a, b, true, Verdict.PartialOverlap, 0, 0, 0, 0, true, 0, [])
        {
            Kind = kind,
            ReverseSegments = inB.Select(r => new Segment(0, r.End - r.Start, r.Start, r.End, 0.05)).ToList(),
        };

    private static Dictionary<int, IReadOnlyList<Segment>> Self(int id, params (double Start, double End)[] ranges) =>
        new() { [id] = ranges.Select(r => new Segment(r.Start, r.End, 0, r.End - r.Start, 0.05)).ToList() };

    [Theory]
    [InlineData(1000, 750, RepeatLevel.Repeat)]
    [InlineData(1000, 749, RepeatLevel.MostlyRepeat)]
    [InlineData(1000, 400, RepeatLevel.MostlyRepeat)]
    [InlineData(1000, 399, RepeatLevel.PartlyRepeat)]
    [InlineData(1200, 180, RepeatLevel.PartlyRepeat)]
    [InlineData(1000, 179, RepeatLevel.New)] // 18 %, but under 3 minutes
    [InlineData(2000, 299, RepeatLevel.New)] // over 3 minutes, but under 15 %
    [InlineData(200, 160, RepeatLevel.New)] // 80 %, but under 3 minutes: every level needs that
    [InlineData(200, 180, RepeatLevel.Repeat)]
    public void Level_follows_the_share(double duration, double repeated, RepeatLevel expected)
    {
        SetRepeat r = RepeatAnalyzer.Analyze(
            [Set(1), Set(2, duration: duration)],
            [Pair(1, 2, PairKind.SameTracks, (0, repeated))],
            new Dictionary<int, IReadOnlyList<Segment>>())[2];

        Assert.Equal(expected, r.Level);
        Assert.Equal(repeated, r.RepeatedSeconds, 6);
        Assert.Equal(repeated / duration, r.Fraction, 6);
    }

    [Fact]
    public void Several_earlier_sets_are_counted_once_and_listed_strongest_first()
    {
        IReadOnlyDictionary<int, SetRepeat> result = RepeatAnalyzer.Analyze(
            [Set(1), Set(2), Set(3), Set(4)],
            [
                Pair(1, 4, PairKind.SameTracks, (0, 200), (150, 250)),
                Pair(2, 4, PairKind.SameRecording, (100, 500)),
                Pair(3, 4, PairKind.SameTracks), // matches only the other way round
            ],
            new Dictionary<int, IReadOnlyList<Segment>>());

        SetRepeat r = result[4];
        Assert.Equal(500, r.RepeatedSeconds, 6);
        Assert.Equal(500, r.FromEarlierSeconds, 6);
        Assert.Equal(0, r.WithinSetSeconds);
        Assert.Equal(RepeatLevel.MostlyRepeat, r.Level);
        Assert.Equal([new RepeatRange(0, 500, RangeKind.Earlier)], r.Ranges);
        Assert.Equal([new RepeatSource(2, 400, PairKind.SameRecording), new RepeatSource(1, 250, PairKind.SameTracks)], r.Sources);

        // The first set is never the later one of a pair.
        Assert.All(new[] { 1, 2, 3 }, id =>
        {
            Assert.Equal(RepeatLevel.New, result[id].Level);
            Assert.Empty(result[id].Ranges);
            Assert.Empty(result[id].Sources);
        });
    }

    [Fact]
    public void Within_set_repeats_count_and_do_not_overlap_earlier_ones()
    {
        SetRepeat r = RepeatAnalyzer.Analyze(
            [Set(1), Set(2)],
            [Pair(1, 2, PairKind.SameTracks, (100, 300), (600, 700))],
            Self(2, (0, 50), (250, 400), (550, 750)))[2];

        Assert.Equal(300, r.FromEarlierSeconds, 6);
        Assert.Equal(400, r.WithinSetSeconds, 6);
        Assert.Equal(550, r.RepeatedSeconds, 6);
        Assert.Equal(
            [
                new RepeatRange(0, 50, RangeKind.Within),
                new RepeatRange(100, 300, RangeKind.Earlier),
                new RepeatRange(300, 400, RangeKind.Within),
                new RepeatRange(550, 600, RangeKind.Within),
                new RepeatRange(600, 700, RangeKind.Earlier),
                new RepeatRange(700, 750, RangeKind.Within),
            ],
            r.Ranges);
        Assert.Equal(r.RepeatedSeconds, r.Ranges.Sum(x => x.End - x.Start), 6);
    }

    [Fact]
    public void First_set_is_new_unless_it_repeats_itself()
    {
        SetRepeat r = RepeatAnalyzer.Analyze([Set(1)], [], Self(1, (600, 1000)))[1];

        Assert.Equal(RepeatLevel.MostlyRepeat, r.Level);
        Assert.Equal(400, r.WithinSetSeconds, 6);
        Assert.Equal(0, r.FromEarlierSeconds);
        Assert.Empty(r.Sources);
    }

    [Fact]
    public void Other_djs_and_failed_files_do_not_count()
    {
        PairResult cross = Pair(1, 2, PairKind.SameRecording, (0, 900)) with { SameDj = false };

        IReadOnlyDictionary<int, SetRepeat> result = RepeatAnalyzer.Analyze(
            [Set(1), Set(2, "Other"), Set(3, status: SetStatus.Error)], [cross], new Dictionary<int, IReadOnlyList<Segment>>());

        Assert.Equal(RepeatLevel.New, result[2].Level);
        Assert.False(result.ContainsKey(3));
    }
}
