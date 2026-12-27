using System.Collections.Concurrent;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The silence cut in the engine: when it runs, what it does to the entry and the file, the Recycle Bin rule. Fake ffmpeg, fake cutter, fake bin.</summary>
public class SilenceEngineTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/dj.live.ts";

    private static Task Wait(Func<bool> condition, int seconds = 20) => JsonStoreTests.WaitFor(condition, Math.Max(seconds, 20));

    private sealed class Rig : IAsyncDisposable
    {
        public RepairProbe Probe { get; } = new();
        public FakeCutter Cutter { get; } = new();
        public FakeRecycleBin Bin { get; } = new();
        public ConcurrentQueue<string> Steps { get; } = new();
        public EngineKit Kit { get; }
        public RecorderEngine Engine => Kit.Engine;

        public Rig(bool cutSilence = true)
        {
            Cutter.Log = Steps;
            Kit = new EngineKit(postProcess: Runner, silenceCutter: Cutter, recycleBin: Bin);
            Probe.Lookup = id => Engine.Recordings.FirstOrDefault(e => e.Id == id);
            Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0, CutSilence = cutSilence });
        }

        private Task<PostProcessResult> Runner(PostProcessJob job, CancellationToken ct)
        {
            Steps.Enqueue(job.Repair ? "repair" : "convert");
            return Probe.Run(job, ct);
        }

        public async Task<(Channel Channel, FakeSession Session)> Record(byte[] bytes)
        {
            Kit.Live = true;
            var channel = Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
            await Engine.StartAsync();
            await Wait(() => Kit.Backend.Sessions.Length == 1, 10);
            var session = Kit.Backend.Sessions[0];
            File.WriteAllBytes(session.Request.FilePath, bytes);
            session.Feed(bytes.Length, TimeSpan.FromSeconds(8));
            await Wait(() => Engine.GetStatus(channel.Id).State == ChannelState.Recording);
            Kit.Live = false;
            return (channel, session);
        }

        /// <summary>A recording that ended and whose silence job is done (or still waiting at the gate).</summary>
        public async Task<string> RecordAndEnd(byte[]? bytes = null, SessionEnd end = SessionEnd.StreamEnded)
        {
            var (_, session) = await Record(bytes ?? MkvFixtures.Finished());
            session.End(end);
            return session.Request.FilePath;
        }

        public Task Idle() => Wait(() => Engine.Recordings.Count == 0 || Engine.Recordings[0].Status != RecordingStatus.Converting && Engine.Recordings[0].Status != RecordingStatus.Recording);

        public ValueTask DisposeAsync() => Kit.DisposeAsync();
    }

    private static SilenceCutResult Cut(double removed = 2520, double newSeconds = 1000, long bytes = 5000, int cuts = 2) =>
        new(SilenceCutKind.Cut, null, removed, newSeconds, bytes, cuts);

    // ---- when it runs ----

    [Fact]
    public async Task A_recording_that_ends_is_cut_when_the_setting_is_on_and_the_file_is_replaced()
    {
        await using var rig = new Rig();
        rig.Cutter.Answer = _ => Cut();
        var original = MkvFixtures.Finished(200_000);

        var file = await rig.RecordAndEnd(original);
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        var call = Assert.Single(rig.Cutter.Calls);
        Assert.Equal(file, call.Source);
        Assert.Equal(new SilenceCutOptions(120, -50, true), call.Options);   // the defaults of the settings
        var entry = Assert.Single(rig.Engine.Recordings);
        Assert.Equal("Stream ended. Silence cut: 42 min removed", entry.Note);
        Assert.Equal(1000, entry.DurationSeconds);
        Assert.Equal(file, entry.FilePath);
        Assert.Equal(5000, new FileInfo(file).Length);   // the new file took the place of the old one
        Assert.Equal(5000, entry.SizeBytes);
        Assert.Null(entry.BusyText);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.part.*"));
        Assert.Contains(rig.Engine.Activity, a => a.Level == ActivityLevel.Success && a.Message.StartsWith("Cut the silence out of") && a.Message.Contains("42 min removed"));
    }

    [Fact]
    public async Task The_row_is_busy_with_its_own_text_while_the_silence_is_cut()
    {
        await using var rig = new Rig();
        rig.Cutter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Cutter.Answer = _ => Cut();

        await rig.RecordAndEnd();
        await Wait(() => rig.Cutter.Calls.Count == 1);

        var busy = Assert.Single(rig.Engine.Recordings);
        Assert.Equal(RecordingStatus.Converting, busy.Status);
        Assert.Equal("Cutting silence", busy.BusyText);
        Assert.Equal("Stream ended", busy.Note);   // the note stays while it runs

        rig.Cutter.Gate.SetResult();
        await Wait(() => rig.Engine.Recordings[0].Status == RecordingStatus.Completed);
        Assert.Null(rig.Engine.Recordings[0].BusyText);
    }

    [Fact]
    public async Task The_busy_text_is_not_written_to_the_history_file()
    {
        await using var rig = new Rig();
        rig.Cutter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.RecordAndEnd();
        await Wait(() => rig.Cutter.Calls.Count == 1);

        Assert.DoesNotContain("Cutting silence", rig.Kit.Read("history.json"));
        rig.Cutter.Gate.SetResult();
    }

    [Fact]
    public async Task Without_the_setting_nothing_is_cut()
    {
        await using var rig = new Rig(cutSilence: false);
        await rig.RecordAndEnd();
        await rig.Idle();
        await Task.Delay(300);

        Assert.Empty(rig.Cutter.Calls);
        Assert.Equal("Stream ended", rig.Engine.Recordings[0].Note);
        Assert.Equal(RecordingStatus.Completed, rig.Engine.Recordings[0].Status);
    }

    [Fact]
    public async Task A_recording_that_the_user_stopped_is_cut_too()
    {
        await using var rig = new Rig();
        rig.Cutter.Answer = _ => Cut();
        var (channel, session) = await rig.Record(MkvFixtures.Finished());

        rig.Engine.StopRecording(channel.Id);
        await Wait(() => rig.Cutter.Calls.Count == 1 && rig.Engine.Recordings[0].Status == RecordingStatus.Completed);

        Assert.Equal("Stopped by you. Silence cut: 42 min removed", rig.Engine.Recordings[0].Note);
    }

    [Fact]
    public async Task A_ts_recording_is_not_cut()
    {
        await using var rig = new Rig();
        rig.Engine.UpdateSettings(s => s with { Format = OutputFormat.Ts });
        var (_, session) = await rig.Record(MkvFixtures.Finished());

        session.End(SessionEnd.StreamEnded);
        await Wait(() => rig.Engine.Recordings[0].Status == RecordingStatus.Completed && rig.Engine.ActiveRecordingCount == 0);
        await Task.Delay(300);

        Assert.Empty(rig.Cutter.Calls);
    }

    [Fact]
    public async Task The_steps_run_in_order_repair_then_cut_then_convert()
    {
        await using var rig = new Rig();
        rig.Engine.UpdateSettings(s => s with { Format = OutputFormat.Mp4 });
        rig.Cutter.Answer = _ => Cut();

        await rig.RecordAndEnd(MkvFixtures.Unfinished());
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }] && rig.Steps.Count == 3);

        Assert.Equal(["repair", "cut", "convert"], rig.Steps.ToArray());
        var entry = Assert.Single(rig.Engine.Recordings);
        Assert.EndsWith(".mp4", entry.FilePath);
        Assert.Equal(OutputFormat.Mp4, entry.Format);
        Assert.Equal("Stream ended. Silence cut: 42 min removed", entry.Note);
    }

    [Fact]
    public async Task A_finished_mkv_is_cut_without_a_repair()
    {
        await using var rig = new Rig();
        rig.Cutter.Answer = _ => Cut();
        await rig.RecordAndEnd(MkvFixtures.Finished());
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);
        Assert.Equal(["cut"], rig.Steps.ToArray());
    }

    [Fact]
    public async Task A_failed_repair_stops_the_cut_but_not_the_entry()
    {
        await using var rig = new Rig();
        rig.Probe.Fail = true;
        var bytes = MkvFixtures.Unfinished();

        var file = await rig.RecordAndEnd(bytes);
        await rig.Idle();
        await Wait(() => rig.Engine.Recordings[0].Status == RecordingStatus.Completed);

        Assert.Empty(rig.Cutter.Calls);
        Assert.StartsWith("Stream ended. Silence not cut: the seek index could not be rebuilt", rig.Engine.Recordings[0].Note);
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    // ---- results ----

    [Fact]
    public async Task Nothing_to_cut_leaves_the_file_and_the_note_alone_and_says_nothing()
    {
        await using var rig = new Rig();
        var bytes = MkvFixtures.Finished();
        var file = await rig.RecordAndEnd(bytes);   // the fake cutter's default answer: nothing to cut
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.Equal("Stream ended", rig.Engine.Recordings[0].Note);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.DoesNotContain(rig.Engine.Activity, a => a.Level is ActivityLevel.Warning or ActivityLevel.Error);
        Assert.DoesNotContain(rig.Engine.Activity, a => a.Message.Contains("silence", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.part.*"));
    }

    [Fact]
    public async Task A_cut_that_fails_keeps_the_original_and_says_why()
    {
        await using var rig = new Rig();
        rig.Cutter.Answer = _ => SilenceCutResult.Failed("the new file is shorter than expected (50 s instead of 55 s)");
        var bytes = MkvFixtures.Finished();

        var file = await rig.RecordAndEnd(bytes);
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal("Stream ended. Silence not cut: the new file is shorter than expected (50 s instead of 55 s)", rig.Engine.Recordings[0].Note);
        Assert.Contains(rig.Engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.StartsWith("Silence not cut: the new file is shorter"));
    }

    [Fact]
    public async Task A_file_that_changes_while_it_is_cut_is_not_replaced()
    {
        await using var rig = new Rig();
        var file = "";
        rig.Cutter.Answer = source =>
        {
            File.AppendAllText(source, "more");   // the recording grew while the cutter worked
            return Cut();
        };
        file = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.StartsWith("Stream ended. Silence not cut: the file changed", rig.Engine.Recordings[0].Note);
        Assert.NotEqual(5000, new FileInfo(file).Length);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.part.*"));
    }

    [Fact]
    public async Task A_file_that_has_the_temp_name_of_the_cut_is_neither_overwritten_nor_deleted()
    {
        await using var rig = new Rig();
        rig.Cutter.Answer = _ => Cut();
        var (_, session) = await rig.Record(MkvFixtures.Finished(200_000));
        var file = session.Request.FilePath;
        // somebody else's file: it has the name "<recording>.part.mkv"
        var foreign = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file) + ".part.mkv");
        byte[] mine = [1, 2, 3, 4];
        File.WriteAllBytes(foreign, mine);

        session.End(SessionEnd.StreamEnded);
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.Equal(mine, File.ReadAllBytes(foreign));
        Assert.Empty(rig.Cutter.Calls);   // the cut did not even start
        Assert.StartsWith("Stream ended. Silence not cut: a file with the temp name", rig.Engine.Recordings[0].Note);
        Assert.Equal(200_000, new FileInfo(file).Length);
    }

    // ---- silent from start to end ----

    [Fact]
    public async Task A_silent_recording_goes_to_the_Recycle_Bin_and_leaves_the_list()
    {
        await using var rig = new Rig();
        rig.Bin.Moves = true;
        rig.Cutter.Answer = _ => new SilenceCutResult(SilenceCutKind.Silent);

        var file = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings.Count == 0);

        Assert.Equal([file], rig.Bin.Calls.ToArray());
        Assert.False(File.Exists(file));
        Assert.Contains(rig.Engine.Activity, a => a.Message.Contains(Path.GetFileName(file) + ": silent from start to end, moved to the Recycle Bin (") && a.Message.EndsWith(")"));
        using var onDisk = JsonDocument.Parse(rig.Kit.Read("history.json"));
        Assert.Equal(0, onDisk.RootElement.GetProperty("Recordings").GetArrayLength());
    }

    [Fact]
    public async Task With_the_bin_setting_off_a_silent_recording_stays_with_a_note()
    {
        await using var rig = new Rig();
        rig.Engine.UpdateSettings(s => s with { TrashSilentRecordings = false });
        rig.Cutter.Answer = _ => new SilenceCutResult(SilenceCutKind.Silent);

        var file = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.Empty(rig.Bin.Calls);
        Assert.True(File.Exists(file));
        Assert.Equal("Stream ended. Silent from start to end", rig.Engine.Recordings[0].Note);
        Assert.False(rig.Engine.Recordings[0].FileMissing);
    }

    [Fact]
    public async Task When_the_bin_cannot_take_the_file_it_and_its_entry_are_kept()
    {
        await using var rig = new Rig();
        rig.Bin.Moves = false;
        rig.Bin.Reason = "this drive has no Recycle Bin";
        rig.Cutter.Answer = _ => new SilenceCutResult(SilenceCutKind.Silent);
        var bytes = MkvFixtures.Finished();

        var file = await rig.RecordAndEnd(bytes);
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.Single(rig.Bin.Calls);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        var entry = rig.Engine.Recordings[0];
        Assert.Equal("Stream ended. Silent from start to end (could not move to the Recycle Bin)", entry.Note);
        Assert.False(entry.FileMissing);
        Assert.Contains(rig.Engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.Contains("could not be moved to the Recycle Bin (this drive has no Recycle Bin). The file was kept."));
    }

    [Fact]
    public async Task A_bin_that_throws_also_keeps_the_file_and_the_entry()
    {
        await using var rig = new Rig();
        rig.Bin.Throws = true;
        rig.Cutter.Answer = _ => new SilenceCutResult(SilenceCutKind.Silent);

        var file = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.True(File.Exists(file));
        Assert.Contains("could not move to the Recycle Bin", rig.Engine.Recordings[0].Note);
    }

    // ---- cancel and crash ----

    [Fact]
    public async Task When_the_app_closes_during_a_cut_the_original_stays_and_the_entry_is_not_stuck_busy()
    {
        await using var rig = new Rig();
        rig.Cutter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = MkvFixtures.Finished();
        var file = await rig.RecordAndEnd(bytes);
        await Wait(() => rig.Cutter.Calls.Count == 1);

        await rig.Engine.DisposeAsync();

        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.part.*"));
        var second = rig.Kit.Create();
        await second.StartAsync();
        var entry = Assert.Single(second.Recordings);
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal("Stream ended", entry.Note);
        Assert.Null(entry.BusyText);
        Assert.Empty(rig.Cutter.Calls.Skip(1));   // the next start does not cut by itself
    }

    [Fact]
    public async Task An_entry_that_was_left_busy_by_a_crash_during_a_cut_is_completed_at_the_next_start()
    {
        var kit = new EngineKit();
        await using var _ = kit;
        await kit.Engine.DisposeAsync();
        var file = Make(kit, "Recordings/DJ/a.mkv", MkvFixtures.Finished());
        WriteHistory(kit, Entry(RecordingStatus.Converting, "Recordings/DJ/a.mkv", "Stream ended"));

        var second = kit.Create();
        await second.StartAsync();

        var entry = Assert.Single(second.Recordings);
        Assert.Equal(RecordingStatus.Completed, entry.Status);   // the file is a finished .mkv in the format of the setting: it was an in-place job
        Assert.Equal("Stream ended", entry.Note);
        Assert.Equal(MkvFixtures.Finished(), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Left_over_temp_folders_of_a_cut_are_removed_at_the_next_start_and_nothing_else()
    {
        var kit = new EngineKit();
        await using var _ = kit;
        await kit.Engine.DisposeAsync();
        var file = Make(kit, "Recordings/DJ/a.mkv", MkvFixtures.Finished());
        var folder = Path.GetDirectoryName(file)!;
        var leftover = Path.Combine(folder, "a.mkv" + SilenceCutter.TempSuffix);
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "seg-000.mkv"), "x");
        File.WriteAllText(Path.Combine(leftover, "list.txt"), "x");
        var strange = Path.Combine(folder, "a.mkv" + SilenceCutter.TempSuffix.Replace("cut", "other"));   // not our name
        Directory.CreateDirectory(strange);
        File.WriteAllText(Path.Combine(strange, "seg-000.mkv"), "x");
        var foreign = Path.Combine(folder, "b.mkv" + SilenceCutter.TempSuffix);   // our name, but a file of somebody else inside
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "notes.txt"), "not ours");
        WriteHistory(kit, Entry(RecordingStatus.Completed, "Recordings/DJ/a.mkv", "Stream ended"));

        var second = kit.Create();
        await second.StartAsync();

        Assert.False(Directory.Exists(leftover));
        Assert.True(File.Exists(Path.Combine(strange, "seg-000.mkv")));
        Assert.True(File.Exists(Path.Combine(foreign, "notes.txt")));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task The_entry_is_not_removed_while_the_file_is_replaced()
    {
        await using var rig = new Rig();
        rig.Cutter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Cutter.Answer = _ => Cut();
        var file = await rig.RecordAndEnd();
        await Wait(() => rig.Cutter.Calls.Count == 1);

        File.Move(file, file + ".moved");   // the replace takes the file away for a moment
        rig.Engine.RefreshRecordingFiles();
        rig.Engine.RefreshRecordingFiles();
        rig.Engine.RefreshRecordingFiles();
        Assert.Single(rig.Engine.Recordings);
        File.Move(file + ".moved", file);

        rig.Cutter.Gate.SetResult();
        await Wait(() => rig.Engine.Recordings[0].Status == RecordingStatus.Completed);
    }

    // ---- by hand ----

    private static RecordingEntry Entry(RecordingStatus status, string file, string? note = null, OutputFormat format = OutputFormat.Mkv) => new()
    {
        ChannelId = Guid.NewGuid(), ChannelName = "DJ", FilePath = file, Status = status, Format = format,
        StartedUtc = DateTime.UtcNow.AddHours(-3), EndedUtc = DateTime.UtcNow.AddHours(-2), Note = note, DurationSeconds = 7200, SizeBytes = 200_000,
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

    /// <summary>An engine that has one finished recording in its history; the automatic setting is off.</summary>
    private static async Task<(Rig Rig, string File, Guid Id)> WithRecording(string relative = "Recordings/DJ/a.mkv", RecordingStatus status = RecordingStatus.Completed, OutputFormat format = OutputFormat.Mkv, byte[]? bytes = null)
    {
        var rig = new Rig(cutSilence: false);
        await rig.Engine.DisposeAsync();
        var file = Make(rig.Kit, relative, bytes ?? MkvFixtures.Finished());
        var entry = Entry(status, relative, "Stream ended", format);
        WriteHistory(rig.Kit, entry);
        var engine = rig.Kit.Create();
        engine.UpdateSettings(s => s with { MinFreeDiskGb = 0, CutSilence = false, SilenceMinSeconds = 30, SilenceThresholdDb = -40, TrashSilentRecordings = true });
        await engine.StartAsync();
        return (rig, file, engine.Recordings[0].Id);
    }

    [Fact]
    public async Task The_manual_command_cuts_with_the_current_settings_also_when_the_automatic_setting_is_off()
    {
        var (rig, file, id) = await WithRecording();
        await using var _ = rig;
        rig.Cutter.Answer = _ => Cut(removed: 600, newSeconds: 6600);

        await rig.Engine.CutSilenceAsync(id);
        await Wait(() => rig.Engine.Recordings[0].Status == RecordingStatus.Completed && rig.Cutter.Calls.Count == 1);

        var call = Assert.Single(rig.Cutter.Calls);
        Assert.Equal(new SilenceCutOptions(30, -40, true), call.Options);
        Assert.Equal(file, call.Source);
        var entry = rig.Engine.Recordings[0];
        Assert.Equal("Stream ended. Silence cut: 10 min removed", entry.Note);
        Assert.Equal(6600, entry.DurationSeconds);
        Assert.Equal(5000, entry.SizeBytes);
        Assert.Equal(["cut"], rig.Steps.ToArray());   // a finished mkv in the right format: no repair and no conversion
    }

    [Fact]
    public async Task The_manual_command_waits_until_the_job_is_done()
    {
        var (rig, _, id) = await WithRecording();
        await using var _ = rig;
        rig.Cutter.Answer = _ => Cut();

        await rig.Engine.CutSilenceAsync(id).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(RecordingStatus.Completed, rig.Engine.Recordings[0].Status);
        Assert.Contains("Silence cut", rig.Engine.Recordings[0].Note);
    }

    [Fact]
    public async Task The_manual_command_with_nothing_to_cut_says_so_once()
    {
        var (rig, file, id) = await WithRecording();
        await using var _ = rig;

        await rig.Engine.CutSilenceAsync(id).WaitAsync(TimeSpan.FromSeconds(20));
        await Wait(() => rig.Engine.Recordings[0].Status == RecordingStatus.Completed);

        Assert.Equal("Stream ended", rig.Engine.Recordings[0].Note);
        Assert.Single(rig.Engine.Activity, a => a.Message.StartsWith("No silence to cut in a.mkv"));
        Assert.Equal(MkvFixtures.Finished(), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task A_manual_cut_of_a_silent_recording_uses_the_bin_setting()
    {
        var (rig, file, id) = await WithRecording();
        await using var _ = rig;
        rig.Bin.Moves = true;
        rig.Cutter.Answer = _ => new SilenceCutResult(SilenceCutKind.Silent);

        await rig.Engine.CutSilenceAsync(id).WaitAsync(TimeSpan.FromSeconds(20));
        await Wait(() => rig.Engine.Recordings.Count == 0);

        Assert.False(File.Exists(file));
        Assert.Single(rig.Bin.Calls);
    }

    [Fact]
    public async Task The_manual_command_is_ignored_for_a_busy_or_unfinished_recording()
    {
        var (rig, _, id) = await WithRecording(status: RecordingStatus.Interrupted);
        await using var _ = rig;

        await rig.Engine.CutSilenceAsync(id);
        await rig.Engine.CutSilenceAsync(Guid.NewGuid());   // an unknown id is no error either

        Assert.Empty(rig.Cutter.Calls);
        Assert.Equal(RecordingStatus.Interrupted, rig.Engine.Recordings[0].Status);
    }

    [Fact]
    public async Task One_recording_never_gets_two_silence_jobs()
    {
        var (rig, _, id) = await WithRecording();
        await using var _ = rig;
        rig.Cutter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Cutter.Answer = _ => Cut();

        var first = rig.Engine.CutSilenceAsync(id);
        await Wait(() => rig.Cutter.Calls.Count == 1);
        await rig.Engine.CutSilenceAsync(id);   // the user clicks again
        await rig.Engine.CutSilenceAsync(id);
        Assert.Single(rig.Cutter.Calls);

        rig.Cutter.Gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(rig.Cutter.Calls);
    }

    [Fact]
    public async Task A_ts_recording_cannot_be_cut_by_hand_and_the_file_is_not_touched()
    {
        var (rig, file, id) = await WithRecording("Recordings/DJ/a.ts", format: OutputFormat.Ts);
        await using var _ = rig;

        await rig.Engine.CutSilenceAsync(id);

        Assert.Empty(rig.Cutter.Calls);
        Assert.Equal(RecordingStatus.Completed, rig.Engine.Recordings[0].Status);
        Assert.Contains(rig.Engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.StartsWith("Silence not cut: only MKV and MP4 recordings can be cut"));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task A_missing_file_cannot_be_cut_by_hand()
    {
        var (rig, file, id) = await WithRecording();
        await using var _ = rig;
        File.Delete(file);

        await rig.Engine.CutSilenceAsync(id);

        Assert.Empty(rig.Cutter.Calls);
        Assert.Contains(rig.Engine.Activity, a => a.Message.StartsWith("Silence not cut: the file is missing"));
    }

    [Fact]
    public async Task A_mp4_recording_can_be_cut_by_hand()
    {
        var (rig, file, id) = await WithRecording("Recordings/DJ/a.mp4", format: OutputFormat.Mp4, bytes: new byte[200_000]);
        await using var _ = rig;
        rig.Cutter.Answer = _ => Cut();
        rig.Engine.UpdateSettings(s => s with { Format = OutputFormat.Mp4 });

        await rig.Engine.CutSilenceAsync(id).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(file, Assert.Single(rig.Cutter.Calls).Source);
        Assert.Contains("Silence cut", rig.Engine.Recordings[0].Note);
    }
}
