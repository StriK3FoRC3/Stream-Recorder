using System.Globalization;
using System.Net;
using System.Text;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Report;

/// <summary>One self-contained HTML page. Everything that comes from disk goes through <see cref="E"/>.</summary>
internal static class HtmlReport
{
    private const string Style = """
        :root { color-scheme: dark; }
        body { margin: 0 auto; max-width: 960px; padding: 24px 16px 64px; background: #0f0d15; color: #ece9f5;
               font: 15px/1.45 "Segoe UI", system-ui, sans-serif; }
        h2 { font-size: 20px; margin: 40px 0 12px; padding-bottom: 4px; border-bottom: 2px solid #6000FF; }
        h3 { font-size: 16px; margin: 24px 0 6px; }
        h1 { font-size: 36px; font-weight: 700; margin: 8px 0; padding: 12px 18px; border-radius: 10px;
               background: linear-gradient(90deg, #6000FF, #B500FF); color: #fff; }
        .muted { color: #b8b2cc; }
        a { color: #d49cff; }
        .card { background: #1a1724; border: 1px solid #302a45; border-left: 4px solid #B500FF; border-radius: 8px;
                padding: 12px 14px; margin: 12px 0; }
        .badge { display: inline-block; background: #6000FF; color: #fff; border-radius: 4px; padding: 1px 8px;
                 font-size: 13px; font-weight: 600; margin-right: 8px; }
        table { border-collapse: collapse; width: 100%; }
        th, td { text-align: left; padding: 3px 12px 3px 0; border-bottom: 1px solid #2a2539; }
        th { color: #b8b2cc; font-weight: 600; font-size: 13px; }
        .repeat { color: #d49cff; font-weight: 600; }
        .pct { float: right; font-size: 36px; font-weight: 700; line-height: 1; color: #d49cff; }
        .card ul { margin: 8px 0 0; padding-left: 18px; }
        td.bar { width: 45%; }
        .key { display: inline-block; width: 10px; height: 10px; margin: 0 4px 0 10px; }
        .key.earlier { background: #B500FF; }
        .key.within { background: #c7adff; }
        .key.loop { background: #7d7d7d; }
        details { margin: 10px 0; }
        summary { cursor: pointer; color: #d49cff; }
        svg { display: block; width: 100%; height: auto; margin-top: 8px; }
        svg text { fill: #b8b2cc; font-size: 13px; }
        svg.mini { height: 14px; margin: 6px 0 0; }
        td svg.mini { margin: 0; }
        .earlier { fill: #B500FF; }
        .within { fill: #c7adff; }
        .loop { fill: #7d7d7d; }
        .track { fill: #2a2539; }
        .a { fill: #B500FF; }
        .b { fill: #c7adff; }
        .band { fill: #B500FF; fill-opacity: 0.22; }
        g:hover .band { fill-opacity: 0.55; }
        """;

    // Timeline layout, in SVG units.
    private const double Left = 20, Width = 970;

    public static string Render(ScanReport report)
    {
        var data = new ReportData(report);
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; ")
            .Append("style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<title>Repeated DJ sets</title>\n<style>\n").Append(Style).Append("\n</style>\n</head>\n<body>\n");

        Header(html, data);
        Repeats(html, data);
        PerDj(html, data);
        NotChecked(html, data);
        Warnings(html, data);
        // Only a test run (--cross-dj) has such pairs. Last on the page.
        Folded(html, data, "Test data: different DJs", data.Cross);

        return html.Append("</body>\n</html>\n").ToString();
    }

    private static void Header(StringBuilder html, ReportData data)
    {
        html.Append("<h1>").Append(E(data.Headline)).Append("</h1>\n")
            .Append("<div class=\"muted\">").Append(E(data.Checks)).Append("</div>\n");
        if (data.Repeats.Count > 0)
        {
            // The index is the one of the DJ's section; DJs with repeats come first.
            html.Append("<div>By DJ: ").AppendJoin(" · ", data.Djs
                    .Select((dj, i) => (dj.Key, Index: i, Count: data.Repeats.Count(s => dj.Contains(s))))
                    .Where(d => d.Count > 0)
                    .Select(d => $"<a href=\"#dj{d.Index}\">{Name(d.Key)}</a> {d.Count}"))
                .Append("</div>\n");
        }
        html.Append("<div class=\"muted\">Played before: Repeat 75 %+ · MostlyRepeat 40 %+ · PartlyRepeat 15 %+ · New less.")
            .Append(" PartlyRepeat and up also need 3 minutes.")
            .Append("<span class=\"key earlier\"></span>in an earlier set")
            .Append("<span class=\"key within\"></span>earlier in this set")
            .Append("<span class=\"key loop\"></span>waiting loop (does not count)</div>\n");
    }

