using System.Globalization;
using System.Text;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Eval;

internal sealed record EvalSource(int Number, string Dj, string Path, double DurationSeconds, string FillerDj, string FillerPath);

/// <summary>One source against one of its own variants.</summary>
internal sealed record EvalRow(
    int Source,
    string Variant,
    double ExpectedSeconds,
    double FoundSeconds,
    double Recall,
    double SpillSeconds,
    double SharedFractionB,
    double? MeanBitError,
    int Segments,
    Verdict Verdict,
    double? AcceptedP50,
    double? AcceptedP90,
    double? AcceptedMax,
    double? RejectedP10,
    double? RejectedP50,
    IReadOnlyList<Placement> Truth,
    IReadOnlyList<Segment> Matches);

/// <summary>One variant, averaged over the sources.</summary>
internal sealed record EvalAverage(
    string Variant,
    double ExpectedSeconds,
    double FoundSeconds,
    double Recall,
    double MinRecall,
    double SpillSeconds,
    double SharedFractionB,
    double? MeanBitError,
    double Segments,
    double? AcceptedP50,
    double? AcceptedP90,
    double? AcceptedMax,
    double? RejectedP50,
    string Verdicts);

/// <summary>A pair that should share nothing.</summary>
internal sealed record NegativePair(
    string A,
    string B,
    double SharedSecondsA,
    double SharedSecondsB,
    Verdict Verdict,
    double? RejectedMin,
    IReadOnlyList<Segment> Matches);

internal sealed record NegativeSummary(
    int Pairs,
    int PairsWithShared,
    double LargestSharedSeconds,
    string? LargestPair,
    Verdict WorstVerdict,
    double? RejectedMin,
    double? RejectedP1,
    double? RejectedP10,
    int AcceptedChunks,
    double? AcceptedMin,
    double? AcceptedP50);

internal sealed record EvalResult(
    DateTime GeneratedUtc,
    MatchOptions Options,
    IReadOnlyList<EvalSource> Sources,
    IReadOnlyList<EvalAverage> Average,
    NegativeSummary Negatives,
    IReadOnlyList<EvalRow> Rows,
    IReadOnlyList<NegativePair> NegativePairs);

internal static class EvalText
{
    private static readonly string[] Header =
    [
        "variant", "expected s", "found s", "recall", "min recall", "spill s", "shared B", "BER", "segments",
        "p50", "p90", "max", "rejected p50", "verdict",
    ];

    public static string Console(EvalResult result)
    {
        List<string[]> cells = [Header, .. result.Average.Select(Cells)];
        int[] widths = Enumerable.Range(0, Header.Length).Select(c => cells.Max(row => row[c].Length)).ToArray();
        var text = new StringBuilder();
        foreach (string[] row in cells)
        {
            // Name and verdict to the left, numbers to the right.
            text.AppendLine(string.Join("  ", row.Select((cell, c) =>
                c == 0 || c == row.Length - 1 ? cell.PadRight(widths[c]) : cell.PadLeft(widths[c]))).TrimEnd());
        }
        text.AppendLine();
        foreach (string line in Negatives(result.Negatives))
            text.AppendLine(line);
        return text.ToString();
    }

    public static string Markdown(EvalResult result)
    {
        var text = new StringBuilder();
        text.AppendLine("# Accuracy check").AppendLine();
        text.AppendLine(Invariant($"Made {result.GeneratedUtc:yyyy-MM-dd HH:mm} UTC.")).AppendLine();
        text.AppendLine("## Sources").AppendLine();
        foreach (EvalSource s in result.Sources)
        {
            text.AppendLine(Invariant(
                $"- {s.Number}: {Name(s.Path)} ({TimeText.Clock(s.DurationSeconds)}), other audio from {Name(s.FillerPath)}"));
        }

        text.AppendLine().AppendLine("## Same audio (averaged over the sources)").AppendLine();
        text.AppendLine("| " + string.Join(" | ", Header) + " |");
        text.AppendLine("|" + string.Concat(Header.Select((_, c) => c == 0 || c == Header.Length - 1 ? "---|" : "---:|")));
        foreach (EvalAverage row in result.Average)
            text.AppendLine("| " + string.Join(" | ", Cells(row)) + " |");

        text.AppendLine().AppendLine("- recall: share of the expected audio that was found.");
        text.AppendLine("- spill s: seconds found outside the expected audio.");
        text.AppendLine("- shared B: share of the test file that was found in the source.");
        text.AppendLine("- BER: bit error rate. 0 is equal. About 0.45 is unrelated.");
        text.AppendLine("- p50, p90, max: bit error rate of the accepted chunks.");
        text.AppendLine("- rejected p50: middle bit error rate of the test file chunks that did not match.");

        text.AppendLine().AppendLine("## Unrelated audio").AppendLine();
        string? pair = result.Negatives.LargestPair;
        NegativeSummary negatives = result.Negatives with { LargestPair = pair is null ? null : MarkdownReport.Escape(pair) };
        foreach (string line in Negatives(negatives))
            text.AppendLine("- " + line);
        return text.ToString();
    }

    private static string Name(string path) => MarkdownReport.Escape(Path.GetFileName(path));

    private static string[] Cells(EvalAverage r) =>
    [
        r.Variant,
        Invariant($"{r.ExpectedSeconds:0}"),
        Invariant($"{r.FoundSeconds:0}"),
        Invariant($"{r.Recall * 100:0.0} %"),
        Invariant($"{r.MinRecall * 100:0.0} %"),
        Invariant($"{r.SpillSeconds:0.0}"),
        Invariant($"{r.SharedFractionB * 100:0.0} %"),
        Ber(r.MeanBitError),
        Invariant($"{r.Segments:0.#}"),
        Ber(r.AcceptedP50),
        Ber(r.AcceptedP90),
        Ber(r.AcceptedMax),
        Ber(r.RejectedP50),
        r.Verdicts,
    ];

    private static string[] Negatives(NegativeSummary n) =>
    [
        Invariant($"Unrelated pairs checked: {n.Pairs}. Pairs with any shared time: {n.PairsWithShared}."),
        Invariant($"Largest wrongly shared time: {n.LargestSharedSeconds:0.0} s") +
            (n.LargestPair is null ? "." : $" ({n.LargestPair})."),
        $"Worst verdict: {n.WorstVerdict}.",
        $"Rejected chunk bit error rate: min {Ber(n.RejectedMin)}, p1 {Ber(n.RejectedP1)}, p10 {Ber(n.RejectedP10)}.",
        Invariant($"Single chunks that passed by chance (too short to count): {n.AcceptedChunks}") +
            (n.AcceptedChunks == 0 ? "." : $" (bit error rate min {Ber(n.AcceptedMin)}, p50 {Ber(n.AcceptedP50)})."),
    ];

    private static string Ber(double? value) => value is double v ? Invariant($"{v:0.000}") : "-";

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
