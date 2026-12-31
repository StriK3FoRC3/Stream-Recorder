using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Probers against local fakes on 127.0.0.1. Never touches a real stream site.</summary>
[Trait("Category", "Integration")]
public class ProberIntegrationTests
{
    private static HttpProber NewHttpProber() => new(HttpProber.CreateClient());

    [Fact]
    public async Task HttpProber_offline_401_then_live()
    {
        await using var server = new TestStreamServer();
        server.SetOffline("/live/dj.live.ts");
        var prober = NewHttpProber();

        var offline = await prober.ProbeAsync(server.Url("/live/dj.live.ts"), default);
        Assert.Equal(new ProbeResult(false, "HTTP 401"), offline);

        if (TestTools.Ffmpeg == null) return;
        server.SetLive("/live/dj.live.ts");
        var live = await ProbeUntilLive(prober, server.Url("/live/dj.live.ts"));
        Assert.Equal("Live", live.Detail);

        server.EndStream("/live/dj.live.ts");
        Assert.Equal(new ProbeResult(false, "HTTP 401"), await prober.ProbeAsync(server.Url("/live/dj.live.ts"), default));
    }

    [Fact]
    public async Task HttpProber_rejects_html_pages_short_bodies_and_errors()
    {
        await using var server = new TestStreamServer();
        server.SetFixed("/page", 200, "text/html", "<html>" + new string('x', 400) + "</html>");
        server.SetFixed("/sneaky", 200, "application/octet-stream", "<html>" + new string('x', 400) + "</html>");
        server.SetFixed("/short", 200, "video/mp2t", new string('x', 100));
        server.SetFixed("/gone", 404, "text/plain", "nope");
        var prober = NewHttpProber();

        Assert.Equal(new ProbeResult(false, "Web page, not a stream"), await prober.ProbeAsync(server.Url("/page"), default));
        Assert.Equal(new ProbeResult(false, "Web page, not a stream"), await prober.ProbeAsync(server.Url("/sneaky"), default));
        Assert.Equal(new ProbeResult(false, "No data"), await prober.ProbeAsync(server.Url("/short"), default));
        Assert.Equal(new ProbeResult(false, "HTTP 404"), await prober.ProbeAsync(server.Url("/gone"), default));
        Assert.Equal(new ProbeResult(false, "HTTP 404"), await prober.ProbeAsync(server.Url("/unknown"), default));
    }

    [Fact]
    public async Task HttpProber_accepts_a_body_of_188_bytes_and_a_m3u8_playlist()
    {
        await using var server = new TestStreamServer();
        server.SetFixed("/ts", 200, "video/mp2t", new string('G', 188));
        server.SetFixed("/live/index.m3u8", 200, "application/vnd.apple.mpegurl", "#EXTM3U\n#EXT-X-VERSION:3\n");
        server.SetFixed("/other/index.m3u8", 200, "text/plain", "hello world, this is not a playlist");
        var prober = NewHttpProber();

        Assert.True((await prober.ProbeAsync(server.Url("/ts"), default)).IsLive);
        Assert.True((await prober.ProbeAsync(server.Url("/live/index.m3u8"), default)).IsLive);
        Assert.False((await prober.ProbeAsync(server.Url("/other/index.m3u8"), default)).IsLive);
    }

    [Fact]
    public async Task HttpProber_reports_a_closed_port()
    {
        int port;
        await using (var server = new TestStreamServer()) port = server.Port;

        var result = await NewHttpProber().ProbeAsync($"http://127.0.0.1:{port}/x", default);

        Assert.False(result.IsLive);
        Assert.Equal("Connection refused", result.Detail);
    }

