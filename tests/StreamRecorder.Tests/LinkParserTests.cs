using System.Diagnostics;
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

    [Theory]
    [InlineData("DJ <https://twitch.tv/name>")]
    [InlineData("DJ https://twitch.tv/name,")]
    [InlineData("DJ (https://twitch.tv/name)")]
    [InlineData("DJ [https://twitch.tv/name].")]
    [InlineData("DJ \"https://twitch.tv/name\";")]
    public void Punctuation_around_a_link_is_not_part_of_it(string line)
    {
        var link = Assert.Single(LinkParser.Parse(line).Links);
        Assert.Equal("https://twitch.tv/name", link.Url);
        Assert.StartsWith("DJ", link.Name);
    }

    [Theory]
    [InlineData("DJ <https://twitch.tv/name>")]
    [InlineData("DJ (https://twitch.tv/name)")]
    [InlineData("DJ [https://twitch.tv/name]")]
    public void The_opening_bracket_is_not_part_of_the_name(string line) =>
        Assert.Equal("DJ", Assert.Single(LinkParser.Parse(line).Links).Name);

    [Theory]
    [InlineData("https://x.example/set_(1).ts")]
    [InlineData("https://x.example/set(1)")]
    [InlineData("https://x.example/a.ts?id=[2]")]
    public void A_bracket_that_opens_inside_the_link_stays(string url) =>
        Assert.Equal(url, Assert.Single(LinkParser.Parse($"DJ ({url})").Links).Url);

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

    [Theory]
    [InlineData("Foo\tftp://user:pw@x.example/a", "Foo\tftp://***@x.example/a")]   // a link type that is not supported
    [InlineData("Foo\trtsp://user:my pw@x.example/a", "Foo\trtsp://***@x.example/a")]   // refused because of the space
    [InlineData("ftp://my user:pw@x.example/a", "ftp://***@x.example/a")]
    [InlineData("Foo\thttp://user:p/w@x.example/a", "Foo\thttp://***@x.example/a")]
    public void A_refused_line_shows_no_credentials(string line, string shown)
    {
        var result = LinkParser.Parse(line);
        Assert.Empty(result.Links);
        Assert.Equal([shown], result.Rejected);
    }

    [Theory]
    [InlineData("ftp://user:pw@old.example https://new.example/a.ts", "ftp://***@old.example")]
    [InlineData("Moonwave ftp://user:my pw@old.example - https://new.example/a.ts", "Moonwave ftp://***@old.example")]   // a space in the password
    [InlineData("captain bass @ home https://new.example/a.ts", "captain bass @ home")]   // no link: the name stays as typed
    public void The_name_holds_no_credentials_of_another_link(string line, string name)
    {
        var link = Assert.Single(LinkParser.Parse(line).Links);
        Assert.Equal(new ParsedLink(name, "https://new.example/a.ts"), link);
    }

    [Theory]
    [InlineData(1, 1_000_000)]
    [InlineData(500, 1900)]   // under the length limit of a link, many lines
    public void Long_lines_of_brackets_are_read_quickly(int lines, int brackets)
    {
        var text = string.Join('\n', Enumerable.Repeat("http://a" + new string(')', brackets), lines));
        var watch = Stopwatch.StartNew();

        var result = LinkParser.Parse(text);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");   // far under a second; without the length limit the time grows with the square
        Assert.Equal(lines, result.Links.Count + result.Duplicates + result.Rejected.Count);
    }

    [Fact]
    public void Enforces_the_size_limits()
    {
        Assert.Throws<UserInputException>(() => LinkParser.Parse(new string('x', LinkParser.MaxChars + 1)));
        Assert.Throws<UserInputException>(() => LinkParser.Parse(string.Concat(Enumerable.Repeat("\n", LinkParser.MaxLines))));
        LinkParser.Parse(string.Concat(Enumerable.Repeat("\n", LinkParser.MaxLines - 1)));
    }
}
