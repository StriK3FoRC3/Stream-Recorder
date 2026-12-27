using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Stands in for ffmpeg in the post-process queue: counts the jobs and writes what a repair would write.</summary>
internal sealed class RepairProbe
{
    private int _running;
    private int _finished;

    public ConcurrentQueue<PostProcessJob> Jobs { get; } = new();

    /// <summary>The status and note of the entry at the moment its job started.</summary>
    public ConcurrentQueue<(RecordingStatus? Status, string? Note)> Seen { get; } = new();

    public bool Fail { get; set; }
    public string Reason { get; set; } = "ffmpeg exit code 1";

    /// <summary>While set, a job does not end.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public int MaxConcurrent { get; private set; }
    public int Finished => Volatile.Read(ref _finished);
    public Func<Guid, RecordingEntry?> Lookup { get; set; } = _ => null;

    public async Task<PostProcessResult> Run(PostProcessJob job, CancellationToken ct)
    {
        var now = Interlocked.Increment(ref _running);
        lock (this) MaxConcurrent = Math.Max(MaxConcurrent, now);
        var entry = Lookup(job.RecordingId);
        Seen.Enqueue((entry?.Status, entry?.Note));
        Jobs.Enqueue(job);
        try
        {
            if (Gate != null) await Gate.Task.WaitAsync(ct);
            var size = new FileInfo(job.SourcePath).Length;
            if (Fail)
                return new PostProcessResult(job, false, job.SourcePath, OutputFormat.Mkv, size, "Repair failed: " + Reason, false, Reason);
            if (job.Repair)
            {
                File.WriteAllBytes(job.SourcePath, MkvFixtures.Finished((int)size));   // the index is back
                return new PostProcessResult(job, true, job.SourcePath, OutputFormat.Mkv, size, null);
            }
            var mp4 = Path.ChangeExtension(job.SourcePath, ".mp4");
            File.WriteAllBytes(mp4, new byte[size]);
            File.Delete(job.SourcePath);
            return new PostProcessResult(job, true, mp4, OutputFormat.Mp4, size, null);
        }
        catch (OperationCanceledException)   // the queue is disposed: the real one reports "cancelled" with AppExit
        {
            return new PostProcessResult(job, false, job.SourcePath, OutputFormat.Mkv, new FileInfo(job.SourcePath).Length,
                "Repair failed: cancelled", true, "cancelled");
        }
        finally
        {
            Interlocked.Decrement(ref _running);
            Interlocked.Increment(ref _finished);
        }
    }
}

