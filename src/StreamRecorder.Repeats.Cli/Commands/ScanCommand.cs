using System.Globalization;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Commands;

internal sealed class ScanCommand : ICommand
{
    public string Name => "scan";

    public string Usage =>
        "repeats scan <recordingsFolder> [--ffmpeg <path>] [--cache <dir>] [--out <dir>] [--jobs N] " +
        "[--cross-dj] [--dj <name>] [--min-shared-seconds N]\n      --cross-dj  test only: also compare different DJs";

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        Arguments arguments = Arguments.Parse(
            args, ["--ffmpeg", "--cache", "--out", "--jobs", "--dj", "--min-shared-seconds"], ["--cross-dj"]);
        if (arguments.Positional.Count != 1)
            throw new UsageException("Give one recordings folder.");
        if (!Directory.Exists(arguments.Positional[0]))
            throw new UsageException($"Folder not found: {arguments.Positional[0]}");

        var options = new MatchOptions();
        var settings = new ScanSettings
        {
            RecordingsFolder = arguments.Positional[0],
            CacheDirectory = Locations.CacheDirectory(arguments),
            FfmpegPath = Locations.Ffmpeg(arguments),
            Jobs = arguments.Number("--jobs", 6, min: 1),
            CrossDj = arguments.Flag("--cross-dj"),
            Dj = arguments.Value("--dj"),
            Options = options with
            {
                MinReportSeconds = arguments.Number("--min-shared-seconds", (int)options.MinReportSeconds, min: 0),
            },
        };
        string reportPath = Path.Combine(
            Path.GetFullPath(arguments.Value("--out") ?? Locations.WorkDirectory("out")), "report.json");

        ScanResult result = await ScanRunner.RunAsync(settings, new ConsoleProgress(), cancellationToken);
        if (result.Report.Sets.Count == 0)
        {
            Console.Error.WriteLine("No recordings found.");
            return 1;
        }

        if (!result.Report.Sets.Any(s => s.Status == SetStatus.Ok))
        {
            Console.Error.WriteLine("Error: no recording could be checked. The report files were not changed.");
            return 1;
        }

        await JsonReport.SaveAsync(result.Report, reportPath, cancellationToken);
        await ReportFiles.WriteAsync(result.Report, Path.GetDirectoryName(reportPath)!, cancellationToken);
        Console.WriteLine();
        foreach (string line in Summary(result.Report))
            Console.WriteLine(line);
        Console.WriteLine();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Compared {result.PairsCompared} pairs and searched each set for self repeats and loops in {result.CompareTime.TotalSeconds:0.0} s."));
        Console.WriteLine($"Report: {reportPath}");
        return 0;
    }

    // Per DJ: the sets that were (partly) played before. The pairs behind it are in report.json.
    internal static IEnumerable<string> Summary(ScanReport report)
    {
        Dictionary<int, SetInfo> sets = report.Sets.ToDictionary(s => s.Id);
        var quiet = new List<string>();

        foreach (IGrouping<string, SetInfo> dj in report.Sets.GroupBy(s => s.Dj, StringComparer.OrdinalIgnoreCase))
        {
            List<SetInfo> repeats = dj
                .Where(s => s.Repeat is { Level: not RepeatLevel.New })
                .OrderByDescending(s => s.Repeat!.Fraction)
                .ThenBy(s => s.Started)
                .ToList();
            if (repeats.Count == 0)
            {
                if (dj.Any(s => s.Status == SetStatus.Ok)) quiet.Add(dj.Key);
                continue;
            }
            // Like the report: PartlyRepeat sets are listed but not counted as repeats.
            int counted = repeats.Count(s => s.Repeat!.Level >= RepeatLevel.MostlyRepeat);
            yield return string.Create(CultureInfo.InvariantCulture,
                $"{ReportData.Clean(dj.Key)}  ({dj.Count()} sets, {counted} {(counted == 1 ? "repeat" : "repeats")})");
            foreach (SetInfo set in repeats)
            {
                yield return string.Create(CultureInfo.InvariantCulture,
                    $"  {set.Repeat!.Level,-12}  {CompareCommand.Percent(set.Repeat.Fraction),5}  {Date(set)} " +
                    $"({TimeText.Clock(set.DurationSeconds)})  {Why(set.Repeat, sets)}");
            }
        }

        if (quiet.Count > 0)
            yield return $"No repeats: {string.Join(", ", quiet.Select(ReportData.Clean))}";
        foreach (SetInfo set in report.Sets.Where(s => s.Status != SetStatus.Ok))
            yield return $"{(set.Status == SetStatus.Skipped ? "Skipped" : "Error")}: {ReportData.Clean(set.File)}  {ReportData.Clean(set.Error)}";
        foreach (SetInfo set in report.Sets.Where(s => !string.IsNullOrWhiteSpace(s.Warning)))
            yield return $"Warning: {ReportData.Clean(set.File)}  {ReportData.Clean(set.Warning)}";
        yield return string.Create(CultureInfo.InvariantCulture, $"report.json has {report.Pairs.Count} pairs.");
    }

    private static string Why(SetRepeat repeat, Dictionary<int, SetInfo> sets)
    {
        const int shown = 3;
        var parts = new List<string>();
        if (repeat.Sources.Count > 0)
        {
            string more = repeat.Sources.Count > shown
                ? string.Create(CultureInfo.InvariantCulture, $" +{repeat.Sources.Count - shown} more")
                : "";
            parts.Add($"same as {string.Join(", ", repeat.Sources.Take(shown).Select(s => Date(sets[s.SetId])))}{more}");
        }
        if (repeat.WithinSetSeconds > 60)
            parts.Add($"repeats itself for {TimeText.Clock(repeat.WithinSetSeconds)}");
        if (repeat.LoopSeconds > 60)
            parts.Add($"waiting loop {TimeText.Clock(repeat.LoopSeconds)} (not counted)");
        return string.Join("; ", parts);
    }

    private static string Date(SetInfo set) => set.Started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    // Writes directly (Progress<T> could print late or out of order).
    private sealed class ConsoleProgress : IProgress<ScanProgress>
    {
        private readonly Lock _lock = new();

        public void Report(ScanProgress p)
        {
            string result = p.Status != SetStatus.Ok
                    ? $"{p.Status.ToString().ToLowerInvariant()}: {ReportData.Clean(p.Error)}"
                : p.Cached ? "cached"
                : string.Create(CultureInfo.InvariantCulture, $"{p.Elapsed.TotalSeconds:0.0} s");
            string count = string.Create(CultureInfo.InvariantCulture, $"[{p.Done}/{p.Total}]");
            lock (_lock)
                Console.WriteLine($"{count} {ReportData.Clean(p.File)}  {result}");
        }
    }
}
