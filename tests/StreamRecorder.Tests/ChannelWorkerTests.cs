using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Runs one ChannelWorker against a fake host, a fake backend and a fake clock.</summary>
internal sealed class WorkerKit : IAsyncDisposable
{
    public const string Url = "https://stream.vrcdn.live/live/dj.live.ts";

    public FakeClock Clock { get; } = new();
    public FakeHost Host { get; }
    public ChannelWorker Worker { get; }
    public Channel Channel { get; }
    public DateTimeOffset Start { get; }

    public WorkerKit(bool autoRecord = true, bool live = false, string? channelUrl = null)
    {
        Start = Clock.GetUtcNow();
        Host = new FakeHost(Clock) { Live = live };
        Channel = new Channel { Name = "DJ", Url = channelUrl ?? Url, AutoRecord = autoRecord, AddedUtc = Start.UtcDateTime };
        Worker = new ChannelWorker(Channel, Host, Clock, TimeSpan.Zero, () => 0);   // no jitter, first check at once
    }

    public ChannelStatus Status => Worker.Status;
    public FakeSession[] Sessions => Host.Backend.Sessions;
    public TimeSpan Elapsed(FakeSession session) => session.StartedAt - Start;

    public ChannelWorker Begin()
    {
        Worker.Start();
        return Worker;
    }

    /// <summary>Waits in real time for the worker to react. The clock does not move.</summary>
    public static async Task Until(Func<bool> condition, string what, int seconds = 20)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(5);
        Assert.True(condition(), $"Timed out waiting for: {what}");
    }

    /// <summary>
    /// True when the worker has nothing to do until the clock moves or a test acts: it waits on a session that is still
    /// running, or it is parked on its timed wait (a fake timer is due in the future). While it handles a result or a
    /// check it is neither, and it reads the clock more than once on the way (a session start, then the next check).
    /// The clock must not move in that time, or the two reads disagree.
    /// </summary>
    private bool IsParked()
    {
        var sessions = Sessions;
        if (sessions.Length > 0 && !sessions[^1].Completion.IsCompleted) return true;
        // a channel that is not checked waits for a command only: no timer
        return Clock.HasPendingTimer || Status is { IsChecking: false, Detail: ChannelStatus.NotCheckedDetail };
    }

    /// <summary>Waits in real time until <see cref="IsParked"/>. The clock does not move. Fails after <paramref name="seconds"/>.</summary>
    private async Task Settle(string what, int seconds = 20)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        // asked once: a worker that was parked can wake up right after (a command it has not taken yet)
        bool parked;
        while (!(parked = IsParked()) && DateTime.UtcNow < end) await Task.Delay(1);
        Assert.True(parked, $"The worker did not settle (no running session and no timed wait) {what}");
    }

    /// <summary>Moves the fake clock in 1 s steps until the condition holds. The worker settles before every step.</summary>
    public async Task AdvanceUntil(Func<bool> condition, string what, int maxSeconds = 300)
    {
        for (var i = 0; i < maxSeconds; i++)
        {
            await Settle($"before waiting for: {what}");
            if (condition()) break;
            Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await Until(condition, what);
    }

    /// <summary>Moves the fake clock by <paramref name="seconds"/>, one second at a time. The worker settles before every step and after the last.</summary>
    public async Task Advance(int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            await Settle($"before clock step {i + 1} of {seconds}");
            Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await Settle($"after {seconds} clock steps");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in Sessions) session.End(SessionEnd.Stopped);
        await Worker.StopAsync(TimeSpan.FromSeconds(5));
        Host.Dispose();
    }
}

public class ChannelWorkerTests
{
    private static readonly TimeSpan Ten = TimeSpan.FromSeconds(10);

