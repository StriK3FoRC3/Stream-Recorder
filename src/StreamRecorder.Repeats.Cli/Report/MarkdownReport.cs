using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Report;

/// <summary>The repeat sets as short plain text, at most 40 lines.</summary>
internal static class MarkdownReport
{
    private const int MaxLines = 32;

    public static string Render(ScanReport report)
    {
        var data = new ReportData(report);
        string warned = data.Warned.Count == 0 ? "" : string.Create(CultureInfo.InvariantCulture,
            $" Sets with a warning: {data.Warned.Count} (see report.html).");
        var lines = new List<string> { "# Repeated DJ sets", "", $"**{data.Headline}**", "", $"{data.Checks}. Waiting loops do not count.{warned}", "" };

        List<string> found = data.HasScores
            ? data.Repeats.Select(set => SetLine(data, set)).ToList()
            : data.SameDj.Select(pair => PairLine(data, pair)).ToList();
        if (!data.HasScores)
            lines.AddRange(["This report.json is old. Set scores are missing. These are the pairs.", ""]);
        // The test block takes two lines of the limit.
        int max = data.Cross.Count == 0 ? MaxLines : MaxLines - 2;
        lines.AddRange(found.Take(max));
        if (found.Count > max)
            lines.Add($"- ... {found.Count - max} more in report.html");
        // Only a test run (--cross-dj) has such pairs.
        if (data.Cross.Count > 0)
        {
            lines.AddRange(["", string.Create(CultureInfo.InvariantCulture,
                $"<details><summary>Test data: different DJs</summary>Pairs: {data.Cross.Count}. See report.html.</details>")]);
        }

        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    private static string SetLine(ReportData data, SetInfo set)
    {
        string why = data.Sources(set).FirstOrDefault() ?? ReportData.Within(set) ?? ReportData.PlayedBefore(set);
        if (ReportData.WaitingLoop(set) is { } loop)
            why += $". {loop}";
        return $"- {Escape(set.Dj)}, {ReportData.Date(set)} ({TimeText.Clock(ReportData.Seconds(set.DurationSeconds))}): " +
               $"{CompareCommand.Percent(ReportData.Fraction(set.Repeat!.Fraction))}" +
               $". {why}";
    }

    private static string PairLine(ReportData data, PairResult pair)
    {
        SetInfo a = data.Set(pair.A), b = data.Set(pair.B);
        return $"- {pair.Verdict}: {Escape(a.Dj)}, {ReportData.Date(a)} + {ReportData.Date(b)}. " +
               $"Shared {CompareCommand.Percent(ReportData.Fraction(pair.FractionA))} / " +
               $"{CompareCommand.Percent(ReportData.Fraction(pair.FractionB))}.";
    }

    // Markdown viewers may render raw HTML and make links, and names come from disk.
    internal static string Escape(string text)
    {
        var plain = new StringBuilder();
        foreach (char c in ReportData.Clean(text))
        {
            if (c == '<') { plain.Append("&lt;"); continue; }
            if (c == '&') { plain.Append("&amp;"); continue; }
            if (c == '@') { plain.Append("&#64;"); continue; } // no mail links
            if (c is '\\' or '`' or '[' or ']' or '*' or '_' or '~')
                plain.Append('\\');
            plain.Append(c);
        }
        // "www." and "://" would become links. A leading "#", ">", "+", "-", "1." or "1)" would start a block.
        return Regex.Replace(plain.ToString(), @"(?<=www)\.|:(?=//)|(?<=^\s*\d+)[.)]|(?<=^\s*)[#>+\-]", @"\$0",
            RegexOptions.IgnoreCase);
    }
}