/// <summary>An .mkv that ffmpeg could not finish is found and repaired by the app itself (engine with fakes).</summary>
public class AutoRepairTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/dj.live.ts";

    private static Task Wait(Func<bool> condition, int seconds = 20) => JsonStoreTests.WaitFor(condition, Math.Max(seconds, 20));

    private static EngineKit Kit(RepairProbe probe)
    {
        var kit = new EngineKit(postProcess: probe.Run);
        probe.Lookup = id => kit.Engine.Recordings.FirstOrDefault(e => e.Id == id);
        kit.Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0 });   // the tests change the free space of the fake disk
        return kit;
    }

    /// <summary>A live stream is recorded; the recorder wrote <paramref name="bytes"/>. The session is still running.</summary>
    private static async Task<(Channel Channel, FakeSession Session)> Record(EngineKit kit, byte[] bytes)
    {
        var engine = kit.Engine;
        kit.Live = true;
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
        var session = kit.Backend.Sessions[0];
        File.WriteAllBytes(session.Request.FilePath, bytes);
        session.Feed(bytes.Length, TimeSpan.FromSeconds(8));
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Recording);
        kit.Live = false;   // it is over: no second recording
        return (channel, session);
    }

    private static string AppLog(EngineKit kit) =>
        string.Join("\n", Directory.EnumerateFiles(kit.Paths.Logs, "app-*.log").Select(File.ReadAllText));

    // ---- when a recording ends ----

    [Fact]
    public async Task A_recording_that_ends_with_an_unfinished_mkv_is_repaired_by_itself_and_keeps_its_note()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        var engine = kit.Engine;
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());
        var file = session.Request.FilePath;
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);

        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => probe.Finished == 1 && engine.Recordings[0].Status == RecordingStatus.Completed);

        var job = Assert.Single(probe.Jobs);
        Assert.True(job.Repair);
        Assert.Equal(file, job.SourcePath);
        Assert.Equal(((RecordingStatus?)RecordingStatus.Converting, (string?)"The stream stopped sending data"), Assert.Single(probe.Seen));   // busy while it runs, the note stays
        var entry = Assert.Single(engine.Recordings);
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal("The stream stopped sending data", entry.Note);   // not "Repaired"
        Assert.Equal(file, entry.FilePath);
        Assert.Equal(new FileInfo(file).Length, entry.SizeBytes);
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(file));
        Assert.True(changes >= 2);   // busy, then done

        Assert.DoesNotContain(engine.Activity, a => a.Level is ActivityLevel.Warning or ActivityLevel.Error);
        Assert.DoesNotContain(engine.Activity, a => a.Message.Contains("Repaired") || a.Message.Contains("seek index"));   // the app log only
        Assert.Contains("Rebuilt the seek index of", AppLog(kit));
        using var onDisk = JsonDocument.Parse(kit.Read("history.json"));
        Assert.Equal("Completed", onDisk.RootElement.GetProperty("Recordings")[0].GetProperty("Status").GetString());
    }

    [Fact]
    public async Task A_finished_mkv_is_not_repaired()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        var (_, session) = await Record(kit, MkvFixtures.Finished());

        session.End(SessionEnd.StreamEnded);
        await Wait(() => kit.Engine.Recordings[0].Status == RecordingStatus.Completed && kit.Engine.ActiveRecordingCount == 0);
        await Task.Delay(500);

        Assert.Empty(probe.Jobs);
        Assert.Equal("Stream ended", kit.Engine.Recordings[0].Note);
    }

    [Fact]
    public async Task A_file_that_cannot_be_judged_is_never_repaired()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        var (_, session) = await Record(kit, new byte[200_000]);   // zeros: unknown

        session.End(SessionEnd.StreamEnded);
        await Wait(() => kit.Engine.Recordings[0].Status == RecordingStatus.Completed && kit.Engine.ActiveRecordingCount == 0);
        await Task.Delay(500);

        Assert.Empty(probe.Jobs);
    }

    [Fact]
    public async Task With_the_mp4_setting_the_conversion_runs_and_no_extra_repair()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        kit.Engine.UpdateSettings(s => s with { Format = OutputFormat.Mp4 });
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());

        session.End(SessionEnd.StreamEnded);
        await Wait(() => probe.Finished == 1 && kit.Engine.Recordings[0].Status == RecordingStatus.Completed);
        await Task.Delay(500);

        var job = Assert.Single(probe.Jobs);
        Assert.False(job.Repair);   // the conversion writes a new file with an index anyway
        Assert.Equal(OutputFormat.Mp4, job.Target);
        Assert.EndsWith(".mp4", kit.Engine.Recordings[0].FilePath);
    }

    [Fact]
    public async Task A_ts_recording_is_never_looked_at()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        kit.Engine.UpdateSettings(s => s with { Format = OutputFormat.Ts });
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());   // unfinished bytes, but the file is a .ts
        Assert.EndsWith(".ts", session.Request.FilePath);

        session.End(SessionEnd.StreamEnded);
        await Wait(() => kit.Engine.Recordings[0].Status == RecordingStatus.Completed && kit.Engine.ActiveRecordingCount == 0);
        await Task.Delay(500);

        Assert.Empty(probe.Jobs);
    }

    [Fact]
    public async Task A_recording_that_is_closed_with_the_app_is_not_repaired_then_but_at_the_next_start()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());
        var file = session.Request.FilePath;

        await kit.Engine.StopAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(probe.Jobs);   // the app is closing: nothing new is started
        var closed = Assert.Single(kit.Engine.Recordings);
        Assert.Equal(RecordingStatus.Completed, closed.Status);
        Assert.Equal("Stopped: the app was closed", closed.Note);
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
        await kit.Engine.DisposeAsync();

        var second = kit.Create();
        await second.StartAsync();
        await Wait(() => probe.Finished == 1 && second.Recordings[0].Status == RecordingStatus.Completed);

        Assert.True(Assert.Single(probe.Jobs).Repair);
        Assert.Equal("Stopped: the app was closed", second.Recordings[0].Note);
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(file));
    }

    // ---- when the engine starts ----

    private static RecordingEntry Entry(RecordingStatus status, string file, string? note = null) => new()
    {
        ChannelId = Guid.NewGuid(), ChannelName = "DJ", FilePath = file, Status = status, Format = OutputFormat.Mkv,
        StartedUtc = DateTime.UtcNow.AddHours(-3), EndedUtc = DateTime.UtcNow.AddHours(-2), Note = note,
    };

    private static string Make(EngineKit kit, string relative, byte[] bytes)
    {
        var path = kit.Paths.ToAbsolute(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void WriteHistory(EngineKit kit, params RecordingEntry[] entries)
    {
        var file = new HistoryFile
        {
            Recordings = [.. entries.Select(e => StoredRecording.From(e with { FilePath = kit.Paths.ToAbsolute(e.FilePath) }, kit.Paths))],
        };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(file, JsonStore<HistoryFile>.Options));
    }

    [Fact]
    public async Task At_start_every_unfinished_mkv_in_the_history_is_repaired_one_after_the_other()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        await kit.Engine.DisposeAsync();
        var unfinished = Entry(RecordingStatus.Completed, "Recordings/DJ/a.mkv", "The stream stopped sending data");
        var interrupted = Entry(RecordingStatus.Interrupted, "Recordings/DJ/b.mkv", "The app closed or crashed while recording");
        var third = Entry(RecordingStatus.Completed, "Recordings/DJ/c.mkv", "Stream ended");
        var finished = Entry(RecordingStatus.Completed, "Recordings/DJ/finished.mkv", "Stream ended");
        var zeros = Entry(RecordingStatus.Completed, "Recordings/DJ/zeros.mkv", "Stream ended");
        var transport = Entry(RecordingStatus.Completed, "Recordings/DJ/old.ts", "Stream ended") with { Format = OutputFormat.Ts };
        var missing = Entry(RecordingStatus.Completed, "Recordings/DJ/gone.mkv", "Stream ended") with { StartedUtc = DateTime.UtcNow };
        var failedBefore = Entry(RecordingStatus.Interrupted, "Recordings/DJ/failed.mkv", "The seek index could not be rebuilt: ffmpeg exit code 1");
        foreach (var name in new[] { "a", "b", "c", "failed" }) Make(kit, $"Recordings/DJ/{name}.mkv", MkvFixtures.Unfinished());
        Make(kit, "Recordings/DJ/finished.mkv", MkvFixtures.Finished());
        Make(kit, "Recordings/DJ/zeros.mkv", new byte[200_000]);
        Make(kit, "Recordings/DJ/old.ts", MkvFixtures.Unfinished());
        WriteHistory(kit, unfinished, interrupted, third, finished, zeros, transport, missing, failedBefore);
        var before = File.ReadAllBytes(kit.Paths.ToAbsolute("Recordings/DJ/failed.mkv"));

        var engine = kit.Create();
        Assert.Empty(probe.Jobs);   // the pass is part of the start, not of the constructor
        await engine.StartAsync();
        await Wait(() => probe.Finished == 3 && engine.Recordings.Count(e => e.Status == RecordingStatus.Converting) == 0);
        await Task.Delay(500);

        Assert.Equal(3, probe.Jobs.Count);
        Assert.All(probe.Jobs, j => Assert.True(j.Repair));
        Assert.Equal(1, probe.MaxConcurrent);   // one after the other
        Assert.Equal(new[] { "a.mkv", "b.mkv", "c.mkv" }, probe.Jobs.Select(j => Path.GetFileName(j.SourcePath)).Order());
        var list = engine.Recordings.ToDictionary(e => e.Id);
        foreach (var entry in new[] { unfinished, interrupted, third })
        {
            Assert.Equal(RecordingStatus.Completed, list[entry.Id].Status);
            Assert.Equal(entry.Note, list[entry.Id].Note);   // the notes stay
            Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(list[entry.Id].FilePath));
        }
        Assert.Equal(RecordingStatus.Interrupted, list[failedBefore.Id].Status);
        Assert.Equal(before, File.ReadAllBytes(kit.Paths.ToAbsolute("Recordings/DJ/failed.mkv")));   // not tried again by itself
        Assert.Equal("Stream ended", list[finished.Id].Note);
        Assert.DoesNotContain(engine.Activity, a => a.Level is ActivityLevel.Warning or ActivityLevel.Error);
    }

    [Fact]
    public async Task The_start_pass_does_not_touch_a_file_that_is_being_recorded()
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());   // a running recording is unfinished by nature
        var running = Assert.Single(kit.Engine.Recordings);
        Assert.Equal(RecordingStatus.Recording, running.Status);

        kit.Engine.RepairUnfinishedRecordings();
        await kit.Engine.RepairRecordingAsync(running.Id);
        await Task.Delay(300);

        Assert.Empty(probe.Jobs);
        Assert.Equal(RecordingStatus.Recording, kit.Engine.Recordings.Single().Status);
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(session.Request.FilePath));
    }

    [Fact]
    public async Task Without_ffmpeg_the_start_pass_does_nothing_and_says_nothing()
    {
        var probe = new RepairProbe();
        await using var kit = new EngineKit(fakeTools: false, postProcess: probe.Run);
        await kit.Engine.DisposeAsync();
        var entry = Entry(RecordingStatus.Completed, "Recordings/DJ/a.mkv", "Stream ended");
        Make(kit, "Recordings/DJ/a.mkv", MkvFixtures.Unfinished());
        WriteHistory(kit, entry);

        var engine = kit.Create();
        await engine.StartAsync();
        await Task.Delay(300);

        Assert.Empty(probe.Jobs);
        Assert.Equal(RecordingStatus.Completed, engine.Recordings.Single().Status);
        Assert.DoesNotContain(engine.Activity, a => a.Message.Contains("Repair") || a.Message.Contains("seek index"));
    }

    // ---- when it does not work ----

    [Fact]
    public async Task A_failed_automatic_repair_leaves_the_file_says_why_and_offers_the_manual_repair()
    {
        var probe = new RepairProbe { Fail = true };
        await using var kit = Kit(probe);
        var engine = kit.Engine;
        var bytes = MkvFixtures.Unfinished();
        var (_, session) = await Record(kit, bytes);
        var file = session.Request.FilePath;

        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => probe.Finished == 1 && engine.Recordings[0].Status == RecordingStatus.Interrupted);

        var entry = Assert.Single(engine.Recordings);
        Assert.Equal("The seek index could not be rebuilt: ffmpeg exit code 1", entry.Note);
        Assert.Equal(file, entry.FilePath);
        Assert.Equal(bytes, File.ReadAllBytes(file));   // untouched
        Assert.Contains(engine.Activity, a => a.Level == ActivityLevel.Warning
            && a.Message.StartsWith("Could not rebuild the seek index of ") && a.Message.Contains("ffmpeg exit code 1"));
        using var onDisk = JsonDocument.Parse(kit.Read("history.json"));
        Assert.Equal("Interrupted", onDisk.RootElement.GetProperty("Recordings")[0].GetProperty("Status").GetString());

        // the manual Repair (shown for Interrupted) works as before
        probe.Fail = false;
        await engine.RepairRecordingAsync(entry.Id);
        var repaired = Assert.Single(engine.Recordings);
        Assert.Equal(RecordingStatus.Completed, repaired.Status);
        Assert.Equal("Repaired", repaired.Note);
        Assert.Contains(engine.Activity, a => a.Level == ActivityLevel.Success && a.Message.StartsWith("Repaired "));
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(file));
        Assert.Equal(2, probe.Jobs.Count);
    }

    [Fact]
    public async Task A_file_whose_automatic_repair_failed_is_not_tried_again_at_the_next_start()
    {
        var probe = new RepairProbe { Fail = true };
        await using var kit = Kit(probe);
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());
        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => probe.Finished == 1 && kit.Engine.Recordings[0].Status == RecordingStatus.Interrupted);
        await kit.Engine.DisposeAsync();

        var second = kit.Create();
        await second.StartAsync();
        await Task.Delay(500);

        Assert.Single(probe.Jobs);
        Assert.Equal(RecordingStatus.Interrupted, second.Recordings[0].Status);
    }

    [Fact]
    public async Task A_repair_that_the_closing_app_cancels_leaves_the_entry_as_it_was_without_a_warning()
    {
        var probe = new RepairProbe { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var kit = Kit(probe);
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());
        var file = session.Request.FilePath;
        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => probe.Jobs.Count == 1);
        Assert.Equal(RecordingStatus.Converting, kit.Engine.Recordings[0].Status);

        await kit.Engine.StopAsync(TimeSpan.FromSeconds(10));   // cancels the running job

        var entry = Assert.Single(kit.Engine.Recordings);
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal("The stream stopped sending data", entry.Note);
        Assert.DoesNotContain(kit.Engine.Activity, a => a.Level is ActivityLevel.Warning or ActivityLevel.Error);
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));   // the next start repairs it
    }
    [Fact]
    public async Task A_repair_that_fails_to_start_in_the_real_queue_is_a_failure_and_not_a_crash()
    {
        await using var kit = new EngineKit();   // no fake runner: the queue runs the empty ffmpeg.exe, which cannot start
        kit.Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0 });
        var bytes = MkvFixtures.Unfinished();
        var (_, session) = await Record(kit, bytes);
        var file = session.Request.FilePath;

        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => kit.Engine.Recordings[0].Status == RecordingStatus.Interrupted);

        var entry = kit.Engine.Recordings[0];
        Assert.StartsWith("The seek index could not be rebuilt: ", entry.Note);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.part.*"));
        Assert.Contains(kit.Engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.StartsWith("Could not rebuild the seek index"));
    }

    [Theory]
    [InlineData(false)]   // one byte less than the file plus 1 GB
    [InlineData(true)]    // exactly the file plus 1 GB: enough
    public async Task A_repair_needs_the_size_of_the_file_plus_1_GB_free(bool enough)
    {
        await using var kit = new EngineKit();   // the real queue, so the real check
        kit.Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0 });
        var bytes = MkvFixtures.Unfinished(300_000);
        var (_, session) = await Record(kit, bytes);
        var file = session.Request.FilePath;
        kit.FreeBytes = bytes.Length + 1024L * 1024 * 1024 - (enough ? 0 : 1);

        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => kit.Engine.Recordings[0].Status == RecordingStatus.Interrupted);   // the fake ffmpeg cannot copy: it fails either way

        var note = kit.Engine.Recordings[0].Note!;
        Assert.StartsWith("The seek index could not be rebuilt: ", note);
        Assert.Equal(!enough, note.Contains("not enough free disk space"));
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.part.*"));
    }

    [Theory]
    [InlineData(false)]   // one byte less than the file plus 1 GB plus the "keep free" limit of 50 GB
    [InlineData(true)]    // exactly that: enough
    public async Task A_repair_must_not_push_the_drive_under_the_keep_free_limit(bool enough)
    {
        await using var kit = new EngineKit();   // the real queue, so the real check; the default limit is 50 GB
        Assert.Equal(50, kit.Engine.Settings.MinFreeDiskGb);
        var bytes = MkvFixtures.Unfinished(300_000);
        var gb = 1024L * 1024 * 1024;
        var (_, session) = await Record(kit, bytes);
        var file = session.Request.FilePath;
        kit.FreeBytes = bytes.Length + gb + 50 * gb - (enough ? 0 : 1);

        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => kit.Engine.Recordings[0].Status == RecordingStatus.Interrupted);   // the fake ffmpeg cannot copy: it fails either way

        var note = kit.Engine.Recordings[0].Note!;
        Assert.StartsWith("The seek index could not be rebuilt: ", note);
        Assert.Equal(!enough, note.Contains("not enough free disk space"));
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    // ---- what the start pass does not try again ----

    [Theory]
    [InlineData(RecordingStatus.Interrupted, "The seek index could not be rebuilt: ffmpeg exit code 1")]
    [InlineData(RecordingStatus.Completed, "Stream ended. Silence not cut: the seek index could not be rebuilt: the new file is too small")]
    [InlineData(RecordingStatus.Interrupted, "Repair failed: ffmpeg exit code 1")]
    public async Task A_file_whose_repair_failed_before_is_not_copied_again_at_every_start(RecordingStatus status, string note)
    {
        var probe = new RepairProbe();
        await using var kit = Kit(probe);
        await kit.Engine.DisposeAsync();
        var entry = Entry(status, "Recordings/DJ/failed.mkv", note);
        Make(kit, "Recordings/DJ/failed.mkv", MkvFixtures.Unfinished());
        WriteHistory(kit, entry);

        var engine = kit.Create();
        await engine.StartAsync();
        await Task.Delay(500);

        Assert.Empty(probe.Jobs);
        Assert.Equal(note, engine.Recordings.Single().Note);
    }

    // ---- never two jobs, never a lost entry ----

    [Fact]
    public async Task One_file_never_gets_two_jobs_and_its_entry_stays_while_the_file_is_replaced()
    {
        var probe = new RepairProbe { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var kit = Kit(probe);
        var engine = kit.Engine;
        var (_, session) = await Record(kit, MkvFixtures.Unfinished());
        var file = session.Request.FilePath;
        session.End(SessionEnd.Stalled, "Connection timed out");
        await Wait(() => probe.Jobs.Count == 1);
        var id = engine.Recordings[0].Id;
        Assert.Equal(RecordingStatus.Converting, engine.Recordings[0].Status);   // the busy state

        engine.RepairUnfinishedRecordings();          // the start pass again
        await engine.RepairRecordingAsync(id);        // the user clicks Repair
        await engine.RepairRecordingAsync(id);
        Assert.Single(probe.Jobs);

        // the file is gone for a moment (the repair replaces it): the entry must not be removed, however often the list looks
        File.Move(file, file + ".moved");
        engine.RefreshRecordingFiles();
        engine.RefreshRecordingFiles();
        engine.RefreshRecordingFiles();
        Assert.Equal(id, Assert.Single(engine.Recordings).Id);
        File.Move(file + ".moved", file);

        probe.Gate.SetResult();
        await Wait(() => probe.Finished == 1 && engine.Recordings[0].Status == RecordingStatus.Completed);
        Assert.Single(probe.Jobs);
        Assert.Equal(1, probe.MaxConcurrent);
    }

    // ---- the waits of the recorder ----

    [Fact]
    public void The_stall_stop_wait_is_long_enough_for_ffmpegs_own_give_up_and_the_stop_wait_stays_short()
    {
        var t = RecorderTimeouts.Default;
        Assert.Equal(TimeSpan.FromSeconds(10), t.StopWait);   // a stop that somebody asked for must not take long
        Assert.Equal(TimeSpan.FromSeconds(70), t.StallStopWait);
        Assert.Equal(TimeSpan.FromSeconds(70), t.StallStopWaitOrDefault);
        // measured: ffmpeg that waits for a silent server gives up 102 s after the cut; the watchdog fires after 45 s
        Assert.True(t.Stall + t.StallStopWaitOrDefault > TimeSpan.FromSeconds(102));
    }

    [Fact]
    public void Without_a_stall_stop_wait_the_stop_wait_is_used()
    {
        var t = new RecorderTimeouts(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4));
        Assert.Null(t.StallStopWait);
        Assert.Equal(TimeSpan.FromSeconds(3), t.StallStopWaitOrDefault);
    }
}