    /// <summary>A live stream is recording and has delivered data.</summary>
    private static async Task<FakeSession> RecordingSession(WorkerKit kit, int index = 0)
    {
        await WorkerKit.Until(() => kit.Sessions.Length > index, "a session starts");
        var session = kit.Sessions[index];
        session.Feed(500_000, Ten);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Recording, "state Recording");
        return session;
    }

    [Fact]
    public async Task Auto_start_when_the_stream_goes_live()
    {
        await using var kit = new WorkerKit();
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");
        Assert.Equal("HTTP 401", kit.Status.Detail);
        Assert.Empty(kit.Sessions);

        kit.Host.Live = true;
        await kit.AdvanceUntil(() => kit.Sessions.Length == 1, "a session starts");
        Assert.Equal(TimeSpan.FromSeconds(30), kit.Elapsed(kit.Sessions[0]));   // the next check (the interval of the fake host)
        Assert.Equal(WorkerKit.Url, kit.Sessions[0].Request.Url);
        Assert.Equal(1, kit.Host.WentLiveCount);
        Assert.NotNull(kit.Status.LiveSinceUtc);

        var session = kit.Sessions[0];
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Starting, "Starting");
        Assert.Equal(0, kit.Host.StartedCount);

        session.Feed(500_000, Ten);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Recording, "Recording");
        await WorkerKit.Until(() => kit.Host.StartedCount == 1, "the host is told");   // the state is published a moment before
        Assert.Equal(500_000, kit.Status.Recording!.Bytes);
        Assert.Null(kit.Status.NextCheckUtc);
        Assert.True(kit.Worker.IsRecording);

        kit.Host.Live = false;
        session.End(SessionEnd.StreamEnded);
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");
        Assert.True(kit.Host.Ended[0].Kept);
        Assert.Equal(StopReason.None, kit.Host.Ended[0].Stop);
        Assert.False(kit.Worker.IsRecording);

        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline again", 10);
        Assert.Null(kit.Status.LiveSinceUtc);
        Assert.Single(kit.Sessions);
    }

    [Fact]
    public async Task A_stream_that_is_live_at_the_first_check_starts_at_once()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "a session starts");
        Assert.Equal(TimeSpan.Zero, kit.Elapsed(kit.Sessions[0]));
        Assert.Equal("A title", kit.Host.Tickets.Length == 1 ? "A title" : "");
    }

    [Fact]
    public async Task Manual_start_records_a_live_stream_even_without_auto_record()
    {
        await using var kit = new WorkerKit(autoRecord: false, live: true);
        var worker = kit.Begin();
        await kit.Advance(20);
        Assert.Empty(kit.Sessions);   // auto record is off

        worker.StartRecording();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "a session starts");   // no waiting for the next check
        Assert.Equal(TimeSpan.FromSeconds(20), kit.Elapsed(kit.Sessions[0]));
    }

    [Fact]
    public async Task Manual_start_on_an_offline_stream_says_not_live()
    {
        await using var kit = new WorkerKit(autoRecord: false);
        var worker = kit.Begin();

        worker.StartRecording();
        await WorkerKit.Until(() => kit.Status.Detail == "Not live right now", "the answer");
        Assert.Empty(kit.Sessions);
        Assert.Null(kit.Status.NextCheckUtc);

        // the request is used up: when the stream goes live later, nothing checks and nothing starts by itself
        kit.Host.Live = true;
        await kit.Advance(35);   // more than the fake host's interval of 30 s
        AssertNotChecked(kit);
        Assert.Single(kit.Host.Probed);
        Assert.Empty(kit.Sessions);
    }

    [Fact]
    public async Task Stop_by_user_does_not_restart_until_the_stream_was_offline_once()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var first = await RecordingSession(kit);

        worker.StopRecording();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");
        Assert.Equal(1, first.StopCalls);
        Assert.Equal(StopReason.User, kit.Host.Ended[0].Stop);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");

        await kit.Advance(90);   // several checks, the stream stays live
        Assert.Single(kit.Sessions);
        Assert.Equal(ChannelState.Live, kit.Status.State);

        kit.Host.Live = false;
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline");
        kit.Host.Live = true;
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "recording again after a new live period");
    }

    [Fact]
    public async Task Manual_start_works_again_after_a_stop_by_user()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        await RecordingSession(kit);
        worker.StopRecording();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");

        worker.StartRecording();
        await WorkerKit.Until(() => kit.Sessions.Length == 2, "a second session");
    }

    [Fact]
    public async Task Stop_and_start_commands_that_do_not_fit_are_ignored()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        await RecordingSession(kit);

        worker.StartRecording();   // already recording
        worker.CheckNow();
        await kit.Advance(3);
        Assert.Single(kit.Sessions);
        Assert.Equal(ChannelState.Recording, kit.Status.State);

        await using var idle = new WorkerKit();
        idle.Begin().StopRecording();   // not recording
        await WorkerKit.Until(() => idle.Status.State == ChannelState.Offline, "Offline");
        Assert.Empty(idle.Sessions);
    }

    [Fact]
    public async Task A_stream_hiccup_makes_a_second_file_after_three_seconds()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Begin();
        var first = await RecordingSession(kit);

        first.End(SessionEnd.StreamEnded);   // the stream is still live for the next probe
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the first file is finalized");
        var endedAt = kit.Clock.GetUtcNow();

        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "a second session");
        Assert.Equal(TimeSpan.FromSeconds(3), kit.Sessions[1].StartedAt - endedAt);
        var tickets = kit.Host.Tickets;
        Assert.Equal(2, tickets.Length);
        Assert.NotEqual(tickets[0].FilePath, tickets[1].FilePath);
        Assert.NotEqual(tickets[0].Id, tickets[1].Id);
    }

    [Fact]
    public async Task Failed_starts_back_off_and_the_third_one_is_an_error()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Backend.OnStart = (session, _) => session.End(SessionEnd.Failed, "boom");
        kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "the first try");

        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the second try");
        await WorkerKit.Until(() => kit.Host.Ended.Length == 2, "the second failure is processed");
        await WorkerKit.Until(() => kit.Status is { State: ChannelState.Live, Detail: { } d } && d.Contains("boom"), "the second failure is shown");   // the status follows the recording's end
        Assert.Equal(ChannelState.Live, kit.Status.State);   // two failures are not an error yet
        Assert.Contains("boom", kit.Status.Detail);

        await kit.AdvanceUntil(() => kit.Sessions.Length == 3, "the third try");
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Error, "Error");
        Assert.Equal("boom", kit.Status.Detail);
        Assert.Single(kit.Host.Problems);

        await kit.AdvanceUntil(() => kit.Sessions.Length == 6, "six tries");
        var seconds = kit.Sessions.Select(s => (int)(s.StartedAt - kit.Sessions[0].StartedAt).TotalSeconds).ToArray();
        Assert.Equal([0, 2, 7, 17, 37, 77], seconds);   // waits of 2, 5, 10, 20, 40 s
        Assert.Single(kit.Host.Problems);   // told once
        Assert.All(kit.Host.Ended, e => Assert.False(e.Kept));
    }

    // The real site, run 1: a positive check, then ffmpeg got 401 after 3 s, and the stream was not recorded for minutes.

    [Fact]
    public async Task A_start_the_server_refuses_once_is_tried_again_after_two_seconds()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index == 0) session.End(SessionEnd.Failed, "Server returned 401 Unauthorized");
        };
        kit.Begin();
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the second try");
        Assert.Equal(TimeSpan.FromSeconds(2), kit.Sessions[1].StartedAt - kit.Sessions[0].StartedAt);
        await RecordingSession(kit, 1);
        Assert.Single(kit.Host.Probed.Skip(1));   // the one check before the second try
    }

    [Fact]
    public async Task After_a_refused_start_the_worker_checks_every_five_seconds_for_a_minute_and_records_when_the_stream_is_back()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Settings = new AppSettings { DirectCheckSeconds = 15 };
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index == 0)
            {
                kit.Host.Live = false;   // the server stops answering right after it refused the start
                session.End(SessionEnd.Failed, "Server returned 401 Unauthorized");
            }
        };
        kit.Begin();
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline after the refusal");
        Assert.Equal(TimeSpan.FromSeconds(5), kit.Status.NextCheckUtc - kit.Status.LastCheckedUtc);

        await kit.Advance(30);
        Assert.Single(kit.Sessions);
        var backAt = kit.Clock.GetUtcNow();
        kit.Host.Live = true;
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "recording when the stream is back");
        Assert.True(kit.Sessions[1].StartedAt - backAt <= TimeSpan.FromSeconds(6), "found within one quick check");
    }

    [Fact]
    public async Task The_quick_checks_end_after_a_minute()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Settings = new AppSettings { DirectCheckSeconds = 15 };
        kit.Host.Backend.OnStart = (session, _) =>
        {
            kit.Host.Live = false;
            session.End(SessionEnd.Failed, "Server returned 401 Unauthorized");
        };
        kit.Begin();
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline after the refusal");
        var refusedAt = kit.Clock.GetUtcNow();

        await kit.AdvanceUntil(() => kit.Status.LastCheckedUtc > refusedAt.UtcDateTime.AddSeconds(62), "a check after the window");
        Assert.Equal(TimeSpan.FromSeconds(15), kit.Status.NextCheckUtc - kit.Status.LastCheckedUtc);   // the normal interval again
    }

    [Fact]
    public async Task After_a_recording_that_dropped_an_offline_check_is_followed_by_quick_checks()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Settings = new AppSettings { DirectCheckSeconds = 15 };
        kit.Begin();
        var first = await RecordingSession(kit);

        kit.Host.Live = false;
        first.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline");
        Assert.Equal(TimeSpan.FromSeconds(5), kit.Status.NextCheckUtc - kit.Status.LastCheckedUtc);
    }

    [Fact]
    public async Task A_session_with_no_data_at_all_counts_as_a_failed_start()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Backend.OnStart = (session, _) => session.End(SessionEnd.Stalled, "No data received");
        kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "the first try");
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the second try");
        Assert.Equal(TimeSpan.FromSeconds(2), kit.Sessions[1].StartedAt - kit.Sessions[0].StartedAt);
    }

    [Fact]
    public async Task A_session_that_ran_30_seconds_resets_the_backoff()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index != 2) session.End(SessionEnd.Failed, "boom");   // the third one works
        };
        kit.Begin();
        await kit.AdvanceUntil(() => kit.Sessions.Length == 3, "the third try");   // fails at 0 s and 2 s, works from 7 s
        var good = await RecordingSession(kit, 2);

        await kit.Advance(31);
        good.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Sessions.Length == 5, "two more tries");
        Assert.Equal(TimeSpan.FromSeconds(2), kit.Sessions[4].StartedAt - kit.Sessions[3].StartedAt);   // 2 s again, not 10 s
    }

    [Fact]
    public async Task A_short_session_does_not_reset_the_backoff()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index != 1) session.End(SessionEnd.Failed, "boom");
        };
        kit.Begin();
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the second try");
        var second = await RecordingSession(kit, 1);   // works for 10 s of the clock only
        await kit.Advance(10);
        second.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Sessions.Length == 4, "two more tries");
        // the failure count was 1 before the good session: the next failures wait 5 s, then 10 s
        Assert.Equal(TimeSpan.FromSeconds(5), kit.Sessions[3].StartedAt - kit.Sessions[2].StartedAt);
    }

    [Fact]
    public async Task Master_switch_off_keeps_showing_live_but_starts_nothing()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Settings = new AppSettings { AutoRecordEnabled = false, DirectCheckSeconds = 15 };
        var worker = kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");
        await kit.Advance(60);
        Assert.Empty(kit.Sessions);
        Assert.Equal(ChannelState.Live, kit.Status.State);
        Assert.True(kit.Host.Probed.Length >= 4);   // it keeps probing

        kit.Host.Settings = new AppSettings { AutoRecordEnabled = true };
        worker.CheckNow();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "recording after the switch is on");
    }

    [Fact]
    public async Task Master_switch_off_leaves_a_running_recording_alone()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Begin();
        var session = await RecordingSession(kit);

        kit.Host.Settings = new AppSettings { AutoRecordEnabled = false };
        await kit.Advance(30);
        Assert.Equal(0, session.StopCalls);
        Assert.Equal(ChannelState.Recording, kit.Status.State);
    }

    [Fact]
    public async Task Disk_guard_stops_the_session_and_blocks_new_ones_until_there_is_space()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var session = await RecordingSession(kit);

        kit.Host.PreFlightError = "Disk almost full";
        worker.DiskLow();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");
        Assert.Equal(1, session.StopCalls);
        Assert.Equal(StopReason.DiskFull, kit.Host.Ended[0].Stop);
        Assert.True(kit.Host.Ended[0].Kept);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Error, "Error");
        Assert.Equal("Disk almost full", kit.Status.Detail);

        await kit.Advance(60);
        Assert.Single(kit.Sessions);
        Assert.Equal("Disk almost full", kit.Status.Detail);

        kit.Host.PreFlightError = null;   // space is back: this is not a stop by the user
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "recording again");
    }

    [Fact]
    public async Task A_failing_pre_flight_check_shows_an_error_and_starts_nothing()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.PreFlightError = "FFmpeg not found";
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Error, "Error");
        Assert.Equal("FFmpeg not found", kit.Status.Detail);
        Assert.Empty(kit.Sessions);
        Assert.Empty(kit.Host.Tickets);
    }

    [Fact]
    public async Task Changing_the_link_while_recording_stops_the_session_and_continues_with_the_new_link()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var first = await RecordingSession(kit);

        const string newUrl = "https://stream.vrcdn.live/live/other.live.ts";
        worker.Update(kit.Channel with { Url = newUrl });

        await WorkerKit.Until(() => kit.Sessions.Length == 2, "a session for the new link");
        Assert.Equal(1, first.StopCalls);
        Assert.Equal(StopReason.LinkChanged, kit.Host.Ended[0].Stop);
        Assert.Equal(newUrl, kit.Sessions[1].Request.Url);
        Assert.Equal(newUrl, kit.Host.Probed[^1]);
        Assert.Equal(TimeSpan.Zero, kit.Sessions[1].StartedAt - first.StartedAt);   // no waiting
    }

    [Fact]
    public async Task Changing_only_the_name_or_auto_record_does_not_stop_a_recording()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var session = await RecordingSession(kit);

        worker.Update(kit.Channel with { Name = "Renamed", AutoRecord = false });
        await kit.Advance(10);
        Assert.Equal(0, session.StopCalls);
        Assert.Equal(ChannelState.Recording, kit.Status.State);
    }

    // ---- auto-record off: not checked ----

    private static void AssertNotChecked(WorkerKit kit)
    {
        Assert.Equal(ChannelState.Unknown, kit.Status.State);
        Assert.Equal(ChannelStatus.NotCheckedDetail, kit.Status.Detail);
        Assert.Null(kit.Status.NextCheckUtc);
        Assert.Null(kit.Status.LiveSinceUtc);
        Assert.False(kit.Status.IsChecking);
    }

    /// <summary>Advances far beyond every interval, quick window and backoff: no check must happen.</summary>
    private static async Task AssertNoMoreChecks(WorkerKit kit)
    {
        var checks = kit.Host.Probed.Length;
        await kit.Advance(200);
        Assert.Equal(checks, kit.Host.Probed.Length);
    }

    [Fact]
    public async Task With_auto_record_off_nothing_is_checked_not_even_after_a_link_edit()
    {
        await using var kit = new WorkerKit(autoRecord: false, live: true);
        var worker = kit.Begin();
        await AssertNoMoreChecks(kit);
        Assert.Empty(kit.Host.Probed);
        AssertNotChecked(kit);

        worker.Update(kit.Channel with { Url = "https://stream.vrcdn.live/live/other.live.ts" });
        worker.Retime();
        await AssertNoMoreChecks(kit);
        Assert.Empty(kit.Host.Probed);
        AssertNotChecked(kit);
    }

    [Theory]
    [InlineData(false, ChannelState.Offline, "HTTP 401")]
    [InlineData(true, ChannelState.Live, "Live")]
    public async Task Check_now_checks_once_and_the_answer_is_forgotten_after_one_interval(bool live, ChannelState state, string detail)
    {
        await using var kit = new WorkerKit(autoRecord: false, live: live);
        var worker = kit.Begin();
        worker.CheckNow();
        await WorkerKit.Until(() => kit.Status.State == state, "the answer");
        Assert.Equal(detail, kit.Status.Detail);
        Assert.Null(kit.Status.NextCheckUtc);
        Assert.Equal(live ? 1 : 0, kit.Host.WentLiveCount);

        await kit.Advance(29);
        Assert.Equal(state, kit.Status.State);
        await kit.Advance(1);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Unknown, "forgotten");
        AssertNotChecked(kit);
        await AssertNoMoreChecks(kit);
        Assert.Single(kit.Host.Probed);
        Assert.Empty(kit.Sessions);
    }

    [Fact]
    public async Task A_manual_recording_is_followed_up_and_then_the_checks_end()
    {
        await using var kit = new WorkerKit(autoRecord: false, live: true);
        var worker = kit.Begin();
        worker.StartRecording();
        var first = await RecordingSession(kit);

        first.End(SessionEnd.StreamEnded);   // a drop: still live, the manual live period goes on
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "finalized");
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the reconnect", 10);
        var second = await RecordingSession(kit, 1);

        kit.Host.Live = false;
        second.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline", 10);
        var checks = kit.Host.Probed.Length;
        await kit.Advance(20);
        Assert.True(kit.Host.Probed.Length >= checks + 3, "the quick checks run");

        await kit.Advance(90);   // the quick window and one interval are over
        AssertNotChecked(kit);
        await AssertNoMoreChecks(kit);
        Assert.Equal(2, kit.Sessions.Length);
    }

    [Fact]
    public async Task A_stop_by_user_ends_the_manual_recording_and_the_checks()
    {
        await using var kit = new WorkerKit(autoRecord: false, live: true);
        var worker = kit.Begin();
        worker.StartRecording();
        await RecordingSession(kit);

        worker.StopRecording();
        await WorkerKit.Until(() => kit.Status.Detail == "Stopped by you", "stopped");
        Assert.Null(kit.Status.NextCheckUtc);
        await kit.Advance(31);
        AssertNotChecked(kit);
        await AssertNoMoreChecks(kit);
        Assert.Single(kit.Host.Probed);
    }

    [Fact]
    public async Task Failed_starts_of_a_manual_recording_are_retried_while_the_stream_is_live()
    {
        await using var kit = new WorkerKit(autoRecord: false, live: true);
        kit.Host.Backend.OnStart = (session, _) => session.End(SessionEnd.Failed, "boom");
        kit.Begin().StartRecording();
        // before the worker took the request it looks "not checked", with nothing to wait for: the clock must not move yet
        await WorkerKit.Until(() => kit.Sessions.Length >= 1, "the first try");
        await kit.AdvanceUntil(() => kit.Sessions.Length == 5, "five tries");

        kit.Host.Live = false;
        await kit.Advance(200);
        AssertNotChecked(kit);
        await AssertNoMoreChecks(kit);
    }

    [Fact]
    public async Task Switching_auto_record_off_drops_the_waiting_check_and_on_checks_at_once()
    {
        await using var kit = new WorkerKit();
        var worker = kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");

        worker.Update(kit.Channel with { AutoRecord = false });
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Unknown, "not checked, without moving the clock");
        AssertNotChecked(kit);
        await AssertNoMoreChecks(kit);
        Assert.Single(kit.Host.Probed);

        kit.Host.Live = true;
        worker.Update(kit.Channel);
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "checked at once");
    }

    [Fact]
    public async Task Switching_auto_record_off_ends_the_quick_checks_of_an_automatic_recording()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var session = await RecordingSession(kit);
        kit.Host.Live = false;
        session.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline", 10);

        worker.Update(kit.Channel with { AutoRecord = false });
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Unknown, "not checked");
        await AssertNoMoreChecks(kit);
    }

    [Fact]
    public async Task A_recording_that_runs_when_auto_record_is_switched_off_goes_on_and_is_not_followed_by_checks()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var session = await RecordingSession(kit);
        worker.Update(kit.Channel with { AutoRecord = false });
        await kit.Advance(10);
        Assert.Equal(0, session.StopCalls);
        Assert.Equal(ChannelState.Recording, kit.Status.State);

        session.End(SessionEnd.StreamEnded);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Unknown, "not checked");
        AssertNotChecked(kit);
        await AssertNoMoreChecks(kit);
        Assert.Single(kit.Sessions);
        Assert.Single(kit.Host.Probed);
    }

    [Fact]
    public async Task Switching_auto_record_off_keeps_the_follow_up_of_a_manual_recording()
    {
        await using var kit = new WorkerKit(live: true);
        var worker = kit.Begin();
        var first = await RecordingSession(kit);
        worker.StopRecording();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");
        worker.StartRecording();
        var manual = await RecordingSession(kit, 1);

        worker.Update(kit.Channel with { AutoRecord = false });
        manual.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Sessions.Length == 3, "the reconnect", 10);
        Assert.Equal(1, first.StopCalls);
    }

    [Fact]
    public async Task Progress_is_published_about_once_per_second()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Begin();
        var session = await RecordingSession(kit);
        var before = kit.Host.Statuses.Length;

        for (var i = 1; i <= 20; i++) session.Feed(500_000 + i * 1000, Ten);   // 20 reports within the same second
        await Task.Delay(100);
        Assert.True(kit.Host.Statuses.Length - before <= 2, $"{kit.Host.Statuses.Length - before} status events");

        kit.Clock.Advance(TimeSpan.FromSeconds(1));
        session.Feed(900_000, Ten);
        await WorkerKit.Until(() => kit.Status.Recording?.Bytes == 900_000, "the next report is published");
    }

    [Fact]
    public async Task Shutdown_stops_a_running_recording_cleanly_and_ends_the_loop()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Begin();
        var session = await RecordingSession(kit);

        await kit.Worker.StopAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, session.StopCalls);
        Assert.True(session.Disposed);
        Assert.Equal(StopReason.Shutdown, kit.Host.Ended.Single().Stop);
        Assert.False(kit.Worker.IsRecording);
    }

    [Fact]
    public async Task Shutdown_of_an_idle_worker_returns_at_once()
    {
        await using var kit = new WorkerKit();
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");
        await kit.Worker.StopAsync(TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // VRCDN: the HTTP link of the same stream is checked and tried first, the own (RTSP) link second.

    private const string RtspUrl = "rtsp://stream.vrcdn.live/live/dj";

    private static WorkerKit AlternateKit(bool live = false, bool alternateLive = true)
    {
        var kit = new WorkerKit(live: live, channelUrl: RtspUrl);
        kit.Host.AlternateUrl = WorkerKit.Url;
        kit.Host.AlternateLive = alternateLive;
        return kit;
    }

    [Fact]
    public async Task The_http_link_is_checked_and_recorded_first_and_the_own_link_is_not_asked()
    {
        await using var kit = AlternateKit(live: true);   // both links are live
        kit.Begin();
        var session = await RecordingSession(kit);
        Assert.Equal(WorkerKit.Url, session.Request.Url);
        Assert.Equal([WorkerKit.Url], kit.Host.Probed);
        Assert.Equal(1, kit.Host.WentLiveCount);
        await WorkerKit.Until(() => kit.Host.OtherLink.Length == 1, "the activity entry is written");
        Assert.True(kit.Host.OtherLink[0].FromAlternate);
        Assert.Null(kit.Host.OtherLink[0].TookOverFrom);
    }

    [Fact]
    public async Task A_stream_live_only_on_the_own_link_is_checked_second_and_recorded_from_it()
    {
        await using var kit = AlternateKit(live: true, alternateLive: false);
        kit.Begin();
        var session = await RecordingSession(kit);
        Assert.Equal(RtspUrl, session.Request.Url);
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Host.Probed);   // the second link only because the first is not live
        Assert.Equal(1, kit.Host.WentLiveCount);
        Assert.Empty(kit.Host.OtherLink);   // the link the user entered: nothing to say
        Assert.False(kit.Host.Tickets[0].FromAlternate);
    }

    [Fact]
    public async Task The_status_names_the_link_only_when_the_first_link_is_not_live()
    {
        await using var onHttp = AlternateKit();
        onHttp.Host.Settings = onHttp.Host.Settings with { AutoRecordEnabled = false };
        onHttp.Begin();
        await WorkerKit.Until(() => onHttp.Status.State == ChannelState.Live, "Live");
        Assert.Equal("Live", onHttp.Status.Detail);
        Assert.NotNull(onHttp.Status.LiveSinceUtc);
        Assert.Empty(onHttp.Sessions);

        await using var onOwn = AlternateKit(live: true, alternateLive: false);
        onOwn.Host.Settings = onOwn.Host.Settings with { AutoRecordEnabled = false };
        onOwn.Begin();
        await WorkerKit.Until(() => onOwn.Status.State == ChannelState.Live, "Live");
        Assert.Equal("Live on the RTSP link only", onOwn.Status.Detail);
    }

    [Fact]
    public async Task A_start_that_fails_on_the_first_link_for_any_reason_goes_to_the_other_link_at_once()
    {
        await using var kit = AlternateKit(live: true);
        kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "the first session");
        kit.Sessions[0].Feed(2000, TimeSpan.FromSeconds(1));   // one frame, then the muxer fails: a 2 KB file
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Recording, "the first data");
        kit.Sessions[0].End(SessionEnd.StreamEnded, "Error submitting a packet to the muxer");

        await WorkerKit.Until(() => kit.Sessions.Length == 2, "the second session");   // the clock does not move
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Sessions.Select(s => s.Request.Url));
        Assert.Equal(kit.Sessions[0].Request.FilePath, kit.Sessions[1].Request.FilePath);
        Assert.Single(kit.Host.Tickets);   // one ticket: one history entry, one log
        Assert.Single(kit.Host.Discarded);   // the junk of the first try is removed before the second try writes
        Assert.Equal(TimeSpan.Zero, kit.Elapsed(kit.Sessions[1]));
        Assert.Empty(kit.Host.Ended);   // the first try was not finalized as a failed start

        await RecordingSession(kit, 1);
        await WorkerKit.Until(() => kit.Host.OtherLink.Length == 2, "the activity entries are written");
        Assert.Equal("HTTP", kit.Host.OtherLink[1].TookOverFrom);   // the entry that names the link that failed
        Assert.False(kit.Host.OtherLink[1].FromAlternate);
        Assert.Equal(2, kit.Host.StartedCount);
        Assert.Equal(1, kit.Host.StartedAgainCount);   // "Recording started" is said once
        Assert.Empty(kit.Host.Problems);
        Assert.Single(kit.Host.Probed);   // no extra check, no backoff

        kit.Sessions[1].End(SessionEnd.StreamEnded);
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the session is finalized");
        await WorkerKit.Until(() => kit.Status.Detail == "Recording ended, checking again", "the end is shown");   // the status follows the recording's end
        Assert.True(kit.Host.Ended[0].Kept);
        Assert.Equal("HTTP", kit.Host.Ended[0].Ticket.TookOverFrom);
        Assert.Equal(ChannelState.Live, kit.Status.State);
        Assert.Equal("Recording ended, checking again", kit.Status.Detail);   // not "Could not start recording"
    }

    [Fact]
    public async Task A_start_with_zero_bytes_on_the_first_link_goes_to_the_other_link_at_once()
    {
        await using var kit = AlternateKit(live: true);
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index == 0) session.End(SessionEnd.Failed, "Server returned 401 Unauthorized");
        };
        kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 2, "the second session");
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Sessions.Select(s => s.Request.Url));
        Assert.Single(kit.Host.Discarded);
        await RecordingSession(kit, 1);
        Assert.Empty(kit.Host.Problems);
    }

    [Fact]
    public async Task When_both_links_fail_it_is_one_failed_start_with_the_normal_backoff_and_the_last_error()
    {
        await using var kit = AlternateKit(live: true);
        kit.Host.Backend.OnStart = (session, index) => session.End(SessionEnd.Failed, index % 2 == 0 ? "first error" : "last error");
        kit.Begin();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the failed start is processed");
        await WorkerKit.Until(() => kit.Status.Detail?.Contains("last error") == true, "the failure is shown");   // the status follows the recording's end
        Assert.Equal(2, kit.Sessions.Length);
        Assert.Single(kit.Host.Discarded);   // the first try; the last one is removed by EndRecording
        Assert.Equal(ChannelState.Live, kit.Status.State);   // one failure is not an error
        Assert.Contains("last error", kit.Status.Detail);

        await kit.AdvanceUntil(() => kit.Sessions.Length == 4, "the next try");
        Assert.Equal(TimeSpan.FromSeconds(2), kit.Elapsed(kit.Sessions[2]));   // backoff 2 s
        Assert.Equal(kit.Elapsed(kit.Sessions[2]), kit.Elapsed(kit.Sessions[3]));   // the other link at once again
        Assert.Equal([WorkerKit.Url, RtspUrl, WorkerKit.Url, RtspUrl], kit.Sessions.Select(s => s.Request.Url));

        await kit.AdvanceUntil(() => kit.Sessions.Length == 6, "the third try");
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Error, "Error after three failed starts");
        Assert.Single(kit.Host.Problems);
        Assert.Equal(TimeSpan.FromSeconds(7), kit.Elapsed(kit.Sessions[4]));   // then 5 s
    }

    [Fact]
    public async Task The_link_that_recorded_well_is_tried_first_until_the_stream_goes_offline()
    {
        await using var kit = AlternateKit(live: true);
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index == 0) session.End(SessionEnd.Failed, "refused");   // the HTTP link fails once
        };
        kit.Begin();
        var first = await RecordingSession(kit, 1);
        Assert.Equal(RtspUrl, first.Request.Url);
        await kit.Advance(31);   // a good session: 30 s or more
        first.End(SessionEnd.StreamEnded);
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");

        await kit.AdvanceUntil(() => kit.Sessions.Length == 3, "the next recording");
        Assert.Equal(RtspUrl, kit.Sessions[2].Request.Url);   // remembered: the own link first
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Host.Probed);   // and the check asked it first
        var second = await RecordingSession(kit, 2);

        kit.Host.Live = false;
        kit.Host.AlternateLive = false;
        second.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline");   // the live period is over
        kit.Host.Live = true;
        kit.Host.AlternateLive = true;
        await kit.AdvanceUntil(() => kit.Sessions.Length == 4, "a recording in the new live period");
        Assert.Equal(WorkerKit.Url, kit.Sessions[3].Request.Url);   // forgotten: the HTTP link first again
    }

    [Fact]
    public async Task A_short_session_does_not_make_its_link_the_remembered_one()
    {
        await using var kit = AlternateKit(live: true);
        kit.Host.Backend.OnStart = (session, index) =>
        {
            if (index == 0) session.End(SessionEnd.Failed, "refused");
        };
        kit.Begin();
        var first = await RecordingSession(kit, 1);
        await kit.Advance(10);
        first.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Sessions.Length == 3, "the next recording");
        Assert.Equal(WorkerKit.Url, kit.Sessions[2].Request.Url);
    }

    [Fact]
    public async Task A_stop_during_the_first_try_does_not_start_the_other_link()
    {
        await using var kit = AlternateKit(live: true);
        var worker = kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "the first session");
        worker.StopRecording();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");
        Assert.Single(kit.Sessions);
        Assert.Equal(StopReason.User, kit.Host.Ended[0].Stop);
        Assert.Empty(kit.Host.Discarded);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");
        Assert.Equal("Stopped by you", kit.Status.Detail);
    }

    [Fact]
    public async Task A_first_try_worth_keeping_is_never_discarded_even_when_it_ends_with_an_error()
    {
        await using var kit = AlternateKit(live: true);
        kit.Begin();
        await WorkerKit.Until(() => kit.Sessions.Length == 1, "the first session");
        kit.Sessions[0].Feed(70 * 1024, TimeSpan.FromSeconds(3));   // just over the keep rule
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Recording, "the first data");
        kit.Sessions[0].End(SessionEnd.Failed, "Connection reset");
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");
        Assert.Single(kit.Sessions);   // no second try onto the same file
        Assert.Empty(kit.Host.Discarded);
        Assert.True(kit.Host.Ended[0].Kept);
    }

    [Fact]
    public async Task A_link_that_the_check_found_not_live_is_not_tried_after_a_failed_start()
    {
        await using var kit = AlternateKit(live: true, alternateLive: false);   // only the own link is live
        kit.Host.Backend.OnStart = (session, _) => session.End(SessionEnd.Failed, "boom");
        kit.Begin();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the failed start is processed");
        await WorkerKit.Until(() => kit.Status.Detail?.Contains("boom") == true, "the failure is shown");   // the status follows the recording's end
        Assert.Single(kit.Sessions);
        Assert.Equal(RtspUrl, kit.Sessions[0].Request.Url);
        Assert.Empty(kit.Host.Discarded);
        Assert.Contains("boom", kit.Status.Detail);
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Host.Probed);
    }

    [Fact]
    public async Task A_channel_without_an_alternate_never_tries_a_second_link()
    {
        await using var kit = new WorkerKit(live: true);
        kit.Host.Backend.OnStart = (session, _) =>
        {
            session.Feed(2000, TimeSpan.FromSeconds(1));
            session.End(SessionEnd.StreamEnded, "muxer error");
        };
        kit.Begin();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the failed start is processed");
        Assert.Single(kit.Sessions);
        Assert.Empty(kit.Host.Discarded);
        Assert.Single(kit.Host.Probed);
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "the next try");
        Assert.Equal(TimeSpan.FromSeconds(2), kit.Elapsed(kit.Sessions[1]));
    }

    [Fact]
    public async Task A_stop_by_user_while_recording_from_the_http_link_does_not_restart()
    {
        await using var kit = AlternateKit();
        var worker = kit.Begin();
        var first = await RecordingSession(kit);

        worker.StopRecording();
        await WorkerKit.Until(() => kit.Host.Ended.Length == 1, "the recording is finalized");
        Assert.Equal(1, first.StopCalls);
        Assert.Equal(StopReason.User, kit.Host.Ended[0].Stop);
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Live, "Live");
        Assert.Equal("Stopped by you", kit.Status.Detail);

        await kit.Advance(90);   // several checks, the stream stays live on the HTTP link
        Assert.Single(kit.Sessions);
        Assert.Equal(ChannelState.Live, kit.Status.State);
        Assert.Equal(1, kit.Host.WentLiveCount);

        kit.Host.Live = true;   // the own link comes back: still the same live period
        await kit.Advance(40);
        Assert.Single(kit.Sessions);

        kit.Host.Live = false;
        kit.Host.AlternateLive = false;
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline");
        kit.Host.AlternateLive = true;
        await kit.AdvanceUntil(() => kit.Sessions.Length == 2, "recording again after a new live period");
    }

    [Fact]
    public async Task When_neither_link_is_live_the_channel_is_offline_with_the_answer_of_the_own_link()
    {
        await using var kit = AlternateKit(alternateLive: false);
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");
        Assert.Equal("HTTP 401", kit.Status.Detail);
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Host.Probed);
        Assert.Equal(0, kit.Host.WentLiveCount);
        Assert.Empty(kit.Sessions);
    }

    [Theory]
    [InlineData(1, "HTTP 401 (no stream)")]
    [InlineData(2, "Server refused the check (429, too many requests)")]
    public async Task The_second_link_is_not_asked_after_no_stream_or_a_refusal(int answer, string detail)
    {
        await using var kit = AlternateKit(alternateLive: false);
        kit.Host.AlternateAnswer = (ProbeAnswer)answer;
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");
        Assert.Equal(detail, kit.Status.Detail);
        Assert.Equal([WorkerKit.Url], kit.Host.Probed);
    }

    [Fact]
    public async Task In_the_quick_window_both_links_are_asked_even_after_no_stream()
    {
        await using var kit = AlternateKit(live: true);
        kit.Begin();
        var first = await RecordingSession(kit);

        kit.Host.Live = false;
        kit.Host.AlternateLive = false;
        kit.Host.AlternateAnswer = ProbeAnswer.NoStream;
        var before = kit.Host.Probed.Length;
        first.End(SessionEnd.StreamEnded);
        await kit.AdvanceUntil(() => kit.Status.State == ChannelState.Offline, "Offline");
        Assert.Equal([WorkerKit.Url, RtspUrl], kit.Host.Probed.Skip(before));
        Assert.Equal("HTTP 401", kit.Status.Detail);   // the answer of the own link

        await kit.Advance(90);   // the window is over
        before = kit.Host.Probed.Length;
        await kit.Advance(60);
        var later = kit.Host.Probed.Skip(before).ToArray();
        Assert.NotEmpty(later);
        Assert.All(later, url => Assert.Equal(WorkerKit.Url, url));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_start_on_a_refused_check_shows_the_refusal(bool alternate)
    {
        const string refused = "Server refused the check (429, too many requests)";
        await using var kit = alternate ? AlternateKit(alternateLive: false) : new WorkerKit(autoRecord: false);
        kit.Host.Answer = ProbeAnswer.Refused;
        kit.Host.AlternateAnswer = ProbeAnswer.Refused;
        var worker = kit.Begin();
        if (!alternate) worker.CheckNow();   // auto-record is off: nothing checks by itself
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");
        var checks = kit.Host.Probed.Length;
        var published = kit.Host.Statuses.Length;

        worker.StartRecording();
        await WorkerKit.Until(() => kit.Host.Probed.Length > checks
            && kit.Host.Statuses.Skip(published).Any(s => !s.IsChecking && s.State == ChannelState.Offline), "the answer");
        Assert.Equal(refused, kit.Status.Detail);
        Assert.DoesNotContain(kit.Host.Statuses, s => s.Detail == "Not live right now");
        Assert.Empty(kit.Sessions);
    }

    [Fact]
    public async Task A_channel_without_an_alternate_is_checked_once_per_check()
    {
        await using var kit = new WorkerKit();
        kit.Host.Settings = new AppSettings { DirectCheckSeconds = 15 };
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "Offline");
        await kit.Advance(40);
        var checks = kit.Host.Probed.Length;
        Assert.InRange(checks, 2, 4);
        Assert.All(kit.Host.Probed, url => Assert.Equal(WorkerKit.Url, url));
    }

    [Fact]
    public async Task Check_now_probes_without_waiting_for_the_interval()
    {
        await using var kit = new WorkerKit();
        var worker = kit.Begin();
        await WorkerKit.Until(() => kit.Host.Probed.Length == 1, "the first probe");
        await WorkerKit.Until(() => kit.Status.State == ChannelState.Offline, "the first check is done");   // a CheckNow that arrives while a check runs is absorbed by it
        worker.CheckNow();
        await WorkerKit.Until(() => kit.Host.Probed.Length == 2, "the second probe");
    }

    [Fact]
    public async Task The_check_interval_comes_from_the_settings_with_jitter()
    {
        await using var kit = new WorkerKit();
        kit.Host.Settings = new AppSettings { DirectCheckSeconds = 20 };
        kit.Begin();
        await WorkerKit.Until(() => kit.Status.LastCheckedUtc != null, "the first check is done");
        Assert.Equal(kit.Start.UtcDateTime.AddSeconds(20), kit.Status.NextCheckUtc);
    }
}

public class DiskGuardTests
{
    [Fact]
    public void Low_space_is_reported_once_and_so_is_the_recovery()
    {
        long? free = 10L * 1024 * 1024 * 1024;
        var guard = new DiskGuard(() => free, () => 2);
        Assert.Equal(DiskChange.None, guard.Check());
        Assert.False(guard.IsLow);

        free = 1L * 1024 * 1024 * 1024;
        Assert.Equal(DiskChange.BecameLow, guard.Check());
        Assert.True(guard.IsLow);
        Assert.Equal(DiskChange.None, guard.Check());

        free = 3L * 1024 * 1024 * 1024;
        Assert.Equal(DiskChange.Recovered, guard.Check());
        Assert.False(guard.IsLow);
    }

    [Fact]
    public void A_limit_of_zero_switches_it_off_and_unknown_space_is_fine()
    {
        long? free = 0;
        var limit = 0;
        var guard = new DiskGuard(() => free, () => limit);
        Assert.Equal(DiskChange.None, guard.Check());

        limit = 5;
        Assert.Equal(DiskChange.BecameLow, guard.Check());
        free = null;
        Assert.Equal(DiskChange.Recovered, guard.Check());
    }
}
