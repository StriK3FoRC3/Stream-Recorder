using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Repeats.Tests;

public class SetMatcherTests
{
    [Fact]
    public void Identical_fingerprints_are_the_same_set()
    {
        uint[] a = Noise(1, 8000);
        PairMatch m = Compare(a, a);

        Assert.Equal(Verdict.SameSet, m.Verdict);
        Assert.Equal(1.0, m.FractionA, 3);
        Assert.Equal(1.0, m.FractionB, 3);
        Assert.Equal(0.0, m.MeanBitError);
        Assert.True(m.SameOrder);
        Assert.Single(m.Segments);
    }

    [Fact]
    public void Part_inside_unrelated_audio_is_found_at_the_right_place()
    {
        uint[] a = Noise(1, 8000);
        uint[] b = Join(Noise(2, 1000), Flip(a[2000..5000], 0.02, 3), Noise(4, 1500));
        PairMatch m = Compare(a, b);

        Segment s = Assert.Single(m.Segments);
        Assert.InRange(s.AStart, Seconds(2000) - 12, Seconds(2000) + 12);
        Assert.InRange(s.AEnd, Seconds(5000) - 12, Seconds(5000) + 12);
        Assert.InRange(s.BStart, Seconds(1000) - 12, Seconds(1000) + 12);
        Assert.InRange(s.BEnd, Seconds(4000) - 12, Seconds(4000) + 12);
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.15)]
    public void Noisy_copy_is_found(double p)
    {
        uint[] a = Noise(1, 8000);
        uint[] b = Join(Noise(2, 700), Flip(a[1000..7000], p, 3), Noise(4, 700));
        PairMatch m = Compare(a, b);

        Assert.True(m.SharedSecondsA >= 0.9 * Seconds(6000), $"A found {m.SharedSecondsA:0} s");
        Assert.True(m.SharedSecondsB >= 0.9 * Seconds(6000), $"B found {m.SharedSecondsB:0} s");
    }

    [Fact]
    public void Unrelated_fingerprints_share_nothing()
    {
        PairMatch m = Compare(Noise(1, 30000), Noise(2, 30000));

        Assert.Equal(Verdict.None, m.Verdict);
        Assert.Equal(0, m.SharedSecondsA);
        Assert.Equal(0, m.SharedSecondsB);
        Assert.Empty(m.Segments);
    }

    [Fact]
    public void Cut_out_gaps_give_segments_with_different_offsets()
    {
        uint[] a = Noise(1, 12000);
        uint[] b = Flip(Join(a[..3000], a[3500..6000], a[6500..9000], a[9500..]), 0.02, 2);
        PairMatch m = Compare(a, b);

        Assert.Equal(4, m.Segments.Count);
        Assert.Equal(4, m.Segments.Select(s => Math.Round((s.BStart - s.AStart) / 10)).Distinct().Count());
        Assert.True(m.SharedSecondsA >= 0.9 * Seconds(10500));
        Assert.True(m.SameOrder);
    }

    [Fact]
    public void Shuffled_blocks_are_not_in_the_same_order()
    {
        uint[] a = Noise(1, 9000);
        uint[] b = Flip(Join(a[6000..], a[..3000], a[3000..6000]), 0.02, 2);
        PairMatch m = Compare(a, b);

        Assert.Equal(Verdict.SameSet, m.Verdict);
        Assert.False(m.SameOrder);
    }

    [Fact]
    public void Slow_drift_is_followed()
    {
        uint[] a = Noise(1, 8000);
        uint[] b = Flip(a.Where((_, i) => i % 60 != 59).ToArray(), 0.02, 2);
        PairMatch m = Compare(a, b);

        Assert.True(m.FractionA >= 0.8, $"A {m.FractionA:0.00}");
        Assert.True(m.FractionB >= 0.8, $"B {m.FractionB:0.00}");
    }

    [Theory]
    [InlineData(32)]
    [InlineData(int.MaxValue)] // all votes count, so only the "flat" rule can stop the match
    public void Flat_chunks_are_not_matched(int maxBucket)
    {
        uint[] silence = Enumerable.Repeat(0x12345678u, 2000).ToArray();
        uint[] a = Join(Noise(1, 2000), silence, Noise(2, 2000));
        uint[] b = Join(Noise(3, 2000), silence, Noise(4, 2000));
        PairMatch m = Compare(a, b, new MatchOptions { MaxBucket = maxBucket });

        Assert.Equal(Verdict.None, m.Verdict);
        Assert.Equal(0, m.SharedSecondsA);
        Assert.Equal(0, m.SharedSecondsB);
    }

    [Theory]
    [InlineData(0.80, 0.75, 3000, 3000, Verdict.SameSet)]
    [InlineData(0.80, 0.50, 3000, 3000, Verdict.Contained)]
    [InlineData(0.10, 0.45, 500, 500, Verdict.LargeOverlap)]
    [InlineData(0.20, 0.05, 200, 200, Verdict.PartialOverlap)]
    [InlineData(0.05, 0.05, 600, 600, Verdict.PartialOverlap)]
    [InlineData(0.05, 0.05, 130, 0, Verdict.SharedTracks)]
    [InlineData(0.05, 0.05, 100, 100, Verdict.None)]
    // Less than 3 minutes of shared audio is never more than SharedTracks, whatever the share is.
    [InlineData(0.90, 0.90, 179, 179, Verdict.SharedTracks)]
    [InlineData(0.90, 0.90, 180, 180, Verdict.SameSet)]
    [InlineData(0.90, 0.20, 150, 150, Verdict.SharedTracks)]
    [InlineData(0.20, 0.05, 130, 130, Verdict.SharedTracks)]
    [InlineData(0.45, 0.05, 71, 71, Verdict.None)]
    [InlineData(0.45, 0.05, 71, 180, Verdict.LargeOverlap)]
    public void Verdict_rules(double fractionA, double fractionB, double sharedA, double sharedB, Verdict expected)
    {
        Assert.Equal(expected, SetMatcher.Judge(fractionA, fractionB, sharedA, sharedB, new MatchOptions()));
    }

    [Fact]
    public void Five_minutes_inside_an_hour_is_contained()
    {
        uint[] hour = Noise(1, Items(3600));
        uint[] part = Flip(hour[Items(1200)..Items(1500)], 0.05, 2);
        PairMatch m = Compare(part, hour);

        Assert.Equal(Verdict.Contained, m.Verdict);
        Assert.True(m.FractionA >= 0.9);
        Assert.InRange(m.FractionB, 0.05, 0.12);
    }

    [Fact]
    public void Diagnostics_are_only_collected_on_request()
    {
        uint[] a = Noise(1, 2000);
        uint[] b = Flip(a, 0.05, 2);

        Assert.Null(Compare(a, b).Diagnostics);
        MatchDiagnostics d = Compare(a, b, new MatchOptions { CollectDiagnostics = true }).Diagnostics!;
        Assert.NotEmpty(d.AToB.AcceptedBer);
        Assert.NotEmpty(d.BToA.AcceptedBer);
        Assert.All(d.AToB.AcceptedBer, ber => Assert.InRange(ber, 0.02, 0.09));
    }

    [Fact]
    public void Too_short_or_empty_fingerprints_match_nothing()
    {
        uint[] a = Noise(1, 50);

        Assert.Equal(Verdict.None, Compare(a, a).Verdict);
        Assert.Equal(Verdict.None, Compare([], Noise(2, 500)).Verdict);
        Assert.Equal(Verdict.None, Compare(Noise(2, 500), []).Verdict);
    }

    [Fact]
    public void Reverse_segments_are_stored_the_same_way_round()
    {
        uint[] a = Noise(1, 8000);
        uint[] b = Join(Noise(2, 1000), Flip(a[2000..5000], 0.02, 3), Noise(4, 1500));
        PairMatch m = Compare(a, b);

        Segment s = Assert.Single(m.ReverseSegments);
        Assert.InRange(s.AStart, Seconds(2000) - 12, Seconds(2000) + 12);
        Assert.InRange(s.AEnd, Seconds(5000) - 12, Seconds(5000) + 12);
        Assert.InRange(s.BStart, Seconds(1000) - 12, Seconds(1000) + 12);
        Assert.InRange(s.BEnd, Seconds(4000) - 12, Seconds(4000) + 12);
    }

    [Fact]
    public void Same_speed_is_zero_percent_also_at_the_edges()
    {
        // B starts in the middle of a chunk of A: the part that hangs over must not look like a speed change.
        uint[] a = Noise(1, 8000);
        PairMatch m = Compare(a, a[1020..6990]);

        Segment s = Assert.Single(m.Segments);
        Assert.Equal(0, s.SpeedPercent, 6);
        Assert.Equal(0, s.BStart, 6);
        Assert.Equal(Seconds(1020), s.AStart, 6);
        Assert.Equal(Seconds(5970), s.BEnd, 6);
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(1.0)]
    public void Speed_percent_is_positive_when_b_is_longer(double percent)
    {
        uint[] a = Noise(1, 8000);
        // One item in 100 is left out or played twice.
        uint[] b = percent < 0
            ? a.Where((_, i) => i % 100 != 99).ToArray()
            : a.SelectMany((item, i) => i % 100 == 99 ? new[] { item, item } : [item]).ToArray();
        PairMatch m = Compare(a, b);

        Assert.All(m.Segments.Concat(m.ReverseSegments), s => Assert.InRange(s.SpeedPercent, percent - 0.3, percent + 0.3));
        Assert.NotEmpty(m.Segments);
        Assert.NotEmpty(m.ReverseSegments);
        Assert.Equal(PairKind.SameTracks, m.Kind);
    }

    [Fact]
    public void Long_match_at_the_same_speed_is_the_same_recording()
    {
        uint[] a = Noise(1, 8000);
        uint[] b = Join(Noise(2, 1000), Flip(a[1000..7000], 0.03, 3), Noise(4, 1000));

        Assert.Equal(PairKind.SameRecording, Compare(a, b).Kind);
    }

    [Fact]
    public void Short_matches_are_the_same_tracks_only()
    {
        // Three pieces of about 6 minutes: none reaches 8 minutes.
        uint[] a = Noise(1, 9000);
        uint[] b = Join(a[6000..], a[3000..6000], a[..3000]);

        Assert.Equal(PairKind.SameTracks, Compare(a, b).Kind);
    }

    [Theory]
    [InlineData(5000, 2000, PairKind.SameRecording)] // 71 % of the matched time is in the long segment
    [InlineData(4000, 3500, PairKind.SameTracks)] // 53 %
    public void Same_recording_needs_most_of_the_matched_time(int longPiece, int shortPiece, PairKind expected)
    {
        uint[] a = Noise(1, 12000);
        uint[] b = Join(a[..longPiece], Noise(2, 1000), a[^shortPiece..]);

        Assert.Equal(expected, Compare(a, b).Kind);
    }

    [Fact]
    public void Self_repeat_fifteen_minutes_later_is_found()
    {
        uint[] block = Noise(1, 2000);
        int lag = Items(900);
        uint[] x = Join(block, Noise(2, lag - block.Length), Flip(block, 0.03, 3), Noise(4, 1000));

        Segment s = Assert.Single(SetMatcher.FindSelfRepeats(new Fingerprint(x)));

        Assert.InRange(s.AStart, Seconds(lag) - 12, Seconds(lag) + 12);
        Assert.InRange(s.AEnd, Seconds(lag + 2000) - 12, Seconds(lag + 2000) + 12);
        Assert.InRange(s.BStart, 0, 12);
        Assert.InRange(s.BEnd, Seconds(2000) - 12, Seconds(2000) + 12);
    }

    [Fact]
    public void Self_repeat_two_minutes_later_is_not_counted()
    {
        uint[] block = Noise(1, Items(90));
        uint[] x = Join(block, Noise(2, Items(120) - block.Length), block, Noise(4, 8000));

        Assert.Empty(SetMatcher.FindSelfRepeats(new Fingerprint(x)));
        // It is there: with a shorter limit it is found.
        Assert.NotEmpty(SetMatcher.FindSelfRepeats(new Fingerprint(x), new MatchOptions { MinSelfLagSeconds = 60 }));
    }

    [Fact]
    public void Looping_audio_only_repeats_after_the_lag_limit()
    {
        uint[] block = Noise(1, Items(60));
        uint[] x = Join(Enumerable.Repeat(block, 30).ToArray());

        IReadOnlyList<Segment> found = SetMatcher.FindSelfRepeats(new Fingerprint(x));

        Assert.NotEmpty(found);
        Assert.All(found, s =>
        {
            Assert.True(s.AStart - s.BStart >= 600, $"lag {s.AStart - s.BStart:0.0} s");
            Assert.True(s.AEnd - s.BEnd >= 600, $"lag {s.AEnd - s.BEnd:0.0} s");
            Assert.True(s.AStart >= 600, $"start {s.AStart:0.0} s");
        });
    }

    [Fact]
    public void Too_short_for_a_self_repeat_finds_nothing()
    {
        Assert.Empty(SetMatcher.FindSelfRepeats(new Fingerprint([])));
        Assert.Empty(SetMatcher.FindSelfRepeats(new Fingerprint(Noise(1, 500))));
    }

    [Fact]
    public void Picked_offsets_are_distinct_peaks()
    {
        // 100..102 is one peak, so it may only take one of the three places.
        int[] offsets = [101, 500, 102, 900, 100, 700];
        int[] votes = [40, 20, 39, 10, 38, 10];
        Span<int> best = stackalloc int[3];

        int found = SetMatcher.PickPeaks(offsets, votes, 2, best);

        Assert.Equal(3, found);
        Assert.Equal([101, 500, 700], best.ToArray()); // equal votes: the smaller offset
        Assert.Equal(1, SetMatcher.PickPeaks([10, 11, 12], [5, 6, 5], 2, best));
        Assert.Equal(2, SetMatcher.PickPeaks([10, 13], [5, 6], 2, best));
    }

    [Fact]
    public void Band_keys_pick_the_documented_bits()
    {
        foreach (uint item in Noise(5, 200))
        {
            Assert.Equal(Select(item, 0x0000FFFF), FingerprintIndex.Key(item, 0));
            Assert.Equal(Select(item, 0xFFFF0000), FingerprintIndex.Key(item, 1));
            Assert.Equal(Select(item, 0x33333333), FingerprintIndex.Key(item, 2));
            Assert.Equal(Select(item, 0xCCCCCCCC), FingerprintIndex.Key(item, 3));
        }

        static int Select(uint value, uint mask)
        {
            int result = 0, next = 0;
            for (int bit = 0; bit < 32; bit++)
                if ((mask >> bit & 1) != 0) result |= (int)(value >> bit & 1) << next++;
            return result;
        }
    }
}