/// <summary>
/// The kill of a recorder that does not end: after the stall watchdog it gets the long wait, after a stop that somebody asked for the
/// short one. A stand-in script plays ffmpeg (it ignores "q" like ffmpeg does while it connects again).
/// </summary>
public class StopWaitTests
{
    private static (IRecordingSession Session, RecordingLog Log) Start(RecorderKit kit, string body, RecorderTimeouts timeouts)
    {
        var script = kit.Dir.Combine("ffmpeg-standin.cmd");
        File.WriteAllText(script, "@echo off\r\n" + body + "\r\n");
        var log = kit.Log.OpenRecording("test");
        var request = new RecordingRequest(Guid.NewGuid(), "http://127.0.0.1:1/x.ts", SourceKind.Direct,
            kit.Dir.Combine("out.mkv"), OutputFormat.Mkv, DateTime.UtcNow, log);
        var recorder = new FfmpegRecorder(script, request, timeouts, kit.Job, _ => { });
        recorder.Start();
        return (recorder, log);
    }

    private static RecorderTimeouts Times(TimeSpan startWindow, TimeSpan stopWait, TimeSpan? stallStopWait, TimeSpan? stall = null) =>
        new(startWindow, stall ?? TimeSpan.FromSeconds(30), stopWait, TimeSpan.FromMilliseconds(100), 1, stallStopWait);