    [Fact]
    public async Task HttpProber_is_cancelled_by_the_caller()
    {
        await using var server = new TestStreamServer();
        using var cts = new CancellationTokenSource();
        server.SetFixed("/x", 401, "text/plain", "x");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewHttpProber().ProbeAsync(server.Url("/x"), cts.Token));
    }

    [Theory]
    [InlineData(200, true, "Live")]
    [InlineData(404, false, "RTSP 404")]
    public async Task RtspProber_reads_the_status_line(int status, bool live, string detail)
    {
        await using var server = new FakeRtspServer(status);

        var result = await new RtspProber().ProbeAsync(server.Url("/live/velvet"), default);

        Assert.Equal(new ProbeResult(live, detail), result);
        Assert.StartsWith("DESCRIBE rtsp://127.0.0.1:" + server.Port + "/live/velvet RTSP/1.0\r\n", server.LastRequest);
        Assert.Contains("CSeq: 1\r\n", server.LastRequest);
        Assert.Contains("User-Agent: StreamRecorder/", server.LastRequest);
        Assert.Contains("Accept: application/sdp\r\n", server.LastRequest);
    }

    [Fact]
    public async Task RtspProber_handles_rtspt_credentials_and_a_closed_port()
    {
        await using var server = new FakeRtspServer();
        var result = await new RtspProber().ProbeAsync($"rtspt://me:pw@127.0.0.1:{server.Port}/live/a", default);

        Assert.True(result.IsLive);
        Assert.DoesNotContain("pw@", server.LastRequest);
        Assert.Contains("Authorization: Basic " + Convert.ToBase64String("me:pw"u8), server.LastRequest);

        int port;
        await using (var closed = new FakeRtspServer()) port = closed.Port;
        Assert.Equal(new ProbeResult(false, "Connection refused"), await new RtspProber().ProbeAsync($"rtsp://127.0.0.1:{port}/a", default));
    }

    [Fact]
    public async Task RtspProber_times_out_when_the_server_says_nothing()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var watch = Stopwatch.StartNew();

            var result = await new RtspProber().ProbeAsync($"rtsp://127.0.0.1:{port}/a", default);

            Assert.Equal(new ProbeResult(false, "Timed out"), result);
            Assert.InRange(watch.Elapsed.TotalSeconds, 5, 10);
        }
        finally
        {
            listener.Stop();
        }
    }

    public static TheoryData<string, string, int> UnauthorizedBodies => new()
    {
        { "[bad http status code]:404", "{0} 401 (no stream)", 1 },
        { "[bad http status code]:429", "Server refused the check (429, too many requests)", 2 },
        { "[bad http status code]:403", "Server refused the check (403)", 2 },
        { "[bad http status code]:500", "{0} 401", 0 },
        { "secret text [bad http status code]:429", "{0} 401", 0 },
        { "[bad http status code]:404" + new string('x', 400), "{0} 401", 0 },
    };

    [Theory]
    [MemberData(nameof(UnauthorizedBodies))]
    public void A_401_body_is_read_as_one_of_the_known_reasons(string body, string detail, int answer)
    {
        foreach (var prefix in new[] { "HTTP", "RTSP" })
            Assert.Equal(new ProbeResult(false, string.Format(detail, prefix), Answer: (ProbeAnswer)answer),
                ProbeText.Unauthorized(body, prefix));
    }

    [Theory]
    [MemberData(nameof(UnauthorizedBodies))]
    public async Task HttpProber_reads_the_reason_of_a_401(string body, string detail, int answer)
    {
        await using var server = new TestStreamServer();
        server.SetFixed("/x", 401, "text/plain", body);

        var result = await NewHttpProber().ProbeAsync(server.Url("/x"), default);

        Assert.Equal(new ProbeResult(false, string.Format(detail, "HTTP"), Answer: (ProbeAnswer)answer), result);
    }

    [Theory]
    [MemberData(nameof(UnauthorizedBodies))]
    public async Task RtspProber_reads_the_reason_of_a_401_without_waiting_for_the_end(string body, string detail, int answer)
    {
        await using var server = new FakeRtspServer(401) { Body = body };
        var watch = Stopwatch.StartNew();

        var result = await new RtspProber().ProbeAsync(server.Url(), default);

        Assert.Equal(new ProbeResult(false, string.Format(detail, "RTSP"), Answer: (ProbeAnswer)answer), result);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 1.9);   // the server keeps the connection open
    }

    [Fact]
    public async Task HttpProber_keeps_the_plain_401_when_the_body_never_comes()
    {
        // FakeRtspServer is used as a plain TCP answerer: the HTTP client needs an HTTP status line.
        await using var server = new FakeRtspServer(401) { Protocol = "HTTP/1.1", Body = "[bad http status code]:404", HoldBody = true };
        var watch = Stopwatch.StartNew();

        var result = await NewHttpProber().ProbeAsync($"http://127.0.0.1:{server.Port}/x", default);

        Assert.Equal(new ProbeResult(false, "HTTP 401"), result);
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 8);
    }

    [Theory]
    [InlineData(null, true)]      // the body never comes
    [InlineData("", false)]       // no Content-Length
    [InlineData("abc", false)]
    [InlineData("-1", false)]
    [InlineData("100000", false)]
    public async Task RtspProber_keeps_the_plain_401_when_the_body_cannot_be_read(string? length, bool hold)
    {
        await using var server = new FakeRtspServer(401) { Body = "[bad http status code]:404", ContentLength = length, HoldBody = hold };
        var watch = Stopwatch.StartNew();

        var result = await new RtspProber().ProbeAsync(server.Url(), default);

        Assert.Equal(new ProbeResult(false, "RTSP 401"), result);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
    }

    [Fact]
    public async Task RtspProber_is_cancelled_by_the_caller_while_it_waits_for_a_401_body()
    {
        await using var server = new FakeRtspServer(401) { Body = "[bad http status code]:404", HoldBody = true };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RtspProber().ProbeAsync(server.Url(), cts.Token));
    }

    [FfmpegFact]
    public async Task FfmpegProber_sees_offline_then_live()
    {
        await using var server = new TestStreamServer();
        server.SetOffline("/live/dj");
        var prober = new FfmpegProber(() => TestTools.Ffmpeg);

        var offline = await prober.ProbeAsync(server.Url("/live/dj"), default);
        Assert.False(offline.IsLive);
        Assert.Contains("401", offline.Detail);

        server.SetLive("/live/dj");
        var live = await ProbeUntilLive(prober, server.Url("/live/dj"));
        Assert.Equal("Live", live.Detail);
    }

    [FfmpegFact]
    public async Task FfmpegProber_without_ffmpeg_says_so()
    {
        var result = await new FfmpegProber(() => null).ProbeAsync("rtmp://127.0.0.1/a", default);
        Assert.Equal(new ProbeResult(false, "FFmpeg not found"), result);
    }

    [StreamlinkFact]
    public async Task StreamlinkProber_on_an_unsupported_local_page_is_not_live()
    {
        await using var server = new TestStreamServer();
        server.SetFixed("/page", 200, "text/html", "<html>nothing here</html>");
        using var dir = new TempDir();
        var prober = new StreamlinkProber(new AppPaths(dir.Path), () => TestTools.Streamlink);

        var result = await prober.ProbeAsync(server.Url("/page"), default);

        Assert.False(result.IsLive);
        Assert.StartsWith("No plugin can handle URL", result.Detail);
        Assert.True(Directory.Exists(StreamlinkEnvironment.Home(new AppPaths(dir.Path))));
    }

    [Fact]
    public async Task Selector_probes_a_live_server_end_to_end()
    {
        await using var server = new TestStreamServer();
        server.SetOffline("/live/dj.live.ts");
        var selector = new ProberSelector(NewHttpProber(), new RtspProber(), new FfmpegProber(() => TestTools.Ffmpeg),
            new StreamlinkProber(new AppPaths(AppContext.BaseDirectory), () => null));
        var channel = new Channel { Name = "DJ", Url = server.Url("/live/dj.live.ts"), Recorder = RecorderChoice.Ffmpeg };

        Assert.Equal(new ProbeResult(false, "HTTP 401"), await selector.ProbeAsync(channel, new AppSettings(), default));
    }

    private static async Task<ProbeResult> ProbeUntilLive(IProber prober, string url)
    {
        // ffmpeg needs a moment to start producing data
        var end = DateTime.UtcNow.AddSeconds(30);
        ProbeResult result;
        do
        {
            result = await prober.ProbeAsync(url, default);
            if (result.IsLive) return result;
            await Task.Delay(300);
        } while (DateTime.UtcNow < end);
        Assert.Fail("the stream never became live: " + result.Detail);
        return result;
    }
}
