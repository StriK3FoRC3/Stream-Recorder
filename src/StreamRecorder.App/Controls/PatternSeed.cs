namespace StreamRecorder.App.Controls;

/// <summary>
/// OVR LitPattern seeds (no WPF types, so the tests can link this file).
/// Variant 0 is FNV-1a over the key (two rounds per character, start value xor the per-start salt; salt 0 outside a normal app start). Variant n continues the same hash over the 4 bytes of n, low byte first.
/// Variants count how often a key was lit anew (OVR LitPattern.Reroll); they are kept per key in memory only.
/// </summary>
public static class PatternSeed
{
    private static readonly Dictionary<string, int> s_variants = new();

    private static int s_salt;

    /// <summary>Per-start salt (OVR LitPattern.Salt). 0 until Randomize runs, which only a normal app start does.</summary>
    public static int Salt => s_salt;

    /// <summary>
    /// OVR LitPattern.Randomize: a random salt, so every app start shows new patterns. Call once, before the first pattern
    /// is drawn (App start). A second call does nothing, so no tone map of another salt can exist. Never called in screenshot mode or tests (salt 0).
    /// </summary>
    public static void Randomize()
    {
        if (s_salt == 0) s_salt = Random.Shared.Next(1, int.MaxValue);
    }

    public static uint Fnv1a(string key) => Fnv1a(key, s_salt);

    /// <summary>FNV-1a start value 2166136261 xor salt (OVR KeyHash). Salt 0 is the plain hash.</summary>
    public static uint Fnv1a(string key, int salt)
    {
        unchecked
        {
            var h = 2166136261u ^ (uint)salt;
            foreach (var c in key)
            {
                h = (h ^ (uint)(c & 0xFF)) * 16777619u;
                h = (h ^ (uint)(c >> 8)) * 16777619u;
            }
            return h;
        }
    }

    /// <summary>Seed of a key at a variant with the current salt.</summary>
    public static int Seed(string key, int variant) => Seed(key, variant, s_salt);

    /// <summary>Seed of a key at a variant. Variant 0 is the plain (salted) hash of the key.</summary>
    public static int Seed(string key, int variant, int salt)
    {
        var h = Fnv1a(key, salt);
        if (variant == 0) return unchecked((int)h);
        unchecked
        {
            for (var i = 0; i < 4; i++) h = (h ^ (uint)((variant >> (8 * i)) & 0xFF)) * 16777619u;
            return (int)h;
        }
    }

    public static int Variant(string key) => s_variants.GetValueOrDefault(key);

    /// <summary>Counts one more activation of the key and returns the new variant.</summary>
    public static int Reroll(string key) => s_variants[key] = Variant(key) + 1;
}
