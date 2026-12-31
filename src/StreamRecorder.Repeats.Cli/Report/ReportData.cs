using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Report;

/// <summary>What both report formats need from a scan result.</summary>
internal sealed partial class ReportData
{
    private readonly Dictionary<int, SetInfo> _sets = [];

    public ReportData(ScanReport report)
    {
        foreach (SetInfo set in report.Sets)
            _sets[set.Id] = set;

        // A report.json can be edited by hand: ignore pairs that point nowhere.
        List<PairResult> pairs = report.Pairs.Where(p => _sets.ContainsKey(p.A) && _sets.ContainsKey(p.B)).ToList();
        SameDj = Strongest(pairs.Where(p => p.SameDj));
        Cross = Strongest(pairs.Where(p => !p.SameDj));
        Checked = report.Sets.Where(s => s.Status == SetStatus.Ok).ToList();
        NotChecked = report.Sets.Where(s => s.Status != SetStatus.Ok).ToList();
        Warned = report.Sets.Where(s => !string.IsNullOrWhiteSpace(s.Warning)).ToList();
        Repeats = Checked.Where(IsRepeat)
            .OrderByDescending(s => Fraction(s.Repeat!.Fraction))
            .ThenBy(s => s.Started)
            .ToList();
        Djs = report.Sets
            .GroupBy(s => s.Dj, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count(IsRepeat))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Pairs of one DJ, strongest first.</summary>
    public List<PairResult> SameDj { get; }
    public List<PairResult> Cross { get; }
    /// <summary>Sets that are Repeat or MostlyRepeat, highest fraction first.</summary>
    public List<SetInfo> Repeats { get; }
    /// <summary>DJs with the most repeats first.</summary>
    public List<IGrouping<string, SetInfo>> Djs { get; }
    public List<SetInfo> Checked { get; }
    public List<SetInfo> NotChecked { get; }
    /// <summary>Sets that were checked, but not all of them.</summary>
    public List<SetInfo> Warned { get; }

    /// <summary>False for a report.json from an older version: it has pairs, but no set scores.</summary>
    public bool HasScores => Checked.Count == 0 || Checked.Any(s => s.Repeat is not null);

    public SetInfo Set(int id) => _sets[id];

    public bool IsOf(PairResult pair, string dj) => Set(pair.A).Dj.Equals(dj, StringComparison.OrdinalIgnoreCase);

    public string Headline => !HasScores
        ? "Set scores are missing"
        : string.Create(CultureInfo.InvariantCulture,
            $"{Repeats.Count} of {Checked.Count} sets {(Repeats.Count == 1 ? "is a repeat" : "are repeats")}");

    public string Checks => string.Create(CultureInfo.InvariantCulture,
        $"{Djs.Count} DJs · {Checked.Count} sets · {Checked.Sum(s => Seconds(s.DurationSeconds)) / 3600:0.0} hours checked");

    /// <summary>One line per earlier set, strongest first.</summary>
    public List<string> Sources(SetInfo set) => (set.Repeat?.Sources ?? [])
        .Where(s => _sets.ContainsKey(s.SetId))
        .Select(s => $"{(s.Kind == PairKind.SameRecording ? "Same recording" : "Same tracks")} as " +
                     $"{Date(_sets[s.SetId])} ({Minutes(s.Seconds)})")
        .ToList();

    /// <summary>Null when the set repeats itself for 1 minute or less.</summary>
    public static string? Within(SetInfo set) =>
        set.Repeat is { } r && Seconds(r.WithinSetSeconds) > 60 ? $"Repeats itself: {Minutes(r.WithinSetSeconds)}" : null;

    /// <summary>Null when the set has 1 minute of waiting loop or less.</summary>
    public static string? WaitingLoop(SetInfo set) =>
        set.Repeat is { } r && Seconds(r.LoopSeconds) > 60 ? $"Waiting loop: {Minutes(r.LoopSeconds)}" : null;

    /// <summary>The reason when there is no earlier set to name and no long self repeat.</summary>
    public static string PlayedBefore(SetInfo set) => $"Played before: {Minutes(set.Repeat?.RepeatedSeconds ?? 0)}";

    /// <summary>
    /// For every text from disk that is shown. Takes the folders off drive and network paths, so a report can be shared.
    /// Control and invisible format characters can hide or reorder text: they become U+FFFD.
    /// U+200D stays, it joins emoji.
    /// </summary>
    public static string Clean(string? text)
    {
        var clean = new StringBuilder();
        string plain = NetworkPath().Replace(DriveFolders().Replace(text ?? "", ""), match =>
        {
            string[] parts = match.Value.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 2 ? parts[^1] : "network path"; // server and share are not for others
        });
        foreach (Rune rune in plain.EnumerateRunes())
        {
            bool hidden = Rune.IsControl(rune) ||
                          (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format && rune.Value != 0x200D);
            clean.Append(hidden ? "\uFFFD" : rune.ToString());
        }
        return clean.ToString();
    }

    // The optional start is the long path form "\\?\C:\".
    [GeneratedRegex(@"(?:\\\\[?.]\\)?(?<![A-Za-z])[A-Za-z]:[\\/]+(?:[^\\/:*?""<>|\r\n]+[\\/]+)*")]
    private static partial Regex DriveFolders();

    // The same pattern as in FfmpegRunner, one line at most.
    [GeneratedRegex(@"(?:\\\\|(?<![\w:/])//)[^\\/\s'""]+(?:[\\/](?:(?!['\s](?:\\\\|//))[^\\/:*?""<>|\r\n])+)+[\\/]?")]
    private static partial Regex NetworkPath();

    // Numbers from a report.json can be anything.
    public static double Seconds(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1e7) : 0;

    public static double Fraction(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    public static string Date(SetInfo set) => set.Started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string Order(PairResult pair) => pair.SameOrder ? "same order" : "different order";

    private static string Minutes(double seconds) => string.Create(CultureInfo.InvariantCulture,
        $"{Math.Max(1, Math.Round(Seconds(seconds) / 60)):0} min");

    private static bool IsRepeat(SetInfo set) =>
        set.Status == SetStatus.Ok && set.Repeat is { Level: RepeatLevel.Repeat or RepeatLevel.MostlyRepeat };

    private static List<PairResult> Strongest(IEnumerable<PairResult> pairs) =>
        pairs.OrderByDescending(p => p.Verdict).ThenByDescending(p => Math.Max(p.SharedSecondsA, p.SharedSecondsB)).ToList();
}
