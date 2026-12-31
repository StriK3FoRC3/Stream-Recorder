using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Same DJ only, set warnings, and names that must stay plain text.</summary>
public class SameDjReportTests
{
    private static ScanReport Report(string dj = "DJ", string? warning = null, params PairResult[] pairs)
    {
        SetInfo Set(int id, string name) => new(
            id, name, $"{id}.mkv", $"{id}.mkv", new DateTime(2026, 12, id), 3600, SetStatus.Ok, null)
        {
            Repeat = new SetRepeat(RepeatLevel.MostlyRepeat, 1800, 0.5, 1800, 0, [], []),
            Warning = id == 1 ? warning : null,
        };
        return new ScanReport(DateTime.UtcNow, "x", new MatchOptions(), [Set(1, dj), Set(2, "Other")], pairs, []);
    }

    private static readonly PairResult Cross =
        new(1, 2, false, Verdict.Contained, 1800, 1800, 0.9, 0.5, true, 0.05, [new Segment(0, 900, 0, 900, 0.05)]);

    [Fact]
    public void Nothing_about_other_DJs_without_such_pairs()
    {
        foreach (string text in (string[])[HtmlReport.Render(Report()), MarkdownReport.Render(Report())])
        {
            Assert.DoesNotContain("different DJs", text);
            Assert.DoesNotContain("Across DJs", text);
        }
    }

    [Fact]
    public void Pairs_of_different_DJs_are_folded_at_the_very_end()
    {
        string html = HtmlReport.Render(Report(warning: "w", pairs: Cross));

        int block = html.IndexOf("<details>\n<summary>Test data: different DJs (1)</summary>", StringComparison.Ordinal);
        Assert.True(block > html.IndexOf("Sets with a warning", StringComparison.Ordinal));
        Assert.EndsWith("</div>\n</details>\n</body>\n</html>\n", html);
        Assert.EndsWith("<details><summary>Test data: different DJs</summary>Pairs: 1. See report.html.</details>\n",
            MarkdownReport.Render(Report(pairs: Cross)));
    }

    [Fact]
    public void A_warning_is_shown_on_the_card_in_the_table_and_in_its_list()
    {
        string html = HtmlReport.Render(Report(warning: "Only <the> first 24 hours were checked."));
        const string shown = "Only &lt;the&gt; first 24 hours were checked.";

        Assert.Contains($"<li>Warning: {shown}</li>", html);
        Assert.Contains($"<div class=\"muted\">{shown}</div></td>", html);
        Assert.Contains("<summary>Sets with a warning (1)</summary>", html);
        Assert.Contains($"<td title=\"1.mkv\">1.mkv</td><td>{shown}</td>", html);
    }

    [Fact]
    public void A_json_without_warning_renders()
    {
        string json = JsonReport.Serialize(Report()).Replace("\"warning\": null", "\"unused\": null");
        Assert.DoesNotContain("\"warning\"", json);

        Assert.DoesNotContain("warning", HtmlReport.Render(JsonReport.Deserialize(json)));
    }

    [Theory]
    [InlineData("someone@example.org", "someone&#64;example.org")]
    [InlineData("# Title", @"\# Title")]
    [InlineData("> quote", @"\> quote")]
    [InlineData("+ item", @"\+ item")]
    [InlineData("- item", @"\- item")]
    [InlineData("12. item", @"12\. item")]
    [InlineData("A-B #1 2.0", "A-B #1 2.0")]
    public void Markdown_names_stay_plain_text(string name, string expected)
    {
        Assert.Equal(expected, MarkdownReport.Escape(name));
        Assert.Contains($"- {expected}, ", MarkdownReport.Render(Report(name)));
    }

    [Theory]
    [InlineData(@"\\nas\music\DJ sets\a set.mkv", "a set.mkv")]
    [InlineData(@"Error opening '\\nas\My Music\Tom's set.mkv': bad", "Error opening 'Tom's set.mkv': bad")]
    [InlineData(@"\\nas\music: not found", "network path: not found")]
    [InlineData(@"\\?\C:\x\a.mkv", "a.mkv")]
    [InlineData(@"\\?\UNC\nas\music\a.mkv", "a.mkv")]
    public void Network_paths_are_cut_to_the_file_name(string text, string expected) =>
        Assert.Equal(expected, ReportData.Clean(text));

    [Fact]
    public void Console_names_are_cleaned()
    {
        ScanReport report = Report("A\u001BB");

        List<string> lines = ScanCommand.Summary(report).ToList();

        Assert.Contains(lines, line => line.StartsWith("A\uFFFDB  (1 sets", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains('\u001B'));
    }
}
