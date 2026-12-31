using System.Collections.Concurrent;

namespace StreamRecorder.Repeats;

/// <summary>One recording of the group. The id is the caller's own and comes back in the result.</summary>
public sealed record GroupSet(string Id, DateTime StartUtc, Fingerprint Fingerprint);

public sealed record GroupOptions
{
    public MatchOptions Match { get; init; } = new();
    public RepeatOptions Repeat { get; init; } = new();

    /// <summary>The most threads the comparison uses at once. -1: no limit of its own. The result is the same for every limit.</summary>
    public int MaxDegreeOfParallelism { get; init; } = -1;

    /// <summary>Where the parallel parts run. Null: the .NET thread pool.</summary>
    public TaskScheduler? Scheduler { get; init; }

    /// <summary>Tests only: called on the thread that is about to compare a pair or to search a set.</summary>
    internal Action? Working { get; init; }

    internal ParallelOptions Parallelism(CancellationToken cancellationToken)
    {
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism, CancellationToken = cancellationToken };
        if (Scheduler != null) parallel.TaskScheduler = Scheduler;
        return parallel;
    }
}

/// <summary>An earlier set and how many seconds of this set it covers.</summary>
public sealed record GroupSource(string SetId, double Seconds, PairKind Kind);

/// <summary>Like <see cref="SetRepeat"/>, with the caller's ids in the sources.</summary>
public sealed record GroupRepeat(
    RepeatLevel Level,
    double RepeatedSeconds,
    double Fraction,
    double FromEarlierSeconds,
    double WithinSetSeconds,
    double LoopSeconds,
    IReadOnlyList<RepeatRange> Ranges,
    IReadOnlyList<GroupSource> Sources,
    IReadOnlyList<SelfSegment> SelfSegments,
    IReadOnlyList<Loop> Loops);

public sealed record GroupSetResult(string Id, double DurationSeconds, GroupRepeat Repeat);

/// <summary>
/// Two sets that share audio. In the segments AStart/AEnd are in the earlier set and BStart/BEnd in the later one.
/// Segments is where the parts of the earlier set are in the later one, ReverseSegments the other way round.
/// </summary>
public sealed record GroupPair(
    string EarlierId,
    string LaterId,
    Verdict Verdict,
    PairKind Kind,
    IReadOnlyList<Segment> Segments,
    IReadOnlyList<Segment> ReverseSegments);

/// <summary>
/// The part of one set that is also in earlier sets. BaseSeconds is its length without loops. The ranges are on
/// the timeline of that set.
/// </summary>
public sealed record Coverage(double Seconds, double BaseSeconds, IReadOnlyList<RepeatRange> Ranges);

public sealed class GroupResult
{
    private readonly Dictionary<string, int> _numbers;

    internal GroupResult(
        IReadOnlyList<GroupSet> sets,
        IReadOnlyList<PairResult> pairs,
        IReadOnlyDictionary<int, SetRepeat> repeats,
        int pairsCompared)
    {
        ScanPairs = pairs;
        ScanRepeats = repeats;
        PairsCompared = pairsCompared;
        _numbers = Enumerable.Range(0, sets.Count).ToDictionary(i => sets[i].Id, i => i + 1, StringComparer.Ordinal);

        string Id(int number) => sets[number - 1].Id;
        Sets = sets.Select((set, i) =>
        {
            SetRepeat r = repeats[i + 1];
            return new GroupSetResult(set.Id, set.Fingerprint.DurationSeconds, new GroupRepeat(
                r.Level,
                r.RepeatedSeconds,
                r.Fraction,
                r.FromEarlierSeconds,
                r.WithinSetSeconds,
                r.LoopSeconds,
                r.Ranges,
                r.Sources.Select(s => new GroupSource(Id(s.SetId), s.Seconds, s.Kind)).ToList(),
                r.SelfSegments,
                r.Loops));
        }).ToList();
        Pairs = pairs
            .Select(p => new GroupPair(Id(p.A), Id(p.B), p.Verdict, p.Kind, p.Segments, p.ReverseSegments))
            .ToList();
    }

    /// <summary>One per set, in the order they were given.</summary>
    public IReadOnlyList<GroupSetResult> Sets { get; }

    /// <summary>Every pair with a verdict other than None.</summary>
    public IReadOnlyList<GroupPair> Pairs { get; }

    public int PairsCompared { get; }

    // For the folder scan. A set's number here is its place in the given list, from 1.
    internal IReadOnlyList<PairResult> ScanPairs { get; }
    internal IReadOnlyDictionary<int, SetRepeat> ScanRepeats { get; }

