using System.Text.RegularExpressions;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>What a shared report may hold, and how the new set data is shown.</summary>
public class ReportSafetyTests
{
    private static ScanReport Report(string dj, string file, SetRepeat? repeat = null, string? error = null)
    {
        var set = new SetInfo(1, dj, file, @"C:\Share\Recordings\x\" + file, new DateTime(2026, 12, 1), 3600,
            error is null ? SetStatus.Ok : SetStatus.Error, error)
        { Repeat = repeat };
        return new ScanReport(DateTime.UtcNow, @"C:\Share\Recordings", new MatchOptions(), [set], [], []);
    }

    private static SetRepeat Repeat(double within = 0, double loop = 0) =>
        new(RepeatLevel.MostlyRepeat, 1800, 0.749, 1800, within,
            loop > 0 ? [new RepeatRange(0, loop, RangeKind.Loop)] : [], [])
        { LoopSeconds = loop };

    [Fact]
    public void No_output_holds_a_drive_path()
    {
        ScanReport[] reports =
        [
            Report(@"C:\dj", @"D:\Some Folder\a.mkv", Repeat()),
            Report("DJ", "a.mkv", error: @"Could not open C:\Share\My Recordings\DJ\a.mkv: bad data, see d:/logs/x.txt"),
        ];

        foreach (ScanReport report in reports)
        {
            Assert.DoesNotMatch("(?<![A-Za-z])[A-Za-z]:[\\\\/]", HtmlReport.Render(report));
            Assert.DoesNotMatch("(?<![A-Za-z])[A-Za-z]:[\\\\/]", MarkdownReport.Render(report));
        }
        Assert.Contains("Could not open a.mkv: bad data, see x.txt", HtmlReport.Render(reports[1]));
        Assert.Contains("<td title=\"a.mkv\">", HtmlReport.Render(reports[1]));
    }

    [Theory]
    [InlineData("\u202E")]
    [InlineData("\u2066")]
    [InlineData("\u200B")]
    [InlineData("\u001B")]
    public void Misleading_characters_are_replaced_for_display_only(string bad)
    {
        ScanReport report = Report($"A{bad}B", $"f{bad}.mkv", Repeat());

        foreach (string text in (string[])[HtmlReport.Render(report), MarkdownReport.Render(report)])
        {
            Assert.DoesNotContain(bad, text, StringComparison.Ordinal);
            Assert.Contains("A\uFFFDB", text, StringComparison.Ordinal);
        }
        Assert.Contains("<bdi>A\uFFFDB</bdi>", HtmlReport.Render(report));
        Assert.Equal($"A{bad}B", JsonReport.Deserialize(JsonReport.Serialize(report)).Sets[0].Dj);
    }

    [Fact]
    public void Joined_emoji_stay_joined()
    {
        const string joined = "\U0001F469\u200D\U0001F3A4";

        Assert.Equal(joined, ReportData.Clean(joined));
    }

    [Fact]
    public void Markdown_names_make_no_markup_or_link()
    {
        string text = MarkdownReport.Render(Report("a_b ~c~ &lt; www.x.org http://y.org", "a.mkv", Repeat()));

        Assert.Contains(@"a\_b \~c\~ &amp;lt; www\.x.org http\://y.org", text);
    }

    [Fact]
    public void Percent_is_rounded_down()
    {
        Assert.Equal("74 %", CompareCommand.Percent(0.749));
        Assert.Equal("29 %", CompareCommand.Percent(0.29));
        Assert.Equal("100 %", CompareCommand.Percent(1));
    }

    [Fact]
    public void Waiting_loop_is_drawn_and_named()
    {
        ScanReport report = Report("DJ", "a.mkv", Repeat(within: 61, loop: 600));
        string html = HtmlReport.Render(report);

        Assert.Contains("<rect class=\"loop\"", html);
        Assert.Contains("<title>Waiting loop: 0:00:00 - 0:10:00</title>", html);
        Assert.Contains("<li>Waiting loop: 10 min</li>", html);
        Assert.Contains("<li>Repeats itself: 1 min</li>", html);
        Assert.Contains("Waiting loop: 10 min", MarkdownReport.Render(report));
        Assert.Contains(ScanCommand.Summary(report), line => line.Contains("waiting loop 0:10:00"));
    }

    [Fact]
    public void Every_card_gives_a_reason()
    {
        string html = HtmlReport.Render(Report("DJ", "a.mkv", Repeat()));

        Assert.Contains("<li>Played before: 30 min</li>", html);
    }

    [Fact]
    public void Page_allows_only_its_own_style()
    {
        string html = HtmlReport.Render(Report("DJ", "a.mkv", Repeat()));

        Assert.Contains("<meta charset=\"utf-8\">\n<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; " +
                        "style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'\">", html);
        Assert.Single(Regex.Matches(html, "<style"));
        Assert.DoesNotContain(" style=", html);
    }
}
