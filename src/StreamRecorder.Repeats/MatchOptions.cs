namespace StreamRecorder.Repeats;

/// <summary>Every number the matcher uses. Change them here (or with "with { }"), nowhere else.</summary>
public sealed record MatchOptions
{
    // Voting
    /// <summary>Index buckets with more positions than this do not vote (silence, held tones).</summary>
    public int MaxBucket { get; init; } = 32;
    /// <summary>Items per chunk, about 11.9 s.</summary>
    public int ChunkItems { get; init; } = 96;
    public int ChunkHop { get; init; } = 48;
    /// <summary>A chunk with fewer distinct values than this share of its items is "flat" and never matched.</summary>
    public double MinDistinctRatio { get; init; } = 0.15;
    /// <summary>Votes of this many neighbour offsets on each side are added up.</summary>
    public int VoteSmoothRadius { get; init; } = 1;
    /// <summary>Offsets per chunk that are picked from the votes and then verified.</summary>
    public int TopOffsets { get; init; } = 12;
    public int MinVotes { get; init; } = 5;

    // Verification
    public int VerifyRadius { get; init; } = 2;
    /// <summary>Share of a chunk that must lie inside the other recording.</summary>
    public double MinInsideRatio { get; init; } = 0.75;
    public double MaxChunkBer { get; init; } = 0.30;
    /// <summary>
    /// A second, third, ... offset of a chunk must be this good. Beats repeat, so near chance offsets are
    /// common, and many of them chain up to matches that are not there.
    /// </summary>
    public double MaxExtraOffsetBer { get; init; } = 0.20;
    /// <summary>Audio can be in the other recording more than once: verified offsets kept per chunk, best first.</summary>
    public int MaxOffsetsPerChunk { get; init; } = 8;
    /// <summary>Hard limit per chunk when matches are extended, so looping audio cannot explode.</summary>
    public int MaxOffsetsAfterExtend { get; init; } = 16;
    /// <summary>Offset search range when a match is extended to a neighbour chunk.</summary>
    public int ExtendRadius { get; init; } = 3;

    // Segments
    public int MaxGapChunks { get; init; } = 2;
    /// <summary>Allowed offset change in items per chunk step.</summary>
    public int MaxOffsetJump { get; init; } = 4;
    public double MinSegmentSeconds { get; init; } = 25;
    // A segment also needs a low mean bit error rate. The limit goes from the short to the long value.
    // The numbers come from segments checked without fingerprints (out/verify.md).
    public double ShortSegmentSeconds { get; init; } = 30;
    public double ShortSegmentMaxBer { get; init; } = 0.23;
    public double LongSegmentBerSeconds { get; init; } = 40;
    public double LongSegmentMaxBer { get; init; } = 0.30;
    // Two DJs rarely share audio, so a short match between their sets is mostly chance. See ForCrossDj.
    public double CrossDjShortSegmentSeconds { get; init; } = 45;
    public double CrossDjShortSegmentMaxBer { get; init; } = 0.14;
    public double CrossDjLongSegmentBerSeconds { get; init; } = 60;
    public double CrossDjLongSegmentMaxBer { get; init; } = 0.25;
    /// <summary>Only segments at least this long decide "same order".</summary>
    public double SameOrderMinSegmentSeconds { get; init; } = 60;

    // Verdict
    public double SameSetFraction { get; init; } = 0.75;
    public double ContainedFraction { get; init; } = 0.75;
    public double LargeOverlapFraction { get; init; } = 0.40;
    public double PartialOverlapFraction { get; init; } = 0.15;
    public double PartialOverlapSeconds { get; init; } = 600;
    public double MinReportSeconds { get; init; } = 120;
    /// <summary>PartialOverlap and stronger also need this much shared time on one side.</summary>
    public double MinOverlapSeconds { get; init; } = 180;

    // Pair kind
    /// <summary>"SameRecording" needs this share of the matched time in long segments without speed difference.</summary>
    public double SameRecordingFraction { get; init; } = 0.60;
    public double LongSegmentSeconds { get; init; } = 480;
    /// <summary>A long segment counts when its two lengths differ by less than this.</summary>
    public double DriftToleranceSeconds { get; init; } = 0.5;

    // Self repeats
    /// <summary>A repeat inside one set must be at least this much later than the first time.</summary>
    public double MinSelfLagSeconds { get; init; } = 600;

    // Loops: the same audio round and round, with a lag below MinSelfLagSeconds
    public double MinLoopLagSeconds { get; init; } = 2;
    public double LoopMaxBer { get; init; } = 0.05;
    public double LoopMinSeconds { get; init; } = 150;
    /// <summary>A loop holds at least this many rounds. Audio played twice back to back is not one.</summary>
    public int LoopMinRounds { get; init; } = 3;

    /// <summary>Collect chunk bit error rates, to tune the thresholds.</summary>
    public bool CollectDiagnostics { get; init; }

    /// <summary>The options for two sets of different DJs: the segment limit uses the CrossDj numbers.</summary>
    public MatchOptions ForCrossDj() => this with
    {
        ShortSegmentSeconds = CrossDjShortSegmentSeconds,
        ShortSegmentMaxBer = CrossDjShortSegmentMaxBer,
        LongSegmentBerSeconds = CrossDjLongSegmentBerSeconds,
        LongSegmentMaxBer = CrossDjLongSegmentMaxBer,
    };

    /// <summary>Highest mean bit error rate of a segment of this length.</summary>
    public double MaxSegmentBer(double seconds)
    {
        double share = Math.Clamp((seconds - ShortSegmentSeconds) / (LongSegmentBerSeconds - ShortSegmentSeconds), 0, 1);
        return ShortSegmentMaxBer + share * (LongSegmentMaxBer - ShortSegmentMaxBer);
    }
}