    [Fact]
    public async Task After_the_stall_watchdog_the_recorder_gets_the_long_wait_and_ends_by_itself()
    {
        using var kit = new RecorderKit();
        var timer = Stopwatch.StartNew();
        // some data first (the file grows once), then nothing for about 6 s
        var (session, log) = Start(kit, $"echo data> \"{kit.Dir.Combine("out.mkv")}\"\r\nping -n 8 127.0.0.1 > nul",
            Times(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20), stall: TimeSpan.FromSeconds(1)));
        using (session) using (log)
        {
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(SessionEnd.Stalled, result.End);
            Assert.Equal(0, result.ExitCode);   // it was not killed: it ended after its 7 s
            Assert.True(timer.Elapsed > TimeSpan.FromSeconds(5), timer.Elapsed.ToString());
        }
    }

    [Fact]
    public async Task When_no_data_came_at_all_the_watchdog_does_not_give_the_long_wait()
    {
        using var kit = new RecorderKit();
        var timer = Stopwatch.StartNew();
        var (session, log) = Start(kit, "ping -n 30 127.0.0.1 > nul",   // no file
            Times(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(25)));
        using (session) using (log)
        {
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(SessionEnd.Stalled, result.End);
            Assert.NotEqual(0, result.ExitCode);   // killed after the short wait: there is no file worth waiting for
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), timer.Elapsed.ToString());
        }
    }

    [Fact]
    public async Task Without_a_long_wait_the_watchdog_kills_after_the_stop_wait_as_before()
    {
        using var kit = new RecorderKit();
        var timer = Stopwatch.StartNew();
        var (session, log) = Start(kit, "ping -n 30 127.0.0.1 > nul",
            Times(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), null));
        using (session) using (log)
        {
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(SessionEnd.Stalled, result.End);
            Assert.NotEqual(0, result.ExitCode);   // killed
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), timer.Elapsed.ToString());
        }
    }

    [Fact]
    public async Task A_stop_that_somebody_asked_for_kills_after_the_short_wait_even_when_a_long_one_is_set()
    {
        using var kit = new RecorderKit();
        var (session, log) = Start(kit, "ping -n 60 127.0.0.1 > nul",
            Times(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(50)));
        using (session) using (log)
        {
            await Task.Delay(500);
            var timer = Stopwatch.StartNew();

            await session.StopAsync();
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(SessionEnd.Stopped, result.End);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), timer.Elapsed.ToString());   // not the 50 s
        }
    }
}

