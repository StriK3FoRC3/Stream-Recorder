using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Moved recordings (relocating entries), the whole-list-missing rule, and "Find recordings" (adding files of the recordings folder).</summary>
public class FindRecordingsTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/dj.live.ts";

    private static RecordingEntry Entry(string name, string file, RecordingStatus status = RecordingStatus.Completed) => new()
    {
        ChannelId = Guid.NewGuid(), ChannelName = name, FilePath = file, Status = status, Format = OutputFormat.Mkv,
        StartedUtc = DateTime.UtcNow.AddHours(-1), DurationSeconds = 1234, Note = "Stream ended",
    };

    private static void WriteHistory(EngineKit kit, params RecordingEntry[] entries)
    {
        var file = new HistoryFile
        {
            Recordings = [.. entries.Select(e => StoredRecording.From(e with { FilePath = kit.Paths.ToAbsolute(e.FilePath) }, kit.Paths))],
        };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(file, JsonStore<HistoryFile>.Options));
    }

    /// <summary>A file of the given size, an hour old (so it counts as finished).</summary>
    private static string Make(string path, int bytes = 100_000, int ageMinutes = 60)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-ageMinutes));
        return path;
    }

    private static string Make(EngineKit kit, string relative, int bytes = 100_000) => Make(kit.Paths.ToAbsolute(relative), bytes);

    // ---- A: relocating ----

    [Fact]
    public async Task Entries_follow_their_files_into_a_new_recordings_folder()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        using var elsewhere = new TempDir();
        var inFolder = Entry("DJ One", "Recordings/DJ One/a.mkv");
        var byChannel = Entry("Other DJ", "Recordings/old name/b.mkv");   // the folder had another name: the channel's name finds it
        var inRoot = Entry("Third", "Recordings/Third/c.mkv");            // the files were put into the root
        Make(kit, "Recordings/DJ One/a.mkv");
        Make(kit, "Recordings/old name/b.mkv");
        Make(kit, "Recordings/Third/c.mkv");
        WriteHistory(kit, inFolder, byChannel, inRoot);
        var engine = kit.Create();
        Assert.All(engine.Recordings, e => Assert.False(e.FileMissing));
        var before = engine.Recordings.ToDictionary(e => e.Id);

        var moved = new[]
        {
            (Path.Combine(elsewhere.Path, "DJ One", "a.mkv"), engine.Recordings.Single(e => e.Id == inFolder.Id).FilePath),
            (Path.Combine(elsewhere.Path, "Other DJ", "b.mkv"), engine.Recordings.Single(e => e.Id == byChannel.Id).FilePath),
            (Path.Combine(elsewhere.Path, "c.mkv"), engine.Recordings.Single(e => e.Id == inRoot.Id).FilePath),
        };
        foreach (var (to, from) in moved)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
        }
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);
        engine.UpdateSettings(s => s with { RecordingsFolder = elsewhere.Path });

        engine.RefreshRecordingFiles();

        var now = engine.Recordings.ToDictionary(e => e.Id);
        Assert.Equal(moved[0].Item1, now[inFolder.Id].FilePath);
        Assert.Equal(moved[1].Item1, now[byChannel.Id].FilePath);
        Assert.Equal(moved[2].Item1, now[inRoot.Id].FilePath);
        Assert.All(now.Values, e => Assert.False(e.FileMissing));
        foreach (var id in now.Keys)   // nothing but the path changed
            Assert.Equal(before[id] with { FilePath = now[id].FilePath }, now[id]);
        Assert.Equal(1, changes);
        Assert.Single(engine.Activity, a => a.Message == "Found 3 recordings in the new folder");
        Assert.Contains(Path.GetFileName(elsewhere.Path), kit.Read("history.json").Replace("\\\\", "\\"));   // saved
    }

    [Fact]
    public async Task A_found_file_is_given_to_one_entry_only()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        using var elsewhere = new TempDir();
        var first = Entry("DJ", Path.Combine(kit.Paths.Root, "old1", "a.mkv"));
        var second = Entry("DJ", Path.Combine(kit.Paths.Root, "old2", "a.mkv"));   // the same file name from another old folder
        Make(Path.Combine(elsewhere.Path, "DJ", "a.mkv"));
        WriteHistory(kit, first, second);
        var engine = kit.Create();
        engine.UpdateSettings(s => s with { RecordingsFolder = elsewhere.Path });

        engine.RefreshRecordingFiles();

        Assert.Single(engine.Recordings, e => !e.FileMissing);   // one file, one entry
        Assert.Single(engine.Recordings, e => e.FilePath.StartsWith(elsewhere.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_missing_file_inside_the_current_folder_is_not_searched_for_elsewhere()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var gone = Entry("DJ", "Recordings/DJ/a.mkv") with { StartedUtc = DateTime.UtcNow };   // just started: stays
        Make(kit, "Recordings/Other/a.mkv");   // same name in another subfolder of the same folder: a different recording
        WriteHistory(kit, gone);
        var engine = kit.Create();

        engine.RefreshRecordingFiles();

        var kept = Assert.Single(engine.Recordings);
        Assert.True(kept.FileMissing);
        Assert.EndsWith(Path.Combine("DJ", "a.mkv"), kept.FilePath);
    }
    // ---- B: the list is not wiped ----

    [Fact]
    public async Task When_every_file_is_missing_the_list_stays_and_the_two_scan_rule_starts_again_after_a_file_comes_back()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var entries = new[] { "a", "b", "c" }.Select(n => Entry("DJ", $"Recordings/DJ/{n}.mkv")).ToArray();
        var files = new[] { "a", "b", "c" }.Select(n => Make(kit, $"Recordings/DJ/{n}.mkv")).ToArray();
        WriteHistory(kit, entries);
        var engine = kit.Create();
        foreach (var file in files) File.Move(file, file + ".moved");   // the folder is gone as a whole

        for (var i = 0; i < 4; i++) engine.RefreshRecordingFiles();

        Assert.Equal(3, engine.Recordings.Count);
        Assert.All(engine.Recordings, e => Assert.True(e.FileMissing));
        Assert.DoesNotContain(engine.Activity, a => a.Message.StartsWith("Removed "));
        Assert.Single(engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.StartsWith("None of the 3 recordings can be found"));   // said once

        File.Move(files[0] + ".moved", files[0]);   // one comes back: the other two are an ordinary deleted case again, but start counting anew
        engine.RefreshRecordingFiles();
        Assert.Equal(3, engine.Recordings.Count);
        engine.RefreshRecordingFiles();
        Assert.Equal(entries[0].Id, Assert.Single(engine.Recordings).Id);
    }

    [Fact]
    public async Task Fewer_than_three_finished_entries_that_are_all_missing_are_removed_as_before()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var a = Entry("DJ", "Recordings/DJ/a.mkv");
        var b = Entry("DJ", "Recordings/DJ/b.mkv");
        WriteHistory(kit, a, b);
        Make(kit, "Recordings/DJ/a.mkv");
        Make(kit, "Recordings/DJ/b.mkv");
        var engine = kit.Create();
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/a.mkv"));
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/b.mkv"));

        engine.RefreshRecordingFiles();
        Assert.Equal(2, engine.Recordings.Count);
        engine.RefreshRecordingFiles();

        Assert.Empty(engine.Recordings);
    }

    [Fact]
    public async Task Some_files_deleted_out_of_many_are_removed_as_before()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var names = new[] { "a", "b", "c", "d" };
        WriteHistory(kit, [.. names.Select(n => Entry("DJ", $"Recordings/DJ/{n}.mkv"))]);
        foreach (var n in names) Make(kit, $"Recordings/DJ/{n}.mkv");
        var engine = kit.Create();
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/a.mkv"));
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/b.mkv"));
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/c.mkv"));

        engine.RefreshRecordingFiles();
        engine.RefreshRecordingFiles();

        Assert.Equal("d.mkv", Path.GetFileName(Assert.Single(engine.Recordings).FilePath));
    }

    // ---- C: Find recordings ----

    private static async Task<RecorderEngine> Fresh(EngineKit kit)
    {
        await kit.Engine.DisposeAsync();
        return kit.Create();
    }

    private static string Stamp(DateTime local) => local.ToString("yyyy-MM-dd HH-mm-ss");

    [Fact]
    public async Task Find_adds_the_recordings_with_name_time_duration_size_and_channel()
    {
        await using var kit = new EngineKit();
        kit.MediaDuration = (file, _) => Task.FromResult<TimeSpan?>(Path.GetFileName(file).StartsWith("DJ") ? TimeSpan.FromSeconds(5400.5) : null);
        var engine = await Fresh(kit);
        var channel = engine.AddChannel("DJ: Live?", DjUrl, true, RecorderChoice.Auto);   // the folder name is the sanitized name
        var inFolder = new DateTime(2026, 5, 6, 21, 30, 15);
        var inRoot = new DateTime(2026, 5, 7, 8, 5, 0);
        var unknown = new DateTime(2026, 5, 8, 9, 0, 0);
        var folder = FileNameBuilder.SanitizeSegment("DJ: Live?");
        var a = Make(Path.Combine(engine.RecordingsFolderPath, folder, $"{folder} - {Stamp(inFolder)}.mkv"), 123_456);
        var b = Make(Path.Combine(engine.RecordingsFolderPath, $"Some Name - {Stamp(inRoot)} (2).mp4"));
        var c = Make(Path.Combine(engine.RecordingsFolderPath, "Stranger", $"Stranger - {Stamp(unknown)}.ts"));
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);

        var added = await engine.FindRecordingsAsync();

        Assert.Equal(3, added);
        Assert.Equal(1, changes);   // one event for the batch
        Assert.Equal(new[] { unknown, inRoot, inFolder }, engine.Recordings.Select(e => TimeZoneInfo.ConvertTimeFromUtc(e.StartedUtc, TimeZoneInfo.Local)).ToArray());   // newest first
        var fromFolder = engine.Recordings.Single(e => e.FilePath == a);
        Assert.Equal(channel.Id, fromFolder.ChannelId);
        Assert.Equal("DJ: Live?", fromFolder.ChannelName);   // the stream's real name
        Assert.Equal(5400.5, fromFolder.DurationSeconds);
        Assert.Equal(fromFolder.StartedUtc + TimeSpan.FromSeconds(5400.5), fromFolder.EndedUtc);
        Assert.Equal(123_456, fromFolder.SizeBytes);
        Assert.Equal(RecordingStatus.Completed, fromFolder.Status);
        Assert.Equal(OutputFormat.Mkv, fromFolder.Format);
        Assert.Equal("Found in the recordings folder", fromFolder.Note);
        Assert.False(fromFolder.FileMissing);

        var fromRoot = engine.Recordings.Single(e => e.FilePath == b);
        Assert.Equal("Some Name", fromRoot.ChannelName);
        Assert.Equal(Guid.Empty, fromRoot.ChannelId);
        Assert.Equal(0, fromRoot.DurationSeconds);   // ffmpeg could not tell: still added
        Assert.Equal(File.GetLastWriteTimeUtc(b), fromRoot.EndedUtc);
        Assert.Equal(OutputFormat.Mp4, fromRoot.Format);

        var stranger = engine.Recordings.Single(e => e.FilePath == c);
        Assert.Equal("Stranger", stranger.ChannelName);   // a folder of no stream
        Assert.Equal(Guid.Empty, stranger.ChannelId);
        Assert.Equal(OutputFormat.Ts, stranger.Format);
        Assert.Contains(engine.Activity, a => a.Message == "Found 3 recordings in the recordings folder");
        Assert.Contains("Found in the recordings folder", kit.Read("history.json"));   // saved
    }

    [Fact]
    public async Task A_found_recording_is_marked_as_found_and_stays_so()
    {
        await using var kit = new EngineKit();
        Make(Path.Combine(kit.Engine.RecordingsFolderPath, "DJ", $"DJ - {Stamp(new DateTime(2026, 5, 6, 21, 30, 15))}.ts"));

        Assert.Equal(1, await kit.Engine.FindRecordingsAsync());
        Assert.True(Assert.Single(kit.Engine.Recordings).Found);

        var engine = await Fresh(kit);
        Assert.True(Assert.Single(engine.Recordings).Found);
        Assert.Contains("\"found\": true", kit.Read("history.json"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Find_ignores_what_is_not_a_finished_recording_of_this_app()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var root = engine.RecordingsFolderPath;
        var stamp = Stamp(new DateTime(2026, 5, 6, 21, 30, 15));
        Make(Path.Combine(root, "DJ", "holiday.mp4"));                                  // a foreign video
        Make(Path.Combine(root, "DJ", "DJ - 2026-13-45 99-99-99.mkv"));                  // not a date
        Make(Path.Combine(root, "DJ", $"DJ - {stamp}.part.mkv"));                        // temp name of a conversion
        Make(Path.Combine(root, "DJ", $"DJ - {stamp}.avi"));                             // not a format of the app
        Make(Path.Combine(root, "DJ", $"DJ - {stamp} (small).mkv"), bytes: 10_000);      // under 64 KB
        Make(Path.Combine(root, "DJ", $"DJ - {stamp} (fresh).mkv"), ageMinutes: 0);      // written just now
        Make(Path.Combine(root, "DJ", "deep", $"DJ - {stamp} (deep).mkv"));              // two levels down
        Make(Path.Combine(root, $"DJ - {stamp} (cut).mkv.cut.tmp", $"DJ - {stamp} (cut).mkv"));   // temp folder of a silence cut
        var hidden = Make(Path.Combine(root, "DJ", $"DJ - {stamp} (hidden).mkv"));
        File.SetAttributes(hidden, FileAttributes.Hidden);
        var inUse = Make(Path.Combine(root, "DJ", $"DJ - {stamp} (open).mkv"));
        using var holder = new FileStream(inUse, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);   // another process writes to it
        var fine = Make(Path.Combine(root, "DJ", $"DJ - {stamp}.mkv"));

        var added = await engine.FindRecordingsAsync();

        Assert.Equal(1, added);
        Assert.Equal(fine, Assert.Single(engine.Recordings).FilePath);
    }

    [Fact]
    public async Task A_second_scan_adds_nothing_and_a_removed_entry_comes_back_only_through_the_button()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var file = Make(Path.Combine(engine.RecordingsFolderPath, "DJ", $"DJ - {Stamp(new DateTime(2026, 5, 6, 21, 30, 15))}.mkv"));

        Assert.Equal(1, await engine.FindRecordingsAsync());
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);
        Assert.Equal(0, await engine.FindRecordingsAsync());
        Assert.Equal(0, changes);   // nothing happened: no event, no save
        Assert.Single(engine.Recordings);

        engine.RemoveRecording(engine.Recordings[0].Id, deleteFile: false);   // "Remove from list" keeps the file on purpose
        engine.RefreshRecordingFiles();
        Assert.Empty(engine.Recordings);
        Assert.True(File.Exists(file));

        Assert.Equal(1, await engine.FindRecordingsAsync());
        Assert.Equal(file, Assert.Single(engine.Recordings).FilePath);
        Assert.True(File.Exists(file));   // the scan never touches a file
        Assert.Equal(100_000, new FileInfo(file).Length);
    }

    [Fact]
    public async Task Find_relocates_entries_first_and_counts_them()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        using var elsewhere = new TempDir();
        var entry = Entry("DJ", "Recordings/DJ/a.mkv");
        var file = Make(kit, "Recordings/DJ/a.mkv");
        WriteHistory(kit, entry);
        var engine = kit.Create();
        Directory.CreateDirectory(Path.Combine(elsewhere.Path, "DJ"));
        File.Move(file, Path.Combine(elsewhere.Path, "DJ", "a.mkv"));
        engine.UpdateSettings(s => s with { RecordingsFolder = elsewhere.Path });

        var found = await engine.FindRecordingsAsync();

        Assert.Equal(1, found);   // relocated, not added a second time
        var kept = Assert.Single(engine.Recordings);
        Assert.Equal(entry.Id, kept.Id);
        Assert.Equal("Stream ended", kept.Note);
    }

    [Fact]
    public async Task A_recordings_folder_that_cannot_be_read_gives_a_warning_and_no_crash()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        Directory.Delete(engine.RecordingsFolderPath, recursive: true);   // a drive that went away looks the same

        Assert.Equal(0, await engine.FindRecordingsAsync());

        Assert.Contains(engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.StartsWith("The recordings folder was not found"));
        Assert.Empty(engine.Recordings);
    }

    [Fact]
    public async Task Two_scans_at_once_are_one_scan_and_a_stopping_engine_ends_it_without_adding()
    {
        await using var kit = new EngineKit();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        kit.MediaDuration = async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.WaitAsync(ct);
            return TimeSpan.FromMinutes(1);
        };
        var engine = await Fresh(kit);
        Make(Path.Combine(engine.RecordingsFolderPath, "DJ", $"DJ - {Stamp(new DateTime(2026, 5, 6, 21, 30, 15))}.mkv"));

        var first = engine.FindRecordingsAsync();
        var second = engine.FindRecordingsAsync();
        Assert.Same(first, second);
        await JsonStoreTests.WaitFor(() => Volatile.Read(ref calls) == 1, 20);
        gate.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(1, calls);
        Assert.Single(engine.Recordings);

        // a second file, and the engine stops while ffmpeg is asked
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.MediaDuration = async (_, ct) =>
        {
            await gate2.Task.WaitAsync(ct);
            return null;
        };
        var other = await Fresh(kit);
        Make(Path.Combine(other.RecordingsFolderPath, "DJ", $"DJ - {Stamp(new DateTime(2026, 6, 6, 21, 30, 15))}.mkv"));
        var running = other.FindRecordingsAsync();
        await other.StopAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, await running);
        Assert.Single(other.Recordings);   // the one that was already in the list; nothing new
        Assert.Equal(0, await other.FindRecordingsAsync());   // stopped: does nothing
    }

    // ---- the parser ----

    [Theory]
    [InlineData("  Duration: 01:30:00.50, start: 0.000000, bitrate: 6000 kb/s", 5400.5)]
    [InlineData("  Duration: 00:00:07.00, start: 0.0", 7)]
    [InlineData("  Duration: 100:00:00, start: 0.0", 360000)]
    public void The_duration_is_read_from_the_stream_info(string text, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), MediaSummaryParser.ParseDuration("Input #0, matroska\n" + text));

    [Theory]
    [InlineData("  Duration: N/A, start: 0.000000")]
    [InlineData("no such line")]
    [InlineData("")]
    public void No_duration_is_null(string text) => Assert.Null(MediaSummaryParser.ParseDuration(text));
}
