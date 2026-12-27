using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The argument builders and parsers against the real ffmpeg and the local test server.</summary>
[Trait("Category", "Integration")]
public class FfmpegIntegrationTests
{
    private static async Task<string> Info(string file)
    {
        var result = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, FfmpegArgs.HevcCheck(file), TimeSpan.FromSeconds(30));
        return result.StdErr;
    }

    /// <summary>Records the live path for a few seconds the way the engine will: progress on stdout, "q" on stdin.</summary>
    private static async Task<(string Stderr, List<FfmpegProgress> Progress, int ExitCode)> Record(string url, string file, OutputFormat format)
    {
        var psi = new ProcessStartInfo(TestTools.Ffmpeg!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in FfmpegArgs.Record(url, file, format)) psi.ArgumentList.Add(arg);

        var parser = new FfmpegProgressParser();
        var progress = new List<FfmpegProgress>();
        var stderr = new System.Text.StringBuilder();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data != null && parser.Feed(e.Data) is { } p) lock (progress) progress.Add(p); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await JsonStoreTests.WaitFor(() => { lock (progress) return progress.Any(p => p.Duration > TimeSpan.FromSeconds(3)); }, 40);
        await process.StandardInput.WriteAsync("q");
        await process.StandardInput.FlushAsync();
        if (!process.WaitForExit(15000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("ffmpeg did not stop after q");
        }
        process.WaitForExit();
        lock (progress) return (stderr.ToString(), [.. progress], process.ExitCode);
    }

    [FfmpegFact]
    public async Task Record_args_make_a_playable_copy_and_the_parsers_understand_ffmpeg()
    {
        await using var server = new TestStreamServer();
        server.SetLive("/live/dj.live.ts");
        using var dir = new TempDir();
        var file = dir.Combine("rec.mkv");

        var (stderr, progress, exitCode) = await Record(server.Url("/live/dj.live.ts"), file, OutputFormat.Mkv);

        Assert.True(exitCode is 0 or 255, "exit " + exitCode);
        Assert.True(new FileInfo(file).Length > 20_000);
        Assert.Contains(progress, p => p.TotalSize > 0);
        Assert.Contains(progress, p => p.BitrateKbps > 0);

        var summary = new MediaSummaryParser();
        foreach (var line in stderr.Split('\n')) summary.Feed(line.TrimEnd('\r'));
        Assert.Equal("360p30 · H.264 · AAC", summary.Summary);

        // the saved file keeps the stream as it was: same codec, size and rate, nothing re-encoded
        var info = await Info(file);
        Assert.Contains("Video: h264", info);
        Assert.Contains("640x360", info);
        Assert.Contains("Audio: aac", info);
        Assert.False(MediaSummaryParser.IsHevc(info));
        var again = new MediaSummaryParser();
        foreach (var line in info.Split('\n')) again.Feed(line.TrimEnd('\r'));
        Assert.Equal("360p30 · H.264 · AAC", again.Summary);
    }

    [FfmpegFact]
    public async Task Ts_recording_remuxes_to_mkv_and_mp4()
    {
        await using var server = new TestStreamServer();
        server.SetLive("/live/dj.live.ts");
        using var dir = new TempDir();
        var ts = dir.Combine("rec.ts");

        var (_, _, exitCode) = await Record(server.Url("/live/dj.live.ts"), ts, OutputFormat.Ts);
        Assert.True(exitCode is 0 or 255, "exit " + exitCode);
        Assert.Contains("mpegts", await Info(ts));

        var mkv = dir.Combine("rec.part.mkv");
        var mp4 = dir.Combine("rec.part.mp4");
        var remux = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, FfmpegArgs.Remux(ts, mkv), TimeSpan.FromSeconds(60));
        var convert = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, FfmpegArgs.ConvertToMp4(ts, mp4, hevc: false), TimeSpan.FromSeconds(60));

        Assert.True(remux.Success, remux.StdErr);
        Assert.True(convert.Success, convert.StdErr);
        Assert.True(new FileInfo(mkv).Length >= new FileInfo(ts).Length * 0.9);
        Assert.True(new FileInfo(mp4).Length >= new FileInfo(ts).Length * 0.9);
        Assert.Contains("Video: h264", await Info(mp4));
    }

    [FfmpegFact]
    public async Task Several_clients_can_read_one_live_stream_and_ending_it_closes_them()
    {
        await using var server = new TestStreamServer();
        server.SetLive("/live/dj.live.ts");
        var prober = new HttpProber(HttpProber.CreateClient());
        var url = server.Url("/live/dj.live.ts");

        using var client = HttpProber.CreateClient();
        var readers = Enumerable.Range(0, 3).Select(async _ =>
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[64 * 1024];
            var total = 0L;
            int n;
            while ((n = await body.ReadAsync(buffer)) > 0) total += n;   // ends when the server closes
            return total;
        }).ToList();

        await JsonStoreTests.WaitFor(() => server.ClientCount("/live/dj.live.ts") == 3, 20);
        await Task.Delay(1500);
        server.EndStream("/live/dj.live.ts");

        var sizes = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(sizes, size => Assert.True(size > 10_000, size.ToString()));
        Assert.Equal(0, server.ClientCount("/live/dj.live.ts"));
        Assert.False((await prober.ProbeAsync(url, default)).IsLive);
    }
}

[Trait("Category", "Integration")]
public class StreamlinkEnvironmentIntegrationTests
{
    [StreamlinkFact]
    public async Task Streamlink_reads_its_config_from_the_app_folder_and_writes_nothing_else()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var env = StreamlinkEnvironment.Variables(paths);
        Directory.CreateDirectory(Path.Combine(env["APPDATA"], "streamlink"));
        File.WriteAllText(Path.Combine(env["APPDATA"], "streamlink", "config"), "loglevel=debug\n");
        var realConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "streamlink");
        var existedBefore = Directory.Exists(realConfig);

        var withOverride = await ProcessRunner.RunAsync(TestTools.Streamlink!, ["--can-handle-url", "https://twitch.tv/x"], TimeSpan.FromSeconds(60), env);
        var without = await ProcessRunner.RunAsync(TestTools.Streamlink!, ["--can-handle-url", "https://twitch.tv/x"], TimeSpan.FromSeconds(60),
            new Dictionary<string, string> { ["APPDATA"] = dir.Combine("elsewhere") });

        Assert.Equal(0, withOverride.ExitCode);
        Assert.Contains("[cli][debug]", withOverride.StdOut + withOverride.StdErr);   // the config of the app folder was used
        Assert.DoesNotContain("[cli][debug]", without.StdOut + without.StdErr);
        Assert.Equal(existedBefore, Directory.Exists(realConfig));
    }

    [StreamlinkFact]
    public async Task Can_handle_url_exit_code_tells_pages_from_other_links()
    {
        using var dir = new TempDir();
        var env = StreamlinkEnvironment.Variables(new AppPaths(dir.Path));

        var twitch = await ProcessRunner.RunAsync(TestTools.Streamlink!, ["--can-handle-url", "https://www.twitch.tv/x"], TimeSpan.FromSeconds(60), env);
        var other = await ProcessRunner.RunAsync(TestTools.Streamlink!, ["--can-handle-url", "https://example.com/x"], TimeSpan.FromSeconds(60), env);

        Assert.Equal(0, twitch.ExitCode);
        Assert.Equal(1, other.ExitCode);
    }
}