/// <summary>A repair replaces the only copy of a recording: it must be a finished .mkv. A stand-in script plays ffmpeg and writes the "repaired" file.</summary>
public class RepairResultCheckTests
{
    private static async Task<(PostProcessResult Result, string File)> Run(RecorderKit kit, byte[] source, byte[] output)
    {
        var file = kit.Dir.Combine("show.mkv");
        File.WriteAllBytes(file, source);
        var prepared = kit.Dir.Combine("prepared.bin");
        File.WriteAllBytes(prepared, output);
        var script = kit.Dir.Combine("ffmpeg-standin.cmd");
        // the last argument of ffmpeg is the output file
        File.WriteAllText(script, "@echo off\r\nfor %%a in (%*) do set last=%%~a\r\ncopy /y \"" + prepared + "\" \"%last%\" > nul\r\n");

        await using var queue = new PostProcessQueue(() => script, kit.Job);
        var done = new TaskCompletionSource<PostProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Finished += r => done.TrySetResult(r);
        queue.Enqueue(new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));
        return (await done.Task.WaitAsync(TimeSpan.FromSeconds(30)), file);
    }

    [Fact]
    public async Task A_new_file_that_is_still_unfinished_does_not_replace_the_original()
    {
        using var kit = new RecorderKit();
        var source = MkvFixtures.Unfinished(300_000);

        var (result, file) = await Run(kit, source, MkvFixtures.Unfinished(300_000));

        Assert.False(result.Success);
        Assert.Equal("the new file is not finished", result.Reason);
        Assert.Equal(source, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(kit.Dir.Path, "*.part.*"));
    }

    [Fact]
    public async Task A_new_file_that_is_finished_replaces_the_original()
    {
        using var kit = new RecorderKit();
        var fixed_ = MkvFixtures.Finished(300_000);

        var (result, file) = await Run(kit, MkvFixtures.Unfinished(300_000), fixed_);

        Assert.True(result.Success, result.Reason);
        Assert.Equal(fixed_, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(kit.Dir.Path, "*.part.*"));
    }
}
