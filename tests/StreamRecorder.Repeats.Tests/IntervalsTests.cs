using StreamRecorder.Repeats.Cli.Eval;

namespace StreamRecorder.Repeats.Tests;

public class IntervalsTests
{
    [Fact]
    public void Union_merges_overlapping_and_touching_and_drops_empty()
    {
        List<Interval> union = Intervals.Union([new(50, 60), new(0, 10), new(5, 20), new(20, 25), new(30, 30)]);

        Assert.Equal([new Interval(0, 25), new Interval(50, 60)], union);
        Assert.Equal(35, Intervals.Total(union));
    }

    [Fact]
    public void Overlap_counts_shared_time_once()
    {
        Interval[] a = [new(0, 100), new(50, 120)];
        Interval[] b = [new(90, 110), new(100, 200)];

        Assert.Equal(30, Intervals.Overlap(a, b), 9);
    }

    [Fact]
    public void Recall_and_spill_with_gaps()
    {
        Interval[] expected = [new(600, 780), new(785, 1020)];
        Interval[] found = [new(590, 700), new(690, 900)];

        // Found inside expected: 600-780 and 785-900.
        Assert.Equal(295.0 / 415.0, Intervals.Recall(found, expected), 9);
        // Outside: 590-600 and 780-785.
        Assert.Equal(15, Intervals.Spill(found, expected), 9);
    }

    [Fact]
    public void Nothing_found_or_nothing_expected()
    {
        Interval[] some = [new(0, 10)];

        Assert.Equal(0, Intervals.Recall([], some));
        Assert.Equal(0, Intervals.Spill([], some));
        Assert.Equal(0, Intervals.Recall(some, []));
        Assert.Equal(10, Intervals.Spill(some, []));
    }

    [Fact]
    public void Percentile_uses_the_nearest_rank()
    {
        double[] values = [4, 1, 3, 2];

        Assert.Equal(1, Intervals.Percentile(values, 0));
        Assert.Equal(2, Intervals.Percentile(values, 0.5));
        Assert.Equal(4, Intervals.Percentile(values, 0.9));
        Assert.Null(Intervals.Percentile([], 0.5));
    }
}
