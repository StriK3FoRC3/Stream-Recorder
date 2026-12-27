using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Listening with the real ffmpeg, local fake streams and a FAKE sound output (the real device is never used).</summary>
[Trait("Category", "Integration")]
public class ListenIntegrationTests
{
    private const string Live = "/live/dj.live.ts";
    private const string LiveTwo = "/live/two.live.ts";
    private const int OneSecond = 192000;   // bytes of 48000 Hz stereo 16 bit

    private static async Task AssertPlays(string file)
    {
        var result = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-v", "error", "-i", file, "-f", "null", "-"], TimeSpan.FromSeconds(60));
        Assert.True(result.Success, result.StdErr);
    }

    private static Task WaitFor(Func<bool> condition, int seconds = 30) => JsonStoreTests.WaitFor(condition, seconds);

    private static Task WaitForState(RecorderEngine engine, Channel channel, ChannelState state, int seconds = 30) =>
        WaitFor(() => engine.GetStatus(channel.Id).State == state, seconds);

    private static Task WaitForListen(RecorderEngine engine, ListenState state, int seconds = 15) =>
        WaitFor(() => engine.Listening.State == state, seconds);

    /// <summary>The channel records and the file holds about <paramref name="seconds"/> seconds.</summary>
    private static async Task WaitForRecording(RecorderEngine engine, Channel channel, double seconds)
    {
        await WaitForState(engine, channel, ChannelState.Recording);
        await WaitFor(() => engine.GetStatus(channel.Id).Recording?.Duration.TotalSeconds >= seconds);
    }

