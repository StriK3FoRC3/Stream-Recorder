using System.Diagnostics;
using System.Globalization;

namespace StreamRecorder.Repeats;

public sealed record ScanSettings
{
    public required string RecordingsFolder { get; init; }
    public required string CacheDirectory { get; init; }
    public required string FfmpegPath { get; init; }
    /// <summary>Parallel ffmpeg processes.</summary>
    public int Jobs { get; init; } = 6;
    public bool CrossDj { get; init; }
    /// <summary>Only this DJ folder, or all when null.</summary>
    public string? Dj { get; init; }
    /// <summary>
    /// The recorder replaces or deletes a file shortly after a recording ends, and can not do that while ffmpeg
    /// reads it.
    /// </summary>
    public static readonly TimeSpan DefaultMinFileAge = TimeSpan.FromMinutes(15);
    /// <summary>A file written more recently than this is skipped: still being recorded or being finished.</summary>
    public TimeSpan MinFileAge { get; init; } = DefaultMinFileAge;
    public MatchOptions Options { get; init; } = new();
    public RepeatOptions Repeat { get; init; } = new();
}

/// <summary>One finished file.</summary>
public sealed record ScanProgress(int Done, int Total, string File, TimeSpan Elapsed, bool Cached, SetStatus Status, string? Error);

public sealed record ScanResult(ScanReport Report, int PairsCompared, TimeSpan CompareTime);

/// <summary>Finds the recordings, fingerprints them and compares the pairs.</summary>
public static class ScanRunner
{
    public static async Task<ScanResult> RunAsync(
        ScanSettings settings, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<MediaFile> files = await LibraryScanner.ScanAsync(settings.RecordingsFolder, cancellationToken).ConfigureAwait(false);
        if (settings.Dj is not null)
            files = files.Where(f => f.Dj.Equals(settings.Dj, StringComparison.OrdinalIgnoreCase)).ToList();

        var sets = new SetInfo[files.Count];
        var prints = new Fingerprint?[files.Count];
        var cache = new FingerprintCache(settings.CacheDirectory, new Fingerprinter(settings.FfmpegPath));
        cache.RemoveOldTempFiles();
        int done = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, files.Count),
            new ParallelOptions { MaxDegreeOfParallelism = settings.Jobs, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                MediaFile file = files[i];
                var watch = Stopwatch.StartNew();
                var status = SetStatus.Ok;
                string? error = null;
                bool cached = false;

                try
                {
                    if (RecordingFile.IsStillRecording(file.Path, settings.MinFileAge))
                    {
                        status = SetStatus.Skipped;
                        error = "Too new (still recording or being finished).";
                    }
                    else
                    {
                        (prints[i], cached) = await cache.GetAsync(file.Path, token).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is FingerprintException or IOException or UnauthorizedAccessException)
                {
                    status = SetStatus.Error;
                    error = Reason(e);
                }

                string name = Path.GetFileName(file.Path);
                sets[i] = new SetInfo(i + 1, file.Dj, name, file.Path, file.Started, prints[i]?.DurationSeconds ?? 0, status, error)
                {
                    Warning = prints[i] is { } print ? Fingerprinter.Warning(print) : null,
                };
                progress?.Report(new ScanProgress(Interlocked.Increment(ref done), files.Count, name, watch.Elapsed, cached, status, error));
            }).ConfigureAwait(false);

        var watch = Stopwatch.StartNew();
        (List<PairResult> pairs, int compared) = await Task.Run(
            () => Analyze(sets, prints, settings, cancellationToken), cancellationToken).ConfigureAwait(false);

        var report = new ScanReport(
            DateTime.UtcNow,
            Path.GetFullPath(settings.RecordingsFolder),
            settings.Options,
            sets,
            pairs,
            Group(sets, pairs));
        return new ScanResult(report, compared, watch.Elapsed);
    }

    // Stored in the report. IO and access messages hold full local paths, so they are not passed on.
    internal static string Reason(Exception e) => e switch
    {
        FingerprintException => e.Message,
        FileNotFoundException or DirectoryNotFoundException => "File not found.",
        UnauthorizedAccessException => "No access.",
        IOException io when RecordingFile.IsInUse(io) => "File is in use.",
        _ => "Could not read or write a file.",
    };

    // One RepeatGroup per DJ folder, the same code as in the app. Fills in the repeats of the sets.
    private static (List<PairResult>, int) Analyze(
        SetInfo[] sets, Fingerprint?[] prints, ScanSettings settings, CancellationToken cancellationToken)
    {
        var options = new GroupOptions { Match = settings.Options, Repeat = settings.Repeat };
        List<int> checkedSets = Enumerable.Range(0, sets.Length).Where(i => prints[i] is not null).ToList();
        var pairs = new List<PairResult>();
        int compared = 0;

        foreach (var dj in checkedSets.GroupBy(i => sets[i].Dj, StringComparer.OrdinalIgnoreCase))
        {
            int[] members = dj.ToArray();
            GroupResult group = RepeatGroup.Analyze(
                members.Select(i => new GroupSet(
                    sets[i].Id.ToString(CultureInfo.InvariantCulture), sets[i].Started, prints[i]!)).ToList(),
                options,
                cancellationToken);
            compared += group.PairsCompared;

            // The group numbers its sets by their place in the list, from 1.
            int Id(int number) => sets[members[number - 1]].Id;
            pairs.AddRange(group.ScanPairs.Select(p => p with { A = Id(p.A), B = Id(p.B) }));
            foreach ((int number, SetRepeat repeat) in group.ScanRepeats)
            {
                List<RepeatSource> sources = repeat.Sources.Select(s => s with { SetId = Id(s.SetId) }).ToList();
                int i = members[number - 1];
                sets[i] = sets[i] with { Repeat = repeat with { Sources = sources } };
            }
        }

        if (settings.CrossDj)
        {
            var todo = new List<(int A, int B)>();
            foreach (int i in checkedSets)
            {
                foreach (int j in checkedSets.Where(j => j > i && !SameDj(sets[i], sets[j])))
                    todo.Add(sets[j].Started < sets[i].Started ? (j, i) : (i, j)); // A is the earlier set
            }
            pairs.AddRange(RepeatGroup
                .ComparePairs(todo, i => prints[i]!, sameDj: false, settings.Options.ForCrossDj(), cancellationToken)
                .Select(p => p with { A = sets[p.A].Id, B = sets[p.B].Id }));
            compared += todo.Count;
        }

        return (pairs.OrderBy(p => p.A).ThenBy(p => p.B).ToList(), compared);
    }

    private static bool SameDj(SetInfo a, SetInfo b) => a.Dj.Equals(b.Dj, StringComparison.OrdinalIgnoreCase);

    // Union-find over the SameSet pairs of one DJ. Contained would join the unrelated parts of one long set.
    internal static List<DjGroup> Group(IReadOnlyList<SetInfo> sets, IReadOnlyList<PairResult> pairs)
    {
        var parent = sets.ToDictionary(s => s.Id, s => s.Id);
        int Root(int id)
        {
            while (parent[id] != id)
                id = parent[id] = parent[parent[id]];
            return id;
        }

        foreach (PairResult pair in pairs)
        {
            if (pair.SameDj && pair.Verdict == Verdict.SameSet)
                parent[Root(pair.B)] = Root(pair.A);
        }

        return sets
            .GroupBy(s => Root(s.Id))
            .Where(g => g.Count() > 1)
            .Select(g => new DjGroup(g.First().Dj, g.Select(s => s.Id).ToList()))
            .ToList();
    }
}
