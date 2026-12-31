using System.Globalization;
using System.Text.RegularExpressions;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

public class ReportTests
{
    private const string BadDj = "<script>alert(1)</script>";
    private const string BadFile = "a \"quoted\" & 'odd' ` name.mkv";

    private static ScanReport Sample()
    {
        SetInfo Set(int id, int day) => new(
            id, BadDj, BadFile, @"C:\x\" + BadFile, new DateTime(2026, 12, day, 20, 0, 0), 3600, SetStatus.Ok, null);
        var failed = new SetInfo(3, BadDj, BadFile, BadFile, new DateTime(2026, 12, 3), 0, SetStatus.Error, "<script>x</script>");
        var pair = new PairResult(1, 2, true, Verdict.Contained, 1800, 1800, 0.9, 0.5, false, 0.05,
            [new Segment(0, 900, 1800, 2700, 0.05), new Segment(900, 1800, 0, 900, 0.05)]);
        return new ScanReport(DateTime.UtcNow, @"C:\x", new MatchOptions(), [Set(1, 1), Set(2, 2), failed], [pair], []);
    }

    [Fact]
    public void Names_from_disk_are_encoded()
    {
        string html = HtmlReport.Render(Sample());

        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("\"quoted\"", html);
        Assert.DoesNotContain("`", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.Contains("title=\"a &quot;quoted&quot; &amp; &#39;odd&#39; &#96; name.mkv\"", html);
        Assert.DoesNotContain("<script", MarkdownReport.Render(Sample()));
    }

    [Fact]
    public void Pair_renders_its_segments()
    {
        string html = HtmlReport.Render(Sample());

        Assert.Contains("Set scores are missing", html);
        Assert.Contains("different order", html);
        Assert.Contains("<title>A 0:00:00 - 0:15:00 = B 0:30:00 - 0:45:00</title>", html);
        Assert.Contains("<title>A 0:15:00 - 0:30:00 = B 0:00:00 - 0:15:00</title>", html);
        Assert.Equal(2, html.Split("<polygon").Length - 1);
    }

    // The same sample with set scores: set 2 repeats set 1.
    private static ScanReport Scored()
    {
        ScanReport sample = Sample();
        var repeat = new SetRepeat(
            RepeatLevel.MostlyRepeat, 2160.5, 0.6, 1800, 360.5,
            [new RepeatRange(0, 1800, RangeKind.Earlier), new RepeatRange(1800, 2160.5, RangeKind.Within)],
            [new RepeatSource(1, 1800, PairKind.SameRecording), new RepeatSource(99, 60, PairKind.SameTracks)]);
        return sample with
        {
            Sets =
            [
                sample.Sets[0] with { Repeat = new SetRepeat(RepeatLevel.New, 0, 0, 0, 0, [], []) },
                sample.Sets[1] with { Repeat = repeat },
                sample.Sets[2],
            ],
        };
    }

    [Fact]
    public void Repeat_card_renders_its_ranges_and_sources()
    {
        string html = HtmlReport.Render(Scored());

        Assert.Contains("1 of 2 sets is a repeat", html);
        Assert.Contains("<div class=\"pct\">60 %</div>", html);
        Assert.Contains("<title>In an earlier set: 0:00:00 - 0:30:00</title>", html);
        Assert.Contains("<title>Earlier in this set: 0:30:00 - 0:36:00</title>", html);
        Assert.Contains("<li>Same recording as 2026-12-01 20:00 (30 min)</li>", html);
        Assert.Contains("<li>Repeats itself: 6 min</li>", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("`", html);
        Assert.Contains("2026-12-02 20:00 (1:00:00): 60 %. Same recording as 2026-12-01 20:00 (30 min)",
            MarkdownReport.Render(Scored()));
    }

    [Fact]
    public void Empty_result_says_so()
    {
        ScanReport scored = Scored();
        ScanReport none = scored with { Sets = [scored.Sets[0]], Pairs = [] };

        Assert.Contains("0 of 1 sets are repeats", HtmlReport.Render(none));
        Assert.Contains("0 of 1 sets are repeats", MarkdownReport.Render(none));
    }

    [Fact]
    public void German_culture_puts_no_decimal_comma_into_svg()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            string html = HtmlReport.Render(Scored());

            MatchCollection svgs = Regex.Matches(html, "<svg.*?</svg>", RegexOptions.Singleline);
            Assert.NotEmpty(svgs);
            Assert.All(svgs, svg => Assert.DoesNotMatch("=\"[^\"]*,[^\"]*\"", svg.Value));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Old_json_without_repeat_renders()
    {
        string json = JsonReport.Serialize(Sample()).Replace("\"repeat\": null", "\"unused\": null");
        Assert.DoesNotContain("\"repeat\"", json);
        ScanReport old = JsonReport.Deserialize(json);

        Assert.Contains("Set scores are missing", HtmlReport.Render(old));
        Assert.Contains("<polygon", HtmlReport.Render(old));
        Assert.Contains("Set scores are missing", MarkdownReport.Render(old));
        Assert.Contains("- Contained:", MarkdownReport.Render(old));
    }

    [Fact]
    public void Markdown_stays_short()
    {
        ScanReport sample = Scored();
        ScanReport many = sample with { Sets = Enumerable.Repeat(sample.Sets[1], 200).ToList() };

        Assert.True(MarkdownReport.Render(many).TrimEnd('\n').Split('\n').Length <= 40);
    }

    [Fact]
    public async Task Report_command_round_trips_a_json()
    {
        string folder = Directory.CreateTempSubdirectory("repeats-report").FullName;
        try
        {
            ScanReport sample = Sample();
            string json = Path.Combine(folder, "report.json");
            await JsonReport.SaveAsync(sample, json);

            Assert.Equal(0, await new ReportCommand().RunAsync([json], CancellationToken.None));

            Assert.Equal(HtmlReport.Render(sample), await File.ReadAllTextAsync(Path.Combine(folder, "report.html")));
            Assert.Equal(MarkdownReport.Render(sample), await File.ReadAllTextAsync(Path.Combine(folder, "report.md")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