    private static void Repeats(StringBuilder html, ReportData data)
    {
        html.Append("<h2>Repeats</h2>\n");
        if (!data.HasScores)
            html.Append("<p>This report.json is old. Set scores are missing. Scan again. The pairs are below.</p>\n");
        else if (data.Repeats.Count == 0)
            html.Append("<p>None.</p>\n");
        foreach (SetInfo set in data.Repeats)
            SetCard(html, data, set);
    }

    private static void SetCard(StringBuilder html, ReportData data, SetInfo set)
    {
        html.Append("<div class=\"card\" title=\"").Append(E(set.File)).Append("\">\n<div class=\"pct\">")
            .Append(CompareCommand.Percent(ReportData.Fraction(set.Repeat!.Fraction))).Append("</div>\n<div><strong>")
            .Append(Name(set.Dj)).Append("</strong></div>\n<div class=\"muted\">").Append(ReportData.Date(set))
            .Append(" · ").Append(Clock(set.DurationSeconds)).Append(" · ").Append(set.Repeat.Level).Append("</div>\n");
        MiniBar(html, set);

        const int shown = 3;
        List<string> lines = data.Sources(set);
        if (lines.Count > shown)
        {
            lines[shown - 1] += string.Create(CultureInfo.InvariantCulture, $" +{lines.Count - shown} more");
            lines.RemoveRange(shown, lines.Count - shown);
        }
        if (ReportData.Within(set) is { } within)
            lines.Add(within);
        if (lines.Count == 0)
            lines.Add(ReportData.PlayedBefore(set));
        if (ReportData.WaitingLoop(set) is { } loop)
            lines.Add(loop);
        if (!string.IsNullOrWhiteSpace(set.Warning))
            lines.Add($"Warning: {set.Warning}");
        html.Append("<ul>\n");
        foreach (string line in lines)
            html.Append("<li>").Append(E(line)).Append("</li>\n");
        html.Append("</ul>\n</div>\n");
    }

    // The set's own timeline, to scale, with the repeated ranges coloured and waiting loops grey.
    private static void MiniBar(StringBuilder html, SetInfo set)
    {
        double duration = ReportData.Seconds(set.DurationSeconds);
        if (set.Repeat is null || duration <= 0) return;

        html.Append("<svg class=\"mini\" viewBox=\"0 0 1000 14\" preserveAspectRatio=\"none\" role=\"img\" ")
            .Append("aria-label=\"Repeated parts and waiting loops of the set\">\n<rect class=\"track\" width=\"1000\" height=\"14\"/>\n");
        foreach (RepeatRange range in set.Repeat.Ranges)
        {
            double start = Math.Min(ReportData.Seconds(range.Start), duration);
            double end = Math.Min(ReportData.Seconds(range.End), duration);
            if (end <= start) continue;
            (string style, string label) = range.Kind switch
            {
                RangeKind.Loop => ("loop", "Waiting loop"),
                RangeKind.Within => ("within", "Earlier in this set"),
                _ => ("earlier", "In an earlier set"),
            };
            double x = Math.Min(999, start / duration * 1000);
            double width = Math.Max(1, end / duration * 1000 - x);
            html.Append(Invariant($"<rect class=\"{style}\" x=\"{x:0.#}\" width=\"{width:0.#}\" height=\"14\">"))
                .Append("<title>").Append(label).Append(": ").Append(Clock(start)).Append(" - ").Append(Clock(end))
                .Append("</title></rect>\n");
        }
        html.Append("</svg>\n");
    }

    private static void PerDj(StringBuilder html, ReportData data)
    {
        html.Append("<h2>Per DJ</h2>\n");
        for (int i = 0; i < data.Djs.Count; i++)
        {
            IGrouping<string, SetInfo> dj = data.Djs[i];
            html.Append("<h3 id=\"dj").Append(i).Append("\">").Append(Name(dj.Key)).Append("</h3>\n")
                .Append("<table>\n<tr><th>Date</th><th>Length</th><th>Level</th><th>Percent</th><th>Timeline</th></tr>\n");
            foreach (SetInfo set in dj.OrderBy(s => s.Started))
                SetRow(html, set);
            html.Append("</table>\n");
            Folded(html, data, "Pair timelines", data.SameDj.Where(p => data.IsOf(p, dj.Key)).ToList());
        }
    }

