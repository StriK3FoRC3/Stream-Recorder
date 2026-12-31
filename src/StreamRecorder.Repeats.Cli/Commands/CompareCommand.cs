using System.Globalization;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Commands;

internal sealed class CompareCommand : ICommand
{
    public string Name => "compare";

    public string Usage => "repeats compare <fileA> <fileB> [--ffmpeg <path>] [--cache <dir>]";

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        Arguments arguments = Arguments.Parse(args, ["--ffmpeg", "--cache"]);
        if (arguments.Positional.Count != 2)
            throw new UsageException("Give two files.");
        foreach (string file in arguments.Positional)
        {
            if (!File.Exists(file)) throw new UsageException($"File not found: {file}");
        }

        var cache = new FingerprintCache(Locations.CacheDirectory(arguments), new Fingerprinter(Locations.Ffmpeg(arguments)));
        (Fingerprint a, _) = await cache.GetAsync(arguments.Positional[0], cancellationToken);
        (Fingerprint b, _) = await cache.GetAsync(arguments.Positional[1], cancellationToken);
        PairMatch match = SetMatcher.Compare(a, b, new MatchOptions(), cancellationToken);

        Console.WriteLine($"A  {TimeText.Clock(a.DurationSeconds)}  {ReportData.Clean(Path.GetFileName(arguments.Positional[0]))}");
        Console.WriteLine($"B  {TimeText.Clock(b.DurationSeconds)}  {ReportData.Clean(Path.GetFileName(arguments.Positional[1]))}");
        Console.WriteLine($"Verdict: {match.Verdict}");
        Console.WriteLine($"Shared: A {TimeText.Clock(match.SharedSecondsA)} ({Percent(match.FractionA)}), " +
                          $"B {TimeText.Clock(match.SharedSecondsB)} ({Percent(match.FractionB)})");
        foreach (Segment s in match.Segments)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"A {TimeText.Clock(s.AStart)}-{TimeText.Clock(s.AEnd)} = B {TimeText.Clock(s.BStart)}-{TimeText.Clock(s.BEnd)}  BER {s.BitError:0.00}"));
        }
        return 0;
    }

    // Rounded down, so a percent never reaches a level limit that the set did not reach.
    // The small addition keeps 0.29 at 29 (0.29 * 100 is 28.999999999999996).
    internal static string Percent(double fraction) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(fraction * 100 + 1e-9):0} %");
}
