namespace StreamRecorder.Repeats.Cli.Eval;

/// <summary>A stretch of time in seconds.</summary>
public readonly record struct Interval(double Start, double End)
{
    public double Length => Math.Max(0, End - Start);
}

/// <summary>Pure maths for the accuracy check.</summary>
public static class Intervals
{
    /// <summary>Sorted and without overlaps. Empty intervals are dropped.</summary>
    public static List<Interval> Union(IEnumerable<Interval> intervals)
    {
        var result = new List<Interval>();
        foreach (Interval next in intervals.Where(i => i.Length > 0).OrderBy(i => i.Start))
        {
            if (result.Count > 0 && next.Start <= result[^1].End)
                result[^1] = result[^1] with { End = Math.Max(result[^1].End, next.End) };
            else
                result.Add(next);
        }
        return result;
    }

    public static double Total(IEnumerable<Interval> intervals) => Union(intervals).Sum(i => i.Length);

    /// <summary>Seconds that are in both.</summary>
    public static double Overlap(IReadOnlyCollection<Interval> a, IReadOnlyCollection<Interval> b) =>
        Math.Max(0, Total(a) + Total(b) - Total(a.Concat(b)));

    /// <summary>Share of the expected time that was found. 0 when nothing was expected.</summary>
    public static double Recall(IReadOnlyCollection<Interval> found, IReadOnlyCollection<Interval> expected)
    {
        double total = Total(expected);
        return total > 0 ? Overlap(found, expected) / total : 0;
    }

    /// <summary>Found seconds outside the expected time.</summary>
    public static double Spill(IReadOnlyCollection<Interval> found, IReadOnlyCollection<Interval> expected) =>
        Math.Max(0, Total(found) - Overlap(found, expected));

    /// <summary>Nearest rank percentile (fraction 0 .. 1). Null when there are no values.</summary>
    public static double? Percentile(IEnumerable<double> values, double fraction)
    {
        double[] sorted = values.Order().ToArray();
        if (sorted.Length == 0) return null;
        int rank = (int)Math.Ceiling(fraction * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }
}