    private static void AssertProcessGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(5000), $"listener process {pid} is still running");
        }
        catch (ArgumentException) { }   // already gone
    }

    /// <summary>Every listener of the engine is over: its task, its process.</summary>
    private static async Task AssertNoListenerLeft(RecorderEngine engine)
    {
        foreach (var session in engine.ListenSessions)
        {
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            if (session.ProcessId is { } pid) AssertProcessGone(pid);
        }
    }

    // ---- through the engine ----

    [FfmpegFact]
    public async Task Listening_to_a_running_recording_plays_in_real_time_and_the_recording_is_not_touched()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        engine.UpdateSettings(s => s with { ListenVolume = 100 });
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        var seen = new List<ListenStatus>();
        engine.ListeningChanged += status => { lock (seen) seen.Add(status); };
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 6);

        var asked = Stopwatch.StartNew();
        engine.StartListening(channel.Id);
        Assert.Equal(new ListenStatus(channel.Id, ListenState.Starting, null), engine.Listening);
        await WaitForListen(engine, ListenState.Playing, 10);
        var toFirstSound = asked.Elapsed;
        var output = kit.Audio.Outputs.Single();
        await WaitFor(() => output.Bytes >= OneSecond, 10);
        Assert.True(output.AnySound, "volume 100: the samples are not all zero");

        // keeps coming at about real-time speed
        var before = output.Bytes;
        await Task.Delay(5000);
        var gained = output.Bytes - before;
        Assert.InRange(gained, 5 * OneSecond * 0.85, 5 * OneSecond * 1.15);

        // the recording was not touched
        Assert.Equal(ChannelState.Recording, engine.GetStatus(channel.Id).State);
        Assert.Equal(1, engine.ActiveRecordingCount);
        Assert.Equal(1, server.ClientCount(Live));
        lock (seen) Assert.Equal([ListenState.Starting, ListenState.Playing], seen.Select(s => s.State));
        Assert.Equal(channel.Id, engine.Listening.ChannelId);

        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        var entry = engine.Recordings.Single();
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal("Stopped by you", entry.Note);
        await AssertPlays(entry.FilePath);
        Assert.True(toFirstSound < TimeSpan.FromSeconds(10), $"first sound after {toFirstSound}");
        Console.WriteLine($"[listen] first sound {toFirstSound.TotalSeconds:0.00} s after StartListening");
    }

    [FfmpegFact]
    public async Task The_volume_is_applied_to_the_running_sound()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);

        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);
        var output = kit.Audio.Outputs.Single();
        await WaitFor(() => output.Bytes >= OneSecond, 10);
        Assert.True(output.AnySound);   // 70 %

        engine.UpdateSettings(s => s with { ListenVolume = 0 });
        await WaitFor(() => output.Bytes - output.LastSoundBytes >= 2 * OneSecond, 20);   // what was already queued comes out first
        var silentFrom = output.Bytes;
        var lastSound = output.LastSoundBytes;
        await WaitFor(() => output.Bytes >= silentFrom + 2 * OneSecond, 10);
        Assert.Equal(lastSound, output.LastSoundBytes);   // exact digital silence from here on
    }

    [FfmpegFact]
    public async Task StopListening_ends_the_sound_at_once_and_leaves_the_recording_alone()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        engine.StopListening();
        Assert.Equal(new ListenStatus(null, ListenState.Off, null), engine.Listening);
        await AssertNoListenerLeft(engine);
        Assert.True(kit.Audio.Outputs.Single().Stopped);

        await Task.Delay(1500);
        Assert.Equal(ChannelState.Recording, engine.GetStatus(channel.Id).State);   // still recording
        Assert.Equal(1, server.ClientCount(Live));
        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        await AssertPlays(engine.Recordings.Single().FilePath);
    }

    [FfmpegFact]
    public async Task When_the_stream_ends_the_file_is_released_and_a_new_recording_continues_the_listening()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit(listenWait: TimeSpan.FromSeconds(30));
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 5);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);
        var first = kit.Audio.Outputs.Single();

        server.EndStream(Live);
        await WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed, 30);
        Assert.Equal(ListenState.Waiting, engine.Listening.State);
        Assert.Equal(channel.Id, engine.Listening.ChannelId);

        // right after the recording completed, the file is free: the test can take it exclusively, rename it and delete it
        var entry = engine.Recordings.Single();
        Assert.True(engine.ListenSessions.Single().FileReleased.IsCompleted);
        await AssertPlays(entry.FilePath);
        using (File.Open(entry.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        var renamed = entry.FilePath + ".renamed";
        File.Move(entry.FilePath, renamed);
        File.Delete(renamed);
        Assert.False(File.Exists(renamed));
        Assert.Equal("Stream ended", entry.Note);

        // the stream comes back within the window: listening goes on by itself, on the new file
        server.SetLive(Live);
        await WaitForListen(engine, ListenState.Starting, 30);
        await WaitForListen(engine, ListenState.Playing, 15);
        Assert.Equal(2, kit.Audio.Outputs.Length);
        var second = kit.Audio.Outputs[1];
        await WaitFor(() => second.Bytes >= OneSecond, 10);
        Assert.True(first.Disposed);
        Assert.Equal(2, engine.Recordings.Count);

        engine.StopListening();
        await AssertNoListenerLeft(engine);
    }

    [FfmpegFact]
    public async Task Waiting_ends_as_Off_when_no_new_recording_comes_in_time()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit(listenWait: TimeSpan.FromSeconds(4));
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        server.EndStream(Live);
        await WaitForListen(engine, ListenState.Waiting, 20);
        await WaitForListen(engine, ListenState.Off, 15);
        Assert.Equal(new ListenStatus(null, ListenState.Off, null), engine.Listening);
        await AssertNoListenerLeft(engine);
    }

    [FfmpegFact]
    public async Task Stopping_the_recording_while_listening_ends_the_listening_at_once()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        Assert.Equal(new ListenStatus(null, ListenState.Off, null), engine.Listening);   // not Waiting
        Assert.True(engine.ListenSessions.Single().FileReleased.IsCompleted);
        var entry = engine.Recordings.Single();
        using (File.Open(entry.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        await AssertNoListenerLeft(engine);
    }

    [FfmpegFact]
    public async Task Removing_the_channel_while_listening_ends_the_listening()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        engine.RemoveChannel(channel.Id);
        Assert.Equal(ListenState.Off, engine.Listening.State);
        await WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed, 30);
        await AssertNoListenerLeft(engine);
        await AssertPlays(engine.Recordings.Single().FilePath);
    }

    [FfmpegFact]
    public async Task With_the_mp4_setting_the_conversion_completes_and_nothing_is_left_over()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit(listenWait: TimeSpan.FromSeconds(30));
        var engine = kit.Engine;
        engine.UpdateSettings(s => s with { Format = OutputFormat.Mp4 });
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 5);
        Assert.EndsWith(".mkv", engine.Recordings.Single().FilePath);   // recorded as mkv, converted afterwards
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        server.EndStream(Live);
        await WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed, 60);

        var entry = engine.Recordings.Single();
        Assert.EndsWith(".mp4", entry.FilePath);
        Assert.Equal(ListenState.Waiting, engine.Listening.State);
        Assert.Equal([entry.FilePath], Directory.EnumerateFiles(kit.Paths.Recordings, "*", SearchOption.AllDirectories));   // no mkv, no .part
        await AssertPlays(entry.FilePath);
        engine.StopListening();
        await AssertNoListenerLeft(engine);
    }

    [FfmpegFact]
    public async Task With_the_ts_setting_listening_works()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        engine.UpdateSettings(s => s with { Format = OutputFormat.Ts });
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 8);
        Assert.EndsWith(".ts", engine.Recordings.Single().FilePath);

        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);
        var output = kit.Audio.Outputs.Single();
        await WaitFor(() => output.Bytes >= OneSecond, 10);
        Assert.True(output.AnySound);

        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        Assert.Equal(ListenState.Off, engine.Listening.State);
        await AssertPlays(engine.Recordings.Single().FilePath);
        await AssertNoListenerLeft(engine);
    }

    [FfmpegFact]
    public async Task Listening_switches_between_two_channels_and_never_runs_two_listeners()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        server.SetLive(LiveTwo);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var one = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        var two = engine.AddChannel("DJ Two", server.Url(LiveTwo), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, one, 4);
        await WaitForRecording(engine, two, 4);

        engine.StartListening(one.Id);
        await WaitForListen(engine, ListenState.Playing, 10);
        Assert.Equal(one.Id, engine.Listening.ChannelId);
        var firstSession = engine.ListenSessions.Single();

        engine.StartListening(two.Id);
        Assert.Equal(new ListenStatus(two.Id, ListenState.Starting, null), engine.Listening);
        Assert.Equal(2, engine.ListenSessions.Count);
        await WaitForListen(engine, ListenState.Playing, 10);
        Assert.Equal(two.Id, engine.Listening.ChannelId);

        await firstSession.Completion.WaitAsync(TimeSpan.FromSeconds(10));   // the first one is gone before the second matters
        if (firstSession.ProcessId is { } pid) AssertProcessGone(pid);
        Assert.True(kit.Audio.Outputs[0].Stopped);
        await WaitFor(() => kit.Audio.Outputs[1].Bytes >= OneSecond, 10);
        Assert.Equal(2, engine.ActiveRecordingCount);   // both still record

        engine.StopListening();
        await AssertNoListenerLeft(engine);
    }

    [FfmpegFact]
    public async Task StopAsync_while_listening_leaves_no_process_and_no_task()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        await engine.StopAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(ListenState.Off, engine.Listening.State);
        Assert.All(engine.ListenSessions, s => Assert.True(s.Completion.IsCompleted));
        await AssertNoListenerLeft(engine);
        Assert.True(kit.Audio.Outputs.Single().Disposed);
        engine.StartListening(channel.Id);   // after the stop nothing starts again
        Assert.Single(engine.ListenSessions);
        await AssertPlays(engine.Recordings.Single().FilePath);
    }

    [FfmpegFact]
    public async Task DisposeAsync_while_listening_leaves_no_process_and_no_task()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 4);
        engine.StartListening(channel.Id);
        await WaitForListen(engine, ListenState.Playing, 10);

        await engine.DisposeAsync();

        Assert.All(engine.ListenSessions, s => Assert.True(s.Completion.IsCompleted));
        await AssertNoListenerLeft(engine);
        Assert.True(kit.Audio.Outputs.Single().Disposed);
    }

    [FfmpegFact]
    public async Task No_sound_device_ends_listening_with_a_reason_and_one_warning()
    {
        await using var server = new TestStreamServer();
        server.SetLive(Live);
        await using var kit = new RealEngineKit();
        var engine = kit.Engine;
        kit.Audio.OpenFails = "No sound device found";
        var channel = engine.AddChannel("DJ One", server.Url(Live), true, RecorderChoice.Auto);
        await engine.StartAsync();
        await WaitForRecording(engine, channel, 3);

        engine.StartListening(channel.Id);
        await WaitFor(() => engine.Listening is { State: ListenState.Off, Detail: not null }, 10);

        Assert.Equal(new ListenStatus(channel.Id, ListenState.Off, "No sound device found"), engine.Listening);
        Assert.Single(engine.Activity, a => a.Level == ActivityLevel.Warning && a.ChannelName == "DJ One"
            && a.Message == "could not listen: No sound device found");
        Assert.Equal(ChannelState.Recording, engine.GetStatus(channel.Id).State);   // the recording does not care
        engine.StopRecording(channel.Id);
        await WaitForState(engine, channel, ChannelState.Live);
        await AssertPlays(engine.Recordings.Single().FilePath);
    }

    // ---- the session on files that ffmpeg writes (also what streamlink writes: MPEG-TS) ----

    /// <summary>ffmpeg writes a test recording in real time: video and (optionally) a sine, to a file that grows.</summary>
    private sealed class GrowingFile : IDisposable
    {
        private readonly Process _ffmpeg;

        public GrowingFile(string file, string format, bool audio = true, int seconds = 30)
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=15" };
            if (audio) args.AddRange(["-re", "-f", "lavfi", "-i", "sine=frequency=440"]);
            args.AddRange(["-t", seconds.ToString(), "-c:v", "libx264", "-preset", "ultrafast", "-g", "15"]);
            if (audio) args.AddRange(["-c:a", "aac"]);
            args.AddRange(["-f", format, "-y", file]);
            var psi = new ProcessStartInfo(TestTools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            _ffmpeg = Process.Start(psi)!;
            _ffmpeg.ErrorDataReceived += (_, _) => { };
            _ffmpeg.BeginErrorReadLine();
        }

        public void Dispose()
        {
            try { _ffmpeg.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _ffmpeg.WaitForExit(5000);
            _ffmpeg.Dispose();
        }
    }

    private static ListenSession NewSession(TempDir dir, string file, FakeAudio audio, ChildProcessJob job, Action? firstSound = null,
        Func<int>? volume = null) =>
        new(Guid.NewGuid(), TestTools.Ffmpeg!, file, DateTime.UtcNow, job, audio.Open, volume ?? (() => 100), firstSound ?? (() => { }));

    [FfmpegTheory]
    [InlineData("matroska", ".mkv")]
    [InlineData("mpegts", ".ts")]
    public async Task A_session_plays_a_growing_file_and_ends_when_the_recording_ends(string format, string extension)
    {
        using var dir = new TempDir();
        using var job = new ChildProcessJob();
        var audio = new FakeAudio();
        var file = dir.Combine("rec" + extension);
        using var writer = new GrowingFile(file, format);
        await WaitFor(() => File.Exists(file) && new FileInfo(file).Length > 300_000, 20);

        var first = 0;
        var session = NewSession(dir, file, audio, job, () => Interlocked.Increment(ref first));
        session.Start();
        var output = await WaitForOutput(audio);
        await WaitFor(() => output.Bytes >= 2 * OneSecond, 15);
        Assert.Equal(1, first);
        Assert.True(output.AnySound);
        Assert.False(session.Completion.IsCompleted);

        session.RecordingEnded();
        await session.FileReleased.WaitAsync(TimeSpan.FromSeconds(5));   // the handle is closed at once
        Assert.Null(await session.Completion.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(output.Drained);
        Assert.True(output.Disposed);
        if (session.ProcessId is { } pid) AssertProcessGone(pid);
    }

    private static async Task<FakeAudioOutput> WaitForOutput(FakeAudio audio)
    {
        await WaitFor(() => audio.Outputs.Length > 0, 10);
        return audio.Outputs[0];
    }

    [FfmpegFact]
    public async Task A_recording_without_an_audio_track_ends_the_session_with_a_plain_reason()
    {
        using var dir = new TempDir();
        using var job = new ChildProcessJob();
        var audio = new FakeAudio();
        var file = dir.Combine("silent.mkv");
        using var writer = new GrowingFile(file, "matroska", audio: false);
        await WaitFor(() => File.Exists(file) && new FileInfo(file).Length > 100_000, 20);

        var session = NewSession(dir, file, audio, job);
        session.Start();
        Assert.Equal("The recording has no audio track", await session.Completion.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(session.FileReleased.IsCompleted);
        Assert.True(audio.Outputs.Single().Disposed);
    }

    [FfmpegFact]
    public async Task A_session_that_is_stopped_before_it_has_data_ends_cleanly()
    {
        using var dir = new TempDir();
        using var job = new ChildProcessJob();
        var audio = new FakeAudio();
        var file = dir.Combine("empty.mkv");
        File.WriteAllBytes(file, []);   // the recorder created it, nothing written yet

        var session = NewSession(dir, file, audio, job);
        session.Start();
        await Task.Delay(500);
        session.Stop();
        Assert.Null(await session.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(session.FileReleased.IsCompleted);
        Assert.Null(session.ProcessId);
    }
}
