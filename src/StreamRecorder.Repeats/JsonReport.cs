using System.Text.Json;
using System.Text.Json.Serialization;

namespace StreamRecorder.Repeats;

/// <summary>Content of report.json. A GUI will read it, so keep names and meaning stable.</summary>
public sealed record ScanReport(
    DateTime GeneratedUtc,
    string RecordingsFolder,
    MatchOptions Options,
    IReadOnlyList<SetInfo> Sets,
    IReadOnlyList<PairResult> Pairs,
    IReadOnlyList<DjGroup> Groups);

public static class JsonReport
{
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<SetStatus>(JsonNamingPolicy.CamelCase), // ok | skipped | error
            new JsonStringEnumConverter<Verdict>(), // SameSet, Contained, ...
            new JsonStringEnumConverter<PairKind>(), // SameRecording, SameTracks
            new JsonStringEnumConverter<RepeatLevel>(), // Repeat, MostlyRepeat, ...
            new JsonStringEnumConverter<RangeKind>(JsonNamingPolicy.CamelCase), // earlier | within | loop
        },
    };

    public static string Serialize(ScanReport report) => JsonSerializer.Serialize(report, Format);

    public static ScanReport Deserialize(string json) =>
        JsonSerializer.Deserialize<ScanReport>(json, Format) ?? throw new InvalidDataException("Empty report.");

    /// <summary>Writes a temp file first, so a reader never sees half a report.</summary>
    public static async Task SaveAsync(ScanReport report, string path, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, Serialize(report), cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    public static async Task<ScanReport> LoadAsync(string path, CancellationToken cancellationToken = default) =>
        Deserialize(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
}
