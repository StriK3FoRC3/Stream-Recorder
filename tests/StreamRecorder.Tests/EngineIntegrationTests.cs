using System.Diagnostics;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The whole engine in a temp app folder, with the real ffmpeg and a local fake stream server.</summary>
internal sealed class RealEngineKit : IAsyncDisposable
{
    public TempDir Dir { get; } = new();
    public AppPaths Paths { get; }
    public RecorderEngine Engine { get; private set; }

    /// <summary>The sound output of listening: a fake, never the real device.</summary>
    public FakeAudio Audio { get; } = new();

    private readonly Func<string, string?>? _alternate;

    private readonly TimeSpan _listenWait;

    /// <param name="listenWait">How long listening waits for a new recording (null = the real 60 s).</param>
    public RealEngineKit(Func<string, string?>? alternate = null, TimeSpan? listenWait = null)
    {
        _alternate = alternate;
        _listenWait = listenWait ?? TimeSpan.FromSeconds(60);
        Paths = new AppPaths(Dir.Path);
        Engine = Create();
        // the shortest check interval; and do not depend on this PC's free space
        Engine.UpdateSettings(s => s with { DirectCheckSeconds = 5, MinFreeDiskGb = 0 });
    }

    /// <summary>A new engine on the same folder, like a restart of the app.</summary>
    public RecorderEngine Create()
    {
        // found through the PATH, so nothing is written next to the test binaries
        var tools = string.Join(Path.PathSeparator, new[] { TestTools.Ffmpeg, TestTools.Streamlink }
            .Where(t => t != null).Select(t => Path.GetDirectoryName(t)!));
        return Engine = new RecorderEngine(Paths, new EngineOptions
        {
            Locator = new ToolLocator(Paths, pathVariable: tools, walkUp: false),
            FirstCheckSpread = TimeSpan.Zero,
            Jitter = 0,
            Alternate = _alternate ?? StreamUrl.VrcdnAlternate,
            RecorderTimeouts = RecorderTimeouts.Default with { ReconnectDelayMax = 1 },   // the real 15 s would make an ended stream wait 26 s
            AudioOutput = Audio.Open,
            ListenWait = _listenWait,
        });
    }

    public string Read(string file) => File.ReadAllText(Path.Combine(Paths.Data, file));

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Dir.Dispose();
    }
}

[Trait("Category", "Integration")]
public class EngineIntegrationTests
{
    private const string Live = "/live/dj.live.ts";
    private const string LiveTwo = "/live/two.live.ts";

    /// <summary>ffmpeg decodes the whole file. A file that starts in the middle of the live stream may carry a
    /// few timestamp warnings, so only the exit code counts.</summary>
    private static async Task AssertPlays(string file)
    {
        var result = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-v", "error", "-i", file, "-f", "null", "-"], TimeSpan.FromSeconds(60));
        Assert.True(result.Success, result.StdErr);
    }

