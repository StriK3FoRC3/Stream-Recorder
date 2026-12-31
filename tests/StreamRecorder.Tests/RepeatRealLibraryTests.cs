using System.Globalization;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;
using StreamRecorder.Repeats;
using Xunit.Abstractions;

namespace StreamRecorder.Tests;

/// <summary>Only runs when both variables name a folder.</summary>
public sealed class RepeatLibraryFactAttribute : FactAttribute
{
    public const string Library = "SR_REPEATS_LIBRARY", Cache = "SR_REPEATS_CACHE";

    public RepeatLibraryFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Library))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Cache)))
            Skip = $"Set {Library} and {Cache} to check a real library.";
    }
}

/// <summary>
/// The repeat check and removal of the engine on a real library, without touching it: the engine only knows empty stand-ins in a temp folder.
/// A real recording is only listed and asked for its size and date (that is the key of its stored fingerprint), and ffmpeg never runs.
/// </summary>
public sealed class RepeatRealLibraryTests(ITestOutputHelper output)
{
    private sealed class StoredPrints(FingerprintCache cache, IReadOnlyDictionary<string, string> real) : IRepeatPrints
    {
        public async Task<Fingerprint> GetAsync(string path, CancellationToken ct) =>
            await LoadCachedAsync(path, ct) ?? throw new FingerprintException("No stored fingerprint.");

        public Task<Fingerprint?> LoadCachedAsync(string path, CancellationToken ct) => cache.LoadCachedAsync(real[path], ct);
    }

    /// <summary>The fake bin, and a second lock: nothing outside the temp folder, whatever the engine asks for.</summary>
    private sealed class TempOnlyBin(Func<string> root) : IRecycleBin
    {
        public FakeRecycleBin Inner { get; } = new();

        public RecycleOutcome MoveToBin(string path) =>
            Path.GetFullPath(path).StartsWith(root(), StringComparison.OrdinalIgnoreCase) ? Inner.MoveToBin(path) : throw new InvalidOperationException(path);
    }

    [RepeatLibraryFact]
    public async Task The_engine_agrees_with_the_analysis_and_removes_only_what_stays_covered()
    {
        var library = Path.GetFullPath(Environment.GetEnvironmentVariable(RepeatLibraryFactAttribute.Library)!);
        var cache = new FingerprintCache(Environment.GetEnvironmentVariable(RepeatLibraryFactAttribute.Cache)!, new Fingerprinter("no-ffmpeg"));
        var real = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var root = "";
        var bin = new TempOnlyBin(() => root);
        await using var kit = new EngineKit(recycleBin: bin, repeatPrints: new StoredPrints(cache, real));
        await kit.Engine.DisposeAsync();
        root = kit.Dir.Path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Assert.False(root.StartsWith(library, StringComparison.OrdinalIgnoreCase));

        var entries = new List<RecordingEntry>();
        var prints = new Dictionary<Guid, Fingerprint>();
        var missing = new List<string>();
        foreach (var file in await LibraryScanner.ScanAsync(library))
        {
            var stored = await cache.LoadCachedAsync(file.Path);
            var standIn = kit.Paths.ToAbsolute($"Recordings/{file.Dj}/{Path.GetFileName(file.Path)}");
            if (stored == null || File.Exists(standIn))
            {
                missing.Add($"{file.Dj}/{Path.GetFileName(file.Path)}");
                continue;
            }
            Assert.StartsWith(root, standIn, StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.GetDirectoryName(standIn)!);
            File.WriteAllBytes(standIn, []);
            real[standIn] = file.Path;
            var entry = new RecordingEntry
            {
                ChannelName = file.Dj, FilePath = standIn, Status = RecordingStatus.Completed, Format = OutputFormat.Mkv,
                StartedUtc = DateTime.SpecifyKind(file.Started, DateTimeKind.Utc), DurationSeconds = stored.DurationSeconds,
            };
            entries.Add(entry);
            prints[entry.Id] = stored;
        }
        var history = new HistoryFile { Recordings = [.. entries.Select(e => StoredRecording.From(e, kit.Paths))] };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(history, JsonStore<HistoryFile>.Options));
        var engine = kit.Create();

        engine.CheckRepeatsNow();
        await JsonStoreTests.WaitFor(() => !engine.IsRepeatWorkerRunning, 1800);

