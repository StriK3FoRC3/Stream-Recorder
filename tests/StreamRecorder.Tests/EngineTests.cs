using System.Collections.Concurrent;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The engine without real processes: lists, settings, recovery, stored paths, and a few runs with fakes.</summary>
public class EngineTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/dj.live.ts";

    /// <summary>Patient: other tests keep the machine busy.</summary>
    private static Task Wait(Func<bool> condition, int seconds = 20) => JsonStoreTests.WaitFor(condition, Math.Max(seconds, 20));

    // The six lines of the spec 4.1 sample plus a duplicate, a comment, a blank line and junk
    private const string Sample =
        "Moonwave\thttps://stream.vrcdn.live/live/moonwave.live.ts\n" +
        "VelvetPaws\trtsp://stream.vrcdn.live/live/velvetpaws\n" +
        "Pixel`\t\trtsp://stream.vrcdn.live/live/pixel\n" +
        "Kiki ^ᆺ^\t\t https://stream.vrcdn.live/live/kiki.live.ts\n" +
        "TurboTheRaccoon\trtspt://stream.vrcdn.live/live/turbotheraccoon\n" +
        "captain bass\thttps://stream.vrcdn.live/live/captainbass.live.ts\n" +
        "Moonwave again\thttps://STREAM.vrcdn.live/live/moonwave.live.ts\n" +
        "# my favourites\n" +
        "\n" +
        "this line has no link at all\n";

    // ---- stream list ----

    [Fact]
    public async Task Import_reads_the_sample_list_with_duplicates_and_junk()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var changes = 0;
        engine.ChannelsChanged += () => Interlocked.Increment(ref changes);

        var result = engine.ImportLinks(Sample);

        Assert.Equal(6, result.Added);
        Assert.Equal(1, result.Duplicates);
        Assert.Equal(["this line has no link at all"], result.Rejected);
        Assert.Equal(1, changes);
        Assert.Equal(["Moonwave", "VelvetPaws", "Pixel`", "Kiki ^ᆺ^", "TurboTheRaccoon", "captain bass"],
            engine.Channels.Select(c => c.Name));
        Assert.Equal("rtspt://stream.vrcdn.live/live/turbotheraccoon", engine.Channels[4].Url);   // as typed
        Assert.All(engine.Channels, c => Assert.True(c.AutoRecord));
        Assert.All(engine.Channels, c => Assert.Equal(RecorderChoice.Auto, c.Recorder));

        var again = engine.ImportLinks(Sample);   // everything is known now
        Assert.Equal(0, again.Added);
        Assert.Equal(7, again.Duplicates);
        Assert.Single(again.Rejected);
        Assert.Equal(1, changes);
        Assert.Equal(6, engine.Channels.Count);
    }

    [Fact]
    public async Task Imported_streams_follow_the_auto_record_setting_for_new_streams()
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { AutoRecordNewChannels = false });
        kit.Engine.ImportLinks("DJ\t" + DjUrl);
        Assert.False(kit.Engine.Channels.Single().AutoRecord);
    }

    [Fact]
    public async Task Import_of_a_huge_text_returns_the_reason_instead_of_throwing()
    {
        await using var kit = new EngineKit();
        var result = kit.Engine.ImportLinks(new string('x', LinkParser.MaxChars + 1));
        Assert.Equal(0, result.Added);
        Assert.Single(result.Rejected);
    }

    [Fact]
    public async Task Export_writes_name_tab_link_per_line_and_import_reads_it_back()
    {
        await using var kit = new EngineKit();
        kit.Engine.ImportLinks(Sample);
        var export = kit.Engine.ExportLinks();
        Assert.Equal(6, export.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("Pixel`\trtsp://stream.vrcdn.live/live/pixel", export);

        await using var other = new EngineKit();
        var result = other.Engine.ImportLinks(export);
        Assert.Equal(6, result.Added);
        Assert.Equal(kit.Engine.Channels.Select(c => (c.Name, c.Url)), other.Engine.Channels.Select(c => (c.Name, c.Url)));
    }

    [Fact]
    public async Task Channels_survive_a_restart_and_keep_their_ids()
    {
        await using var kit = new EngineKit();
        var added = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await kit.Engine.DisposeAsync();

        var second = kit.Create();
        var loaded = Assert.Single(second.Channels);
        Assert.Equal(added.Id, loaded.Id);
        Assert.Equal("DJ", loaded.Name);
        Assert.Equal(added.AddedUtc, loaded.AddedUtc);
    }

    [Fact]
    public async Task Add_checks_the_link_and_the_name_with_messages_for_the_user()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;

        Assert.Equal("This link type is not supported.",
            Assert.Throws<UserInputException>(() => engine.AddChannel("x", "file:///c:/secret.mkv", true, RecorderChoice.Auto)).Message);
        Assert.Equal("Enter a link.",
            Assert.Throws<UserInputException>(() => engine.AddChannel("x", "  ", true, RecorderChoice.Auto)).Message);
        Assert.Contains("http and https",
            Assert.Throws<UserInputException>(() => engine.AddChannel("x", "rtsp://host/a", true, RecorderChoice.Streamlink)).Message);
        Assert.Contains("name",
            Assert.Throws<UserInputException>(() => engine.AddChannel("a\nb", DjUrl, true, RecorderChoice.Auto)).Message);
        Assert.Contains("too long",
            Assert.Throws<UserInputException>(() => engine.AddChannel(new string('n', 101), DjUrl, true, RecorderChoice.Auto)).Message);
        Assert.Empty(engine.Channels);

        var channel = engine.AddChannel("  DJ  ", "  " + DjUrl + " ", false, RecorderChoice.Auto);
        Assert.Equal("DJ", channel.Name);
        Assert.Equal(DjUrl, channel.Url);
        Assert.False(channel.AutoRecord);

        var duplicate = Assert.Throws<UserInputException>(() =>
            engine.AddChannel("Other", "HTTPS://Stream.VRCDN.live/live/dj.live.ts/", true, RecorderChoice.Auto));
        Assert.Contains("already in your list", duplicate.Message);
        Assert.Contains("DJ", duplicate.Message);
    }

    [Fact]
    public async Task A_missing_name_is_taken_from_the_link()
    {
        await using var kit = new EngineKit();
        var channel = kit.Engine.AddChannel("", "https://www.twitch.tv/SomeStreamer", true, RecorderChoice.Auto);
        Assert.Equal("SomeStreamer", channel.Name);
    }

    [Fact]
    public async Task Update_changes_stored_fields_and_checks_duplicates()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var a = engine.AddChannel("A", "https://stream.vrcdn.live/live/a.live.ts", true, RecorderChoice.Auto);
        var b = engine.AddChannel("B", "https://stream.vrcdn.live/live/b.live.ts", true, RecorderChoice.Auto);
        var changes = 0;
        engine.ChannelsChanged += () => Interlocked.Increment(ref changes);

        engine.UpdateChannel(a with { Name = "A2", AutoRecord = false, AddedUtc = DateTime.UtcNow.AddYears(-5) });
        var updated = engine.Channels.First(c => c.Id == a.Id);
        Assert.Equal("A2", updated.Name);
        Assert.False(updated.AutoRecord);
        Assert.Equal(a.AddedUtc, updated.AddedUtc);   // not the caller's business
        Assert.Equal(1, changes);

        engine.UpdateChannel(updated with { Url = "https://stream.vrcdn.live/live/a2.live.ts" });   // its own link is no duplicate
        Assert.Contains("already in your list", Assert.Throws<UserInputException>(() =>
            engine.UpdateChannel(b with { Url = "https://stream.vrcdn.live/live/a2.live.ts" })).Message);
        Assert.Throws<UserInputException>(() => engine.UpdateChannel(b with { Url = "ftp://x/y" }));
        Assert.Contains("does not exist", Assert.Throws<UserInputException>(() =>
            engine.UpdateChannel(new Channel { Name = "Ghost", Url = "https://stream.vrcdn.live/live/g.live.ts" })).Message);
    }

    [Fact]
    public async Task Remove_drops_the_stream_but_keeps_its_history()
    {
        await using var kit = new EngineKit();
        var channel = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await kit.Engine.DisposeAsync();
        WriteHistory(kit, Entry(channel.Id, RecordingStatus.Completed, "Recordings/DJ/a.mkv") with { StartedUtc = DateTime.UtcNow });   // file missing, but fresh: not auto-removed

        var second = kit.Create();
        second.RemoveChannel(channel.Id);
        Assert.Empty(second.Channels);
        Assert.Single(second.Recordings);
        Assert.Equal(ChannelState.Unknown, second.GetStatus(channel.Id).State);
        second.RemoveChannel(Guid.NewGuid());   // unknown ids are ignored
    }

    [Fact]
    public async Task Describe_link_and_preview_file_name_need_no_network()
    {
        await using var kit = new EngineKit();
        var rtsp = kit.Engine.DescribeLink("rtspt://stream.vrcdn.live/live/dj", RecorderChoice.Auto);
        Assert.True(rtsp.IsValid);
        Assert.Equal("VRCDN · RTSP", rtsp.Label);
        Assert.Equal("FFmpeg", rtsp.RecorderName);
        Assert.Equal("Streamlink", kit.Engine.DescribeLink("https://twitch.tv/x", RecorderChoice.Auto).RecorderName);
        Assert.False(kit.Engine.DescribeLink("javascript:alert(1)", RecorderChoice.Auto).IsValid);
        Assert.False(kit.Engine.DescribeLink(null!, RecorderChoice.Auto).IsValid);

        Assert.Matches(@"^Sample DJ - \d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2}\.mkv$", kit.Engine.PreviewFileName("{name} - {date} {time}"));
        kit.Engine.UpdateSettings(s => s with { Format = OutputFormat.Ts });
        Assert.Equal("Sample DJ_Sample title_.ts", kit.Engine.PreviewFileName("{name}/{title}?"));
    }

    // ---- settings ----

    [Fact]
    public async Task Settings_are_clamped_to_their_ranges()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        AppSettings? seen = null;
        engine.SettingsChanged += s => seen = s;

        engine.UpdateSettings(s => s with
        {
            DirectCheckSeconds = 1, PageCheckSeconds = 5000, MinFreeDiskGb = 900, FileNamePattern = "   ",
            WindowWidth = double.NaN, WindowLeft = double.PositiveInfinity, Format = (OutputFormat)42,
        });
        var settings = engine.Settings;
        Assert.Equal(5, settings.DirectCheckSeconds);
        Assert.Equal(900, settings.PageCheckSeconds);
        Assert.Equal(500, settings.MinFreeDiskGb);
        Assert.Equal("{name} - {date} {time}", settings.FileNamePattern);
        Assert.Equal(1120, settings.WindowWidth);
        Assert.Null(settings.WindowLeft);
        Assert.Equal(OutputFormat.Mkv, settings.Format);
        Assert.Equal(settings, seen);

        engine.UpdateSettings(s => s with { DirectCheckSeconds = 9999, PageCheckSeconds = 0, MinFreeDiskGb = -3 });
        Assert.Equal(600, engine.Settings.DirectCheckSeconds);
        Assert.Equal(30, engine.Settings.PageCheckSeconds);
        Assert.Equal(0, engine.Settings.MinFreeDiskGb);

        engine.UpdateSettings(s => s with { DirectCheckSeconds = 30, PageCheckSeconds = 120 });
        Assert.Equal((30, 120), (engine.Settings.DirectCheckSeconds, engine.Settings.PageCheckSeconds));
    }

    [Fact]
    public async Task Settings_are_clamped_when_loaded()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"),
            """{ "DirectCheckSeconds": 1, "MinFreeDiskGb": 7000, "Format": "Mp4", "SomethingNew": 1 }""");

        var engine = kit.Create();
        Assert.Equal(5, engine.Settings.DirectCheckSeconds);
        Assert.Equal(500, engine.Settings.MinFreeDiskGb);
        Assert.Equal(OutputFormat.Mp4, engine.Settings.Format);
        Assert.Equal(120, engine.Settings.PageCheckSeconds);   // missing: default
    }

    [Fact]
    public async Task A_settings_change_that_changes_nothing_raises_no_event()
    {
        await using var kit = new EngineKit();
        var events = 0;
        kit.Engine.SettingsChanged += _ => Interlocked.Increment(ref events);
        kit.Engine.UpdateSettings(s => s);
        kit.Engine.UpdateSettings(s => s with { DirectCheckSeconds = 1 });   // clamped to 5
        kit.Engine.UpdateSettings(s => s with { DirectCheckSeconds = 2 });   // 5 again
        Assert.Equal(1, events);
    }

    [Fact]
    public async Task The_recordings_folder_is_stored_relative_inside_the_app_folder_and_absolute_outside()
    {
        await using var kit = new EngineKit();
        using var outside = new TempDir();
        var engine = kit.Engine;
        Assert.Equal(Path.Combine(kit.Paths.Root, "Recordings"), engine.RecordingsFolderPath);

        engine.UpdateSettings(s => s with { RecordingsFolder = Path.Combine(kit.Paths.Root, "My Streams") });
        Assert.Equal("My Streams", engine.Settings.RecordingsFolder);
        Assert.True(Directory.Exists(Path.Combine(kit.Paths.Root, "My Streams")));
        await Wait(() => File.Exists(Path.Combine(kit.Paths.Data, "settings.json")));   // settings are saved a moment later (debounced)
        Assert.Contains("\"RecordingsFolder\": \"My Streams\"", kit.Read("settings.json"));
        Assert.DoesNotContain(kit.Paths.Root.Replace("\\", "\\\\"), kit.Read("settings.json"));

        engine.UpdateSettings(s => s with { RecordingsFolder = outside.Path });
        Assert.Equal(outside.Path, engine.Settings.RecordingsFolder);
        Assert.Equal(outside.Path, engine.RecordingsFolderPath);

        engine.UpdateSettings(s => s with { RecordingsFolder = "  " });   // empty: back to the default
        Assert.Equal("Recordings", engine.Settings.RecordingsFolder);
        engine.UpdateSettings(s => s with { RecordingsFolder = "bad\0name" });   // not a path: the old value stays
        Assert.Equal("Recordings", engine.Settings.RecordingsFolder);
    }

    [Fact]
    public async Task A_recordings_folder_that_cannot_be_created_is_refused_with_a_warning()
    {
        await using var kit = new EngineKit();
        var file = Path.Combine(kit.Paths.Root, "iam-a-file");
        File.WriteAllText(file, "x");
        var activity = new ConcurrentQueue<ActivityEntry>();
        kit.Engine.ActivityAdded += activity.Enqueue;

        kit.Engine.UpdateSettings(s => s with { RecordingsFolder = Path.Combine(file, "sub") });

        Assert.Equal("Recordings", kit.Engine.Settings.RecordingsFolder);
        Assert.Contains(activity, a => a.Level == ActivityLevel.Warning);
    }

    [Fact]
    public async Task Tools_are_found_in_the_app_folder_before_start()
    {
        await using var kit = new EngineKit();
        Assert.True(kit.Engine.Tools.Ffmpeg.Found);
        Assert.StartsWith(kit.Paths.Tools, kit.Engine.Tools.Ffmpeg.Path);
        Assert.True(kit.Engine.Tools.Streamlink.Found);

        await using var bare = new EngineKit(fakeTools: false);
        Assert.False(bare.Engine.Tools.Ffmpeg.Found);
    }

    [Fact]
    public async Task Start_writes_one_app_log_line_per_tool()
    {
        await using var kit = new EngineKit();   // fake tools: found, version unknown
        await kit.Engine.StartAsync();

        var log = File.ReadAllText(new FileLog(kit.Paths).AppLogPath(DateTime.Now));
        Assert.Contains($"FFmpeg: found at {kit.Paths.Tools}", log);
        Assert.Contains("Streamlink: found at", log);

        await using var bare = new EngineKit(fakeTools: false);
        await bare.Engine.StartAsync();
        Assert.Contains("FFmpeg: not found", File.ReadAllText(new FileLog(bare.Paths).AppLogPath(DateTime.Now)));
    }

    [Fact]
    public async Task Null_lists_in_the_stored_files_do_not_stop_the_engine()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "channels.json"), "{\"Channels\": null}");
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), "{\"Recordings\": null}");

        var engine = kit.Create();

        Assert.Empty(engine.Channels);
        Assert.Empty(engine.Recordings);
    }

    // ---- history: recovery and stored paths ----

    private static RecordingEntry Entry(Guid channel, RecordingStatus status, string file, OutputFormat format = OutputFormat.Mkv) => new()
    {
        ChannelId = channel, ChannelName = "DJ", FilePath = file, Status = status, Format = format,
        StartedUtc = DateTime.UtcNow.AddHours(-1),
    };

    private static void WriteHistory(EngineKit kit, params RecordingEntry[] entries)
    {
        var file = new HistoryFile
        {
            Recordings = [.. entries.Select(e => StoredRecording.From(e with { FilePath = kit.Paths.ToAbsolute(e.FilePath) }, kit.Paths))],
        };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(file, JsonStore<HistoryFile>.Options));
    }

    private static string Make(EngineKit kit, string relative, int bytes)
    {
        var path = kit.Paths.ToAbsolute(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public async Task Startup_recovery_marks_recordings_interrupted_or_removes_them()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var channel = Guid.NewGuid();
        Make(kit, "Recordings/DJ/running.mkv", 200_000);
        Make(kit, "Recordings/DJ/converting.ts", 300_000);
        Make(kit, "Recordings/DJ/tiny.mkv", 1000);
        Make(kit, "Recordings/DJ/done.mkv", 400_000);
        var leftover = Make(kit, "Recordings/DJ/converting.part.mp4", 50_000);
        var notOurs = Make(kit, "Recordings/DJ/notes.part.txt", 10);
        var titled = Make(kit, "Recordings/DJ/Mix.Part.2 - 2026-12-13 21-04-10.mkv", 10);   // ".Part." in a name
        var running = Entry(channel, RecordingStatus.Recording, "Recordings/DJ/running.mkv");
        var converting = Entry(channel, RecordingStatus.Converting, "Recordings/DJ/converting.ts", OutputFormat.Mp4);
        var tiny = Entry(channel, RecordingStatus.Recording, "Recordings/DJ/tiny.mkv");
        var missing = Entry(channel, RecordingStatus.Recording, "Recordings/DJ/gone.mkv");
        var done = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/done.mkv");
        WriteHistory(kit, running, converting, tiny, missing, done);

        var engine = kit.Create();
        var list = engine.Recordings;

        Assert.Equal(3, list.Count);
        var interrupted = list.Single(e => e.Id == running.Id);
        Assert.Equal(RecordingStatus.Interrupted, interrupted.Status);
        Assert.Equal(200_000, interrupted.SizeBytes);
        Assert.NotNull(interrupted.EndedUtc);
        Assert.Equal(OutputFormat.Mkv, interrupted.Format);
        Assert.False(interrupted.FileMissing);
        var unconverted = list.Single(e => e.Id == converting.Id);
        Assert.Equal(RecordingStatus.Interrupted, unconverted.Status);
        Assert.Equal(OutputFormat.Ts, unconverted.Format);   // the file is the unconverted source
        Assert.Equal(RecordingStatus.Completed, list.Single(e => e.Id == done.Id).Status);
        Assert.DoesNotContain(list, e => e.Id == tiny.Id || e.Id == missing.Id);
        Assert.False(File.Exists(Path.Combine(kit.Paths.Recordings, "DJ", "tiny.mkv")));   // too small to keep
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(notOurs));
        Assert.True(File.Exists(titled));
        Assert.Contains(engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.Contains("interrupted"));

        // saved: the next start sees the same
        await engine.DisposeAsync();
        var third = kit.Create();
        Assert.Equal(3, third.Recordings.Count);
        Assert.Equal(2, third.Recordings.Count(e => e.Status == RecordingStatus.Interrupted));
    }

    [Fact]
    public async Task Recovery_keeps_entries_whose_drive_is_not_attached()
    {
        var letter = "ZYXWVUTSRQPONMLKJIHGFED".First(c => !Directory.Exists($@"{c}:\"));
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var entry = Entry(Guid.NewGuid(), RecordingStatus.Recording, $@"{letter}:\Streams\DJ\show.mkv");
        WriteHistory(kit, entry);

        var kept = kit.Create().Recordings.Single();

        Assert.Equal(entry.Id, kept.Id);
        Assert.Equal(RecordingStatus.Interrupted, kept.Status);
        Assert.True(kept.FileMissing);
    }

    [Fact]
    public async Task Recovery_finds_a_conversion_that_finished_just_before_the_crash()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        Make(kit, "Recordings/DJ/show.mp4", 300_000);   // renamed, the source is already deleted
        WriteHistory(kit, Entry(Guid.NewGuid(), RecordingStatus.Converting, "Recordings/DJ/show.mkv", OutputFormat.Mp4));

        var entry = kit.Create().Recordings.Single();
        Assert.Equal(RecordingStatus.Completed, entry.Status);
        Assert.EndsWith("show.mp4", entry.FilePath);
        Assert.Equal(OutputFormat.Mp4, entry.Format);
    }

    [Fact]
    public async Task Paths_in_the_stored_history_are_relative_and_missing_files_are_flagged()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        using var outside = new TempDir();
        File.WriteAllBytes(Path.Combine(outside.Path, "far.mkv"), new byte[100_000]);
        Make(kit, "Recordings/DJ/near.mkv", 100_000);
        var channel = Guid.NewGuid();
        var near = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/near.mkv");
        var far = Entry(channel, RecordingStatus.Completed, Path.Combine(outside.Path, "far.mkv"));
        var gone = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/gone.mkv") with { StartedUtc = DateTime.UtcNow };   // just started: not auto-removed
        WriteHistory(kit, near, far, gone);

        var engine = kit.Create();
        Assert.All(engine.Recordings, e => Assert.True(Path.IsPathRooted(e.FilePath)));   // absolute in memory
        Assert.True(engine.Recordings.Single(e => e.Id == gone.Id).FileMissing);
        Assert.False(engine.Recordings.Single(e => e.Id == near.Id).FileMissing);

        engine.RemoveRecording(gone.Id, deleteFile: false);   // makes it save
        using var json = JsonDocument.Parse(kit.Read("history.json"));
        var paths = json.RootElement.GetProperty("Recordings").EnumerateArray()
            .ToDictionary(e => e.GetProperty("Id").GetGuid(), e => e.GetProperty("FilePath").GetString()!);
        Assert.Equal(Path.Combine("Recordings", "DJ", "near.mkv"), paths[near.Id]);
        Assert.Equal(Path.Combine(outside.Path, "far.mkv"), paths[far.Id]);   // outside: stays absolute
        Assert.False(paths.ContainsKey(gone.Id));
        Assert.DoesNotContain("FileMissing", kit.Read("history.json"));
        Assert.DoesNotContain(kit.Paths.Root.Replace("\\", "\\\\"), kit.Read("history.json").Replace(outside.Path.Replace("\\", "\\\\"), ""));
    }

    [Fact]
    public async Task Refresh_updates_missing_flags_and_sizes()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var file = Make(kit, "Recordings/DJ/a.mkv", 100_000);
        WriteHistory(kit, Entry(Guid.NewGuid(), RecordingStatus.Completed, "Recordings/DJ/a.mkv") with { SizeBytes = 1, StartedUtc = DateTime.UtcNow });   // just started: kept when the file goes
        var engine = kit.Create();
        Assert.Equal(100_000, engine.Recordings.Single().SizeBytes);   // already looked at on load
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);

        engine.RefreshRecordingFiles();
        Assert.Equal(0, changes);   // nothing changed

        File.WriteAllBytes(file, new byte[150_000]);
        engine.RefreshRecordingFiles();
        Assert.Equal(150_000, engine.Recordings.Single().SizeBytes);
        Assert.Equal(1, changes);

        File.Delete(file);
        engine.RefreshRecordingFiles();
        Assert.True(engine.Recordings.Single().FileMissing);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Remove_recording_without_deleting_keeps_the_file()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var file = Make(kit, "Recordings/DJ/a.mkv", 100_000);
        var done = Entry(Guid.NewGuid(), RecordingStatus.Completed, "Recordings/DJ/a.mkv");
        WriteHistory(kit, done);
        var engine = kit.Create();

        engine.RemoveRecording(Guid.NewGuid(), deleteFile: true);   // unknown: ignored
        Assert.Single(engine.Recordings);
        engine.RemoveRecording(done.Id, deleteFile: false);
        Assert.Empty(engine.Recordings);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Refresh_removes_entries_whose_file_was_deleted_but_keeps_active_and_fresh_ones()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var channel = Guid.NewGuid();
        var kept = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/kept.mkv");
        var deleted = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/deleted.mkv");
        var deleted2 = Entry(channel, RecordingStatus.Interrupted, "Recordings/DJ/deleted2.mkv");
        var fresh = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/fresh.mkv") with { StartedUtc = DateTime.UtcNow };
        Make(kit, "Recordings/DJ/kept.mkv", 100_000);
        Make(kit, "Recordings/DJ/deleted.mkv", 100_000);
        Make(kit, "Recordings/DJ/deleted2.mkv", 100_000);
        Make(kit, "Recordings/DJ/fresh.mkv", 100_000);
        WriteHistory(kit, kept, deleted, deleted2, fresh);
        var engine = kit.Create();
        Assert.Equal(4, engine.Recordings.Count);

        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/deleted.mkv"));
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/deleted2.mkv"));
        File.Delete(kit.Paths.ToAbsolute("Recordings/DJ/fresh.mkv"));
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);
        engine.RefreshRecordingFiles();
        Assert.Equal(4, engine.Recordings.Count);   // first sighting: only marked as missing (a disk hiccup must not wipe the list)
        Assert.True(engine.Recordings.Single(e => e.Id == deleted.Id).FileMissing);
        changes = 0;
        engine.RefreshRecordingFiles();

        Assert.Equal(1, changes);   // one event for the whole pass
        var left = engine.Recordings.ToDictionary(e => e.Id);
        Assert.False(left.ContainsKey(deleted.Id));
        Assert.False(left.ContainsKey(deleted2.Id));
        Assert.False(left[kept.Id].FileMissing);
        Assert.True(left[fresh.Id].FileMissing);        // started a moment ago: the file may not exist yet
        Assert.Contains(engine.Activity, a => a.Message == "Removed 2 recordings whose files were deleted");
        Assert.DoesNotContain("deleted.mkv", kit.Read("history.json"));
    }

    [Fact]
    public async Task Refresh_does_not_remove_an_active_entry_whose_file_is_missing()
    {
        var clock = new FakeClock();
        await using var kit = new EngineKit(time: clock);
        var engine = kit.Engine;
        kit.Live = true;
        engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
        var session = kit.Backend.Sessions[0];
        Deliver(session);
        await Wait(() => engine.ActiveRecordingCount == 1);

        File.Delete(session.Request.FilePath);
        clock.Advance(TimeSpan.FromMinutes(5));   // well past the grace time: only the status keeps it
        engine.RefreshRecordingFiles();
        engine.RefreshRecordingFiles();

        var running = Assert.Single(engine.Recordings);   // still recording: kept
        Assert.Equal(RecordingStatus.Recording, running.Status);
        Assert.DoesNotContain(engine.Activity, a => a.Message.StartsWith("Removed "));
    }

    [Fact]
    public async Task Refresh_keeps_entries_on_a_missing_drive()
    {
        var drive = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).First(c => !Directory.Exists($"{c}:\\"));
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var entry = Entry(Guid.NewGuid(), RecordingStatus.Completed, $"{drive}:\\Recordings\\x.mkv");
        WriteHistory(kit, entry);
        var engine = kit.Create();

        engine.RefreshRecordingFiles();
        engine.RefreshRecordingFiles();

        var kept = Assert.Single(engine.Recordings);   // unplugged drive: marked missing, never removed
        Assert.True(kept.FileMissing);
    }

    [Fact]
    public async Task Remove_recordings_batch_fires_once_and_keeps_files_unless_asked()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var channel = Guid.NewGuid();
        var a = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/a.mkv");
        var b = Entry(channel, RecordingStatus.Interrupted, "Recordings/DJ/b.mkv");
        var c = Entry(channel, RecordingStatus.Completed, "Recordings/DJ/c.mkv");
        var files = new[] { "a", "b", "c" }.Select(n => Make(kit, $"Recordings/DJ/{n}.mkv", 100_000)).ToArray();
        WriteHistory(kit, a, b, c);
        var engine = kit.Create();
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);

        engine.RemoveRecordings([a.Id, b.Id, Guid.NewGuid()], deleteFiles: false);

        Assert.Equal(1, changes);   // one event for the batch
        Assert.Equal(c.Id, Assert.Single(engine.Recordings).Id);
        Assert.All(files, f => Assert.True(File.Exists(f)));   // list only
        using var json = JsonDocument.Parse(kit.Read("history.json"));
        Assert.Single(json.RootElement.GetProperty("Recordings").EnumerateArray());

        engine.RemoveRecordings([a.Id], deleteFiles: false);
        Assert.Equal(1, changes);   // nothing left to remove: no event
    }

    [Fact]
    public async Task Repair_of_a_missing_file_only_adds_an_activity_entry()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var entry = Entry(Guid.NewGuid(), RecordingStatus.Interrupted, "Recordings/DJ/gone.mkv") with { StartedUtc = DateTime.UtcNow };   // fresh: not auto-removed
        WriteHistory(kit, entry);
        var engine = kit.Create();

        await engine.RepairRecordingAsync(entry.Id);
        await engine.RepairRecordingAsync(Guid.NewGuid());

        Assert.Equal(RecordingStatus.Interrupted, engine.Recordings.Single().Status);
        Assert.Contains(engine.Activity, a => a.Message.StartsWith("Repair failed"));
    }

    [Fact]
    public async Task Activity_is_capped_oldest_first_and_can_be_cleared()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var entry = Entry(Guid.NewGuid(), RecordingStatus.Interrupted, "Recordings/DJ/gone.mkv") with { StartedUtc = DateTime.UtcNow };   // fresh: not auto-removed
        WriteHistory(kit, entry);
        var engine = kit.Create();

        for (var i = 0; i < RecorderEngine.ActivityLimit + 100; i++) await engine.RepairRecordingAsync(entry.Id);

        Assert.Equal(RecorderEngine.ActivityLimit, engine.Activity.Count);
        Assert.True(engine.Activity[0].TimeUtc <= engine.Activity[^1].TimeUtc);
        engine.ClearActivity();
        Assert.Empty(engine.Activity);
    }

    [Fact]
    public async Task Credentials_never_reach_the_activity_or_the_logs()
    {
        await using var kit = new EngineKit();
        kit.Live = true;
        kit.Backend.OnStart = (session, _) => session.End(SessionEnd.Failed, "cannot open rtsp://user:secret@cam.example.com/live");
        kit.Engine.AddChannel("Cam", "rtsp://user:secret@cam.example.com/live", true, RecorderChoice.Auto);

        await kit.Engine.StartAsync();
        await Wait(() => kit.Engine.Activity.Any(a => a.Message.StartsWith("Could not record")), 10);
        await kit.Engine.StopAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(kit.Engine.Activity, a => a.Message.Contains("***@cam.example.com"));
        Assert.DoesNotContain(kit.Engine.Activity, a => a.Message.Contains("secret"));
        foreach (var log in Directory.EnumerateFiles(kit.Paths.Logs, "*.log", SearchOption.AllDirectories))
            Assert.DoesNotContain("secret", File.ReadAllText(log));
    }

    // ---- the engine with a fake prober and a fake recorder ----

    /// <summary>The recorder wrote a file and reports it.</summary>
    private static void Deliver(FakeSession session, int bytes = 200_000)
    {
        File.WriteAllBytes(session.Request.FilePath, new byte[bytes]);
        session.Feed(bytes, TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task A_live_stream_is_recorded_and_finalized_with_fakes()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        var notifications = new ConcurrentQueue<EngineNotification>();
        engine.Notification += notifications.Enqueue;
        var channelChanges = 0;
        engine.ChannelsChanged += () => Interlocked.Increment(ref channelChanges);
        engine.UpdateSettings(s => s with { NotifyOnRecordingEnd = true });
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);

        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
        var session = kit.Backend.Sessions[0];
        Deliver(session);
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Recording);

        Assert.Equal(1, engine.ActiveRecordingCount);
        var running = Assert.Single(engine.Recordings);
        Assert.Equal(RecordingStatus.Recording, running.Status);
        Assert.Equal(200_000, running.SizeBytes);   // live numbers from the recorder
        Assert.Equal(Path.Combine(kit.Paths.Recordings, "DJ"), Path.GetDirectoryName(running.FilePath));
        Assert.StartsWith("DJ - ", Path.GetFileName(running.FilePath));
        Assert.NotNull(engine.Channels.Single().LastLiveUtc);
        using (var onDisk = JsonDocument.Parse(kit.Read("history.json")))   // saved at the start already
            Assert.Equal("Recording", onDisk.RootElement.GetProperty("Recordings")[0].GetProperty("Status").GetString());

        kit.Live = false;
        session.End(SessionEnd.StreamEnded);
        await Wait(() => engine.Recordings[0].Status == RecordingStatus.Completed);
        var done = engine.Recordings[0];
        Assert.Equal("Stream ended", done.Note);
        Assert.Equal(8, done.DurationSeconds);
        Assert.Equal(200_000, done.SizeBytes);
        Assert.NotNull(done.EndedUtc);
        await Wait(() => engine.ActiveRecordingCount == 0);
        // the notification and the activity line come a moment after the status changes
        await Wait(() => notifications.Any(n => n.Kind == NotificationKind.RecordingEnded)
            && engine.Activity.Any(a => a.Message.StartsWith("Recording ended")));

        Assert.Contains(notifications, n => n.Kind == NotificationKind.WentLive && n.Title == "DJ");
        Assert.Contains(notifications, n => n.Kind == NotificationKind.RecordingStarted);
        Assert.Contains(notifications, n => n.Kind == NotificationKind.RecordingEnded && n.Message.Contains("0:00:08"));
        Assert.Contains(engine.Activity, a => a.Message.StartsWith("Recording ended (0:00:08, 195.3 KB)"));
        Assert.True(channelChanges >= 1);
    }

    [Fact]
    public async Task A_channel_added_while_start_checks_the_tools_gets_only_one_worker()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;

        var starting = engine.StartAsync();   // still busy with the tool check when the channel arrives
        engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await starting;
        await Wait(() => kit.Backend.Sessions.Length >= 1, 10);
        await Task.Delay(500);

        Assert.Single(kit.Backend.Sessions);   // a second worker would have started a second recording
    }

    [Fact]
    public async Task Notifications_follow_the_notify_settings()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        var notifications = new ConcurrentQueue<EngineNotification>();
        engine.Notification += notifications.Enqueue;
        engine.UpdateSettings(s => s with { NotifyOnLive = false, NotifyOnRecordingEnd = false });
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);

        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
        Deliver(kit.Backend.Sessions[0]);
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Recording);
        engine.StopRecording(channel.Id);
        await Wait(() => engine.Recordings[0].Status == RecordingStatus.Completed);

        Assert.Empty(notifications);   // only problems get through when both are off
    }

    [Fact]
    public async Task Short_recordings_are_deleted_and_the_entry_removed()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);

        var session = kit.Backend.Sessions[0];
        Deliver(session, 1000);   // under 64 KB
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Recording);
        engine.StopRecording(channel.Id);

        await Wait(() => engine.Recordings.Count == 0);
        Assert.False(File.Exists(session.Request.FilePath));
        Assert.Contains(engine.Activity, a => a.Message == "Nothing recorded");
    }

    [Fact]
    public async Task A_failed_start_is_reported_as_a_warning_with_the_tool_error()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        kit.Backend.OnStart = (session, _) => session.End(SessionEnd.Failed, "401 Unauthorized");
        engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);

        await engine.StartAsync();

        await Wait(() => engine.Activity.Any(a => a.Message == "Could not record: 401 Unauthorized"), 10);
        Assert.Empty(engine.Recordings);
    }

    [Fact]
    public async Task Without_ffmpeg_a_live_stream_shows_an_error_and_nothing_starts()
    {
        await using var kit = new EngineKit(fakeTools: false);
        var engine = kit.Engine;
        kit.Live = true;
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);

        await engine.StartAsync();

        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Error, 10);
        Assert.Equal("FFmpeg not found", engine.GetStatus(channel.Id).Detail);
        Assert.Empty(kit.Backend.Sessions);
        Assert.Contains(engine.Activity, a => a.Level == ActivityLevel.Warning && a.Message.Contains("FFmpeg was not found"));
    }

    [Fact]
    public async Task Removing_a_stream_stops_its_recording_and_keeps_the_history()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
        var session = kit.Backend.Sessions[0];
        Deliver(session);
        await Wait(() => engine.ActiveRecordingCount == 1);

        engine.RemoveChannel(channel.Id);

        await Wait(() => session.StopCalls == 1);
        await Wait(() => engine.Recordings.Single().Status == RecordingStatus.Completed);
        Assert.Empty(engine.Channels);
        await Wait(() => engine.ActiveRecordingCount == 0);
    }

    [Fact]
    public async Task Stop_async_finalizes_running_recordings_and_saves_everything()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        // the two VRCDN links are checked half an interval apart: with the default the second one comes after a minute
        engine.UpdateSettings(s => s with { DirectCheckSeconds = 5 });
        engine.AddChannel("A", "https://stream.vrcdn.live/live/a.live.ts", true, RecorderChoice.Auto);
        engine.AddChannel("B", "https://stream.vrcdn.live/live/b.live.ts", true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 2, 10);
        foreach (var session in kit.Backend.Sessions) Deliver(session);
        await Wait(() => engine.ActiveRecordingCount == 2);

        await engine.StopAsync(TimeSpan.FromSeconds(10));

        Assert.All(kit.Backend.Sessions, s => Assert.Equal(1, s.StopCalls));
        Assert.All(engine.Recordings, e =>
        {
            Assert.Equal(RecordingStatus.Completed, e.Status);
            Assert.Equal("Stopped: the app was closed", e.Note);
        });
        Assert.Equal(0, engine.ActiveRecordingCount);
        using var onDisk = JsonDocument.Parse(kit.Read("history.json"));
        Assert.Equal(2, onDisk.RootElement.GetProperty("Recordings").GetArrayLength());
        await engine.StopAsync(TimeSpan.FromSeconds(1));   // twice is fine
    }

    [Fact]
    public async Task Turning_the_master_switch_on_starts_a_live_stream_at_once()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        kit.Live = true;
        engine.UpdateSettings(s => s with { AutoRecordEnabled = false });
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Live, 10);
        Assert.Empty(kit.Backend.Sessions);

        engine.UpdateSettings(s => s with { AutoRecordEnabled = true });   // no waiting for the next check

        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
    }

    [Fact]
    public async Task Disk_guard_stops_recordings_tells_once_and_lets_them_start_again()
    {
        var clock = new FakeClock();
        await using var kit = new EngineKit(time: clock);
        var engine = kit.Engine;
        kit.Live = true;
        var notifications = new ConcurrentQueue<EngineNotification>();
        engine.Notification += notifications.Enqueue;
        engine.UpdateSettings(s => s with { MinFreeDiskGb = 2, DirectCheckSeconds = 15 });
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1, 10);
        var session = kit.Backend.Sessions[0];
        Deliver(session);
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Recording);

        kit.FreeBytes = 1L * 1024 * 1024 * 1024;
        clock.Advance(TimeSpan.FromSeconds(15));   // the guard looks every 15 s
        await Wait(() => session.StopCalls == 1);
        await Wait(() => engine.GetStatus(channel.Id).State == ChannelState.Error);
        Assert.Equal("Disk almost full", engine.GetStatus(channel.Id).Detail);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Single(notifications, n => n.Kind == NotificationKind.Problem);   // told once
        Assert.Equal(RecordingStatus.Completed, engine.Recordings.Single().Status);
        Assert.Equal("Stopped: disk almost full", engine.Recordings.Single().Note);
        Assert.Single(kit.Backend.Sessions);   // nothing new while the disk is full

        kit.FreeBytes = 50L * 1024 * 1024 * 1024;
        clock.Advance(TimeSpan.FromSeconds(15));
        await Wait(() => kit.Backend.Sessions.Length == 2, 10);   // back in business
    }

    [Fact]
    public async Task Events_are_never_raised_while_an_internal_lock_is_held()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var problems = new ConcurrentQueue<string>();

        // another thread must be able to take every lock of the engine while a handler runs
        void Check(string where)
        {
            var other = Task.Factory.StartNew(() =>   // its own thread: a busy thread pool must not fail this test
            {
                _ = engine.Channels;
                _ = engine.Recordings;
                _ = engine.Activity;
                _ = engine.ActiveRecordingCount;
                engine.UpdateSettings(s => s);
            }, TaskCreationOptions.LongRunning);
            if (!other.Wait(TimeSpan.FromSeconds(10))) problems.Enqueue(where);
        }
        engine.ChannelsChanged += () => Check("ChannelsChanged");
        engine.RecordingsChanged += () => Check("RecordingsChanged");
        engine.ActivityAdded += _ => Check("ActivityAdded");
        engine.StatusChanged += _ => Check("StatusChanged");
        engine.SettingsChanged += _ => Check("SettingsChanged");
        engine.Notification += _ => Check("Notification");
        engine.ToolsChanged += () => Check("ToolsChanged");

        kit.Live = true;
        engine.UpdateSettings(s => s with { NotifyOnRecordingEnd = true, DirectCheckSeconds = 30 });
        var channel = engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        engine.ImportLinks("X\thttps://stream.vrcdn.live/live/x.live.ts");
        await engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 2, 10);
        foreach (var session in kit.Backend.Sessions) Deliver(session);
        await Wait(() => engine.ActiveRecordingCount == 2);

        engine.StopRecording(channel.Id);
        await Wait(() => engine.ActiveRecordingCount == 1);
        engine.UpdateChannel(engine.Channels[1] with { Url = "https://stream.vrcdn.live/live/y.live.ts" });
        engine.RemoveRecording(engine.Recordings.Last().Id, false);
        engine.RefreshRecordingFiles();
        await engine.StopAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(problems);
    }

    [Fact]
    public async Task A_throwing_event_handler_does_not_break_the_engine()
    {
        await using var kit = new EngineKit();
        var seen = 0;
        kit.Engine.ChannelsChanged += () => throw new InvalidOperationException("boom");
        kit.Engine.ChannelsChanged += () => Interlocked.Increment(ref seen);

        kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);

        Assert.Equal(1, seen);
        Assert.Single(kit.Engine.Channels);
    }
}