    private static void SetRow(StringBuilder html, SetInfo set)
    {
        bool ok = set.Status == SetStatus.Ok;
        SetRepeat? repeat = ok ? set.Repeat : null;
        string level = set.Status switch
        {
            SetStatus.Skipped => "skipped",
            SetStatus.Error => "failed",
            _ => repeat?.Level.ToString() ?? "-",
        };
        string style = repeat is { Level: RepeatLevel.Repeat or RepeatLevel.MostlyRepeat } ? "repeat" : "muted";
        html.Append("<tr title=\"").Append(E(set.File)).Append("\"><td>").Append(ReportData.Date(set))
            .Append("</td><td>").Append(ok ? Clock(set.DurationSeconds) : "-")
            .Append("</td><td class=\"").Append(style).Append("\">").Append(level);
        if (!string.IsNullOrWhiteSpace(set.Warning))
            html.Append("<div class=\"muted\">").Append(E(set.Warning)).Append("</div>");
        html.Append("</td><td>").Append(repeat is null ? "-" : CompareCommand.Percent(ReportData.Fraction(repeat.Fraction)))
            .Append("</td><td class=\"bar\">");
        if (repeat is not null)
            MiniBar(html, set);
        html.Append("</td></tr>\n");
    }

    private static void NotChecked(StringBuilder html, ReportData data)
    {
        html.Append("<h2>Skipped and failed files</h2>\n");
        if (data.NotChecked.Count == 0)
        {
            html.Append("<p class=\"muted\">None.</p>\n");
            return;
        }
        html.Append("<details>\n<summary>").Append(data.NotChecked.Count).Append(" files</summary>\n")
            .Append("<table>\n<tr><th>File</th><th>Reason</th></tr>\n");
        foreach (SetInfo set in data.NotChecked)
        {
            html.Append("<tr><td title=\"").Append(E(set.File)).Append("\">").Append(E(set.File)).Append("</td><td>")
                .Append(set.Status == SetStatus.Skipped ? "Skipped: " : "Failed: ").Append(E(set.Error)).Append("</td></tr>\n");
        }
        html.Append("</table>\n</details>\n");
    }

    private static void Warnings(StringBuilder html, ReportData data)
    {
        if (data.Warned.Count == 0) return;
        html.Append("<details>\n<summary>Sets with a warning (").Append(data.Warned.Count).Append(")</summary>\n")
            .Append("<table>\n<tr><th>File</th><th>Warning</th></tr>\n");
        foreach (SetInfo set in data.Warned)
        {
            html.Append("<tr><td title=\"").Append(E(set.File)).Append("\">").Append(E(set.File)).Append("</td><td>")
                .Append(E(set.Warning)).Append("</td></tr>\n");
        }
        html.Append("</table>\n</details>\n");
    }

    private static void Folded(StringBuilder html, ReportData data, string label, List<PairResult> pairs)
    {
        if (pairs.Count == 0) return;
        html.Append("<details>\n<summary>").Append(label).Append(" (").Append(pairs.Count).Append(")</summary>\n");
        foreach (PairResult pair in pairs)
            Card(html, data, pair);
        html.Append("</details>\n");
    }

    private static void Card(StringBuilder html, ReportData data, PairResult pair)
    {
        SetInfo a = data.Set(pair.A), b = data.Set(pair.B);
        string dj = pair.SameDj ? Name(a.Dj) : $"{Name(a.Dj)} / {Name(b.Dj)}";
        html.Append("<div class=\"card\">\n<div>");
        // An old report.json has no kind: do not make one up.
        if (data.HasScores)
            html.Append("<span class=\"badge\">").Append(pair.Kind).Append("</span>");
        html.Append("<strong>").Append(dj).Append("</strong> <span class=\"muted\">· ").Append(pair.Verdict)
            .Append(" · ").Append(ReportData.Order(pair));
        if (Speed(pair) is { } speed)
            html.Append(" · ").Append(speed);
        html.Append("</span></div>\n")
            .Append("<table>\n<tr><th></th><th>Date</th><th>Length</th><th>Shared</th><th>Percent</th></tr>\n");
        Row(html, "A", a, pair.SharedSecondsA, pair.FractionA);
        Row(html, "B", b, pair.SharedSecondsB, pair.FractionB);
        html.Append("</table>\n");
        Timeline(html, a, b, pair.Segments);
        html.Append("</div>\n");
    }