    /// <summary>The duration stored in the file itself.</summary>
    private static async Task<double> MediaSeconds(string file)
    {
        var match = System.Text.RegularExpressions.Regex.Match(await StreamInfo(file), @"Duration: (\d+):(\d+):(\d+\.\d+)");
        Assert.True(match.Success, "the file has no duration");
        return int.Parse(match.Groups[1].Value) * 3600 + int.Parse(match.Groups[2].Value) * 60
            + double.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> StreamInfo(string file) =>
        (await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-i", file], TimeSpan.FromSeconds(30))).StdErr;

    private static ChannelState StateOf(RecorderEngine engine, Channel channel) => engine.GetStatus(channel.Id).State;

    private static Task WaitForState(RecorderEngine engine, Channel channel, ChannelState state, int seconds = 30) =>
        JsonStoreTests.WaitFor(() => StateOf(engine, channel) == state, seconds);

    /// <summary>The channel records and has about <paramref name="seconds"/> seconds in the file.</summary>
    private static async Task WaitForRecording(RecorderEngine engine, Channel channel, double seconds)
    {
        await WaitForState(engine, channel, ChannelState.Recording);
        await JsonStoreTests.WaitFor(() => engine.GetStatus(channel.Id).Recording?.Duration.TotalSeconds >= seconds, 30);
    }

    [FfmpegFact]
    public async Task A_stream_that_goes_live_is_recorded_by_itself_until_it_ends()
    {
        await using var server = new TestStreamServer();
        server.SetOffline(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForState(engine, channel, ChannelState.Offline, 15);
        Assert.Equal("HTTP 401", engine.GetStatus(channel.Id).Detail);
        Assert.Empty(engine.Recordings);

        var clock = Stopwatch.StartNew();
        server.SetLive(Live);
        await WaitForRecording(engine, channel, 4);   // found by the next check (every 5 s), no CheckNow
        Assert.NotNull(engine.Channels.Single().LastLiveUtc);
        Assert.Contains(engine.Activity, a => a.Message == "is live" && a.ChannelName == "DJ One");
        Assert.Contains(engine.Activity, a => a.Message == "Recording started");
        Assert.Equal(1, engine.ActiveRecordingCount);
        Assert.Equal(RecordingStatus.Recording, engine.Recordings.Single().Status);

        server.EndStream(Live);
        await JsonStoreTests.WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed, 30);

        var entry = engine.Recordings.Single();
        Assert.Equal("Stream ended", entry.Note);
        Assert.Equal(OutputFormat.Mkv, entry.Format);
        Assert.Equal(Path.Combine(kit.Paths.Recordings, "DJ One"), Path.GetDirectoryName(entry.FilePath));
        Assert.EndsWith(".mkv", entry.FilePath);
        Assert.True(File.Exists(entry.FilePath));
        Assert.Equal(new FileInfo(entry.FilePath).Length, entry.SizeBytes);
        Assert.InRange(entry.SizeBytes, 64 * 1024, 200L * 1024 * 1024);
        Assert.InRange(entry.DurationSeconds, 3, clock.Elapsed.TotalSeconds + 2);
        Assert.NotNull(entry.EndedUtc);

        await AssertPlays(entry.FilePath);
        var info = await StreamInfo(entry.FilePath);
        Assert.Contains("Video: h264", info);   // copied, not re-encoded
        Assert.Contains("640x360", info);
        Assert.Contains("Audio: aac", info);
        Assert.InRange(await MediaSeconds(entry.FilePath), entry.DurationSeconds - 3, entry.DurationSeconds + 3);   // about right

        await WaitForState(engine, channel, ChannelState.Offline, 15);   // re-checked after 3 s: gone
        Assert.Equal(0, engine.ActiveRecordingCount);
        Assert.Contains(engine.Activity, a => a.Message.StartsWith("Recording ended"));
        using var onDisk = JsonDocument.Parse(kit.Read("history.json"));
        Assert.Equal("Completed", onDisk.RootElement.GetProperty("Recordings")[0].GetProperty("Status").GetString());
    }

    [FfmpegFact]
    public async Task A_vrcdn_channel_is_recorded_from_its_http_link_without_asking_the_rtsp_link()
    {
        await using var rtsp = new FakeRtspServer(401);
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit(url => url == rtsp.Url("/live/dj") ? server.Url(Live) : null);
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", rtsp.Url("/live/dj"), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, channel, 3);   // the HTTP link is checked first and is live
        await JsonStoreTests.WaitFor(() => engine.Activity.Any(a => a.Message == "Recording from the HTTP link" && a.ChannelName == "DJ One"), 10);
        Assert.Equal("", rtsp.LastRequest);   // the RTSP form was never asked

        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        var entry = engine.Recordings.Single();
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal("Stopped by you, from the HTTP link", entry.Note);
        Assert.InRange(entry.SizeBytes, 64 * 1024, 200L * 1024 * 1024);
        await AssertPlays(entry.FilePath);
        Assert.Contains("Video: h264", await StreamInfo(entry.FilePath));
    }

    /// <summary>A few frames of MPEG-TS: a link that answers, gives a first picture and then ends (a 2 KB file, never kept).</summary>
    private static async Task<byte[]> ShortStream()
    {
        using var dir = new TempDir();
        var file = dir.Combine("short.ts");
        var result = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
            "testsrc2=size=320x180:rate=15", "-t", "0.3", "-c:v", "libx264", "-preset", "ultrafast", "-f", "mpegts", file], TimeSpan.FromSeconds(30));
        Assert.True(result.Success, result.StdErr);
        return await File.ReadAllBytesAsync(file);
    }

    private static void AssertNoTroubleShown(RecorderEngine engine, Channel channel)
    {
        Assert.DoesNotContain(engine.Activity, a => a.Level is ActivityLevel.Warning or ActivityLevel.Error);
        Assert.DoesNotContain(engine.Activity, a => a.Message.StartsWith("Could not"));
        Assert.NotEqual(ChannelState.Error, StateOf(engine, channel));
    }

    // The night of the VPN: both links live, the own (RTSP) link gives one picture and then fails. Here the own link is
    // a local stand-in that answers with a few frames, mapped to the HTTP form of the same stream like VRCDN does.

