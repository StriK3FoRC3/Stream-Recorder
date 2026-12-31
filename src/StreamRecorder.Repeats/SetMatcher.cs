using System.Buffers;
using System.Numerics;

namespace StreamRecorder.Repeats;

/// <summary>Finds the audio that two recordings have in common.</summary>
public static class SetMatcher
{
    public static PairMatch Compare(Fingerprint a, Fingerprint b, MatchOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new MatchOptions();
        Direction ab = Find(a, b, options, cancellationToken);
        Direction ba = Find(b, a, options, cancellationToken);

        // Stored the same way round as ab: AStart/AEnd are in a.
        Segment[] reverse = ba.Segments.Select(s => new Segment(s.BStart, s.BEnd, s.AStart, s.AEnd, s.BitError)).ToArray();

        double fractionA = a.Length == 0 ? 0 : ab.SharedSeconds / a.DurationSeconds;
        double fractionB = b.Length == 0 ? 0 : ba.SharedSeconds / b.DurationSeconds;
        Verdict verdict = Judge(fractionA, fractionB, ab.SharedSeconds, ba.SharedSeconds, options);

        return new PairMatch(
            verdict,
            ab.SharedSeconds,
            ba.SharedSeconds,
            fractionA,
            fractionB,
            IsSameOrder(ab.Segments, options),
            MeanBitError(ab.Segments.Count > 0 ? ab.Segments : ba.Segments),
            ab.Segments,
            reverse,
            Classify(ab.Segments, options),
            options.CollectDiagnostics ? new MatchDiagnostics(ab.Diagnostics!, ba.Diagnostics!) : null);
    }

    /// <summary>
    /// Where was audio of x already played earlier in x? AStart/AEnd is the range, BStart/BEnd is the earlier place.
    /// </summary>
    public static IReadOnlyList<Segment> FindSelfRepeats(
        Fingerprint x, MatchOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new MatchOptions();
        int lag = (int)Math.Ceiling(options.MinSelfLagSeconds * Fingerprint.ItemsPerSecond);
        return Find(x, x, options, cancellationToken, maxOffset: -Math.Max(1, lag)).Segments;
    }

