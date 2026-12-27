using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The recorders and the post-process queue against the real ffmpeg and local fake streams.</summary>
[Trait("Category", "Integration")]
public class RecorderIntegrationTests
{
    private const string Live = "/live/dj.live.ts";

    private static Task<ProcessResult> Ffmpeg(params string[] args) =>
        ProcessRunner.RunAsync(TestTools.Ffmpeg!, args, TimeSpan.FromSeconds(60));

    private static async Task<string> Info(string file) => (await Ffmpeg("-hide_banner", "-i", file)).StdErr;

    /// <summary>ffmpeg decodes the whole file without a single complaint. Only the timestamp warning that a recording
    /// can carry when it joined the live stream in the middle of a picture group is let through (the file still plays).</summary>
    private static async Task AssertPlaysToTheEnd(string file)
    {
        var result = await Ffmpeg("-v", "error", "-i", file, "-f", "null", "-");
        Assert.True(result.Success, result.StdErr);
        var complaints = result.StdErr.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.Contains("non monotonically increasing dts") && !l.StartsWith("Last message repeated"));
        Assert.True(!complaints.Any(), file + ": " + result.StdErr);
    }

    /// <summary>The log is still open for writing, so it is read with shared access.</summary>
    private static string ReadLog(TestRun run)
    {
        using var reader = new StreamReader(new FileStream(run.Log.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    /// <summary>Everything a failed recording leaves to look at: the result, the progress over time and the ffmpeg log.</summary>
    private static string Describe(TestRun run, SessionResult result)
    {
        var steps = run.Progress.Where((_, i) => i % 5 == 0).Select(p => $"{p.Bytes}B/{p.Duration.TotalSeconds:0.0}s");
        return $"{result.End}, error '{result.LastError}', exit {result.ExitCode}, {result.Bytes} bytes, {result.Duration}; " +
               $"progress {string.Join(" ", steps)}; log:\n{ReadLog(run)}";
    }

    private static Task WaitForDuration(TestRun run, double seconds) =>
        JsonStoreTests.WaitFor(() => run.Last?.Duration >= TimeSpan.FromSeconds(seconds), 40);

    /// <summary>A short test file made by ffmpeg itself (H.264 + AAC, 2 s).</summary>
    private static async Task MakeSample(string file)
    {
        var result = await Ffmpeg("-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=15",
            "-f", "lavfi", "-i", "sine=frequency=440", "-t", "2", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-y", file);
        Assert.True(result.Success, result.StdErr);
    }

    [FfmpegFact]
    public async Task Six_seconds_then_a_clean_stop_gives_a_playable_copy_of_the_stream()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("DJ", "dj.mkv");

        var run = kit.Start(server.Url(Live), file);
        await WaitForDuration(run, 6);
        await run.Session.StopAsync();
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(SessionEnd.Stopped, result.End);
        Assert.Null(result.LastError);
        Assert.True(result.ExitCode is 0 or 255, "exit " + result.ExitCode);
        Assert.True(result.Bytes > 20_000);
        Assert.True(result.Duration >= TimeSpan.FromSeconds(6));
        Assert.Equal(new FileInfo(file).Length, result.Bytes);

        var progress = run.Progress;
        Assert.True(progress.Count >= 5);
        Assert.Equal(progress.Select(p => p.Bytes).OrderBy(b => b), progress.Select(p => p.Bytes));   // never shrinks
        Assert.Contains(progress, p => p.BitrateKbps > 0);
        Assert.All(progress, p => Assert.Equal(file, p.FilePath));
        Assert.Equal("360p30 · H.264 · AAC", progress.Last().MediaSummary);

        // the video was copied: same codec, picture size and frame rate as the source, no encoder ran
        await AssertPlaysToTheEnd(file);
        var info = await Info(file);
        Assert.Contains("Video: h264", info);
        Assert.Contains("640x360", info);
        Assert.Contains("30 fps", info);
        Assert.Contains("Audio: aac", info);
        Assert.DoesNotContain("Lavc", info);
        Assert.Contains("ffmpeg", ReadLog(run), StringComparison.OrdinalIgnoreCase);   // stderr is in the log
    }

    [FfmpegFact]
    public async Task The_stream_ending_by_itself_gives_StreamEnded_and_a_finished_file()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.mkv");

        var run = kit.Start(server.Url(Live), file);
        await WaitForDuration(run, 3);
        server.EndStream(Live);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SessionEnd.StreamEnded, result.End);
        Assert.True(result.Bytes > 20_000);
        var info = await Info(file);
        Assert.Contains("Video: h264", info);
        Assert.Contains("Duration: 00:00:0", info);   // the index and duration were written
    }

    [FfmpegFact]
    public async Task A_cut_connection_is_bridged_by_the_same_ffmpeg_in_the_same_file()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.mkv");

        var run = kit.Start(server.Url(Live), file);
        await WaitForDuration(run, 4);
        var cutAt = run.Last!;
        server.Cut(Live);   // reset, and the stream answers again at once

        await JsonStoreTests.WaitFor(() => run.Last!.Duration >= cutAt.Duration + TimeSpan.FromSeconds(4)
            && run.Last.Bytes > cutAt.Bytes + 20_000, 40);   // the file grows again
        Assert.False(run.Completion.IsCompleted);   // the same process went on
        Assert.Equal(2, server.RequestCount(Live));   // its first connection and one more, nobody else asked
        await run.Session.StopAsync();
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(SessionEnd.Stopped, result.End);
        Assert.True(result.Reconnects >= 1, "reconnects " + result.Reconnects);
        Assert.True(result.Duration >= TimeSpan.FromSeconds(8), result.Duration.ToString());   // both sides of the joint
        Assert.Contains("Will reconnect", ReadLog(run));
        await AssertPlaysToTheEnd(file);   // exit code 0
        var info = await Info(file);
        Assert.Matches(@"Duration: 00:00:\d", info);   // finished: the duration was written
        Assert.Contains("Video: h264", info);
        Assert.Contains("Audio: aac", info);
        Assert.Equal(2, info.Split('\n').Count(l => l.TrimStart().StartsWith("Stream #0:")));   // one video and one audio stream
    }

    [FfmpegFact]
    public async Task A_clean_end_of_the_stream_ends_the_recording_quickly_and_is_no_interruption()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var run = kit.Start(server.Url(Live), kit.Dir.Combine("dj.mkv"));
        await WaitForDuration(run, 3);

        var ended = Stopwatch.StartNew();
        server.EndStream(Live);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(ended.Elapsed < TimeSpan.FromSeconds(15), ended.Elapsed.ToString());   // the waits are 0 and 1 s in the tests
        Assert.Equal(SessionEnd.StreamEnded, result.End);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.LastError);
        Assert.Equal(0, result.Reconnects);   // the cut at the end of the stream never came back
    }

    [FfmpegFact]
    public async Task A_cut_followed_by_401_ends_the_recording_as_a_normal_end()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.mkv");
        var run = kit.Start(server.Url(Live), file);
        await WaitForDuration(run, 3);

        var ended = Stopwatch.StartNew();
        server.Cut(Live, away: true);   // VRCDN answers 401 for a stream that is over
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(ended.Elapsed < TimeSpan.FromSeconds(15), ended.Elapsed.ToString());
        Assert.Equal(SessionEnd.StreamEnded, result.End);   // not Failed, not Stalled
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.LastError);
        Assert.Equal(0, result.Reconnects);
        Assert.True(result.Bytes > 20_000);
        await AssertPlaysToTheEnd(file);
        Assert.Contains("Duration: 00:00:0", await Info(file));
    }

    [FfmpegFact]
    public async Task A_cut_that_lasts_longer_than_ffmpeg_waits_ends_the_session_with_a_finished_file()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.mkv");
        var run = kit.Start(server.Url(Live), file);
        await WaitForDuration(run, 3);

        server.Cut(Live, away: true);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));   // the waits are 0 and 1 s in the tests
        server.Restore(Live);   // too late for this process: the engine starts the next file (engine tests)

        Assert.Equal(SessionEnd.StreamEnded, result.End);
        Assert.Equal(0, server.ClientCount(Live));
        Assert.Contains("Duration: 00:00:0", await Info(file));
    }

    [FfmpegFact]
    public async Task A_stop_while_ffmpeg_waits_to_reconnect_ends_within_the_stop_timeout_with_a_playable_file()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        // the real waits (0, 1, 3, 7, 15 s): ffmpeg does not react to q while it waits, so the kill path of the app ends it
        kit.Timeouts = kit.Timeouts with { Stall = TimeSpan.FromSeconds(60), StopWait = TimeSpan.FromSeconds(2), ReconnectDelayMax = 15 };
        var file = kit.Dir.Combine("dj.mkv");
        var run = kit.Start(server.Url(Live), file);
        await WaitForDuration(run, 4);
        server.Cut(Live, away: true);
        await JsonStoreTests.WaitFor(() => ReadLog(run).Contains("Will reconnect"), 10);   // it waits to connect again now

        var stopped = Stopwatch.StartNew();
        await run.Session.StopAsync();
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(stopped.Elapsed < TimeSpan.FromSeconds(8), stopped.Elapsed.ToString());   // the stop timeout, not the 26 s of waiting
        Assert.Equal(SessionEnd.Stopped, result.End);
        var decoded = await Ffmpeg("-v", "error", "-i", file, "-f", "null", "-");
        Assert.True(decoded.Success, decoded.StdErr);   // playable (a killed Matroska file has no index, the repair of the app rebuilds it)
        Assert.Contains("Video: h264", await Info(file));
    }

    [FfmpegFact]
    public async Task A_stream_that_goes_silent_is_Stalled_and_the_file_is_still_good()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var stalling = new StallingServer(server.Url(Live), TimeSpan.FromSeconds(5));
        using var kit = new RecorderKit();
        kit.Timeouts = kit.Timeouts with { Stall = TimeSpan.FromSeconds(3) };
        var file = kit.Dir.Combine("dj.mkv");

        var run = kit.Start(stalling.Url, file);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(40));

        Assert.Equal(SessionEnd.Stalled, result.End);
        Assert.True(result.Bytes > 5_000);
        Assert.False(string.IsNullOrEmpty(result.LastError));
        Assert.Contains("Video: h264", await Info(file));
    }

    [FfmpegFact]
    public async Task A_stream_that_never_sends_data_is_Stalled_after_the_start_window()
    {
        await using var stalling = new StallingServer(null, TimeSpan.Zero);
        using var kit = new RecorderKit();
        kit.Timeouts = kit.Timeouts with { StartWindow = TimeSpan.FromSeconds(2) };

        var run = kit.Start(stalling.Url, kit.Dir.Combine("dj.mkv"));
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SessionEnd.Stalled, result.End);
        Assert.Equal(0, result.Bytes);
        Assert.False(string.IsNullOrEmpty(result.LastError));
    }

    [FfmpegFact]
    public async Task An_offline_stream_fails_and_names_the_reason()
    {
        await using var server = new TestStreamServer();
        server.SetOffline(Live);
        using var kit = new RecorderKit();

        var run = kit.Start(server.Url(Live), kit.Dir.Combine("dj.mkv"));
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SessionEnd.Failed, result.End);
        Assert.Equal(0, result.Bytes);
        Assert.Contains("401", result.LastError);
        Assert.False(File.Exists(kit.Dir.Combine("dj.mkv")));
    }

    [FfmpegFact]
    public async Task Two_recordings_run_at_the_same_time()
    {
        await using var server = new TestStreamServer();
        server.SetLive("/live/a.live.ts");
        server.SetLive("/live/b.live.ts");
        using var kit = new RecorderKit();

        var a = kit.Start(server.Url("/live/a.live.ts"), kit.Dir.Combine("A", "a.mkv"));
        var b = kit.Start(server.Url("/live/b.live.ts"), kit.Dir.Combine("B", "b.mkv"));
        await WaitForDuration(a, 3);
        await WaitForDuration(b, 3);
        await Task.WhenAll(a.Session.StopAsync(), b.Session.StopAsync());
        var results = await Task.WhenAll(a.Completion, b.Completion).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(results[0].End == SessionEnd.Stopped, "A: " + Describe(a, results[0]));
        Assert.True(results[1].End == SessionEnd.Stopped, "B: " + Describe(b, results[1]));
        Assert.All(results, r => Assert.True(r.Bytes > 20_000));
        await AssertPlaysToTheEnd(kit.Dir.Combine("A", "a.mkv"));
        await AssertPlaysToTheEnd(kit.Dir.Combine("B", "b.mkv"));
    }

    [FfmpegFact]
    public async Task The_Ts_setting_records_mpegts()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.ts");

        var run = kit.Start(server.Url(Live), file, OutputFormat.Ts);
        await WaitForDuration(run, 3);
        await run.Session.StopAsync();
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(result.End == SessionEnd.Stopped, Describe(run, result));
        var info = await Info(file);
        Assert.Contains("mpegts", info);
        Assert.Contains("Video: h264", info);
        Assert.Contains("Audio: aac", info);
        await AssertPlaysToTheEnd(file);
    }

    [FfmpegFact]
    public async Task Disposing_the_job_ends_a_running_recording()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();

        var run = kit.Start(server.Url(Live), kit.Dir.Combine("dj.mkv"));
        await WaitForDuration(run, 2);
        kit.Job.Dispose();

        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotEqual(SessionEnd.Stopped, result.End);   // nobody asked it to stop
    }

    [FfmpegFact]
    public async Task Disposing_a_session_kills_its_process()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        using var kit = new RecorderKit();

        var run = kit.Start(server.Url(Live), kit.Dir.Combine("dj.mkv"));
        await WaitForDuration(run, 2);
        run.Session.Dispose();

        Assert.True(run.Completion.IsCompleted);
        await JsonStoreTests.WaitFor(() => server.ClientCount(Live) == 0, 10);   // ffmpeg hung up
    }

    // ---- Streamlink: a script stands in for streamlink.exe (no real site is ever contacted) ----

    private static string StandIn(RecorderKit kit, string body)
    {
        var script = kit.Dir.Combine("standin.cmd");
        File.WriteAllText(script, "@echo off\r\n" + body + "\r\n");
        return script;
    }

    private static string WriteTs(string file, string extra = "") =>
        $"\"{TestTools.Ffmpeg}\" -hide_banner -loglevel error -re -f lavfi -i testsrc2=size=320x180:rate=15 " +
        $"{extra} -c:v libx264 -preset ultrafast -f mpegts -y \"{file}\"";

    [FfmpegFact]
    public async Task Streamlink_session_polls_the_file_logs_the_output_and_is_killed_to_stop()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("tw.ts");
        var script = StandIn(kit, "echo [cli][info] Opening stream: 720p30 (hls)\r\necho APPDATA=%APPDATA%\r\necho ARGS=%*\r\n" + WriteTs(file));

        var run = kit.StartStandIn(script, file);
        await JsonStoreTests.WaitFor(() => run.Last?.Bytes > 5_000 && run.Last.Duration >= TimeSpan.FromSeconds(2), 30);
        await run.Session.StopAsync();
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(SessionEnd.Stopped, result.End);
        Assert.True(result.Bytes > 5_000);
        Assert.Equal(new FileInfo(file).Length, result.Bytes);
        Assert.Equal("720p30 · HLS", run.Last!.MediaSummary);
        Assert.Contains(run.Progress, p => p.BitrateKbps > 0);

        var log = ReadLog(run);
        Assert.Contains("Opening stream: 720p30 (hls)", log);
        Assert.Contains("APPDATA=" + StreamlinkEnvironment.Home(kit.Paths), log);   // the portable home reached the process
        Assert.Contains("--output " + file, log);
        Assert.Contains("--ffmpeg-ffmpeg " + TestTools.Ffmpeg, log);
        Assert.True(Directory.Exists(StreamlinkEnvironment.Home(kit.Paths)));
        // the whole tree is gone: nothing keeps the file open
        await using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [FfmpegFact]
    public async Task Streamlink_session_ends_as_StreamEnded_when_the_tool_finishes_by_itself()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("tw.ts");
        var script = StandIn(kit, WriteTs(file, "-t 3"));

        var run = kit.StartStandIn(script, file);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SessionEnd.StreamEnded, result.End);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.LastError);
        Assert.True(result.Bytes > 5_000);
    }

    [Fact]
    public async Task Streamlink_session_with_no_file_is_Stalled_after_the_start_window()
    {
        using var kit = new RecorderKit();
        kit.Timeouts = kit.Timeouts with { StartWindow = TimeSpan.FromSeconds(2) };
        var script = StandIn(kit, "ping -n 60 127.0.0.1 > nul");

        var run = kit.StartStandIn(script, kit.Dir.Combine("tw.ts"));
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SessionEnd.Stalled, result.End);
        Assert.Equal(0, result.Bytes);
    }

    [Fact]
    public async Task Streamlink_error_line_becomes_the_failure_text()
    {
        using var kit = new RecorderKit();
        var script = StandIn(kit, "echo [cli][info] Found matching plugin twitch\r\necho error: No playable streams found on this URL\r\nexit /b 1");

        var run = kit.StartStandIn(script, kit.Dir.Combine("tw.ts"));
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SessionEnd.Failed, result.End);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("error: No playable streams found on this URL", result.LastError);
    }

    // ---- ChildProcessJob ----

    [FfmpegFact]
    public async Task Disposing_the_job_object_ends_a_running_ffmpeg()
    {
        var job = new ChildProcessJob();
        var psi = new ProcessStartInfo(TestTools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=15", "-f", "null", "-" })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        try
        {
            job.Assign(process);
            await Task.Delay(1000);
            Assert.False(process.HasExited);

            job.Dispose();

            Assert.True(process.WaitForExit(10_000), "ffmpeg is still running after the job was closed");
            Assert.Throws<ObjectDisposedException>(() => job.Assign(process));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);   // our own process, by handle
        }
    }

    // ---- PostProcessQueue ----

    [FfmpegFact]
    public async Task Mp4_conversion_replaces_the_mkv_only_after_the_copy_is_verified()
    {
        using var kit = new RecorderKit();
        var source = kit.Dir.Combine("DJ", "dj.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await MakeSample(source);
        var sourceSize = new FileInfo(source).Length;
        var existedWhenDone = (bool?)null;
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);
        var done = new TaskCompletionSource<PostProcessResult>();
        queue.Finished += r => { existedWhenDone = File.Exists(r.Job.SourcePath); done.SetResult(r); };

        queue.Enqueue(new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mp4));
        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));

        var mp4 = kit.Dir.Combine("DJ", "dj.mp4");
        Assert.True(result.Success, result.Note);
        Assert.Equal(mp4, result.FilePath);
        Assert.Equal(OutputFormat.Mp4, result.Format);
        Assert.Equal(new FileInfo(mp4).Length, result.SizeBytes);
        Assert.True(result.SizeBytes >= sourceSize * PostProcessQueue.MinSizeRatio);
        Assert.Null(result.Note);
        Assert.False(File.Exists(source));
        Assert.False(existedWhenDone);
        Assert.Empty(Directory.GetFiles(kit.Dir.Combine("DJ"), "*.part.*"));
        await AssertPlaysToTheEnd(mp4);
        Assert.Contains("Video: h264", await Info(mp4));
    }

    [FfmpegFact]
    public async Task A_ts_recording_is_remuxed_to_mkv()
    {
        using var kit = new RecorderKit();
        var source = kit.Dir.Combine("tw.ts");
        await MakeSample(source);
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);

        var result = await RunJob(queue, new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mkv));

        Assert.True(result.Success, result.Note);
        Assert.Equal(kit.Dir.Combine("tw.mkv"), result.FilePath);
        Assert.Equal(OutputFormat.Mkv, result.Format);
        Assert.False(File.Exists(source));
        await AssertPlaysToTheEnd(result.FilePath);
    }

    [FfmpegFact]
    public async Task A_failing_conversion_keeps_the_source_and_leaves_no_temp_file()
    {
        using var kit = new RecorderKit();
        var source = kit.Dir.Combine("broken.ts");
        File.WriteAllText(source, "this is not a video, not even close");
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);

        var result = await RunJob(queue, new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mp4));

        Assert.False(result.Success);
        Assert.StartsWith("Not converted: ", result.Note);
        Assert.Equal(source, result.FilePath);
        Assert.Equal(OutputFormat.Ts, result.Format);
        Assert.Equal("this is not a video, not even close", File.ReadAllText(source));
        Assert.Equal([source], Directory.GetFiles(kit.Dir.Path, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.Combine(kit.Dir.Path, "logs"))).ToArray());
    }

    [FfmpegFact]
    public async Task A_name_that_is_taken_gets_a_number_and_nothing_is_overwritten()
    {
        using var kit = new RecorderKit();
        var source = kit.Dir.Combine("dj.mkv");
        await MakeSample(source);
        File.WriteAllText(kit.Dir.Combine("dj.mp4"), "someone else's file");
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);

        var result = await RunJob(queue, new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mp4));

        Assert.True(result.Success, result.Note);
        Assert.Equal(kit.Dir.Combine("dj (2).mp4"), result.FilePath);
        Assert.Equal("someone else's file", File.ReadAllText(kit.Dir.Combine("dj.mp4")));
    }

    [FfmpegFact]
    public async Task Repair_rebuilds_the_file_in_place()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.mkv");
        await MakeSample(file);
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);

        var result = await RunJob(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        Assert.Equal(file, result.FilePath);
        Assert.True(File.Exists(file));
        Assert.Empty(Directory.GetFiles(kit.Dir.Path, "*.part.*"));
        await AssertPlaysToTheEnd(file);
    }

    [FfmpegFact]
    public async Task A_failed_repair_keeps_the_file_and_says_so()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("dj.mkv");
        File.WriteAllText(file, "not a video");
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);

        var result = await RunJob(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.False(result.Success);
        Assert.StartsWith("Repair failed: ", result.Note);
        Assert.Equal("not a video", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(kit.Dir.Path, "*.part.*"));
    }

    [FfmpegFact]
    public async Task Jobs_run_one_after_the_other_in_order()
    {
        using var kit = new RecorderKit();
        var jobs = new List<PostProcessJob>();
        for (var i = 0; i < 3; i++)
        {
            var source = kit.Dir.Combine($"{i}.mkv");
            await MakeSample(source);
            jobs.Add(new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mp4));
        }
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, kit.Job);
        var order = new List<Guid>();
        queue.Finished += r => { lock (order) order.Add(r.Job.RecordingId); };

        foreach (var job in jobs) queue.Enqueue(job);
        await JsonStoreTests.WaitFor(() => { lock (order) return order.Count == 3; }, 60);

        lock (order) Assert.Equal(jobs.Select(j => j.RecordingId), order);
        Assert.All(jobs, j => Assert.True(File.Exists(Path.ChangeExtension(j.SourcePath, ".mp4"))));
    }

    private static async Task<PostProcessResult> RunJob(PostProcessQueue queue, PostProcessJob job)
    {
        var done = new TaskCompletionSource<PostProcessResult>();
        queue.Finished += done.SetResult;
        queue.Enqueue(job);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }
}