    [FfmpegFact]
    public async Task Tonight_both_links_live_and_the_rtsp_form_failing_after_its_first_bytes_the_recording_runs_from_the_http_form()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        server.SetFixed("/live/own", 200, "video/mp2t", "");
        server.SetFixedBytes("/live/own", await ShortStream());
        await using var kit = new RealEngineKit(url => url == server.Url("/live/own") ? server.Url(Live) : null);
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url("/live/own"), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        Assert.Contains(engine.Activity, a => a.Message == "Recording from the HTTP link");   // from the start, not after the own link failed
        Assert.DoesNotContain(engine.Activity, a => a.Message.Contains("link failed"));

        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        var entry = engine.Recordings.Single();
        Assert.Equal("Stopped by you, from the HTTP link", entry.Note);
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        await AssertPlays(entry.FilePath);
        AssertNoTroubleShown(engine, channel);
    }

    [FfmpegFact]
    public async Task When_the_http_form_fails_at_the_start_the_own_link_takes_over_without_a_failed_start()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        server.SetFixedBytes("/live/http", await ShortStream());
        await using var kit = new RealEngineKit(url => url == server.Url(Live) ? server.Url("/live/http") : null);
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        Assert.True(server.RequestCount("/live/http") >= 2);   // the check, then the first try
        Assert.Contains(engine.Activity, a => a.Message == "HTTP link failed, recording from the RTSP link");
        Assert.Equal(1, engine.Activity.Count(a => a.Message == "Recording started"));
        var path = engine.Recordings.Single().FilePath;   // one entry, one file

        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        var entry = engine.Recordings.Single();
        Assert.Equal(path, entry.FilePath);
        Assert.Equal("Stopped by you, from the RTSP link", entry.Note);
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.InRange(entry.SizeBytes, 64 * 1024, 200L * 1024 * 1024);
        await AssertPlays(path);
        AssertNoTroubleShown(engine, channel);
        Assert.Single(Directory.EnumerateFiles(kit.Paths.Recordings, "*", SearchOption.AllDirectories));   // no junk left
    }

    [FfmpegFact]
    public async Task A_cut_connection_is_bridged_in_the_same_file_and_the_note_says_so()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, channel, 3);
        var cutAt = engine.GetStatus(channel.Id).Recording!.Duration;
        server.Cut(Live);   // the connection is reset and the server answers again at once

        await JsonStoreTests.WaitFor(() => engine.GetStatus(channel.Id).Recording?.Duration >= cutAt + TimeSpan.FromSeconds(4), 40);
        Assert.Equal(ChannelState.Recording, StateOf(engine, channel));
        Assert.Single(engine.Recordings);   // no second file
        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);

        var entry = engine.Recordings.Single();
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal("Stopped by you. Connection was interrupted 1 time, short gaps in the file", entry.Note);
        Assert.InRange(entry.DurationSeconds, cutAt.TotalSeconds + 4, 60);   // both sides of the joint
        await AssertPlays(entry.FilePath);
        Assert.Equal(1, engine.Activity.Count(a => a.Message == "Recording started"));
        AssertNoTroubleShown(engine, channel);
    }

    [FfmpegFact]
    public async Task A_cut_followed_by_401_is_a_normal_end_and_the_next_file_starts_when_the_stream_is_back()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, channel, 3);
        server.Cut(Live, away: true);   // longer than ffmpeg waits (1 s in the tests)
        await JsonStoreTests.WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed, 30);

        var first = engine.Recordings.Single();
        Assert.Equal("Stream ended", first.Note);   // nothing scary
        await JsonStoreTests.WaitFor(() => engine.Activity.Any(a => a.Message.StartsWith("Recording ended")), 10);
        AssertNoTroubleShown(engine, channel);
        await AssertPlays(first.FilePath);

        server.Restore(Live);
        await WaitForRecording(engine, channel, 2);   // found by the next check
        Assert.Equal(2, engine.Recordings.Count);
        var second = engine.Recordings.First(e => e.Id != first.Id);
        Assert.NotEqual(first.FilePath, second.FilePath);   // a new file, the old one is untouched
        Assert.True(File.Exists(first.FilePath));
    }

    [FfmpegFact]
    public async Task A_manual_stop_does_not_restart_while_the_stream_is_still_live()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, channel, 3);   // the first check finds it live
        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        var first = engine.Recordings.Single();
        Assert.Equal(RecordingStatus.Completed, first.Status);
        Assert.Equal("Stopped by you", first.Note);
        await AssertPlays(first.FilePath);

        var probes = server.RequestCount(Live);
        var end = DateTime.UtcNow.AddSeconds(8);   // longer than one check interval (5 s)
        while (DateTime.UtcNow < end)
        {
            Assert.Equal(0, engine.ActiveRecordingCount);
            await Task.Delay(200);
        }
        Assert.True(server.RequestCount(Live) > probes, "the channel is still being watched");
        Assert.Equal(ChannelState.Live, StateOf(engine, channel));
        Assert.Single(engine.Recordings);

        // offline once, then live again: a new live period records again
        server.EndStream(Live);
        engine.CheckNow(channel.Id);
        await WaitForState(engine, channel, ChannelState.Offline, 15);
        server.SetLive(Live);
        engine.CheckNow(channel.Id);
        await WaitForRecording(engine, channel, 2);
        Assert.Equal(2, engine.Recordings.Count);
        Assert.NotEqual(engine.Recordings[0].FilePath, engine.Recordings[1].FilePath);
    }

    [FfmpegFact]
    public async Task Two_streams_record_at_the_same_time_and_stop_async_finalizes_both()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        server.SetLive(LiveTwo);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var one = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        var two = engine.AddChannel("DJ Two", server.Url(LiveTwo), true, RecorderChoice.Auto);

        await engine.StartAsync();
        await WaitForRecording(engine, one, 3);
        await WaitForRecording(engine, two, 3);
        Assert.Equal(2, engine.ActiveRecordingCount);
        Assert.Equal(2, engine.Recordings.Count(e => e.Status == RecordingStatus.Recording));
        Assert.Equal(2, engine.Recordings.Select(e => e.FilePath).Distinct().Count());

        var stopped = Stopwatch.StartNew();
        await engine.StopAsync(TimeSpan.FromSeconds(15));
        Assert.True(stopped.Elapsed < TimeSpan.FromSeconds(10), $"StopAsync took {stopped.Elapsed}");   // both at once, not one after the other

        Assert.Equal(0, engine.ActiveRecordingCount);
        Assert.Equal(2, engine.Recordings.Count);
        foreach (var entry in engine.Recordings)
        {
            Assert.Equal(RecordingStatus.Completed, entry.Status);
            Assert.Equal("Stopped: the app was closed", entry.Note);
            Assert.InRange(entry.DurationSeconds, 2, 60);
            await AssertPlays(entry.FilePath);   // a clean stop leaves a complete file
        }
        using var onDisk = JsonDocument.Parse(kit.Read("history.json"));
        Assert.All(onDisk.RootElement.GetProperty("Recordings").EnumerateArray(),
            e => Assert.Equal("Completed", e.GetProperty("Status").GetString()));
    }

    [FfmpegFact]
    public async Task A_second_engine_after_a_simulated_crash_marks_the_recording_interrupted_and_repair_fixes_it()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);

        // what the disk looks like when the app dies now: the entry still says Recording
        var crashed = kit.Read("history.json");
        using (var json = JsonDocument.Parse(crashed))
            Assert.Equal("Recording", json.RootElement.GetProperty("Recordings")[0].GetProperty("Status").GetString());
        var file = engine.Recordings.Single().FilePath;
        await engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), crashed);
        server.EndStream(Live);

        var second = kit.Create();
        var entry = second.Recordings.Single();
        Assert.Equal(RecordingStatus.Interrupted, entry.Status);
        Assert.Equal(file, entry.FilePath);
        Assert.InRange(entry.SizeBytes, 64 * 1024, long.MaxValue);
        Assert.Equal(new FileInfo(file).Length, entry.SizeBytes);
        Assert.NotNull(entry.EndedUtc);
        Assert.False(entry.FileMissing);
        Assert.Contains(second.Activity, a => a.Level == ActivityLevel.Warning && a.Message.Contains("interrupted"));

        await second.StartAsync();
        await second.RepairRecordingAsync(entry.Id);

        var repaired = second.Recordings.Single();
        Assert.Equal(RecordingStatus.Completed, repaired.Status);
        Assert.Equal("Repaired", repaired.Note);
        Assert.Equal(file, repaired.FilePath);
        await AssertPlays(file);
        Assert.Empty(Directory.EnumerateFiles(kit.Paths.Recordings, "*.part.*", SearchOption.AllDirectories));
    }

    [FfmpegFact]
    public async Task The_mp4_setting_converts_after_the_stop_and_removes_the_mkv()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        engine.UpdateSettings(s => s with { Format = OutputFormat.Mp4 });
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 3);
        var recorded = engine.Recordings.Single().FilePath;
        Assert.EndsWith(".mkv", recorded);   // recorded as mkv, converted afterwards

        engine.StopRecording(channel.Id);
        await JsonStoreTests.WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed, 60);

        var entry = engine.Recordings.Single();
        Assert.EndsWith(".mp4", entry.FilePath);
        Assert.Equal(OutputFormat.Mp4, entry.Format);
        Assert.Equal("Stopped by you", entry.Note);
        Assert.True(File.Exists(entry.FilePath));
        Assert.False(File.Exists(recorded));
        await AssertPlays(entry.FilePath);
        Assert.Contains("Video: h264", await StreamInfo(entry.FilePath));
        Assert.Contains(engine.Activity, a => a.Message.StartsWith("Converted to"));
    }
}
