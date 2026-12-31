using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using StreamRecorder.Repeats.Cli.Eval;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Commands;

/// <summary>Makes test files with known content from real recordings and measures what the matcher finds.</summary>
internal sealed class EvalCommand : ICommand
{
    private const long PreferredSize = 1_500_000_000;
    private const double MinSourceSeconds = 30 * 60;
    private const int Jobs = 6;
    private static readonly TimeSpan EncodeTimeout = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<Verdict>() },
    };

    public string Name => "eval";

    public string Usage =>
        "repeats eval <recordingsFolder> [--ffmpeg <path>] [--sources N] [--work <dir>] [--cache <dir>] [--out <dir>] [--keep]";

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        Arguments arguments = Arguments.Parse(args, ["--ffmpeg", "--sources", "--work", "--cache", "--out"], ["--keep"]);
        if (arguments.Positional.Count != 1)
            throw new UsageException("Give one recordings folder.");
        if (!Directory.Exists(arguments.Positional[0]))
            throw new UsageException($"Folder not found: {arguments.Positional[0]}");

        string ffmpeg = Locations.Ffmpeg(arguments);
        int sourceCount = arguments.Number("--sources", 3, min: 1);
        string work = Path.Combine(
            Path.GetFullPath(arguments.Value("--work") ?? Locations.WorkDirectory("eval-work")), "variants");
        string outFolder = Path.GetFullPath(arguments.Value("--out") ?? Locations.WorkDirectory("out"));
        var cache = new FingerprintCache(Locations.CacheDirectory(arguments), new Fingerprinter(ffmpeg));
        var watch = Stopwatch.StartNew();

        (List<EvalSource> sources, List<Fingerprint> full) =
            await PickSourcesAsync(arguments.Positional[0], sourceCount, cache, cancellationToken);
        foreach (EvalSource s in sources)
        {
            Console.WriteLine($"Source {s.Number}: {ReportData.Clean(s.Path)}  ({TimeText.Clock(s.DurationSeconds)})");
            Console.WriteLine($"  other audio: {ReportData.Clean(s.FillerPath)}");
        }

        IReadOnlyList<Variant> variants = Variant.All();
        var prints = new Fingerprint[sources.Count, variants.Count];
        var made = new List<string>();
        try
        {
            Directory.CreateDirectory(work);
            Console.WriteLine($"Making {sources.Count * variants.Count} test files...");
            var fingerprinter = new Fingerprinter(ffmpeg);
            var jobs = from s in Enumerable.Range(0, sources.Count) from v in Enumerable.Range(0, variants.Count) select (s, v);
            await Parallel.ForEachAsync(
                jobs.ToList(),
                new ParallelOptions { MaxDegreeOfParallelism = Jobs, CancellationToken = cancellationToken },
                async (job, token) =>
                {
                    Variant variant = variants[job.v];
                    EvalSource source = sources[job.s];
                    string media = Path.Combine(work, $"s{source.Number}_{variant.Name}{variant.Extension}");
                    string print = media + ".fp";
                    lock (made) made.AddRange([media, print]);
                    await FfmpegRunner.RunAsync(
                        ffmpeg, variant.FfmpegArguments(source.Path, source.FillerPath, media), EncodeTimeout, token);
                    await fingerprinter.RunAsync(media, print, token);
                    prints[job.s, job.v] = await Fingerprint.LoadAsync(print, token);
                });
        }
        finally
        {
            if (!arguments.Flag("--keep")) Delete(work, made);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Test files ready after {watch.Elapsed.TotalSeconds:0} s. Comparing..."));
        EvalResult result = Measure(sources, full, variants, prints, cancellationToken);

        Directory.CreateDirectory(outFolder);
        string markdown = Path.Combine(outFolder, "eval.md");
        string json = Path.Combine(outFolder, "eval.json");
        await File.WriteAllTextAsync(markdown, EvalText.Markdown(result), cancellationToken);
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(result, Format), cancellationToken);

        Console.WriteLine();
        Console.Write(EvalText.Console(result));
        Console.WriteLine();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Done in {watch.Elapsed.TotalSeconds:0} s."));
        Console.WriteLine($"Report: {markdown}");
        Console.WriteLine($"Data:   {json}");
        return 0;
    }

    // The first N DJ folders (ordinal order) give the sources, the next N give the other audio.
    private static async Task<(List<EvalSource>, List<Fingerprint>)> PickSourcesAsync(
        string folder, int count, FingerprintCache cache, CancellationToken cancellationToken)
    {
        IReadOnlyList<MediaFile> files = await LibraryScanner.ScanAsync(folder, cancellationToken);
        var picked = new List<(MediaFile File, Fingerprint Print)>();

        foreach (IGrouping<string, MediaFile> dj in files.GroupBy(f => f.Dj).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (picked.Count == 2 * count) break;
            IEnumerable<MediaFile> closest = dj
                .OrderBy(f => Math.Abs(new FileInfo(f.Path).Length - PreferredSize))
                .ThenBy(f => f.Path, StringComparer.Ordinal);
            foreach (MediaFile file in closest)
            {
                if (RecordingFile.IsStillRecording(file.Path, ScanSettings.DefaultMinFileAge)) continue;
                Fingerprint print;
                try
                {
                    (print, _) = await cache.GetAsync(file.Path, cancellationToken);
                }
                catch (FingerprintException e)
                {
                    Console.Error.WriteLine($"Skipped {ReportData.Clean(file.Path)}: {ReportData.Clean(e.Message)}");
                    continue;
                }
                if (print.DurationSeconds < MinSourceSeconds) continue;
                picked.Add((file, print));
                break;
            }
        }

        if (picked.Count <= count)
            throw new UsageException($"Need at least {count + 1} DJ folders with a recording of 30 minutes or more.");

        int fillers = picked.Count - count;
        var sources = new List<EvalSource>();
        for (int i = 0; i < count; i++)
        {
            MediaFile file = picked[i].File, filler = picked[count + i % fillers].File;
            sources.Add(new EvalSource(i + 1, file.Dj, file.Path, picked[i].Print.DurationSeconds, filler.Dj, filler.Path));
        }
        return (sources, picked.Take(count).Select(p => p.Print).ToList());
    }

    private static EvalResult Measure(
        List<EvalSource> sources, List<Fingerprint> full, IReadOnlyList<Variant> variants, Fingerprint[,] prints,
        CancellationToken cancellationToken)
    {
        var options = new MatchOptions { CollectDiagnostics = true };

        var same = from s in Enumerable.Range(0, sources.Count) from v in Enumerable.Range(0, variants.Count) select (s, v);
        List<EvalRow> rows = same.AsParallel().AsOrdered().WithCancellation(cancellationToken)
            .Select(job => Row(
                sources[job.s].Number, variants[job.v],
                SetMatcher.Compare(full[job.s], prints[job.s, job.v], options, cancellationToken)))
            .ToList();

        // Every source against the variants of the other sources, and against the other sources.
        var unrelated = new List<(string A, string B, Fingerprint PrintA, Fingerprint PrintB)>();
        for (int a = 0; a < sources.Count; a++)
        {
            for (int b = 0; b < sources.Count; b++)
            {
                if (a == b) continue;
                for (int v = 0; v < variants.Count; v++)
                    unrelated.Add(($"source {a + 1}", $"source {b + 1} {variants[v].Name}", full[a], prints[b, v]));
                if (a < b)
                    unrelated.Add(($"source {a + 1}", $"source {b + 1}", full[a], full[b]));
            }
        }
        var checks = unrelated.AsParallel().AsOrdered().WithCancellation(cancellationToken)
            .Select(pair => (pair.A, pair.B, Match: SetMatcher.Compare(pair.PrintA, pair.PrintB, options, cancellationToken)))
            .ToList();

        List<NegativePair> negatives = checks.Select(c => new NegativePair(
                c.A, c.B, c.Match.SharedSecondsA, c.Match.SharedSecondsB, c.Match.Verdict,
                Rejected(c.Match).Select(x => (double?)x).Min(), c.Match.Segments))
            .ToList();
        double[] rejected = checks.SelectMany(c => Rejected(c.Match)).ToArray();
        double[] accepted = checks.SelectMany(c => Accepted(c.Match)).ToArray();
        NegativePair? largest = negatives.MaxBy(Shared);
        var summary = new NegativeSummary(
            negatives.Count,
            negatives.Count(n => Shared(n) > 0),
            largest is null ? 0 : Shared(largest),
            largest is null || Shared(largest) == 0 ? null : $"{largest.A} / {largest.B}",
            negatives.Count == 0 ? Verdict.None : negatives.Max(n => n.Verdict),
            Intervals.Percentile(rejected, 0),
            Intervals.Percentile(rejected, 0.01),
            Intervals.Percentile(rejected, 0.10),
            accepted.Length,
            Intervals.Percentile(accepted, 0),
            Intervals.Percentile(accepted, 0.5));

        List<EvalAverage> average = rows.GroupBy(r => r.Variant).Select(Average).ToList();
        return new EvalResult(DateTime.UtcNow, options, sources, average, summary, rows, negatives);
    }

    private static double Shared(NegativePair pair) => Math.Max(pair.SharedSecondsA, pair.SharedSecondsB);

    private static IEnumerable<double> Accepted(PairMatch m) =>
        m.Diagnostics!.AToB.AcceptedBer.Concat(m.Diagnostics.BToA.AcceptedBer);

    private static IEnumerable<double> Rejected(PairMatch m) =>
        m.Diagnostics!.AToB.RejectedBer.Concat(m.Diagnostics.BToA.RejectedBer);

    private static EvalRow Row(int source, Variant variant, PairMatch m)
    {
        IReadOnlyList<Placement> truth = variant.Truth();
        List<Interval> expected = Intervals.Union(truth.Select(t => new Interval(t.SourceStart, t.SourceEnd)));
        List<Interval> found = Intervals.Union(m.Segments.Select(s => new Interval(s.AStart, s.AEnd)));
        return new EvalRow(
            source,
            variant.Name,
            Intervals.Total(expected),
            Intervals.Total(found),
            Intervals.Recall(found, expected),
            Intervals.Spill(found, expected),
            m.FractionB,
            m.Segments.Count > 0 ? m.MeanBitError : null,
            m.Segments.Count,
            m.Verdict,
            Intervals.Percentile(Accepted(m), 0.5),
            Intervals.Percentile(Accepted(m), 0.9),
            Intervals.Percentile(Accepted(m), 1),
            // Only the test file's chunks: most chunks of the full source have nothing to find.
            Intervals.Percentile(m.Diagnostics!.BToA.RejectedBer, 0.1),
            Intervals.Percentile(m.Diagnostics.BToA.RejectedBer, 0.5),
            truth,
            m.Segments);
    }

    private static EvalAverage Average(IGrouping<string, EvalRow> rows) => new(
        rows.Key,
        rows.Average(r => r.ExpectedSeconds),
        rows.Average(r => r.FoundSeconds),
        rows.Average(r => r.Recall),
        rows.Min(r => r.Recall),
        rows.Average(r => r.SpillSeconds),
        rows.Average(r => r.SharedFractionB),
        rows.Average(r => r.MeanBitError), // of the sources that have a value
        rows.Average(r => r.Segments),
        rows.Average(r => r.AcceptedP50),
        rows.Average(r => r.AcceptedP90),
        rows.Max(r => r.AcceptedMax),
        rows.Average(r => r.RejectedP50),
        string.Join(", ", rows.GroupBy(r => r.Verdict).OrderByDescending(g => g.Key).Select(g => $"{g.Key} x{g.Count()}")));

    // Removes only the files made here.
    private static void Delete(string folder, IEnumerable<string> files)
    {
        foreach (string file in files)
            File.Delete(file);
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }
}
