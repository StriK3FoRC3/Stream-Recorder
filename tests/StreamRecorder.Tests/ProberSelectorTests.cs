using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class ProberSelectorTests
{
    private sealed class FakeProber(string name) : IProber
    {
        public string Name { get; } = name;
        public List<string> Urls { get; } = [];
        public int Running, MaxRunning;
        public TaskCompletionSource Gate { get; set; } = Done();
        public Exception? Throw { get; set; }

        public static TaskCompletionSource Done()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult();
            return tcs;
        }

        public async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
        {
            lock (Urls) Urls.Add(url);
            var now = Interlocked.Increment(ref Running);
            lock (this) MaxRunning = Math.Max(MaxRunning, now);
            try
            {
                await Gate.Task.WaitAsync(ct);
                if (Throw != null) throw Throw;
                return new ProbeResult(true, Name);
            }
            finally { Interlocked.Decrement(ref Running); }
        }
    }

    private sealed class FakeCheck(bool? answer) : IStreamlinkUrlCheck
    {
        public bool? CanHandle(string url) => answer;
    }

    private readonly FakeProber _http = new("http"), _rtsp = new("rtsp"), _ffmpeg = new("ffmpeg"), _streamlink = new("streamlink");

    private ProberSelector Selector(IStreamlinkUrlCheck? check = null) => new(_http, _rtsp, _ffmpeg, _streamlink, check);

    [Theory]
    [InlineData("https://stream.vrcdn.live/live/a.live.ts", RecorderChoice.Auto, LiveCheckMode.Fast, "http")]
    [InlineData("http://example.com/x.m3u8", RecorderChoice.Auto, LiveCheckMode.Fast, "http")]
    [InlineData("rtsp://stream.vrcdn.live/live/a", RecorderChoice.Auto, LiveCheckMode.Fast, "rtsp")]
    [InlineData("rtspt://stream.vrcdn.live/live/a", RecorderChoice.Auto, LiveCheckMode.Fast, "rtsp")]
    [InlineData("rtsps://example.com/a", RecorderChoice.Auto, LiveCheckMode.Fast, "rtsp")]
    [InlineData("rtmp://example.com/a/b", RecorderChoice.Auto, LiveCheckMode.Fast, "ffmpeg")]
    [InlineData("srt://example.com:9000", RecorderChoice.Auto, LiveCheckMode.Fast, "ffmpeg")]
    [InlineData("https://stream.vrcdn.live/live/a.live.ts", RecorderChoice.Auto, LiveCheckMode.Ffmpeg, "ffmpeg")]
    [InlineData("rtsp://stream.vrcdn.live/live/a", RecorderChoice.Auto, LiveCheckMode.Ffmpeg, "ffmpeg")]
    [InlineData("https://www.twitch.tv/foo", RecorderChoice.Auto, LiveCheckMode.Fast, "streamlink")]
    [InlineData("https://www.twitch.tv/foo", RecorderChoice.Auto, LiveCheckMode.Ffmpeg, "streamlink")]
    [InlineData("https://www.twitch.tv/foo", RecorderChoice.Ffmpeg, LiveCheckMode.Fast, "http")]
    [InlineData("https://example.com/a.ts", RecorderChoice.Streamlink, LiveCheckMode.Fast, "streamlink")]
    public void Picks_the_prober_for_the_link_and_the_mode(string url, RecorderChoice recorder, LiveCheckMode mode, string expected) =>
        Assert.Equal(expected, ((FakeProber)Selector().Select(url, recorder, mode)).Name);

    [Fact]
    public void Uses_the_streamlink_answer_for_unknown_pages()
    {
        Assert.Same(_streamlink, Selector(new FakeCheck(true)).Select("https://example.com/watch/x", RecorderChoice.Auto, LiveCheckMode.Fast));
        Assert.Same(_http, Selector(new FakeCheck(false)).Select("https://example.com/watch/x", RecorderChoice.Auto, LiveCheckMode.Fast));
    }

    [Fact]
    public async Task Probes_a_channel_with_the_right_url()
    {
        var channel = new Channel { Name = "Pixel", Url = "https://stream.vrcdn.live/live/pixel.live.ts" };

        var result = await Selector().ProbeAsync(channel, new AppSettings(), default);

        Assert.Equal(new ProbeResult(true, "http"), result);
        Assert.Equal([channel.Url], _http.Urls);
    }

    [Fact]
    public async Task An_invalid_link_is_not_live_with_a_reason()
    {
        var result = await Selector().ProbeAsync(new Channel { Url = "file:///x" }, new AppSettings(), default);
        Assert.False(result.IsLive);
        Assert.Equal("This link type is not supported.", result.Detail);
    }

    [Fact]
    public async Task A_prober_that_throws_gives_not_live_without_credentials()
    {
        _http.Throw = new InvalidOperationException("boom at rtsp://user:pw@host/x");
        var result = await Selector().ProbeAsync(new Channel { Url = "https://h/a.ts" }, new AppSettings(), default);
        Assert.False(result.IsLive);
        Assert.Equal("boom at rtsp://***@host/x", result.Detail);
    }

    [Fact]
    public async Task Cancelling_is_not_swallowed()
    {
        _http.Gate = new TaskCompletionSource();
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Selector().ProbeAsync(new Channel { Url = "https://h/a.ts" }, new AppSettings(), cts.Token));
    }

    [Fact]
    public async Task At_most_6_direct_probes_run_at_once_across_all_direct_probers()
    {
        var selector = Selector();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _http.Gate = _rtsp.Gate = gate;
        var urls = Enumerable.Range(0, 20).Select(i => i % 2 == 0 ? $"https://h/{i}.ts" : $"rtsp://h/{i}").ToList();

        var tasks = urls.Select(u => selector.ProbeAsync(new Channel { Url = u }, new AppSettings(), default)).ToList();
        await JsonStoreTests.WaitFor(() => _http.Running + _rtsp.Running == 6);
        await Task.Delay(150);

        Assert.Equal(6, _http.Running + _rtsp.Running);
        gate.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(20, _http.Urls.Count + _rtsp.Urls.Count);
    }

    [Fact]
    public async Task At_most_2_streamlink_probes_run_at_once_and_do_not_block_direct_ones()
    {
        var selector = Selector();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _streamlink.Gate = gate;

        var pages = Enumerable.Range(0, 6).Select(i => selector.ProbeAsync(new Channel { Url = $"https://twitch.tv/c{i}" }, new AppSettings(), default)).ToList();
        await JsonStoreTests.WaitFor(() => _streamlink.Running == 2);
        await Task.Delay(150);
        Assert.Equal(2, _streamlink.Running);

        var direct = await selector.ProbeAsync(new Channel { Url = "https://h/a.ts" }, new AppSettings(), default);
        Assert.True(direct.IsLive);

        gate.SetResult();
        await Task.WhenAll(pages);
        Assert.Equal(2, _streamlink.MaxRunning);
    }

    [Fact]
    public async Task A_cancelled_wait_for_a_slot_does_not_leak_the_slot()
    {
        var selector = new ProberSelector(_http, _rtsp, _ffmpeg, _streamlink, null, directLimit: 1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _http.Gate = gate;
        var first = selector.ProbeAsync(new Channel { Url = "https://h/a.ts" }, new AppSettings(), default);
        await JsonStoreTests.WaitFor(() => _http.Running == 1);

        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => selector.ProbeAsync(new Channel { Url = "https://h/b.ts" }, new AppSettings(), cts.Token));

        gate.SetResult();
        await first;
        Assert.True((await selector.ProbeAsync(new Channel { Url = "https://h/c.ts" }, new AppSettings(), default)).IsLive);
    }
}