    // The median speed difference, weighted by segment length.
    private static string? Speed(PairResult pair)
    {
        List<Segment> segments = pair.Segments
            .Where(s => double.IsFinite(s.SpeedPercent) && Math.Abs(s.SpeedPercent) < 100)
            .OrderBy(s => s.SpeedPercent)
            .ToList();
        double half = segments.Sum(s => ReportData.Seconds(s.AEnd - s.AStart)) / 2, seen = 0;
        foreach (Segment s in segments)
        {
            seen += ReportData.Seconds(s.AEnd - s.AStart);
            if (seen < half) continue;
            double percent = s.SpeedPercent;
            return Math.Abs(percent) < 0.1
                ? "same speed"
                : Invariant($"B is {Math.Abs(percent):0.0} % {(percent > 0 ? "slower" : "faster")}");
        }
        return null;
    }

    private static void Row(StringBuilder html, string name, SetInfo set, double shared, double fraction) =>
        html.Append("<tr title=\"").Append(E(set.File)).Append("\"><td>").Append(name)
            .Append("</td><td>").Append(ReportData.Date(set))
            .Append("</td><td>").Append(Clock(set.DurationSeconds))
            .Append("</td><td>").Append(Clock(shared))
            .Append("</td><td>").Append(CompareCommand.Percent(ReportData.Fraction(fraction))).Append("</td></tr>\n");

    // Two bars to the same scale, A on top. Matched parts are joined by a band.
    private static void Timeline(StringBuilder html, SetInfo a, SetInfo b, IReadOnlyList<Segment> segments)
    {
        double lengthA = ReportData.Seconds(a.DurationSeconds), lengthB = ReportData.Seconds(b.DurationSeconds);
        double longest = Math.Max(1, Math.Max(lengthA, lengthB));
        double X(double seconds) => Left + Math.Clamp(ReportData.Seconds(seconds) / longest, 0, 1) * Width;

        html.Append("<svg viewBox=\"0 0 1000 96\" role=\"img\" aria-label=\"Timeline of A and B\">\n")
            .Append("<text x=\"2\" y=\"31\">A</text><text x=\"2\" y=\"73\">B</text>\n");
        Bar(html, 18, X(lengthA));
        Bar(html, 60, X(lengthB));
        html.Append("<text x=\"20\" y=\"13\">0:00:00</text><text x=\"20\" y=\"92\">0:00:00</text>\n");
        End(html, 13, X(lengthA), lengthA);
        End(html, 92, X(lengthB), lengthB);

        foreach (Segment s in segments)
        {
            if (!(double.IsFinite(s.AStart + s.AEnd + s.BStart + s.BEnd) && s.AEnd > s.AStart && s.BEnd > s.BStart))
                continue;
            double a0 = X(s.AStart), a1 = X(s.AEnd), b0 = X(s.BStart), b1 = X(s.BEnd);
            html.Append("<g><title>A ").Append(Clock(s.AStart)).Append(" - ").Append(Clock(s.AEnd))
                .Append(" = B ").Append(Clock(s.BStart)).Append(" - ").Append(Clock(s.BEnd))
                .Append("</title>")
                .Append(Invariant($"<polygon class=\"band\" points=\"{a0:0.#} 36 {a1:0.#} 36 {b1:0.#} 60 {b0:0.#} 60\"/>"))
                .Append(Invariant($"<rect class=\"a\" x=\"{a0:0.#}\" y=\"18\" width=\"{Math.Max(1, a1 - a0):0.#}\" height=\"18\"/>"))
                .Append(Invariant($"<rect class=\"b\" x=\"{b0:0.#}\" y=\"60\" width=\"{Math.Max(1, b1 - b0):0.#}\" height=\"18\"/>"))
                .Append("</g>\n");
        }
        html.Append("</svg>\n");
    }

    private static void Bar(StringBuilder html, int y, double end) =>
        html.Append(Invariant($"<rect class=\"track\" x=\"{Left}\" y=\"{y}\" width=\"{end - Left:0.#}\" height=\"18\"/>\n"));

    // The end time sits under the end of its bar, but never on top of the "0:00:00" label.
    private static void End(StringBuilder html, int y, double end, double seconds) =>
        html.Append(Invariant($"<text x=\"{Math.Max(end, 140):0.#}\" y=\"{y}\" text-anchor=\"end\">{TimeText.Clock(seconds)}</text>\n"));

    private static string Clock(double seconds) => TimeText.Clock(ReportData.Seconds(seconds));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // HtmlEncode leaves the backtick alone; encode it too.
    private static string E(string? text) => WebUtility.HtmlEncode(ReportData.Clean(text)).Replace("`", "&#96;");

    // A right-to-left name must not reorder the text around it.
    private static string Name(string dj) => $"<bdi>{E(dj)}</bdi>";
}
