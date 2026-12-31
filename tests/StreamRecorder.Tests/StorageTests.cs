using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class JsonStoreTests
{
    [Fact]
    public void Round_trips_settings_with_enums_as_strings()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        using var store = new JsonStore<AppSettings>(path, () => new AppSettings());
        var settings = new AppSettings { Format = OutputFormat.Mp4, LiveCheck = LiveCheckMode.Ffmpeg, DirectCheckSeconds = 42, WindowLeft = 12.5 };

        store.Save(settings);

        var text = File.ReadAllText(path);
        Assert.Contains("\"Mp4\"", text);
        Assert.Contains("\n", text);   // indented
        Assert.Equal(settings, store.Load());
    }

    [Fact]
    public void Round_trips_a_list_of_channels()
    {
        using var dir = new TempDir();
        using var store = new JsonStore<List<Channel>>(dir.Combine("channels.json"), () => []);
        var channels = new List<Channel>
        {
            new() { Name = "Kiki ^ᆺ^", Url = "rtspt://h/a", Recorder = RecorderChoice.Ffmpeg, AddedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) },
            new() { Name = "Pixel`", Url = "https://h/b.ts", LastLiveUtc = new DateTime(2026, 12, 2, 1, 2, 3, DateTimeKind.Utc) },
        };
        store.Save(channels);
        Assert.Equal(channels, store.Load());
    }

    [Fact]
    public void Missing_file_gives_defaults() =>
        Assert.Equal(new AppSettings(), new JsonStore<AppSettings>(Path.Combine(Path.GetTempPath(), "sr-none", "x.json"), () => new AppSettings()).Load());

    [Fact]
    public void Missing_properties_get_defaults_and_unknown_ones_are_ignored()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, """{ "Format": "Ts", "FromTheFuture": [1,2,3], "DirectCheckSeconds": 30 }""");

        var loaded = new JsonStore<AppSettings>(path, () => new AppSettings()).Load();

        Assert.Equal(OutputFormat.Ts, loaded.Format);
        Assert.Equal(30, loaded.DirectCheckSeconds);
        Assert.Equal(120, loaded.PageCheckSeconds);
        Assert.True(loaded.CloseToTray);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("{\"Format\":\"Wav\"}")]
    public void Corrupt_file_is_kept_as_a_copy_and_defaults_are_used(string content)
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        File.WriteAllText(path, content);
        var log = new List<string>();

        var loaded = new JsonStore<AppSettings>(path, () => new AppSettings(), log.Add).Load();

        Assert.Equal(new AppSettings(), loaded);
        var copy = Assert.Single(Directory.GetFiles(dir.Path, "settings.corrupt-*.json"));
        Assert.Equal(content, File.ReadAllText(copy));
        Assert.Single(log);
    }

    [Fact]
    public void Write_replaces_the_file_atomically_and_leaves_no_temp_file()
    {
        using var dir = new TempDir();
        var path = dir.Combine("data", "settings.json");   // the folder does not exist yet
        using var store = new JsonStore<AppSettings>(path, () => new AppSettings());

        store.Save(new AppSettings { DirectCheckSeconds = 20 });
        store.Save(new AppSettings { DirectCheckSeconds = 30 });

        Assert.Equal(30, store.Load().DirectCheckSeconds);
        Assert.Equal([path], Directory.GetFiles(dir.Combine("data")));
    }

    [Fact]
    public void A_failed_write_keeps_the_old_file()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        using var store = new JsonStore<AppSettings>(path, () => new AppSettings());
        store.Save(new AppSettings { DirectCheckSeconds = 20 });

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))   // blocks the temp file
            Assert.ThrowsAny<IOException>(() => store.Save(new AppSettings { DirectCheckSeconds = 99 }));

        Assert.Equal(20, store.Load().DirectCheckSeconds);
    }

    [Fact]
    public async Task Debounced_saves_are_merged_and_flush_writes_at_once()
    {
        using var dir = new TempDir();
        var path = dir.Combine("history.json");
        using var store = new JsonStore<List<int>>(path, () => [], debounce: TimeSpan.FromMilliseconds(100));

        store.SaveDebounced([1]);
        store.SaveDebounced([1, 2]);
        Assert.False(File.Exists(path));

        await WaitFor(() => File.Exists(path));
        Assert.Equal([1, 2], store.Load());

        store.SaveDebounced([1, 2, 3]);
        store.Flush();
        Assert.Equal([1, 2, 3], store.Load());
    }

    [Fact]
    public void Dispose_flushes_a_waiting_write()
    {
        using var dir = new TempDir();
        var path = dir.Combine("history.json");
        var store = new JsonStore<List<int>>(path, () => [], debounce: TimeSpan.FromMinutes(5));
        store.SaveDebounced([7]);
        store.Dispose();
        Assert.Equal([7], new JsonStore<List<int>>(path, () => []).Load());
    }

    [Fact]
    public async Task Parallel_saves_leave_one_valid_file()
    {
        using var dir = new TempDir();
        var path = dir.Combine("history.json");
        using var store = new JsonStore<List<int>>(path, () => []);

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => store.Save([i, i, i]))));

        Assert.Equal(3, store.Load().Count);
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void A_file_held_by_another_program_is_not_written_over()
    {
        using var dir = new TempDir();
        var path = dir.Combine("history.json");
        File.WriteAllText(path, "[1,2,3]");
        var log = new List<string>();
        var store = new JsonStore<List<int>>(path, () => [], log.Add, TimeSpan.FromMinutes(5));

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty(store.Load());
        store.Save([9]);
        store.SaveDebounced([9]);
        store.Flush();
        store.Dispose();

        Assert.True(store.Held);
        Assert.False(store.AccessDenied);
        Assert.False(store.Unreadable);   // held is not damaged
        Assert.Equal("[1,2,3]", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(dir.Path));
        Assert.Single(log);
    }

    [Fact]
    public async Task A_file_that_is_free_again_soon_is_read()
    {
        using var dir = new TempDir();
        var path = dir.Combine("history.json");
        File.WriteAllText(path, "[1,2,3]");
        using var store = new JsonStore<List<int>>(path, () => []);
        var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = new Thread(() => { Thread.Sleep(150); held.Dispose(); });

        release.Start();
        var loaded = await Task.Run(() => store.Load());
        release.Join();

        Assert.Equal([1, 2, 3], loaded);
        Assert.False(store.Held);
    }

    [Fact]
    public async Task Held_data_files_are_kept_and_said_once_each()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        var files = new[] { "settings.json", "channels.json", "history.json" };
        var texts = new[] { """{ "DirectCheckSeconds": 42 }""", """{ "Channels": [] }""", """{ "Recordings": [] }""" };
        // not held itself, but its recordings are not listed without the history: it must stay too
        var marks = $$"""{ "Recordings": [ { "Id": "{{Guid.NewGuid()}}", "Keep": true } ] }""";
        File.WriteAllText(Path.Combine(kit.Paths.Data, "repeats.json"), marks);
        var held = new List<FileStream>();
        for (var i = 0; i < files.Length; i++)
        {
            var path = Path.Combine(kit.Paths.Data, files[i]);
            File.WriteAllText(path, texts[i]);
            held.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        }

        var engine = kit.Create();
        held.ForEach(stream => stream.Dispose());
        await engine.StartAsync();   // saves the settings
        engine.AddChannel("Moonwave", "https://x.example/a.ts", false, RecorderChoice.Auto);
        await engine.DisposeAsync();

        Assert.Equal(files.Select(f => $"Could not read {f}. Another program is using it. Changes are not saved until you restart the app."),
            engine.Activity.Where(a => a.Message.StartsWith("Could not read")).Select(a => a.Message));
        Assert.Equal(texts, files.Select(kit.Read));
        Assert.Equal(marks, kit.Read("repeats.json"));
    }

    [Fact]
    public void A_value_that_could_not_be_written_is_still_there_for_the_next_flush()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        using var store = new JsonStore<List<int>>(path, () => [], debounce: TimeSpan.FromMinutes(5));
        store.SaveDebounced([7]);

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))   // blocks the temp file
            Assert.ThrowsAny<IOException>(store.Flush);
        store.Flush();

        Assert.Equal([7], store.Load());
    }

    [Fact]
    public void A_value_that_Save_could_not_write_is_still_there_for_the_next_flush()
    {
        using var dir = new TempDir();
        var path = dir.Combine("channels.json");
        using var store = new JsonStore<List<int>>(path, () => [], debounce: TimeSpan.FromMinutes(5));
        store.SaveDebounced([1]);

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))   // blocks the temp file
            Assert.ThrowsAny<IOException>(() => store.Save([7]));   // the caller is still told
        store.Flush();

        Assert.Equal([7], store.Load());   // the new value, not the older one that waited
    }

    [Fact]
    public async Task A_failed_immediate_save_is_tried_again_by_itself()
    {
        using var dir = new TempDir();
        var path = dir.Combine("channels.json");
        using var store = new JsonStore<List<int>>(path, () => [], debounce: TimeSpan.FromMilliseconds(50));

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            Assert.ThrowsAny<IOException>(() => store.Save([7]));

        await WaitFor(() => File.Exists(path), 20);
        Assert.Equal([7], store.Load());
    }

    [Fact]
    public async Task A_failed_immediate_save_is_not_tried_again_after_dispose()
    {
        using var dir = new TempDir();
        var path = dir.Combine("channels.json");
        var store = new JsonStore<List<int>>(path, () => [], debounce: TimeSpan.FromMilliseconds(50));

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Save([7]));
            store.Dispose();
        }
        await Task.Delay(500);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_failed_delayed_save_is_tried_again()
    {
        using var dir = new TempDir();
        var path = dir.Combine("settings.json");
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var store = new JsonStore<List<int>>(path, () => [], log.Enqueue, TimeSpan.FromMilliseconds(50));

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            store.SaveDebounced([7]);
            await WaitFor(() => !log.IsEmpty);
        }

        await WaitFor(() => File.Exists(path), 20);
        Assert.Equal([7], store.Load());
    }

    internal static async Task WaitFor(Func<bool> condition, int seconds = 5)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(condition(), "condition did not become true in time");
    }
}

