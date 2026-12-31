using System.Diagnostics;
using System.Text;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Logins in links: never shown or logged, and sent in the right form.</summary>
public class FullCheckSecurityTests
{
    [Theory]
    [InlineData("rtsp://user:p@ss@host", "rtsp://***@host")]
    [InlineData("rtsp://user:p@s@s@host:8554/a", "rtsp://***@host:8554/a")]
    [InlineData("http://user:p/w@host/a", "http://***@host/a")]
    [InlineData("http://user:/w@host/a", "http://user:/w@host/a")]   // an empty port: this is the host "user"
    [InlineData("http://user:12/w@host/a", "http://user:12/w@host/a")]   // host "user", port 12
    [InlineData("http://user:123456/w@host/a", "http://***@host/a")]   // no port is that high
    [InlineData("http://user:p#w@host/a", "http://***@host/a")]
    [InlineData("http://user:p?w@host/a", "http://***@host/a")]
    [InlineData("http://user:p@host/a@b", "http://***@host/a@b")]
    [InlineData("http://user@host/a", "http://***@host/a")]
    [InlineData("a http://u:p@one/x b http://v:q/r@two/y c", "a http://***@one/x b http://***@two/y c")]
    [InlineData("https://one.example/get?u=http://v:q@two/y", "https://one.example/get?u=http://***@two/y")]
    [InlineData("\"https://one.example/a\",\"https://v:q@two/y\"", "\"https://one.example/a\",\"https://***@two/y\"")]
    public void The_whole_login_is_hidden(string text, string expected)
    {
        Assert.Equal(expected, LinkMask.Credentials(text));   // the crash log
        Assert.Equal(expected, StreamUrl.Mask(text));
    }

    [Theory]
    [InlineData("https://www.youtube.com/@SomeOne")]
    [InlineData("https://www.youtube.com:443/@SomeOne/live")]
    [InlineData("https://x.example/a?mail=me@y.example")]
    [InlineData("https://x.example?mail=me@y.example")]
    [InlineData("http://[::1]:8080/@SomeOne")]
    [InlineData("http://[::1]/@SomeOne")]
    [InlineData("https://x.example: 401, ask me@y.example")]
    [InlineData("http://@host/a")]
    [InlineData("://")]
    [InlineData("http://")]
    [InlineData("")]
    public void Text_without_a_login_stays(string text) => Assert.Equal(text, StreamUrl.Mask(text));

    [Theory]
    [InlineData("://a:b/")]
    [InlineData("://a@b/")]
    [InlineData("://")]
    [InlineData("a:b/c")]
    [InlineData("@")]
    public void A_long_line_is_masked_quickly(string part)
    {
        var text = "http://" + string.Concat(Enumerable.Repeat(part, 1_000_000 / part.Length));
        var watch = Stopwatch.StartNew();
        StreamUrl.Mask(text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");   // milliseconds; minutes when the time grows with the square
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("me", "me:")]
    [InlineData("me:", "me:")]
    [InlineData("me:p%40w", "me:p@w")]
    public async Task RtspProber_sends_the_login_with_its_colon(string userInfo, string sent)
    {
        await using var server = new FakeRtspServer();

        var result = await new RtspProber().ProbeAsync($"rtsp://{userInfo}@127.0.0.1:{server.Port}/live/a", default);

        Assert.True(result.IsLive);
        Assert.Contains("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(sent)) + "\r\n", server.LastRequest);
    }
}
