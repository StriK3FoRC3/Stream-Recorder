using System.Globalization;
using System.Text.Json;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Commands;

internal sealed class ReportCommand(long maxBytes = ReportCommand.MaxBytes) : ICommand
{
    private const long MaxBytes = 100 * 1024 * 1024;

    public string Name => "report";

    public string Usage => "repeats report <report.json> [--out <dir>]";

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        Arguments arguments = Arguments.Parse(args, ["--out"]);
        if (arguments.Positional.Count != 1)
            throw new UsageException("Give one report.json file.");
        string file = Path.GetFullPath(arguments.Positional[0]);
        if (!File.Exists(file))
            throw new UsageException($"File not found: {file}");
        string folder = Path.GetFullPath(arguments.Value("--out") ?? Path.GetDirectoryName(file)!);
        if (new FileInfo(file).Length > maxBytes)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"report.json is too large. The limit is {maxBytes / (1024.0 * 1024):0.##} MB."));
        }

        ScanReport report;
        try
        {
            report = await JsonReport.LoadAsync(file, cancellationToken);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Not a report.json: {e.Message}");
        }
        if (report.Sets is null || report.Pairs is null ||
            report.Sets.Any(s => s?.Dj is null || s.File is null || s.Repeat is { Ranges: null } or { Sources: null }) ||
            report.Sets.Any(s => s.Repeat is { } r && (r.Ranges.Any(x => x is null) || r.Sources.Any(x => x is null))) ||
            report.Pairs.Any(p => p?.Segments is null || p.ReverseSegments is null ||
                                 p.Segments.Any(x => x is null)))
        {
            throw new InvalidDataException("Not a report.json: parts are missing.");
        }

        await ReportFiles.WriteAsync(report, folder, cancellationToken);
        Console.WriteLine($"Report: {Path.Combine(folder, "report.html")}");
        return 0;
    }
}
