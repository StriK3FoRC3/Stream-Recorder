namespace StreamRecorder.Repeats;

/// <summary>Where the per set levels start.</summary>
public sealed record RepeatOptions
{
    public double RepeatFraction { get; init; } = 0.75;
    public double MostlyRepeatFraction { get; init; } = 0.40;
    public double PartlyRepeatFraction { get; init; } = 0.15;
    /// <summary>Every level other than New also needs this much repeated time.</summary>
    public double MinRepeatedSeconds { get; init; } = 180;
}

/// <summary>How much of each set was already played before. Works on the scan result only: no files.</summary>
public static class RepeatAnalyzer
{
    private readonly record struct Span(double Start, double End);

    // A first playing may stick out of the repeat that covers it by about one chunk.
    private const double FirstPlayedSlackSeconds = 15;

    /// <summary>
    /// One entry per set with status Ok, by set id. In every pair B is the later set, so the matches
    /// of a set with earlier sets are the B ranges of the pairs where it is B. Pairs with verdict None do
    /// not count. Loops are taken out of everything that is repeated, and out of the length of the set.
    /// </summary>
    public static IReadOnlyDictionary<int, SetRepeat> Analyze(
        IReadOnlyList<SetInfo> sets,
        IReadOnlyList<PairResult> pairs,
        IReadOnlyDictionary<int, IReadOnlyList<Segment>> selfRepeats,
        RepeatOptions? options = null,
        IReadOnlyDictionary<int, IReadOnlyList<Loop>>? loops = null)
    {
        options ??= new RepeatOptions();
        ILookup<int, PairResult> asLater = pairs.Where(p => p.SameDj && p.Verdict != Verdict.None).ToLookup(p => p.B);
        var result = new Dictionary<int, SetRepeat>();

        foreach (SetInfo set in sets.Where(s => s.Status == SetStatus.Ok))
        {
            IReadOnlyList<Loop> setLoops = loops?.GetValueOrDefault(set.Id) ?? [];
            List<Span> loop = Union(setLoops.Select(l => new Span(l.Start, l.End)));
            var earlier = new List<Span>();
            var sources = new List<RepeatSource>();
            foreach (PairResult pair in asLater[set.Id])
            {
                List<Span> ranges = Shared(pair, loop);
                if (ranges.Count == 0) continue;
                earlier.AddRange(ranges);
                sources.Add(new RepeatSource(pair.A, Total(ranges), pair.Kind));
            }
            earlier = Union(earlier);
            IReadOnlyList<Segment> self = selfRepeats.GetValueOrDefault(set.Id) ?? [];
            List<Span> within = Without(Union(self.Select(s => new Span(s.AStart, s.AEnd))), loop).ToList();

            double repeated = Total(Union(earlier.Concat(within)));
            double loopSeconds = Total(loop);
            double outsideLoops = set.DurationSeconds - loopSeconds;
            double fraction = outsideLoops > 0 ? Math.Min(1, repeated / outsideLoops) : 0;

            result[set.Id] = new SetRepeat(
                Level(fraction, repeated, options),
                repeated,
                fraction,
                Total(earlier),
                Total(within),
                earlier.Select(s => new RepeatRange(s.Start, s.End, RangeKind.Earlier))
                    .Concat(Without(within, earlier).Select(s => new RepeatRange(s.Start, s.End, RangeKind.Within)))
                    .Concat(loop.Select(s => new RepeatRange(s.Start, s.End, RangeKind.Loop)))
                    .OrderBy(r => r.Start)
                    .ToList(),
                sources.OrderByDescending(s => s.Seconds).ThenBy(s => s.SetId).ToList())
            {
                LoopSeconds = loopSeconds,
                SelfSegments = SelfSegments(self, loop),
                Loops = setLoops,
            };
        }
        return result;
    }

    // What FromEarlierSeconds would be with only these pairs. In every pair B is the set asked about.
    internal static Coverage Coverage(double durationSeconds, IEnumerable<PairResult> pairs, IReadOnlyList<Loop> loops)
    {
        List<Span> loop = Union(loops.Select(l => new Span(l.Start, l.End)));
        List<Span> earlier = Union(pairs.SelectMany(p => Shared(p, loop)));
        return new Coverage(
            Total(earlier),
            Math.Max(0, durationSeconds - Total(loop)),
            earlier.Select(s => new RepeatRange(s.Start, s.End, RangeKind.Earlier)).ToList());
    }

    // The parts of the later set that the earlier set of the pair also has, without loops.
    private static List<Span> Shared(PairResult pair, IReadOnlyList<Span> loop) =>
        Without(Union(pair.ReverseSegments.Select(s => new Span(s.BStart, s.BEnd))), loop).ToList();

    // The self repeats outside loops. A repeat of a repeat points to the first time, not to the second.
    private static List<SelfSegment> SelfSegments(IReadOnlyList<Segment> self, IReadOnlyList<Span> loop)
    {
        var result = new List<SelfSegment>();
        foreach (Segment s in self.OrderBy(s => s.AStart))
        {
            double speed = (s.BEnd - s.BStart) / (s.AEnd - s.AStart);
            foreach (Span part in Without([new Span(s.AStart, s.AEnd)], loop))
            {
                double first = s.BStart + (part.Start - s.AStart) * speed;
                double firstEnd = s.BStart + (part.End - s.AStart) * speed;
                SelfSegment? earlier = result.Find(e =>
                    first >= e.Start - FirstPlayedSlackSeconds && firstEnd <= e.End + FirstPlayedSlackSeconds);
                double shift = earlier is null ? 0 : earlier.FirstStart - earlier.Start;
                result.Add(new SelfSegment(part.Start, part.End, Math.Max(0, first + shift), firstEnd + shift));
            }
        }
        return result;
    }

    // With less than MinRepeatedSeconds outside loops a set is always New.
    private static RepeatLevel Level(double fraction, double seconds, RepeatOptions o)
    {
        if (seconds < o.MinRepeatedSeconds) return RepeatLevel.New;
        if (fraction >= o.RepeatFraction) return RepeatLevel.Repeat;
        if (fraction >= o.MostlyRepeatFraction) return RepeatLevel.MostlyRepeat;
        if (fraction >= o.PartlyRepeatFraction) return RepeatLevel.PartlyRepeat;
        return RepeatLevel.New;
    }

    // Sorted and without overlaps.
    private static List<Span> Union(IEnumerable<Span> spans)
    {
        var result = new List<Span>();
        foreach (Span next in spans.Where(s => s.End > s.Start).OrderBy(s => s.Start))
        {
            if (result.Count > 0 && next.Start <= result[^1].End)
                result[^1] = result[^1] with { End = Math.Max(result[^1].End, next.End) };
            else
                result.Add(next);
        }
        return result;
    }

    private static double Total(IEnumerable<Span> union) => union.Sum(s => s.End - s.Start);

    // The parts of "spans" that are not in "cut". Both are unions.
    private static IEnumerable<Span> Without(IEnumerable<Span> spans, IReadOnlyList<Span> cut)
    {
        foreach (Span span in spans)
        {
            double from = span.Start;
            foreach (Span c in cut)
            {
                if (c.End <= from || c.Start >= span.End) continue;
                if (c.Start > from) yield return new Span(from, c.Start);
                from = c.End;
            }
            if (from < span.End) yield return new Span(from, span.End);
        }
    }
}
