using System.Text;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>User name and password of an http link in the fast live check. Local fakes on 127.0.0.1 only.</summary>
[Trait("Category", "Integration")]
public class FullCheckHttpAuthTests
{
    // FakeRtspServer is used as a plain TCP answerer: the HTTP client needs an HTTP status line.
    private static FakeRtspServer LiveServer() => new() { Protocol = "HTTP/1.1", Body = new string('G', 188) };

    private static string Header(string credentials) =>
        "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)) + "\r\n";

    [Theory]
    [InlineData("me:pw", "me:pw")]
    [InlineData("me%40home:p%3Aw%2F%20%C3%BC", "me@home:p:w/ \u00fc")]   // percent-decoded
    [InlineData("me:", "me:")]
    [InlineData("me", "me:")]
    public async Task HttpProber_sends_the_credentials_of_the_link(string userInfo, string sent)
    {
        await using var server = LiveServer();

        var result = await new HttpProber(HttpProber.CreateClient()).ProbeAsync($"http://{userInfo}@127.0.0.1:{server.Port}/live.ts", default);

        Assert.Equal(new ProbeResult(true, "Live"), result);
        Assert.Contains(Header(sent), server.LastRequest);
        Assert.StartsWith("GET /live.ts HTTP/1.1\r\n", server.LastRequest);
        Assert.DoesNotContain(userInfo + "@", server.LastRequest);
    }

    [Fact]
    public async Task HttpProber_sends_no_credentials_for_a_link_without_them()
    {
        await using var server = LiveServer();
        using var client = HttpProber.CreateClient();
        var prober = new HttpProber(client);

        await prober.ProbeAsync($"http://me:pw@127.0.0.1:{server.Port}/a.ts", default);
        Assert.Contains("Authorization:", server.LastRequest);

        await prober.ProbeAsync($"http://127.0.0.1:{server.Port}/b.ts", default);   // same shared client
        Assert.StartsWith("GET /b.ts ", server.LastRequest);
        Assert.DoesNotContain("Authorization:", server.LastRequest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("other:secret@")]   // a login the server put into the redirect was not typed by the user
    public async Task HttpProber_sends_no_credentials_after_a_redirect(string inRedirect)
    {
        await using var target = LiveServer();
        await using var first = new FakeRtspServer(302)
        {
            Protocol = "HTTP/1.1",
            ContentLength = $"0\r\nLocation: http://{inRedirect}127.0.0.1:{target.Port}/moved.ts",
        };

        var result = await new HttpProber(HttpProber.CreateClient()).ProbeAsync($"http://me:pw@127.0.0.1:{first.Port}/live.ts", default);

        Assert.True(result.IsLive);
        Assert.Contains(Header("me:pw"), first.LastRequest);
        Assert.StartsWith("GET /moved.ts ", target.LastRequest);
        Assert.DoesNotContain("Authorization:", target.LastRequest);
    }

    [Fact]
    public async Task HttpProber_does_not_show_the_credentials_when_the_login_is_wrong()
    {
        await using var server = new TestStreamServer();
        server.SetOffline("/live.ts");

        var result = await new HttpProber(HttpProber.CreateClient()).ProbeAsync($"http://me:pw@127.0.0.1:{server.Port}/live.ts", default);

        Assert.Equal(new ProbeResult(false, "HTTP 401"), result);
    }
}