        // what the matching library says about the same groups
        var groups = entries.GroupBy(e => e.ChannelName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(e => e.StartedUtc).ThenBy(e => e.Id).ToArray())
            .Select(g => (Members: g, Result: RepeatGroup.Analyze([.. g.Select(e => new GroupSet(e.Id.ToString("N"), e.StartedUtc, prints[e.Id]))])))
            .ToArray();
        var infos = engine.Repeats.ToDictionary(r => r.RecordingId);
        int mostly = 0, repeat = 0;
        foreach (var set in groups.SelectMany(g => g.Result.Sets))
        {
            var info = infos[Guid.Parse(set.Id)];
            Assert.Equal(RepeatState.Checked, info.State);
            var length = set.DurationSeconds - set.Repeat.LoopSeconds;
            Assert.Equal(length > 0 ? 100 * set.Repeat.FromEarlierSeconds / length : 0, info.Percent, 6);
            var grade = RepeatRules.Grade(info.Percent, info.RepeatedSeconds);
            if (grade == RepeatGrade.Mostly) mostly++;
            if (grade == RepeatGrade.Repeat) repeat++;
        }

        void AssertStaysCovered(IReadOnlyCollection<Guid> gone, int limit)
        {
            foreach (var (members, result) in groups)
                foreach (var entry in members.Where(m => gone.Contains(m.Id)))
                {
                    var left = result.EarlierCoverage(entry.Id.ToString("N"), other => !gone.Contains(Guid.Parse(other)), false);
                    Assert.True(left.Seconds >= RepeatRules.MinSeconds && 100 * left.Seconds / left.BaseSeconds >= limit - 1e-9,
                        $"{real[entry.FilePath]}: what stays does not cover it at {limit} %");
                }
        }

        async Task<IReadOnlyList<Guid>> Walk(int limit)
        {
            engine.UpdateSettings(s => s with { RepeatRemovePercent = limit });
            var found = await engine.FindRepeatsToRemoveAsync();
            AssertStaysCovered(found.ToHashSet(), limit);
            var hours = entries.Where(e => found.Contains(e.Id)).Sum(e => e.DurationSeconds) / 3600;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"At {limit} %: {found.Count} would be removed, {hours:0.00} h"));
            return found;
        }

        output.WriteLine($"Recordings {entries.Count}, DJs {groups.Length}, cache misses {missing.Count}, Mostly {mostly}, Repeat {repeat}");
        foreach (var name in missing) output.WriteLine($"  no stored fingerprint: {name}");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"All recordings: {entries.Sum(e => e.DurationSeconds) / 3600:0.00} h"));
        await Walk(75);
        var at90 = await Walk(90);
        // for the user to judge: the share that is in recordings that stay (the tab's number also counts those that would go themselves)
        foreach (var entry in entries.Where(e => at90.Contains(e.Id)).OrderBy(e => real[e.FilePath], StringComparer.OrdinalIgnoreCase))
        {
            var result = groups.First(g => g.Members.Any(m => m.Id == entry.Id)).Result;
            var left = result.EarlierCoverage(entry.Id.ToString("N"), other => !at90.Contains(Guid.Parse(other)), false);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {entry.ChannelName}/{Path.GetFileName(entry.FilePath)}  {entry.DurationSeconds / 3600:0.00} h  in what stays {100 * left.Seconds / left.BaseSeconds:0.0} % (tab {infos[entry.Id].Percent:0.0} %), stays: ")
                + string.Join(", ", infos[entry.Id].Origins.Where(o => !at90.Contains(o.RecordingId)).Take(3).Select(o => o.FileName)));
        }
        Assert.True(entries.Count > 0, "No recording with a stored fingerprint.");

        Assert.Empty(bin.Inner.Calls);
        var removed = await engine.RemoveRepeatsAsync(at90);
        Assert.Equal(new CleanupResult(at90.Count, 0), removed);
        Assert.All(bin.Inner.Calls, path => Assert.StartsWith(root, path, StringComparison.OrdinalIgnoreCase));
        var stayed = engine.Recordings.Select(e => e.Id).ToHashSet();
        AssertStaysCovered([.. entries.Select(e => e.Id).Where(id => !stayed.Contains(id))], 90);
        await JsonStoreTests.WaitFor(() => !engine.IsRepeatWorkerRunning, 600);
    }
}
