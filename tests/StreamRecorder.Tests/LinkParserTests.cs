using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class LinkParserTests
{
    // the sample of spec 4.1, tabs included
    private const string Sample =
        "Moonwave\thttps://stream.vrcdn.live/live/moonwave.live.ts\n" +
        "VelvetPaws\trtsp://stream.vrcdn.live/live/velvetpaws\n" +
        "Pixel`\t\trtsp://stream.vrcdn.live/live/pixel\n" +
        "Kiki ^ᆺ^\t\t https://stream.vrcdn.live/live/kiki.live.ts\n" +
        "TurboTheRaccoon\trtspt://stream.vrcdn.live/live/turbotheraccoon\n" +
        "captain bass\thttps://stream.vrcdn.live/live/captainbass.live.ts\n";

    [Fact]
    public void Parses_the_six_sample_lines_with_names_as_typed()
    {
        var result = LinkParser.Parse(Sample);

        Assert.Equal(0, result.Duplicates);
        Assert.Empty(result.Rejected);
        Assert.Equal(
        [
            new ParsedLink("Moonwave", "https://stream.vrcdn.live/live/moonwave.live.ts"),
            new ParsedLink("VelvetPaws", "rtsp://stream.vrcdn.live/live/velvetpaws"),
            new ParsedLink("Pixel`", "rtsp://stream.vrcdn.live/live/pixel"),
            new ParsedLink("Kiki ^ᆺ^", "https://stream.vrcdn.live/live/kiki.live.ts"),
            new ParsedLink("TurboTheRaccoon", "rtspt://stream.vrcdn.live/live/turbotheraccoon"),
            new ParsedLink("captain bass", "https://stream.vrcdn.live/live/captainbass.live.ts"),
        ], result.Links);
    }

    [Fact]
    public void Works_with_windows_line_breaks_and_a_byte_order_mark()
    {
        var result = LinkParser.Parse("\uFEFF" + Sample.Replace("\n", "\r\n"));
        Assert.Equal(6, result.Links.Count);
        Assert.Equal("Moonwave", result.Links[0].Name);
    }

    [Theory]
    [InlineData("DJ Foo - https://x.example/a.ts", "DJ Foo")]
    [InlineData("DJ Foo: https://x.example/a.ts", "DJ Foo")]
    [InlineData("DJ Foo | https://x.example/a.ts", "DJ Foo")]
    [InlineData("DJ Foo = https://x.example/a.ts", "DJ Foo")]
    [InlineData("DJ Foo, https://x.example/a.ts", "DJ Foo")]
    [InlineData("DJ Foo -:|=, \t https://x.example/a.ts", "DJ Foo")]
    [InlineData("DJ Foo https://x.example/a.ts", "DJ Foo")]
    public void Removes_trailing_separators_from_the_name(string line, string name) =>
        Assert.Equal(name, Assert.Single(LinkParser.Parse(line).Links).Name);

    [Fact]
    public void Derives_a_name_when_there_is_none()
    {
        var result = LinkParser.Parse(
            "https://stream.vrcdn.live/live/moonwave.live.ts\n" +
            "https://www.twitch.tv/SomeOne\n" +
            "https://www.youtube.com/@Chan\n" +
            "https://kick.com/kicker\n" +
            "https://example.com/a.ts\n");
        Assert.Equal(["moonwave", "SomeOne", "Chan", "kicker", "example.com"], result.Links.Select(l => l.Name));
    }

    [Fact]
    public void Ignores_blank_and_comment_lines_and_reports_other_lines()
    {
        var result = LinkParser.Parse("# my streams\n\n   \nthis has no link\nFoo\thttps://x.example/a.ts\nftp://x.example/file\n");
        Assert.Single(result.Links);
        Assert.Equal(["this has no link", "ftp://x.example/file"], result.Rejected);
    }

    [Fact]
    public void Counts_duplicates_against_earlier_lines_and_existing_channels()
    {
        var existing = new[] { StreamUrl.Normalize("rtsp://stream.vrcdn.live/live/pixel") };
        var result = LinkParser.Parse(
            "A\thttps://x.example/a.ts\n" +
            "B\tHTTPS://X.example/a.ts/\n" +
            "C\trtspt://stream.vrcdn.live/live/pixel\n" +
            "D\thttps://x.example/d.ts\n", existing);

        Assert.Equal(["A", "D"], result.Links.Select(l => l.Name));
        Assert.Equal(2, result.Duplicates);
    }

    [Fact]
    public void Rejects_lines_whose_link_is_invalid_and_hides_credentials()
    {
        var result = LinkParser.Parse("Foo\thttp://\nBar\thttps://user:pw@" + new string('a', 2100) + ".example/\n");
        Assert.Empty(result.Links);
        Assert.Equal(2, result.Rejected.Count);
        Assert.DoesNotContain("pw@", result.Rejected[1]);
    }

    [Fact]
    public void Enforces_the_size_limits()
    {
        Assert.Throws<UserInputException>(() => LinkParser.Parse(new string('x', LinkParser.MaxChars + 1)));
        Assert.Throws<UserInputException>(() => LinkParser.Parse(string.Concat(Enumerable.Repeat("\n", LinkParser.MaxLines))));
        LinkParser.Parse(string.Concat(Enumerable.Repeat("\n", LinkParser.MaxLines - 1)));
    }
}
