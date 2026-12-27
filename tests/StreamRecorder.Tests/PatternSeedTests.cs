using StreamRecorder.App.Controls;

namespace StreamRecorder.Tests;

public class PatternSeedTests
{
    [Fact]
    public void Variant_zero_is_the_plain_key_hash()
    {
        Assert.Equal(unchecked((int)PatternSeed.Fnv1a("Settings")), PatternSeed.Seed("Settings", 0));
        Assert.Equal(unchecked((int)2166136261u), PatternSeed.Seed("", 0));
    }

    [Fact]
    public void Same_variant_gives_the_same_seed_and_other_variants_differ()
    {
        Assert.Equal(PatternSeed.Seed("Streams", 3), PatternSeed.Seed("Streams", 3));
        var seeds = Enumerable.Range(0, 50).Select(n => PatternSeed.Seed("Streams", n)).Distinct().Count();
        Assert.Equal(50, seeds);
    }

    [Fact]
    public void Salt_zero_gives_the_old_seeds()
    {
        Assert.Equal(2166136261u, PatternSeed.Fnv1a("", 0));
        Assert.Equal(PatternSeed.Seed("Settings", 0, 0), unchecked((int)PatternSeed.Fnv1a("Settings", 0)));
        Assert.Equal(PatternSeed.Seed("Streams", 3), PatternSeed.Seed("Streams", 3, 0));   // nobody calls Randomize in tests: static salt is 0
        Assert.Equal(unchecked((int)2166136261u), PatternSeed.Seed("", 0, 0));
    }

    [Fact]
    public void Same_salt_same_seed_and_different_salts_differ()
    {
        Assert.Equal(PatternSeed.Seed("Streams", 0, 12345), PatternSeed.Seed("Streams", 0, 12345));
        Assert.NotEqual(PatternSeed.Seed("Streams", 0, 12345), PatternSeed.Seed("Streams", 0, 54321));
        Assert.NotEqual(PatternSeed.Seed("Streams", 0, 0), PatternSeed.Seed("Streams", 0, 12345));
        Assert.Equal(unchecked((int)(2166136261u ^ 12345u)), PatternSeed.Seed("", 0, 12345));
    }

    [Fact]
    public void Variant_with_a_salt_differs_from_variant_zero_with_that_salt()
    {
        Assert.NotEqual(PatternSeed.Seed("Streams", 0, 777), PatternSeed.Seed("Streams", 1, 777));
        Assert.Equal(PatternSeed.Seed("Streams", 2, 777), PatternSeed.Seed("Streams", 2, 777));
    }

    [Fact]
    public void Reroll_counts_per_key()
    {
        const string key = "reroll-test-key";
        Assert.Equal(0, PatternSeed.Variant(key));
        Assert.Equal(1, PatternSeed.Reroll(key));
        Assert.Equal(2, PatternSeed.Reroll(key));
        Assert.Equal(2, PatternSeed.Variant(key));
        Assert.Equal(0, PatternSeed.Variant("another-key"));
    }
}