    /// <summary>
    /// The part of a set that is also in the earlier sets that "includeSource" accepts, by the rules of
    /// FromEarlierSeconds. Repeats inside the set itself are never part of it.
    /// </summary>
    /// <param name="sameRecordingOnly">Count only replayed recordings, not the same tracks mixed again.</param>
    public Coverage EarlierCoverage(string laterId, Func<string, bool> includeSource, bool sameRecordingOnly)
    {
        ArgumentNullException.ThrowIfNull(includeSource);
        if (!_numbers.TryGetValue(laterId, out int later))
            throw new ArgumentException($"No set with this id: {laterId}", nameof(laterId));

        GroupSetResult set = Sets[later - 1];
        IEnumerable<PairResult> pairs = ScanPairs.Where(p =>
            p.B == later
            && (!sameRecordingOnly || p.Kind == PairKind.SameRecording)
            && includeSource(Sets[p.A - 1].Id));
        return RepeatAnalyzer.Coverage(set.DurationSeconds, pairs, set.Repeat.Loops);
    }
}

/// <summary>Compares the recordings of one DJ with each other. No files: the fingerprints are given.</summary>
public static class RepeatGroup
{
    /// <summary>
    /// The earlier of two sets is the one with the smaller start. With the same start it is the one that comes
    /// first in the list. Takes a while: call it off the UI thread.
    /// </summary>
    public static GroupResult Analyze(
        IReadOnlyList<GroupSet> sets, GroupOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sets);
        options ??= new GroupOptions();
        if (sets.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != sets.Count)
            throw new ArgumentException("Every set needs its own id.", nameof(sets));

        SetInfo[] infos = sets
            .Select((s, i) => new SetInfo(i + 1, "", "", "", s.StartUtc, s.Fingerprint.DurationSeconds, SetStatus.Ok, null))
            .ToArray();
        var todo = new List<(int A, int B)>();
        for (int i = 0; i < sets.Count; i++)
        {
            for (int j = i + 1; j < sets.Count; j++)
                todo.Add(sets[j].StartUtc < sets[i].StartUtc ? (j + 1, i + 1) : (i + 1, j + 1)); // A is the earlier set
        }

        List<PairResult> pairs = ComparePairs(todo, n => sets[n - 1].Fingerprint, sameDj: true, options.Match, cancellationToken, options);
        var (self, loops) = SearchEachSet(sets, options, cancellationToken);
        IReadOnlyDictionary<int, SetRepeat> repeats = RepeatAnalyzer.Analyze(infos, pairs, self, options.Repeat, loops);
        return new GroupResult(sets.ToArray(), pairs, repeats, todo.Count);
    }

    // The pairs with a verdict, ordered by A and B. "print" gives the fingerprint of a number in "todo".
    internal static List<PairResult> ComparePairs(
        List<(int A, int B)> todo,
        Func<int, Fingerprint> print,
        bool sameDj,
        MatchOptions options,
        CancellationToken cancellationToken,
        GroupOptions? limits = null)
    {
        limits ??= new GroupOptions();
        var found = new ConcurrentBag<PairResult>();
        Parallel.ForEach(
            Partitioner.Create(todo, loadBalance: true),
            limits.Parallelism(cancellationToken),
            pair =>
            {
                limits.Working?.Invoke();
                PairMatch m = SetMatcher.Compare(print(pair.A), print(pair.B), options, cancellationToken);
                if (m.Verdict == Verdict.None) return;
                found.Add(new PairResult(
                    pair.A, pair.B, sameDj, m.Verdict,
                    m.SharedSecondsA, m.SharedSecondsB, m.FractionA, m.FractionB, m.SameOrder, m.MeanBitError, m.Segments)
                {
                    Kind = m.Kind,
                    ReverseSegments = m.ReverseSegments,
                });
            });
        return found.OrderBy(p => p.A).ThenBy(p => p.B).ToList();
    }

    // Self repeats and loops of every set.
    private static (Dictionary<int, IReadOnlyList<Segment>>, Dictionary<int, IReadOnlyList<Loop>>) SearchEachSet(
        IReadOnlyList<GroupSet> sets, GroupOptions options, CancellationToken cancellationToken)
    {
        var self = new ConcurrentDictionary<int, IReadOnlyList<Segment>>();
        var loops = new ConcurrentDictionary<int, IReadOnlyList<Loop>>();
        Parallel.ForEach(
            Partitioner.Create(Enumerable.Range(0, sets.Count).ToList(), loadBalance: true),
            options.Parallelism(cancellationToken),
            i =>
            {
                options.Working?.Invoke();
                self[i + 1] = SetMatcher.FindSelfRepeats(sets[i].Fingerprint, options.Match, cancellationToken);
                loops[i + 1] = SetMatcher.FindLoops(sets[i].Fingerprint, options.Match, cancellationToken);
            });
        return (new Dictionary<int, IReadOnlyList<Segment>>(self), new Dictionary<int, IReadOnlyList<Loop>>(loops));
    }
}
