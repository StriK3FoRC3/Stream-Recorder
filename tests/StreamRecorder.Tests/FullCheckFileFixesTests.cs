using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Fixes of the full check (docs\review\2026-12-31-full-check.md) around the recording files: F16, F20, F22, F24.</summary>
public class FullCheckFileFixesTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/moonwave.live.ts";

    /// <summary>Patient: other tests keep the machine busy.</summary>
    private static Task Wait(Func<bool> condition, int seconds = 20) => JsonStoreTests.WaitFor(condition, seconds);

    /// <summary>One recording in the list and on the disk; the engine is not created again yet.</summary>
    private static async Task<RecordingEntry> Listed(EngineKit kit, RecordingStatus status, string note)
    {
        await kit.Engine.DisposeAsync();
        var path = kit.Paths.ToAbsolute("Recordings/Moonwave/set.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, MkvFixtures.Finished(100_000));
        var entry = new RecordingEntry
        {
            ChannelId = Guid.NewGuid(), ChannelName = "Moonwave", FilePath = path, Status = status, Format = OutputFormat.Mkv,
            StartedUtc = DateTime.UtcNow.AddHours(-3), EndedUtc = DateTime.UtcNow.AddHours(-2), Note = note,
        };
        var file = new HistoryFile { Recordings = [StoredRecording.From(entry, kit.Paths)] };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(file, JsonStore<HistoryFile>.Options));
        return entry;
    }

    // ---- F16: a conversion needs free space too ----

    [Fact]
    public async Task A_conversion_without_enough_free_space_keeps_the_source()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("show.ts");
        var bytes = new byte[300_000];
        File.WriteAllBytes(file, bytes);
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job,
            freeBytes: _ => bytes.Length + PostProcessQueue.RepairSpareBytes - 1);
        var done = new TaskCompletionSource<PostProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Finished += r => done.TrySetResult(r);

        queue.Enqueue(new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv));
        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Success);
        Assert.Equal("Not converted: there is not enough free disk space for a copy", result.Note);
        Assert.Equal(file, result.FilePath);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal([file], Directory.GetFiles(kit.Dir.Path, "show*"));
    }

    // ---- F20: a kill during a repair by hand ----

    [Theory]
    [InlineData("Repairing", null)]
    [InlineData("Stream ended", "Stream ended")]
    public async Task After_a_kill_during_a_repair_the_busy_note_is_gone(string stored, string? expected)
    {
        await using var kit = new EngineKit();
        await Listed(kit, RecordingStatus.Converting, stored);

        var entry = Assert.Single(kit.Create().Recordings);

        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.Equal(expected, entry.Note);
    }

    // ---- F22: quitting during a repair by hand ----

    [Theory]
    [InlineData(RecordingStatus.Completed)]
    [InlineData(RecordingStatus.Interrupted)]
    public async Task A_repair_by_hand_that_the_closing_app_cancels_is_not_a_failed_repair(RecordingStatus status)
    {
        var probe = new RepairProbe { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var kit = new EngineKit(postProcess: probe.Run);
        var listed = await Listed(kit, status, "Stream ended");
        var engine = kit.Create();

        var repair = engine.RepairRecordingAsync(listed.Id);
        await Wait(() => probe.Jobs.Count == 1);
        await engine.StopAsync(TimeSpan.FromSeconds(10));
        await repair.WaitAsync(TimeSpan.FromSeconds(10));

        var entry = Assert.Single(engine.Recordings);
        Assert.Equal(status, entry.Status);
        Assert.Equal("Stream ended", entry.Note);
    }

    // ---- F24: a removed stream takes its "keep short recordings" with it ----

    [Fact]
    public async Task A_recording_of_a_removed_stream_is_not_cleaned_up_as_too_short()
    {
        var bin = new FakeRecycleBin();
        await using var kit = new EngineKit(recycleBin: bin);
        await kit.Engine.DisposeAsync();
        kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(8));
        var engine = kit.Create();
        engine.UpdateSettings(s => s with { RemoveShortRecordings = true });
        var channel = engine.AddChannel("Moonwave", DjUrl, true, RecorderChoice.Auto);
        engine.UpdateChannel(channel with { RemoveShortOverride = false });
        kit.Live = true;
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        var session = kit.Backend.Sessions[0];
        File.WriteAllBytes(session.Request.FilePath, new byte[200_000]);
        session.Feed(200_000, TimeSpan.FromSeconds(8));
        await Wait(() => engine.ActiveRecordingCount == 1);

        engine.RemoveChannel(channel.Id);
        await Wait(() => engine.Recordings.Single().Status == RecordingStatus.Completed);
        await Task.Delay(700);   // the clean-up check runs in the background

        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(session.Request.FilePath));
        Assert.Single(engine.Recordings);
    }
}

/// <summary>F21 and F27 of the full check: they need the made-up recordings of the repeat tests.</summary>
public partial class RepeatEngineTests
{
    // ---- F21: "Delete file" that does not delete ----

    [Theory]
    [InlineData(false)]   // "No" to Windows' question, or the file is in use
    [InlineData(true)]    // anything else that goes wrong
    public async Task A_file_that_was_not_deleted_keeps_its_entry_its_keep_mark_and_its_result(bool throws)
    {
        var (prints, a, b) = Pair();
        prints.Audio["c.mkv"] = Part(8, 600);
        var c = Entry("c.mkv", 3);
        await using var kit = await KitWith(prints, [a, b, c]);
        var engine = kit.Engine;
        await CheckAll(engine);
        engine.SetRepeatKeep(b.Id, true);
        var percent = Info(engine, b)!.Percent;
        Assert.True(percent > 50);
        engine.MoveDeletedFile = path =>   // never the real bin
        {
            if (Path.GetFileName(path) == "c.mkv")
            {
                File.Delete(path);
                return true;
            }
            if (throws) throw new IOException("boom");
            return false;
        };

        engine.RemoveRecordings([b.Id, c.Id], deleteFiles: true);
        await Wait(() => engine.Recordings.Count == 2 && engine.Repeats.All(r => r.RecordingId != c.Id));
        await Idle(engine);

        Assert.Equal([b.Id, a.Id], engine.Recordings.Select(e => e.Id));   // back in its place, newest first
        Assert.True(File.Exists(FullPath(kit, b)));
        Assert.True(Info(engine, b)!.Keep);
        Assert.Equal(percent, Info(engine, b)!.Percent);
        Assert.Contains(b.Id.ToString(), kit.Read("history.json"));
        Assert.Contains(engine.Activity, x => x.Message == "Could not move b.mkv to the Recycle Bin.");
    }

    // ---- F27: moved files ----

    [Fact]
    public async Task Checked_recordings_without_a_stored_fingerprint_are_counted_until_they_are_checked_again()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        var engine = kit.Engine;
        Limit(engine, 50);
        await CheckAll(engine);
        Assert.Equal(0, await engine.CountRepeatsToCheckAgainAsync());

        prints.Forget(FullPath(kit, a));   // what moving the files does: nothing is stored under the path
        prints.Forget(FullPath(kit, b));

        Assert.Empty(await engine.FindRepeatsToRemoveAsync());
        Assert.Equal(2, await engine.CountRepeatsToCheckAgainAsync());

        await CheckAll(engine);

        Assert.Equal(0, await engine.CountRepeatsToCheckAgainAsync());
        Assert.Equal([b.Id], await engine.FindRepeatsToRemoveAsync());
    }
}
