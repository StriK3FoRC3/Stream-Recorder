using System.Globalization;
using StreamRecorder.Repeats;
using Xunit.Abstractions;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Only runs when both variables name a folder.</summary>
public sealed class RealLibraryFactAttribute : FactAttribute
{
    public const string Library = "SR_REPEATS_LIBRARY", Cache = "SR_REPEATS_CACHE";

    public RealLibraryFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Library))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Cache)))
            Skip = $"Set {Library} and {Cache} to check a real library.";
    }
}

/// <summary>The group analysis on real recordings. Reads only, and only stored fingerprints.</summary>
public sealed class RealLibraryTests(ITestOutputHelper output)
{
    [RealLibraryFact]
    public async Task With_every_source_the_coverage_is_what_the_set_reports()
    {
        string library = Environment.GetEnvironmentVariable(RealLibraryFactAttribute.Library)!;
        // No ffmpeg: only LoadCachedAsync is used, and it never starts one.
        var cache = new FingerprintCache(
            Environment.GetEnvironmentVariable(RealLibraryFactAttribute.Cache)!, new Fingerprinter("no-ffmpeg"));
        IReadOnlyList<MediaFile> files = await LibraryScanner.ScanAsync(library);

        int djs = 0, sets = 0, missing = 0, pairs = 0, covered = 0, sameRecording = 0, lowered = 0;
        foreach (var dj in files.GroupBy(f => f.Dj, StringComparer.OrdinalIgnoreCase))
        {
            var group = new List<GroupSet>();
            foreach (MediaFile file in dj)
            {
                if (await cache.LoadCachedAsync(file.Path) is { } print)
                    group.Add(new GroupSet(file.Path, file.Started, print));
                else
                    missing++;
            }
            if (group.Count == 0) continue;
            GroupResult result = RepeatGroup.Analyze(group);
            djs++;
            sets += result.Sets.Count;
            pairs += result.Pairs.Count;

            foreach (GroupSetResult set in result.Sets)
            {
                Coverage all = result.EarlierCoverage(set.Id, _ => true, false);
                Assert.Equal(set.Repeat.FromEarlierSeconds, all.Seconds);
                Assert.Equal(set.DurationSeconds - set.Repeat.LoopSeconds, all.BaseSeconds);
                double fraction = all.BaseSeconds > 0 ? Math.Min(1, set.Repeat.RepeatedSeconds / all.BaseSeconds) : 0;
                Assert.Equal(set.Repeat.Fraction, fraction);

                double replayed = result.EarlierCoverage(set.Id, _ => true, true).Seconds;
                Assert.InRange(replayed, 0, all.Seconds);
                if (all.Seconds > 0) covered++;
                if (replayed > 0) sameRecording++;
                if (set.Repeat.Sources.Count > 0)
                {
                    string strongest = set.Repeat.Sources[0].SetId;
                    double rest = result.EarlierCoverage(set.Id, id => id != strongest, false).Seconds;
                    Assert.InRange(rest, 0, all.Seconds);
                    if (rest < all.Seconds) lowered++;
                }
            }
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"DJs {djs}, sets {sets}, not in the cache {missing}, pairs {pairs}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Sets equal to their own numbers: {sets}. With coverage {covered}, from same recording {sameRecording}, " +
            $"lower without the strongest source {lowered}."));
        Assert.True(sets > 0, "No recording with a stored fingerprint.");
    }
}
