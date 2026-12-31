namespace StreamRecorder.Repeats;

/// <summary>Ordered from weakest to strongest.</summary>
public enum Verdict { None, SharedTracks, PartialOverlap, LargeOverlap, Contained, SameSet }

public enum SetStatus { Ok, Skipped, Error }

/// <summary>SameRecording: a replayed recording. SameTracks: the same tracks mixed again, maybe at another speed.</summary>
public enum PairKind { SameTracks, SameRecording }

/// <summary>How much of a set was played before. Ordered from weakest to strongest.</summary>
public enum RepeatLevel { New, PartlyRepeat, MostlyRepeat, Repeat }

/// <summary>Earlier: played in an earlier set. Within: played earlier in the same set. Loop: a waiting loop.</summary>
public enum RangeKind { Earlier, Within, Loop }

/// <summary>A stretch of A that is also in B. Times are seconds from the start of each recording.</summary>
public sealed record Segment(double AStart, double AEnd, double BStart, double BEnd, double BitError)
{
    /// <summary>How much longer the stretch is in B than in A. Positive: B plays it slower.</summary>
    public double SpeedPercent => AEnd > AStart ? ((BEnd - BStart) / (AEnd - AStart) - 1) * 100 : 0;
}

/// <summary>A repeated stretch of one set. Ranges never overlap; "loop" wins over "earlier", that over "within".</summary>
public sealed record RepeatRange(double Start, double End, RangeKind Kind);

/// <summary>An earlier set and how many seconds of this set it covers.</summary>
public sealed record RepeatSource(int SetId, double Seconds, PairKind Kind);

/// <summary>A stretch that runs the same audio round and round. LagSeconds is the length of one round or a few.</summary>
public sealed record Loop(double Start, double End, double LagSeconds);

/// <summary>A repeat inside one set, and where that audio was first played.</summary>
public sealed record SelfSegment(double Start, double End, double FirstStart, double FirstEnd);

/// <summary>
/// How much of one set was played before. RepeatedSeconds counts time that is both "from earlier" and
/// "within set" once. Loops count for neither, and Fraction is a share of the time outside loops.
/// Sources are ordered, strongest first.
/// </summary>
public sealed record SetRepeat(
    RepeatLevel Level,
    double RepeatedSeconds,
    double Fraction,
    double FromEarlierSeconds,
    double WithinSetSeconds,
    IReadOnlyList<RepeatRange> Ranges,
    IReadOnlyList<RepeatSource> Sources)
{
    public double LoopSeconds { get; init; }
    public IReadOnlyList<SelfSegment> SelfSegments { get; init; } = [];
    public IReadOnlyList<Loop> Loops { get; init; } = [];
}

/// <summary>Chunk bit error rates of one search direction.</summary>
public sealed record DirectionDiagnostics(IReadOnlyList<double> AcceptedBer, IReadOnlyList<double> RejectedBer);

public sealed record MatchDiagnostics(DirectionDiagnostics AToB, DirectionDiagnostics BToA);

public sealed record PairMatch(
    Verdict Verdict,
    double SharedSecondsA,
    double SharedSecondsB,
    double FractionA,
    double FractionB,
    bool SameOrder,
    double MeanBitError,
    IReadOnlyList<Segment> Segments,
    IReadOnlyList<Segment> ReverseSegments,
    PairKind Kind,
    MatchDiagnostics? Diagnostics = null);

public sealed record SetInfo(
    int Id,
    string Dj,
    string File,
    string Path,
    DateTime Started,
    double DurationSeconds,
    SetStatus Status,
    string? Error)
{
    /// <summary>Null when the set was not checked (skipped, failed).</summary>
    public SetRepeat? Repeat { get; init; }

    /// <summary>The set was checked, but not all of it.</summary>
    public string? Warning { get; init; }
}

/// <summary>A and B are set ids. A is the earlier set.</summary>
public sealed record PairResult(
    int A,
    int B,
    bool SameDj,
    Verdict Verdict,
    double SharedSecondsA,
    double SharedSecondsB,
    double FractionA,
    double FractionB,
    bool SameOrder,
    double MeanBitError,
    IReadOnlyList<Segment> Segments)
{
    public PairKind Kind { get; init; }

    /// <summary>Where the parts of B are in A. Same orientation as Segments: AStart/AEnd are in A.</summary>
    public IReadOnlyList<Segment> ReverseSegments { get; init; } = [];
}

/// <summary>Sets of one DJ that are (nearly) the same recording (joined by SameSet pairs).</summary>
public sealed record DjGroup(string Dj, IReadOnlyList<int> SetIds);
