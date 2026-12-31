using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Fixes of the full check (docs\review\2026-12-31-full-check.md) around recording: F9, F11, F17, F18, F25.</summary>
public class FullCheckRecordingFixesTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/moonwave.live.ts";

    /// <summary>Patient: other tests keep the machine busy.</summary>
    private static Task Wait(Func<bool> condition, int seconds = 20) => JsonStoreTests.WaitFor(condition, seconds);

    /// <summary>A live stream is recording and has delivered data.</summary>
    private static async Task<FakeSession> RecordingSession(WorkerKit kit, int index = 0)
    {
        await WorkerKit.Until(() => kit.Sessions.Length > index, "a session starts");
        var session = kit.Sessions[index];
        session.Feed(500_000, TimeSpan.FromSeconds(10));
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Recording, "state Recording");
        return session;
    }

    /// <summary>The recorder wrote a file and reports it.</summary>
    private static void Deliver(FakeSession session)
    {
        File.WriteAllBytes(session.Request.FilePath, new byte[200_000]);
        session.Feed(200_000, TimeSpan.FromSeconds(8));
    }

    // ---- F11: a refused check says nothing about the stream ----

    [Fact]
    public async Task A_refused_check_does_not_forget_a_stop_by_user()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        await RecordingSession(kit);
        worker.StopRecording();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");

        kit.Host.Answer = ProbeAnswer.Refused;
        kit.Host.Live = false;
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "the refused check");
        kit.Host.Answer = ProbeAnswer.Normal;
        kit.Host.Live = true;
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Live, "live again");
        await kit.Advance(60);

        Assert.Single(kit.Sessions);
        Assert.Equal(1, kit.Host.WentLiveCount);   // still the same live period: no second "is live"
        Assert.Equal(0, kit.Host.LiveEndedCount);
    }

    [Fact]
    public async Task Record_after_a_stop_is_not_lost_when_its_check_is_refused()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        await RecordingSession(kit);
        worker.StopRecording();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");

        kit.Host.Answer = ProbeAnswer.Refused;
        kit.Host.Live = false;
        worker.StartRecording();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "the refused check");
        kit.Host.Answer = ProbeAnswer.Normal;
        kit.Host.Live = true;

        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the recording the user asked for");
    }

    [Fact]
    public async Task A_manual_recording_goes_on_after_refused_checks_longer_than_the_quick_window()
    {
        await using var kit = new WorkerKit(autoRecord: false, live: true);
        kit.Begin().StartRecording();
        var first = await RecordingSession(kit);

        kit.Host.Answer = ProbeAnswer.Refused;
        kit.Host.Live = false;
        first.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "the refused check", 10);
        await kit.Advance(120);   // longer than the quick window
        Assert.NotNull(kit.Status.NextCheckUtc);

        kit.Host.Answer = ProbeAnswer.Normal;
        kit.Host.Live = true;
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "recording again", 60);
        Assert.Equal(1, kit.Host.WentLiveCount);
    }

    // ---- F9: "last live" is when the live period ended ----

    [Fact]
    public async Task The_host_is_told_once_when_a_live_period_ends()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Begin();
        var session = await RecordingSession(kit);
        Assert.Equal(0, kit.Host.LiveEndedCount);

        kit.Host.Live = false;
        session.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline");
        await kit.Advance(60);   // more checks of an offline stream

        Assert.Equal(1, kit.Host.LiveEndedCount);
    }

    [Fact]
    public async Task Last_live_is_set_again_when_the_live_period_ends()
    {
        var clock = new FakeClock();
        await using var kit = new EngineKit(time: clock);
        var engine = kit.Engine;
        kit.Live = true;
        engine.AddChannel("Moonwave", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        var session = kit.Backend.Sessions[0];
        Deliver(session);
        await Wait(() => engine.ActiveRecordingCount == 1);
        var wentLive = engine.Channels.Single().LastLiveUtc!.Value;

        clock.Advance(TimeSpan.FromHours(1));
        kit.Live = false;
        session.End(SessionEnd.StreamEnded);

        await Wait(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));   // the check after the recording comes a moment later
            return engine.Channels.Single().LastLiveUtc >= wentLive.AddHours(1);
        });
    }

    // ---- F17: a second StopAsync waits for the first ----

    [Fact]
    public async Task A_second_stop_waits_until_the_first_one_is_through()
    {
        using var hold = new ManualResetEventSlim();
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        var stopping = false;
        engine.StatusChanged += s =>
        {
            if (s.State != ChannelState.Stopping) return;
            Volatile.Write(ref stopping, true);
            hold.Wait(TimeSpan.FromSeconds(30));   // the stop of the recording takes its time
        };
        engine.AddChannel("Moonwave", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        Deliver(kit.Backend.Sessions[0]);
        await Wait(() => engine.ActiveRecordingCount == 1);

        var first = Task.Run(() => engine.StopAsync(TimeSpan.FromSeconds(60)));
        await Wait(() => Volatile.Read(ref stopping));
        var second = engine.StopAsync(TimeSpan.FromSeconds(1));
        Assert.False(second.IsCompleted);

        hold.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(RecordingStatus.Completed, engine.Recordings.Single().Status);
    }

    // ---- F18: the note of a removed stream ----

    [Fact]
    public async Task Removing_a_stream_that_records_says_so_in_the_note()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        var channel = engine.AddChannel("Moonwave", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        Deliver(kit.Backend.Sessions[0]);
        await Wait(() => engine.ActiveRecordingCount == 1);

        engine.RemoveChannel(channel.Id);

        await Wait(() => engine.Recordings.Single().Status == RecordingStatus.Completed);
        Assert.Equal("Stopped: the stream was removed", engine.Recordings.Single().Note);
    }

    // ---- F25: a question to streamlink without an answer is asked again ----

    [Fact]
    public async Task A_link_streamlink_did_not_answer_for_is_asked_again_after_a_while()
    {
        using var dir = new TempDir();
        using var job = new ChildProcessJob();
        var clock = new FakeClock();
        // stands in for streamlink: exit code 2 (no answer) until the file "ready" exists
        var script = dir.Combine("streamlink-standin.cmd");
        File.WriteAllText(script, "@echo off\r\necho x>>\"%~dp0runs.txt\"\r\nif exist \"%~dp0ready\" exit /b 0\r\nexit /b 2\r\n");
        var runs = dir.Combine("runs.txt");
        int Runs()
        {
            try { return File.Exists(runs) ? File.ReadAllText(runs).Count(c => c == 'x') : 0; }
            catch (IOException) { return 0; }   // the script is writing it right now
        }
        var check = new StreamlinkUrlCheck(new AppPaths(dir.Path), () => script, job, clock);
        const string url = "https://example.com/moonwave";

        check.Warm(url, RecorderChoice.Auto);
        await Wait(() => Runs() == 1);
        await Task.Delay(1000);   // the process ends
        File.WriteAllText(dir.Combine("ready"), "");
        check.Warm(url, RecorderChoice.Auto);   // too soon
        await Task.Delay(500);
        Assert.Equal(1, Runs());
        Assert.Null(check.CanHandle(url));

        await Wait(() =>
        {
            clock.Advance(StreamlinkUrlCheck.RetryAfter);
            check.Warm(url, RecorderChoice.Auto);
            return check.CanHandle(url) == true;   // the second question was asked and answered
        });
    }

    [Fact]
    public async Task A_live_check_asks_streamlink_again_for_a_link_without_an_answer()
    {
        var clock = new FakeClock();
        await using var kit = new EngineKit(time: clock);
        var engine = kit.Engine;
        // auto record off: after the start nothing asks about the link until the test checks it
        var channel = engine.AddChannel("Moonwave", "https://example.org/moonwave", false, RecorderChoice.Auto);
        await engine.StartAsync();
        await Task.Delay(1000);   // the empty streamlink.exe of the kit does not start: no answer
        // stands in for a streamlink that says yes: cmd.exe ignores the arguments, finds its input closed and ends with 0
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Path.Combine(kit.Paths.Root, "tools", "streamlink", "bin", "streamlink.exe"), overwrite: true);
        var host = (IChannelHost)engine;
        Assert.Equal(SourceKind.Direct, host.Classify(channel));

        await Wait(() =>
        {
            clock.Advance(StreamlinkUrlCheck.RetryAfter);
            engine.CheckNow(channel.Id);
            return host.Classify(channel) == SourceKind.Page;   // the check asked, and the answer came
        });
    }
}
