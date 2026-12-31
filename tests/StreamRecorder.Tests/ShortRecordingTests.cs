using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>"Remove recordings shorter than X minutes": settings, the decision rules, "Clean up now" and the automatic check after a recording.</summary>
public class ShortRecordingTests
{
    private const string DjUrl = "https://stream.vrcdn.live/live/dj.live.ts";

    private static Task Wait(Func<bool> condition, int seconds = 20) => JsonStoreTests.WaitFor(condition, Math.Max(seconds, 20));

    // ---- settings ----

    [Fact]
    public void The_defaults_are_off_five_minutes_and_the_Recycle_Bin()
    {
        var settings = new AppSettings();
        Assert.False(settings.RemoveShortRecordings);
        Assert.Equal(5, settings.ShortRecordingMinutes);
        Assert.True(settings.ShortRecordingsToRecycleBin);
        var channel = new Channel();
        Assert.Null(channel.RemoveShortOverride);
        Assert.Null(channel.ShortMinutesOverride);
    }

    [Fact]
    public async Task An_old_settings_file_and_an_old_channel_list_load_with_the_defaults()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"), """{ "MinFreeDiskGb": 20 }""");
        File.WriteAllText(Path.Combine(kit.Paths.Data, "channels.json"),
            """{ "Channels": [ { "Id": "5b2f4a52-1c3d-4e0a-9d5b-6a0f0c1d2e3f", "Name": "Old", "Url": "https://stream.vrcdn.live/live/old.live.ts", "AutoRecord": true } ] }""");

        var engine = kit.Create();

        Assert.Equal(20, engine.Settings.MinFreeDiskGb);
        Assert.False(engine.Settings.RemoveShortRecordings);
        Assert.Equal(5, engine.Settings.ShortRecordingMinutes);
        Assert.True(engine.Settings.ShortRecordingsToRecycleBin);
        var channel = Assert.Single(engine.Channels);
        Assert.Null(channel.RemoveShortOverride);
        Assert.Null(channel.ShortMinutesOverride);
    }

    [Fact]
    public async Task The_values_are_stored_and_loaded_again()
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { RemoveShortRecordings = true, ShortRecordingMinutes = 12, ShortRecordingsToRecycleBin = false });
        var channel = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(channel with { RemoveShortOverride = false, ShortMinutesOverride = 30 });
        await kit.Engine.DisposeAsync();

        var engine = kit.Create();

        Assert.True(engine.Settings.RemoveShortRecordings);
        Assert.Equal(12, engine.Settings.ShortRecordingMinutes);
        Assert.False(engine.Settings.ShortRecordingsToRecycleBin);
        var loaded = Assert.Single(engine.Channels);
        Assert.False(loaded.RemoveShortOverride);
        Assert.Equal(30, loaded.ShortMinutesOverride);
    }

    [Theory]
    [InlineData(-3, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(600, 600)]
    [InlineData(601, 600)]
    [InlineData(int.MaxValue, 600)]
    public async Task The_minutes_are_kept_between_1_and_600(int given, int expected)
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { ShortRecordingMinutes = given });
        Assert.Equal(expected, kit.Engine.Settings.ShortRecordingMinutes);
        var channel = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(channel with { ShortMinutesOverride = given });
        Assert.Equal(expected, kit.Engine.Channels.Single().ShortMinutesOverride);
    }

    [Fact]
    public async Task A_channel_without_an_override_stays_without_one_when_it_is_edited()
    {
        await using var kit = new EngineKit();
        var channel = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(channel with { Name = "DJ 2" });
        Assert.Null(kit.Engine.Channels.Single().RemoveShortOverride);
        Assert.Null(kit.Engine.Channels.Single().ShortMinutesOverride);
    }

    // ---- the rules ----

    [Fact]
    public void A_stream_without_overrides_uses_the_global_values()
    {
        var global = new AppSettings { RemoveShortRecordings = true, ShortRecordingMinutes = 8 };
        Assert.Equal((true, 8), ShortRecordingPolicy.Resolve(global, new Channel()));
        Assert.Equal((true, 8), ShortRecordingPolicy.Resolve(global, null));
        Assert.Equal((false, 5), ShortRecordingPolicy.Resolve(new AppSettings(), null));
    }

    [Fact]
    public void The_override_of_a_stream_wins_over_the_global_values()
    {
        var on = new AppSettings { RemoveShortRecordings = true, ShortRecordingMinutes = 8 };
        var off = new AppSettings { RemoveShortRecordings = false, ShortRecordingMinutes = 8 };
        Assert.Equal((false, 8), ShortRecordingPolicy.Resolve(on, new Channel { RemoveShortOverride = false }));
        Assert.Equal((true, 8), ShortRecordingPolicy.Resolve(off, new Channel { RemoveShortOverride = true }));
        Assert.Equal((true, 20), ShortRecordingPolicy.Resolve(on, new Channel { ShortMinutesOverride = 20 }));
        Assert.Equal((true, 600), ShortRecordingPolicy.Resolve(on, new Channel { ShortMinutesOverride = 9999 }));   // a stored file with a bad value
        Assert.Equal((true, 1), ShortRecordingPolicy.Resolve(on, new Channel { ShortMinutesOverride = 0 }));
    }

    [Fact]
    public void Clean_up_now_ignores_the_global_switch_but_not_a_stream_that_is_off()
    {
        var off = new AppSettings { RemoveShortRecordings = false, ShortRecordingMinutes = 8 };
        Assert.Equal((true, 8), ShortRecordingPolicy.ResolveForSweep(off, null));
        Assert.Equal((true, 8), ShortRecordingPolicy.ResolveForSweep(off, new Channel()));
        Assert.Equal((true, 3), ShortRecordingPolicy.ResolveForSweep(off, new Channel { RemoveShortOverride = true, ShortMinutesOverride = 3 }));
        Assert.Equal((false, 8), ShortRecordingPolicy.ResolveForSweep(off, new Channel { RemoveShortOverride = false }));
    }

    [Theory]
    [InlineData(1, 59.9, ShortDecision.Remove)]
    [InlineData(1, 60.0, ShortDecision.KeepLongEnough)]   // exactly the limit stays: only shorter ones go
    [InlineData(5, 299.0, ShortDecision.Remove)]
    [InlineData(5, 300.0, ShortDecision.KeepLongEnough)]
    [InlineData(5, 3600.0, ShortDecision.KeepLongEnough)]
    [InlineData(600, 35999.0, ShortDecision.Remove)]
    [InlineData(0, 59.0, ShortDecision.Remove)]           // a limit below 1 counts as 1 minute
    public void Only_a_recording_shorter_than_the_limit_is_removed(int minutes, double seconds, ShortDecision expected) =>
        Assert.Equal(expected, ShortRecordingPolicy.Decide(true, minutes, RecordingStatus.Completed, false, seconds));

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void An_unknown_length_is_never_removed(double? seconds) =>
        Assert.Equal(ShortDecision.KeepUnknownDuration, ShortRecordingPolicy.Decide(true, 5, RecordingStatus.Completed, false, seconds));

    [Theory]
    [InlineData(RecordingStatus.Recording)]
    [InlineData(RecordingStatus.Converting)]
    [InlineData(RecordingStatus.Interrupted)]
    public void A_recording_that_is_not_finished_is_never_removed(RecordingStatus status) =>
        Assert.Equal(ShortDecision.KeepNotFinished, ShortRecordingPolicy.Decide(true, 5, status, false, 10));

    [Fact]
    public void A_completed_recording_that_a_job_still_works_on_and_a_switched_off_stream_are_kept()
    {
        Assert.Equal(ShortDecision.KeepNotFinished, ShortRecordingPolicy.Decide(true, 5, RecordingStatus.Completed, busy: true, 10));
        Assert.Equal(ShortDecision.KeepSwitchedOff, ShortRecordingPolicy.Decide(false, 5, RecordingStatus.Completed, false, 10));
    }

    // ---- Clean up now ----

    private static RecordingEntry Entry(Guid channelId, string channel, string file, RecordingStatus status = RecordingStatus.Completed, double seconds = 0) => new()
    {
        ChannelId = channelId, ChannelName = channel, FilePath = file, Status = status, Format = OutputFormat.Mkv,
        StartedUtc = DateTime.UtcNow.AddHours(-1), DurationSeconds = seconds, Note = "Stream ended",
    };

    private static void WriteHistory(EngineKit kit, params RecordingEntry[] entries)
    {
        var file = new HistoryFile
        {
            Recordings = [.. entries.Select(e => StoredRecording.From(e with { FilePath = kit.Paths.ToAbsolute(e.FilePath) }, kit.Paths))],
        };
        File.WriteAllText(Path.Combine(kit.Paths.Data, "history.json"), JsonSerializer.Serialize(file, JsonStore<HistoryFile>.Options));
    }

    private static string Make(EngineKit kit, string relative)
    {
        var path = kit.Paths.ToAbsolute(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[100_000]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        return path;
    }

    /// <summary>A kit whose ffmpeg answers the given lengths (by file name; a name that is not in the map is unreadable) and whose bin takes files.</summary>
    private static EngineKit KitWith(Dictionary<string, double> lengths, FakeRecycleBin? bin = null)
    {
        var kit = new EngineKit(recycleBin: bin ?? new FakeRecycleBin());
        kit.MediaDuration = (file, _) => Task.FromResult<TimeSpan?>(lengths.TryGetValue(Path.GetFileName(file), out var s) ? TimeSpan.FromSeconds(s) : null);
        return kit;
    }

    private static async Task<RecorderEngine> Reopen(EngineKit kit, params RecordingEntry[] entries)
    {
        await kit.Engine.DisposeAsync();
        WriteHistory(kit, entries);
        var engine = kit.Create();
        engine.UpdateSettings(s => s with { MinFreeDiskGb = 0 });
        return engine;
    }

    [Fact]
    public async Task Clean_up_now_finds_only_finished_recordings_that_are_shorter_than_the_limit()
    {
        var id = Guid.NewGuid();
        await using var kit = KitWith(new() { ["short.mkv"] = 120, ["long.mkv"] = 3600, ["busy.mkv"] = 10, ["gone.mkv"] = 10, ["edge.mkv"] = 300 });
        var short1 = Entry(id, "DJ", "Recordings/DJ/short.mkv");
        var engine = await Reopen(kit,
            short1,
            Entry(id, "DJ", "Recordings/DJ/long.mkv"),
            Entry(id, "DJ", "Recordings/DJ/busy.mkv", RecordingStatus.Interrupted),
            Entry(id, "DJ", "Recordings/DJ/gone.mkv"),                       // no file
            Entry(id, "DJ", "Recordings/DJ/unreadable.mkv"),                 // length not known: kept
            Entry(id, "DJ", "Recordings/DJ/edge.mkv"));                      // exactly 5 minutes: kept
        foreach (var name in new[] { "short", "long", "busy", "unreadable", "edge" }) Make(kit, $"Recordings/DJ/{name}.mkv");

        var found = await engine.FindShortRecordingsAsync();

        var one = Assert.Single(found);
        Assert.Equal("short.mkv", one.FileName);
        Assert.Equal(120, one.DurationSeconds);
        Assert.Equal("DJ", one.ChannelName);
        Assert.Equal(6, engine.Recordings.Count);   // finding changes nothing
        Assert.True(File.Exists(kit.Paths.ToAbsolute("Recordings/DJ/short.mkv")));
    }

    [Fact]
    public async Task The_recorded_length_is_used_only_when_the_file_cannot_be_read()
    {
        var id = Guid.NewGuid();
        await using var kit = KitWith(new() { ["read.mkv"] = 4000 });   // the file says 4000 s, the entry says 30 s: the file wins
        var engine = await Reopen(kit,
            Entry(id, "DJ", "Recordings/DJ/read.mkv", seconds: 30),
            Entry(id, "DJ", "Recordings/DJ/noread.mkv", seconds: 30),      // unreadable: the entry's 30 s count
            Entry(id, "DJ", "Recordings/DJ/nothing.mkv", seconds: 0));     // unreadable and unknown: kept
        foreach (var name in new[] { "read", "noread", "nothing" }) Make(kit, $"Recordings/DJ/{name}.mkv");

        var found = await engine.FindShortRecordingsAsync();

        Assert.Equal(["noread.mkv"], found.Select(f => f.FileName));
    }

    [Fact]
    public async Task A_found_file_of_a_stream_without_a_typed_name_keeps_its_switched_off_rule()
    {
        const string file = "radio.example.com - 2026-05-06 21-30-15.mkv";
        var bin = new FakeRecycleBin();
        await using var kit = KitWith(new() { [file] = 120 }, bin);
        var stream = kit.Engine.AddChannel("", "https://radio.example.com/alice.ts", true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(stream with { RemoveShortOverride = false });
        var engine = await Reopen(kit);
        var path = kit.Paths.ToAbsolute($"Recordings/radio.example.com/{file}");
        Make(kit, $"Recordings/radio.example.com/{file}");
        File.WriteAllBytes(path, new byte[100 * 1024]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        Assert.Equal(1, await engine.FindRecordingsAsync());
        var added = Assert.Single(engine.Recordings);
        Assert.Equal(stream.Id, added.ChannelId);

        var found = await engine.FindShortRecordingsAsync();
        await engine.RemoveShortRecordingsAsync([added.Id]);

        Assert.Empty(found);
        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task A_found_file_in_the_old_folder_of_two_moved_streams_stays_with_the_first_one()
    {
        const string file = "radio.example.com - 2026-05-06 21-30-15.mkv";
        var bin = new FakeRecycleBin();
        await using var kit = KitWith(new() { [file] = 120 }, bin);
        var first = kit.Engine.AddChannel("", "https://radio.example.com/alice.ts", true, RecorderChoice.Auto);
        var second = kit.Engine.AddChannel("", "https://radio.example.com/bob.ts", true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(first with { Url = "https://other.example.net/alice.ts", RemoveShortOverride = false });
        kit.Engine.UpdateChannel(second with { Url = "https://other.example.net/bob.ts" });
        var engine = await Reopen(kit);
        var path = kit.Paths.ToAbsolute($"Recordings/radio.example.com/{file}");
        Make(kit, $"Recordings/radio.example.com/{file}");
        File.WriteAllBytes(path, new byte[100 * 1024]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        Assert.Equal(1, await engine.FindRecordingsAsync());
        var added = Assert.Single(engine.Recordings);
        Assert.Equal(first.Id, added.ChannelId);
        Assert.True(added.DjUnknown);

        var found = await engine.FindShortRecordingsAsync();
        await engine.RemoveShortRecordingsAsync([added.Id]);

        Assert.Empty(found);
        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task A_stream_with_its_own_limit_or_switched_off_is_looked_at_by_its_own_rules()
    {
        await using var kit = KitWith(new() { ["a.mkv"] = 400, ["b.mkv"] = 400, ["c.mkv"] = 400 });
        var own = kit.Engine.AddChannel("Own", "https://stream.vrcdn.live/live/own.live.ts", true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(own with { ShortMinutesOverride = 10 });             // 400 s < 10 min: goes
        var off = kit.Engine.AddChannel("Off", "https://stream.vrcdn.live/live/off.live.ts", true, RecorderChoice.Auto);
        kit.Engine.UpdateChannel(off with { RemoveShortOverride = false });           // switched off: stays
        var plain = kit.Engine.AddChannel("Plain", "https://stream.vrcdn.live/live/plain.live.ts", true, RecorderChoice.Auto);   // global 5 min: 400 s stays
        var engine = await Reopen(kit,
            Entry(own.Id, "Own", "Recordings/Own/a.mkv"),
            Entry(off.Id, "Off", "Recordings/Off/b.mkv"),
            Entry(plain.Id, "Plain", "Recordings/Plain/c.mkv"));
        Make(kit, "Recordings/Own/a.mkv"); Make(kit, "Recordings/Off/b.mkv"); Make(kit, "Recordings/Plain/c.mkv");

        var found = await engine.FindShortRecordingsAsync();

        Assert.Equal(["a.mkv"], found.Select(f => f.FileName));
    }

    [Fact]
    public async Task Removing_moves_the_files_to_the_Recycle_Bin_and_takes_the_entries_out_of_the_list()
    {
        var id = Guid.NewGuid();
        var bin = new FakeRecycleBin();
        await using var kit = KitWith(new() { ["s1.mkv"] = 60, ["s2.mkv"] = 90 }, bin);
        var a = Entry(id, "DJ", "Recordings/DJ/s1.mkv");
        var b = Entry(id, "DJ", "Recordings/DJ/s2.mkv");
        var engine = await Reopen(kit, a, b);
        Make(kit, "Recordings/DJ/s1.mkv"); Make(kit, "Recordings/DJ/s2.mkv");
        var other = Make(kit, "Recordings/DJ/not-ours.mkv");   // in the folder, but not in the list
        var changes = 0;
        engine.RecordingsChanged += () => Interlocked.Increment(ref changes);

        var result = await engine.RemoveShortRecordingsAsync([a.Id, b.Id]);

        Assert.Equal(new CleanupResult(2, 0), result);
        Assert.Equal(2, bin.Calls.Count);
        Assert.Empty(engine.Recordings);
        Assert.True(File.Exists(other));
        Assert.True(changes > 0);
        Assert.DoesNotContain("s1.mkv", kit.Read("history.json"));
        Assert.Contains(engine.Activity, x => x.Message.Contains("s1.mkv") && x.Message.Contains("Recycle Bin"));
    }

    [Fact]
    public async Task With_the_bin_off_the_files_are_deleted_and_the_bin_is_not_asked()
    {
        var id = Guid.NewGuid();
        var bin = new FakeRecycleBin();
        await using var kit = KitWith(new() { ["s1.mkv"] = 60 }, bin);
        var a = Entry(id, "DJ", "Recordings/DJ/s1.mkv");
        var engine = await Reopen(kit, a);
        var file = Make(kit, "Recordings/DJ/s1.mkv");
        engine.UpdateSettings(s => s with { ShortRecordingsToRecycleBin = false });

        var result = await engine.RemoveShortRecordingsAsync([a.Id]);

        Assert.Equal(new CleanupResult(1, 0), result);
        Assert.False(File.Exists(file));
        Assert.Empty(bin.Calls);
        Assert.Empty(engine.Recordings);
        Assert.Contains(engine.Activity, x => x.Message.Contains("deleted"));
    }

    [Fact]
    public async Task When_the_bin_refuses_the_file_and_the_entry_stay()
    {
        var id = Guid.NewGuid();
        var bin = new FakeRecycleBin { Moves = false };
        await using var kit = KitWith(new() { ["s1.mkv"] = 60 }, bin);
        var a = Entry(id, "DJ", "Recordings/DJ/s1.mkv");
        var engine = await Reopen(kit, a);
        var file = Make(kit, "Recordings/DJ/s1.mkv");

        var result = await engine.RemoveShortRecordingsAsync([a.Id]);

        Assert.Equal(new CleanupResult(0, 1), result);
        Assert.True(File.Exists(file));
        Assert.Single(engine.Recordings);
        Assert.Contains(engine.Activity, x => x.Level == ActivityLevel.Warning && x.Message.Contains("could not be moved"));
    }

    [Fact]
    public async Task A_bin_that_throws_does_not_crash_and_keeps_everything()
    {
        var id = Guid.NewGuid();
        var bin = new FakeRecycleBin { Throws = true };
        await using var kit = KitWith(new() { ["s1.mkv"] = 60 }, bin);
        var a = Entry(id, "DJ", "Recordings/DJ/s1.mkv");
        var engine = await Reopen(kit, a);
        var file = Make(kit, "Recordings/DJ/s1.mkv");

        await engine.RemoveShortRecordingsAsync([a.Id]);   // the engine must not let the exception out

        Assert.True(File.Exists(file));
        Assert.Single(engine.Recordings);
    }

    [Fact]
    public async Task Removing_looks_again_and_skips_what_changed_or_is_not_in_the_list()
    {
        var id = Guid.NewGuid();
        await using var kit = KitWith(new() { ["grew.mkv"] = 3600, ["busy.mkv"] = 30, ["short.mkv"] = 30 });
        var grew = Entry(id, "DJ", "Recordings/DJ/grew.mkv");
        var busy = Entry(id, "DJ", "Recordings/DJ/busy.mkv", RecordingStatus.Interrupted);
        var good = Entry(id, "DJ", "Recordings/DJ/short.mkv");
        var engine = await Reopen(kit, grew, busy, good);
        Make(kit, "Recordings/DJ/grew.mkv"); Make(kit, "Recordings/DJ/busy.mkv"); Make(kit, "Recordings/DJ/short.mkv");

        var result = await engine.RemoveShortRecordingsAsync([grew.Id, busy.Id, good.Id, Guid.NewGuid()]);

        Assert.Equal(new CleanupResult(1, 3), result);
        Assert.Equal(2, engine.Recordings.Count);
        Assert.True(File.Exists(kit.Paths.ToAbsolute("Recordings/DJ/grew.mkv")));
        Assert.True(File.Exists(kit.Paths.ToAbsolute("Recordings/DJ/busy.mkv")));
    }

    // ---- automatic: when a recording is finished ----

    private sealed class Rig : IAsyncDisposable
    {
        public FakeRecycleBin Bin { get; } = new();
        public EngineKit Kit { get; }
        public RecorderEngine Engine => Kit.Engine;
        public int LengthAsked;

        public Rig(double? seconds, bool enabled = true, Func<AppSettings, AppSettings>? more = null)
        {
            Kit = new EngineKit(recycleBin: Bin);
            Kit.MediaDuration = (_, _) =>
            {
                Interlocked.Increment(ref LengthAsked);
                return Task.FromResult<TimeSpan?>(seconds is { } s ? TimeSpan.FromSeconds(s) : null);
            };
            Kit.Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Kit.Create();
            Engine.UpdateSettings(s => (more ?? (x => x))(s with { MinFreeDiskGb = 0, RemoveShortRecordings = enabled }));
        }

        public async Task<(Channel Channel, string File)> RecordAndEnd(Func<Channel, Channel>? channel = null)
        {
            Kit.Live = true;
            var ch = Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
            if (channel != null) Engine.UpdateChannel(channel(ch));
            await Engine.StartAsync();
            await Wait(() => Kit.Backend.Sessions.Length == 1, 10);
            var session = Kit.Backend.Sessions[0];
            var bytes = MkvFixtures.Finished();
            File.WriteAllBytes(session.Request.FilePath, bytes);
            session.Feed(bytes.Length, TimeSpan.FromSeconds(8));
            await Wait(() => Engine.GetStatus(ch.Id).State == ChannelState.Recording);
            Kit.Live = false;
            session.End(SessionEnd.StreamEnded);
            return (ch, session.Request.FilePath);
        }

        public ValueTask DisposeAsync() => Kit.DisposeAsync();
    }

    [Fact]
    public async Task A_short_recording_is_removed_when_it_is_finished()
    {
        await using var rig = new Rig(seconds: 90);

        var (_, file) = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings.Count == 0);

        Assert.Equal([file], rig.Bin.Calls.ToArray());
        Assert.False(File.Exists(file));
        Assert.Contains(rig.Engine.Activity, a => a.Message.Contains("shorter than 5 min") && a.Message.Contains("Recycle Bin"));
    }

    [Fact]
    public async Task A_long_recording_is_kept()
    {
        await using var rig = new Rig(seconds: 3600);

        var (_, file) = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);
        await Wait(() => rig.LengthAsked == 1);
        await Task.Delay(500);

        Assert.Empty(rig.Bin.Calls);
        Assert.True(File.Exists(file));
        Assert.Single(rig.Engine.Recordings);
    }

    [Fact]
    public async Task Nothing_is_looked_at_when_the_setting_is_off()
    {
        await using var rig = new Rig(seconds: 90, enabled: false);

        var (_, file) = await rig.RecordAndEnd();
        await Wait(() => rig.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);
        await Task.Delay(1000);

        Assert.Equal(0, rig.LengthAsked);
        Assert.Empty(rig.Bin.Calls);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task The_override_of_the_stream_switches_it_off_or_changes_the_limit()
    {
        await using (var off = new Rig(seconds: 90))
        {
            var (_, file) = await off.RecordAndEnd(c => c with { RemoveShortOverride = false });
            await Wait(() => off.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);
            await Task.Delay(1000);
            Assert.True(File.Exists(file));
            Assert.Empty(off.Bin.Calls);
        }

        await using var limit = new Rig(seconds: 90);   // 90 s is below the global 5 minutes, but the own limit of 1 minute keeps it
        var (_, kept) = await limit.RecordAndEnd(c => c with { ShortMinutesOverride = 1 });
        await Wait(() => limit.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);
        await Wait(() => limit.LengthAsked == 1);
        await Task.Delay(500);
        Assert.True(File.Exists(kept));
        Assert.Empty(limit.Bin.Calls);
    }

    [Fact]
    public async Task A_stream_that_is_on_by_itself_works_when_the_global_switch_is_off()
    {
        await using var rig = new Rig(seconds: 90, enabled: false);

        var (_, file) = await rig.RecordAndEnd(c => c with { RemoveShortOverride = true });
        await Wait(() => rig.Engine.Recordings.Count == 0);

        Assert.Equal([file], rig.Bin.Calls.ToArray());
    }

    [Fact]
    public async Task A_refusing_bin_keeps_the_recording_after_it_ends()
    {
        await using var rig = new Rig(seconds: 90);
        rig.Bin.Moves = false;

        var (_, file) = await rig.RecordAndEnd();
        await Wait(() => rig.Bin.Calls.Count == 1);
        await Task.Delay(300);

        Assert.True(File.Exists(file));
        var entry = Assert.Single(rig.Engine.Recordings);
        Assert.Equal(RecordingStatus.Completed, entry.Status);
    }
}