    /// <summary>
    /// Where does x run the same audio round and round (a waiting screen)? Every chunk is compared with x at every
    /// short lag, so neither the length of a round nor that of the loop matters. Ranges never overlap and are sorted.
    /// </summary>
    public static IReadOnlyList<Loop> FindLoops(
        Fingerprint x, MatchOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new MatchOptions();
        ReadOnlySpan<uint> items = x.Items;
        int size = options.ChunkItems;
        int count = items.Length < size ? 0 : (items.Length - size + options.ChunkHop - 1) / options.ChunkHop + 1;
        int nearest = Math.Max(1, (int)Math.Ceiling(options.MinLoopLagSeconds * Fingerprint.ItemsPerSecond));
        // Later partners are self repeats.
        int farthest = (int)Math.Ceiling(options.MinSelfLagSeconds * Fingerprint.ItemsPerSecond) - 1;

        var chains = new List<LoopChain>();
        var open = new List<LoopChain>();
        var scratch = new uint[size];
        for (int c = 0; c < count; c++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = Math.Min(c * options.ChunkHop, items.Length - size); // the last chunk ends with x
            if (IsFlat(items.Slice(start, size), scratch, options)) continue;
            int lag = SmallestLag(items, start, nearest, Math.Min(farthest, start), options);
            if (lag == 0) continue;

            open.RemoveAll(o => c - o.LastChunk - 1 > options.MaxGapChunks);
            LoopChain? chain = open.Find(o => SameRound(lag, o.Lag));
            if (chain is null)
            {
                chain = new LoopChain { Start = start, Lag = lag };
                chains.Add(chain);
                open.Add(chain);
            }
            (chain.Lag, chain.LastChunk, chain.End) = (Math.Min(chain.Lag, lag), c, start + size);
        }

        var merged = new List<(int Start, int End, int Lag)>();
        foreach ((int start, int end, int lag) in chains
                     // The first round has no earlier partner.
                     .Select(c => (Start: LoopStart(x.Items, c.Start - c.Lag, c.Lag, options), c.End, c.Lag))
                     .Where(r => Seconds(r.End - r.Start) >= options.LoopMinSeconds
                                 && r.End - r.Start >= options.LoopMinRounds * r.Lag)
                     .Order())
        {
            if (merged.Count > 0 && start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end), Math.Min(merged[^1].Lag, lag));
            else
                merged.Add((start, end, lag));
        }
        return merged.Select(r => new Loop(Seconds(r.Start), Seconds(r.End), Seconds(r.Lag))).ToList();
    }

    /// <summary>Chunks that repeat with the same round. Positions and lag are in items.</summary>
    private sealed class LoopChain
    {
        public int Start;
        public int End;
        public int Lag; // the smallest of its chunks: one round
        public int LastChunk;
    }

    // The smallest lag with almost the same audio that far before the chunk, or 0. A lag is dropped as soon as
    // too many bits differ, which for other audio is after a few items.
    private static int SmallestLag(ReadOnlySpan<uint> items, int start, int nearest, int farthest, MatchOptions o)
    {
        ReadOnlySpan<uint> chunk = items.Slice(start, o.ChunkItems);
        int allowed = (int)(o.LoopMaxBer * 32 * chunk.Length);
        for (int lag = nearest; lag <= farthest; lag++)
        {
            ReadOnlySpan<uint> earlier = items.Slice(start - lag, chunk.Length);
            int bits = 0;
            for (int i = 0; i < chunk.Length && bits <= allowed; i++)
                bits += BitOperations.PopCount(chunk[i] ^ earlier[i]);
            if (bits <= allowed) return lag;
        }
        return 0;
    }

    // Chunks start only every ChunkHop items and need a whole partner, so a loop can begin a bit earlier:
    // goes back as long as the next few items still come again after a round or a few.
    private static int LoopStart(ReadOnlySpan<uint> items, int start, int lag, MatchOptions o)
    {
        while (start > 0 && ComesAgain(items, start - 1, lag, o)) start--;
        return start;
    }

    // A round is not a whole number of items: one item more or less counts too.
    private static bool ComesAgain(ReadOnlySpan<uint> items, int from, int lag, MatchOptions o)
    {
        const int window = 8;
        int allowed = (int)(o.LoopMaxBer * 32 * window);
        for (int rounds = 1; rounds <= o.LoopMinRounds; rounds++)
        {
            for (int later = from + rounds * lag - 1; later <= from + rounds * lag + 1; later++)
            {
                if (later + window > items.Length) return false;
                int bits = 0;
                for (int i = 0; i < window; i++)
                    bits += BitOperations.PopCount(items[from + i] ^ items[later + i]);
                if (bits <= allowed) return true;
            }
        }
        return false;
    }

    // The same lag (within 1 item), or one is a whole number of the other: several rounds.
    private static bool SameRound(int a, int b)
    {
        int small = Math.Min(a, b), big = Math.Max(a, b);
        int rounds = (int)Math.Round((double)big / small);
        // A round is not a whole number of items, so the error grows with the rounds. It stays small
        // against one round, or every lag would fit.
        double slack = Math.Clamp(rounds / 2.0, 1, Math.Max(1, small / 12.0));
        return Math.Abs(big - rounds * small) <= slack;
    }

    /// <summary>The first rule that fits wins.</summary>
    internal static Verdict Judge(double fractionA, double fractionB, double sharedA, double sharedB, MatchOptions o)
    {
        double low = Math.Min(fractionA, fractionB), high = Math.Max(fractionA, fractionB);
        double shared = Math.Max(sharedA, sharedB);
        if (shared >= o.MinOverlapSeconds) // a short set reaches a high share with very little audio
        {
            if (low >= o.SameSetFraction) return Verdict.SameSet;
            if (high >= o.ContainedFraction) return Verdict.Contained;
            if (high >= o.LargeOverlapFraction) return Verdict.LargeOverlap;
            if (high >= o.PartialOverlapFraction || Math.Min(sharedA, sharedB) >= o.PartialOverlapSeconds) return Verdict.PartialOverlap;
        }
        if (shared >= o.MinReportSeconds) return Verdict.SharedTracks;
        return Verdict.None;
    }

    // Long matches with equal length on both sides only come from a replayed recording.
    private static PairKind Classify(IReadOnlyList<Segment> segments, MatchOptions o)
    {
        double total = segments.Sum(s => s.AEnd - s.AStart);
        double steady = segments
            .Where(s => s.AEnd - s.AStart >= o.LongSegmentSeconds
                        && Math.Abs((s.BEnd - s.BStart) - (s.AEnd - s.AStart)) < o.DriftToleranceSeconds)
            .Sum(s => s.AEnd - s.AStart);
        return total > 0 && steady >= o.SameRecordingFraction * total ? PairKind.SameRecording : PairKind.SameTracks;
    }

    private sealed record Direction(IReadOnlyList<Segment> Segments, double SharedSeconds, DirectionDiagnostics? Diagnostics);

    /// <summary>A verified place of a chunk. Offset: position in y minus position in x.</summary>
    private readonly record struct Hit(int Offset, double Ber);

    /// <summary>One chunk and one of its offsets, as part of a chain.</summary>
    private readonly record struct Link(int Chunk, int Offset, double Ber);

    /// <summary>A stretch of x (in items) that follows one chain.</summary>
    private readonly record struct Piece(int Start, int End, int FirstOffset, int LastOffset, double Ber);

    private struct Chunk
    {
        public int Start;
        public bool Flat;
        public List<Hit>? Hits; // null: not matched
        public double RejectedBer; // NaN when no candidate failed
    }

    // For every chunk of x: where, if anywhere, does the same audio occur in y?
    // Only offsets up to maxOffset are allowed.
    private static Direction Find(
        Fingerprint x, Fingerprint y, MatchOptions o, CancellationToken cancellationToken, int? maxOffset = null)
    {
        Chunk[] chunks = MatchChunks(x, y, o, cancellationToken, maxOffset ?? y.Length); // no offset is larger than that
        List<List<Link>> chains = BuildChains(chunks, o);
        List<Segment> segments = SelectSegments(chains, chunks, y.Length, o, out double sharedSeconds);
        return new Direction(segments, sharedSeconds, o.CollectDiagnostics ? Diagnose(chunks) : null);
    }

    private static Chunk[] MatchChunks(
        Fingerprint x, Fingerprint y, MatchOptions o, CancellationToken cancellationToken, int maxOffset)
    {
        int size = o.ChunkItems;
        int count = x.Length < size || y.Length == 0 ? 0 : (x.Length - size + o.ChunkHop - 1) / o.ChunkHop + 1;
        var chunks = new Chunk[count];

        if (count > 0)
        {
            MatchByVotes(x, y, chunks, maxOffset, o, cancellationToken);
            Extend(x.Items, y.Items, chunks, maxOffset, o);
        }
        return chunks;
    }

    private static void MatchByVotes(
        Fingerprint x, Fingerprint y, Chunk[] chunks, int maxOffset, MatchOptions o,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<uint> xs = x.Items, ys = y.Items;
        FingerprintIndex index = y.Index;
        int size = o.ChunkItems, radius = o.VoteSmoothRadius;
        var verified = new List<Hit>(o.TopOffsets);

        // Votes are counted per offset relative to the chunk start: -(size - 1) .. y.Length - 1.
        int shift = size + radius;
        int slots = ys.Length + size + 2 * radius + 1;
        int[] votes = ArrayPool<int>.Shared.Rent(slots);
        int[] touched = ArrayPool<int>.Shared.Rent(slots);
        uint[] sorted = ArrayPool<uint>.Shared.Rent(size);
        int[] peaks = ArrayPool<int>.Shared.Rent(slots);
        int[] peakVotes = ArrayPool<int>.Shared.Rent(slots);
        Span<int> best = stackalloc int[o.TopOffsets];
        votes.AsSpan(0, slots).Clear();

        try
        {
            for (int c = 0; c < chunks.Length; c++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ref Chunk chunk = ref chunks[c];
                chunk.Start = Math.Min(c * o.ChunkHop, xs.Length - size); // the last chunk ends with x
                chunk.RejectedBer = double.NaN;
                ReadOnlySpan<uint> part = xs.Slice(chunk.Start, size);
                chunk.Flat = IsFlat(part, sorted.AsSpan(0, size), o);
                if (chunk.Flat) continue;

                int touchedCount = 0;
                for (int i = 0; i < size; i++)
                {
                    for (int band = 0; band < FingerprintIndex.BandCount; band++)
                    {
                        ReadOnlySpan<int> positions = index.Positions(band, FingerprintIndex.Key(part[i], band));
                        int last = chunk.Start + i + maxOffset; // latest position that may vote
                        if (positions.Length > o.MaxBucket) continue;
                        foreach (int j in positions)
                        {
                            if (j > last) break; // positions are ascending
                            int slot = j - i + shift;
                            if (votes[slot]++ == 0) touched[touchedCount++] = slot;
                        }
                    }
                }

                int candidates = 0;
                for (int t = 0; t < touchedCount; t++)
                {
                    int slot = touched[t], sum = 0;
                    for (int s = slot - radius; s <= slot + radius; s++)
                        sum += votes[s];
                    if (sum < o.MinVotes) continue;
                    (peaks[candidates], peakVotes[candidates]) = (slot, sum);
                    candidates++;
                }
                int found = PickPeaks(peaks.AsSpan(0, candidates), peakVotes.AsSpan(0, candidates), radius + 1, best);

                for (int t = 0; t < touchedCount; t++)
                    votes[touched[t]] = 0;

                double bestBer = double.PositiveInfinity;
                verified.Clear();
                for (int k = 0; k < found; k++)
                {
                    int center = best[k] - shift - chunk.Start;
                    (int offset, double ber) = BestOffset(part, ys, chunk.Start, center, o.VerifyRadius, maxOffset, o);
                    bestBer = Math.Min(bestBer, ber);
                    if (ber <= o.MaxChunkBer) verified.Add(new Hit(offset, ber));
                }

                if (verified.Count > 0)
                    chunk.Hits = DistinctPeaks(verified, o);
                else if (double.IsFinite(bestBer))
                    chunk.RejectedBer = bestBer;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(votes);
            ArrayPool<int>.Shared.Return(touched);
            ArrayPool<uint>.Shared.Return(sorted);
            ArrayPool<int>.Shared.Return(peaks);
            ArrayPool<int>.Shared.Return(peakVotes);
        }
    }

    // The verified offsets of one chunk, best first. An offset close to a better one is the same peak.
    private static List<Hit> DistinctPeaks(List<Hit> verified, MatchOptions o)
    {
        verified.Sort(static (a, b) => a.Ber != b.Ber ? a.Ber.CompareTo(b.Ber) : a.Offset.CompareTo(b.Offset));
        var hits = new List<Hit>();
        foreach (Hit hit in verified)
        {
            if (hits.Count == o.MaxOffsetsPerChunk) break;
            if (hits.Count > 0 && hit.Ber > o.MaxExtraOffsetBer) break;
            if (!Holds(hits, hit.Offset, o.ExtendRadius)) hits.Add(hit);
        }
        return hits;
    }

    private static bool Holds(List<Hit> hits, int offset, int distance)
    {
        foreach (Hit hit in hits)
            if (Math.Abs(hit.Offset - offset) <= distance) return true;
        return false;
    }

    // The strongest offsets first (ties: the smaller offset). An offset close to a picked one is the same peak.
    internal static int PickPeaks(ReadOnlySpan<int> offsets, ReadOnlySpan<int> votes, int distance, Span<int> best)
    {
        int found = 0;
        while (found < best.Length)
        {
            int pick = -1;
            for (int i = 0; i < offsets.Length; i++)
            {
                if (pick >= 0 && (votes[i] < votes[pick] || (votes[i] == votes[pick] && offsets[i] > offsets[pick]))) continue;
                bool near = false;
                for (int k = 0; k < found && !near; k++)
                    near = Math.Abs(offsets[i] - best[k]) <= distance;
                if (!near) pick = i;
            }
            if (pick < 0) break;
            best[found++] = offsets[pick];
        }
        return found;
    }

    // Grows every match into the neighbour chunks that do not have it yet. Follows slow drift and fills holes
    // with too few votes. The cap per chunk keeps looping material from exploding.
    private static void Extend(ReadOnlySpan<uint> xs, ReadOnlySpan<uint> ys, Chunk[] chunks, int maxOffset, MatchOptions o)
    {
        var queue = new Queue<(int Chunk, int Offset)>();
        for (int c = 0; c < chunks.Length; c++)
            foreach (Hit hit in chunks[c].Hits ?? [])
                queue.Enqueue((c, hit.Offset));

        while (queue.TryDequeue(out (int Chunk, int Offset) from))
        {
            for (int n = from.Chunk - 1; n <= from.Chunk + 1; n += 2)
            {
                if (n < 0 || n >= chunks.Length || chunks[n].Flat) continue;
                ref Chunk next = ref chunks[n];
                if (next.Hits is { } held
                    && (held.Count >= o.MaxOffsetsAfterExtend || Holds(held, from.Offset, o.ExtendRadius))) continue;
                (int offset, double ber) = BestOffset(
                    xs.Slice(next.Start, o.ChunkItems), ys, next.Start, from.Offset, o.ExtendRadius, maxOffset, o);
                if (ber > (next.Hits is null ? o.MaxChunkBer : o.MaxExtraOffsetBer)) continue;
                (next.Hits ??= []).Add(new Hit(offset, ber));
                queue.Enqueue((n, offset));
            }
        }
    }

    private static bool IsFlat(ReadOnlySpan<uint> chunk, Span<uint> scratch, MatchOptions o)
    {
        chunk.CopyTo(scratch);
        scratch.Sort();
        int distinct = 1;
        for (int i = 1; i < scratch.Length; i++)
            if (scratch[i] != scratch[i - 1]) distinct++;
        return distinct < o.MinDistinctRatio * o.ChunkItems;
    }

    // Lowest bit error rate at the offsets center - radius .. center + radius, but never above maxOffset.
    private static (int Offset, double Ber) BestOffset(
        ReadOnlySpan<uint> chunk, ReadOnlySpan<uint> y, int chunkStart, int center, int radius, int maxOffset, MatchOptions o)
    {
        int bestOffset = center;
        double bestBer = double.PositiveInfinity;
        for (int offset = center - radius; offset <= Math.Min(center + radius, maxOffset); offset++)
        {
            int position = chunkStart + offset;
            int from = Math.Max(0, -position), to = Math.Min(chunk.Length, y.Length - position);
            int inside = to - from;
            if (inside <= 0 || inside < o.MinInsideRatio * chunk.Length) continue;

            int bits = 0;
            for (int i = from; i < to; i++)
                bits += BitOperations.PopCount(chunk[i] ^ y[position + i]);
            double ber = bits / (32.0 * inside);
            if (ber < bestBer) (bestOffset, bestBer) = (offset, ber);
        }
        return (bestOffset, bestBer);
    }

    // Walks the chunks in order with several chains open at once. Each offset of a chunk joins the open chain
    // whose last offset is nearest, or starts a new chain. A chain takes one offset per chunk.
    private static List<List<Link>> BuildChains(Chunk[] chunks, MatchOptions o)
    {
        var chains = new List<List<Link>>();
        var open = new List<int>(); // indexes into chains
        var joins = new List<(int Jump, int Gap, double Ber, int Offset, int Chain, int Hit)>();
        var used = new List<bool>();

        for (int c = 0; c < chunks.Length; c++)
        {
            if (chunks[c].Hits is not { } hits) continue;
            open.RemoveAll(i => c - chains[i][^1].Chunk - 1 > o.MaxGapChunks);

            joins.Clear();
            used.Clear();
            for (int h = 0; h < hits.Count; h++)
            {
                used.Add(false);
                foreach (int i in open)
                {
                    Link last = chains[i][^1];
                    int gap = c - last.Chunk - 1;
                    int jump = Math.Abs(hits[h].Offset - last.Offset);
                    if (jump <= o.MaxOffsetJump * (1 + gap))
                        joins.Add((jump, gap, hits[h].Ber, hits[h].Offset, i, h));
                }
            }

            joins.Sort(); // a fixed order, so the same input gives the same chains
            foreach ((int _, int _, double ber, int offset, int i, int h) in joins)
            {
                if (used[h] || chains[i][^1].Chunk == c) continue;
                chains[i].Add(new Link(c, offset, ber));
                used[h] = true;
            }

            for (int h = 0; h < hits.Count; h++)
            {
                if (used[h]) continue;
                open.Add(chains.Count);
                chains.Add([new Link(c, hits[h].Offset, hits[h].Ber)]);
            }
        }
        return chains;
    }

    // The part of a chain between the items "from" and "to". Null when it is too short,
    // or too noisy for its length.
    private static Piece? ToPiece(List<Link> links, Chunk[] chunks, int from, int to, int yLength, MatchOptions o)
    {
        Link first = links[0], last = links[^1];
        // A chunk may hang over an edge of y. That part is not shared: cut it on both sides,
        // so both lengths stay true (speed, pair kind).
        int start = Math.Max(Math.Max(chunks[first.Chunk].Start, from), -first.Offset);
        int end = Math.Min(Math.Min(chunks[last.Chunk].Start + o.ChunkItems, to), yLength - last.Offset);
        double seconds = Seconds(end - start);
        if (seconds < o.MinSegmentSeconds) return null;

        double ber = links.Average(l => l.Ber);
        return ber <= o.MaxSegmentBer(seconds) + 1e-9 // rounding of the mean
            ? new Piece(start, end, first.Offset, last.Offset, ber)
            : null;
    }

    // Longest chain first. A later chain only keeps what is not covered yet, so segments do not overlap in x.
    // Also returns the length of the union of the x ranges.
    private static List<Segment> SelectSegments(
        List<List<Link>> chains, Chunk[] chunks, int yLength, MatchOptions o, out double sharedSeconds)
    {
        var candidates = chains
            .Select(links => (Links: links, Whole: ToPiece(links, chunks, 0, int.MaxValue, yLength, o)))
            .Where(c => c.Whole is not null)
            .Select(c => (c.Links, Whole: c.Whole!.Value))
            .OrderByDescending(c => c.Whole.End - c.Whole.Start)
            .ThenBy(c => c.Whole.Ber)
            .ThenBy(c => c.Whole.Start)
            .ThenBy(c => c.Whole.FirstOffset);

        var pieces = new List<Piece>(); // sorted by start, without overlaps
        foreach ((List<Link> links, Piece whole) in candidates)
        {
            foreach ((int from, int to) in Free(pieces, whole.Start, whole.End))
            {
                // The chunks that are at least half outside what is covered already.
                List<Link> part = links
                    .Where(l => Math.Min(chunks[l.Chunk].Start + o.ChunkItems, to) - Math.Max(chunks[l.Chunk].Start, from)
                                >= o.ChunkItems / 2)
                    .ToList();
                if (part.Count == 0 || ToPiece(part, chunks, from, to, yLength, o) is not { } piece) continue;
                int at = pieces.FindIndex(p => p.Start > piece.Start);
                pieces.Insert(at < 0 ? pieces.Count : at, piece);
            }
        }

        sharedSeconds = Seconds(pieces.Sum(p => p.End - p.Start));
        return pieces
            .Select(p => new Segment(
                Seconds(p.Start),
                Seconds(p.End),
                Seconds(p.Start + p.FirstOffset),
                Seconds(p.End + p.LastOffset),
                p.Ber))
            .ToList();
    }

    // The gaps between the pieces inside start .. end.
    private static List<(int From, int To)> Free(List<Piece> pieces, int start, int end)
    {
        var free = new List<(int, int)>();
        foreach (Piece piece in pieces)
        {
            if (piece.End <= start) continue;
            if (piece.Start >= end) break;
            if (piece.Start > start) free.Add((start, piece.Start));
            start = piece.End;
        }
        if (start < end) free.Add((start, end));
        return free;
    }

    private static double Seconds(int items) => items / Fingerprint.ItemsPerSecond;

    private static bool IsSameOrder(IReadOnlyList<Segment> segments, MatchOptions o)
    {
        double previous = double.NegativeInfinity;
        foreach (Segment s in segments.Where(s => s.AEnd - s.AStart >= o.SameOrderMinSegmentSeconds).OrderBy(s => s.AStart))
        {
            if (s.BStart <= previous) return false;
            previous = s.BStart;
        }
        return true;
    }

    // Weighted by segment length.
    private static double MeanBitError(IReadOnlyList<Segment> segments)
    {
        double length = segments.Sum(s => s.AEnd - s.AStart);
        return length > 0 ? segments.Sum(s => s.BitError * (s.AEnd - s.AStart)) / length : 0;
    }

    private static DirectionDiagnostics Diagnose(Chunk[] chunks) => new(
        chunks.Where(c => c.Hits is not null).Select(c => c.Hits!.Min(h => h.Ber)).ToArray(),
        chunks.Where(c => c.Hits is null && !c.Flat && !double.IsNaN(c.RejectedBer)).Select(c => c.RejectedBer).ToArray());
}