public class FileLogTests
{
    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Writes_lines_to_the_daily_file_and_hides_credentials()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var log = new FileLog(paths, new FakeTime(Noon));

        log.Info("started");
        log.Error("failed rtsp://user:secret@host/live/a");

        var lines = File.ReadAllLines(Path.Combine(paths.Logs, "app-20261213.log"));
        Assert.Equal(2, lines.Length);
        Assert.Equal("12:00:00.000 [INF] started", lines[0]);
        Assert.Equal("12:00:00.000 [ERR] failed rtsp://***@host/live/a", lines[1]);
    }

    [Fact]
    public void Keeps_14_days_of_app_logs()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        Directory.CreateDirectory(paths.Logs);
        foreach (var days in new[] { 0, 5, 13, 14, 15, 40 })
            File.WriteAllText(Path.Combine(paths.Logs, $"app-{Noon.AddDays(-days):yyyyMMdd}.log"), "x");
        File.WriteAllText(Path.Combine(paths.Logs, "crash.log"), "keep");

        new FileLog(paths, new FakeTime(Noon)).Info("now");

        var names = Directory.GetFiles(paths.Logs).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(
        [
            "app-20261130.log", "app-20261208.log", "app-20261213.log", "crash.log",
        ], names);
    }

    [Fact]
    public void Recording_log_gets_a_timestamped_name_and_masks_credentials()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var log = new FileLog(paths, new FakeTime(Noon));

        using (var rec = log.OpenRecording("DJ: Foo"))
        {
            Assert.Equal(Path.Combine(paths.RecLogs, "20261213-120000-DJ_ Foo.log"), rec.Path);
            rec.WriteLine("opening rtsp://u:p@h/a");
            rec.WriteLine("second");
        }

        Assert.Equal(["opening rtsp://***@h/a", "second"], File.ReadAllLines(Path.Combine(paths.RecLogs, "20261213-120000-DJ_ Foo.log")));
    }

    [Fact]
    public void Recording_log_never_throws_when_the_disk_write_fails()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "a.log");
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var rec = new RecordingLog(path, stream);
        rec.WriteLine("before");
        stream.Dispose();   // the drive goes away: every write fails now

        rec.WriteLine("after 1");   // runs on a process output thread in the app; a throw there ends the whole app
        rec.WriteLine("after 2");

        Assert.Equal(["before"], File.ReadAllLines(path));
    }

    [Fact]
    public void Two_recordings_in_the_same_second_get_different_files()
    {
        using var dir = new TempDir();
        var log = new FileLog(new AppPaths(dir.Path), new FakeTime(Noon));
        using var a = log.OpenRecording("DJ");
        using var b = log.OpenRecording("DJ");
        Assert.NotEqual(a.Path, b.Path);
    }

    [Fact]
    public void Keeps_the_newest_60_recording_logs()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        Directory.CreateDirectory(paths.RecLogs);
        for (var i = 0; i < 70; i++)
            File.WriteAllText(Path.Combine(paths.RecLogs, $"202612{i / 24 + 1:00}-{i % 24:00}0000-x.log"), "x");

        using var current = new FileLog(paths, new FakeTime(Noon.AddDays(10))).OpenRecording("new");

        var files = Directory.GetFiles(paths.RecLogs).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(60, files.Count);
        Assert.Contains(Path.GetFileName(current.Path), files);
        Assert.DoesNotContain("20261201-000000-x.log", files);
        Assert.Contains("20261203-210000-x.log", files);   // the newest old file survives
    }

    [Fact]
    public void Many_threads_can_log_at_once()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var log = new FileLog(paths, new FakeTime(Noon));

        Parallel.For(0, 200, i => log.Info($"line {i}"));

        Assert.Equal(200, File.ReadAllLines(Path.Combine(paths.Logs, "app-20261213.log")).Length);
    }
}
