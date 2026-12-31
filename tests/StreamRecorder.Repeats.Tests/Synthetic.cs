using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Made-up fingerprints with fixed seeds.</summary>
internal static class Synthetic
{
    public static uint[] Noise(int seed, int count)
    {
        var random = new Random(seed);
        var items = new uint[count];
        for (int i = 0; i < count; i++)
            items[i] = (uint)random.NextInt64(0, 1L << 32);
        return items;
    }

    /// <summary>"Same audio": every bit flipped on its own with probability p.</summary>
    public static uint[] Flip(uint[] items, double p, int seed)
    {
        var random = new Random(seed);
        var result = (uint[])items.Clone();
        for (int i = 0; i < result.Length; i++)
            for (int bit = 0; bit < 32; bit++)
                if (random.NextDouble() < p) result[i] ^= 1u << bit;
        return result;
    }

    public static uint[] Join(params uint[][] parts) => parts.SelectMany(p => p).ToArray();

    public static int Items(double seconds) => (int)(seconds * Fingerprint.ItemsPerSecond);

    public static double Seconds(int items) => items / Fingerprint.ItemsPerSecond;

    public static PairMatch Compare(uint[] a, uint[] b, MatchOptions? options = null) =>
        SetMatcher.Compare(new Fingerprint(a), new Fingerprint(b), options);
}
