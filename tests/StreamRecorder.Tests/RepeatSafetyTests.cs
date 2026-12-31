using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;
using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Tests;

/// <summary>
/// What must never cost a recording or end the app: a fingerprint of only a part, a damaged repeats.json, lost keep marks, and who is the same DJ.
/// </summary>
public partial class RepeatEngineTests
{
    private const string SecondDjUrl = "https://stream.vrcdn.live/live/dj2.live.ts";

    // ---- a fingerprint that is not the whole recording ----

    /// <summary>
    /// first (300 s) and later (the same 300 s, then 900 s that exist nowhere else), made by the given step, checked with the real ffmpeg in a temp
    /// engine. The later one must be Failed and stay.
    /// </summary>
    private static async Task RealShortPrint(string laterName, string problem, Func<string, string, string, Task> makeLater,
        Func<string, IDisposable>? whileRead = null)
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var folder = Path.Combine(dir.Path, "Recordings");
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "first.mkv");
        var rest = Path.Combine(dir.Path, "rest.mkv");
        var later = Path.Combine(folder, laterName);
        await Ffmpeg("-f", "lavfi", "-i", "anoisesrc=r=48000:d=300:c=pink:seed=11", "-c:a", "aac", "-b:a", "96k", first);
        await Ffmpeg("-f", "lavfi", "-i", "anoisesrc=r=48000:d=900:c=pink:seed=22", "-c:a", "aac", "-b:a", "96k", rest);
        await makeLater(first, rest, later);
        paths.EnsureCreated();
        var a = Entry("first.mkv", 1) with { FilePath = first, DurationSeconds = 300 };
        var b = Entry(laterName, 2) with { FilePath = later, DurationSeconds = 1200 };   // what the recorder noted
        var history = new HistoryFile { Recordings = [StoredRecording.From(a, paths), StoredRecording.From(b, paths)] };
        File.WriteAllText(Path.Combine(paths.Data, "history.json"), JsonSerializer.Serialize(history, JsonStore<HistoryFile>.Options));
        var bin = new FakeRecycleBin();
        await using var engine = new RecorderEngine(paths, new EngineOptions
        {
            Locator = new ToolLocator(new AppPaths(AppContext.BaseDirectory), pathVariable: "", walkUp: true), RecycleBin = bin,
        });
        using (whileRead?.Invoke(later))
        {
            engine.CheckRepeatsNow();
            await Wait(() => !engine.IsRepeatWorkerRunning, 180);
        }

        var info = engine.Repeats.Single(r => r.RecordingId == b.Id);
        await engine.RemoveRepeatsAsync([.. await engine.FindRepeatsToRemoveAsync(), b.Id]);

        Assert.True(bin.Calls.IsEmpty,
            $"A 1200 s recording with 900 s that are nowhere else went to the bin as a {info.Percent:0} % repeat ({info.State}, {info.RepeatedSeconds:0} s repeated)");
        Assert.True(File.Exists(later));
        Assert.Equal(RepeatState.Failed, info.State);
        Assert.Matches(problem, info.Problem!);
    }

    private const string FirstFiveMinutes = @"^Only the first 0:0[45]:\d\d of 0:20:00 could be read\.$";

    [FfmpegFact]
    [Trait("Category", "Integration")]
    public Task A_ts_whose_sound_goes_on_in_a_second_track_is_not_removed() => RealShortPrint("later.ts", FirstFiveMinutes, async (first, rest, later) =>
    {
        // the sender restarts with another PID: two .ts pieces one after the other, as streamlink writes them
        await Ffmpeg("-i", first, "-c", "copy", "-f", "mpegts", "-streamid", "0:256", later + ".1");
        await Ffmpeg("-i", rest, "-c", "copy", "-f", "mpegts", "-streamid", "0:300", later + ".2");
        File.WriteAllBytes(later, [.. File.ReadAllBytes(later + ".1"), .. File.ReadAllBytes(later + ".2")]);
    });

    [FfmpegFact]
    [Trait("Category", "Integration")]
    public Task A_recording_with_a_jump_in_its_times_is_not_removed() => RealShortPrint("later.mkv", FirstFiveMinutes, async (first, rest, later) =>
    {
        var list = later + ".txt";
        File.WriteAllLines(list, [$"file '{first.Replace('\\', '/')}'", $"file '{rest.Replace('\\', '/')}'"]);
        await Ffmpeg("-f", "concat", "-safe", "0", "-i", list, "-c", "copy", "-bsf:a", "setts=ts='if(gt(PTS*TB,300),PTS+90000/TB,PTS)'", later);
    });

    [FfmpegFact]
    [Trait("Category", "Integration")]
    public Task A_read_error_in_the_middle_does_not_make_a_repeat() => RealShortPrint("later.mkv",
        @"^The recording could not be read to the end\.$",   // said by the read itself, so nothing is kept in the cache
        async (first, rest, later) =>
        {
            var list = later + ".txt";
            File.WriteAllLines(list, [$"file '{first.Replace('\\', '/')}'", $"file '{rest.Replace('\\', '/')}'"]);
            await Ffmpeg("-f", "concat", "-safe", "0", "-i", list, "-c", "copy", later);
        }, later =>
        {
            // a part of the file that cannot be read for a moment (bad sector, USB disk or NAS that drops out)
            var stream = new FileStream(later, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            stream.Lock((long)(stream.Length * 0.27), 65536);
            return stream;
        });

    [Fact]
    public async Task A_fingerprint_much_shorter_than_the_recording_never_removes_it()
    {
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = Part(1, 600);
        prints.Audio["b.mkv"] = Again(Part(1, 600));
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2) with { DurationSeconds = 3 * 3600 };   // three hours, of which ten minutes were fingerprinted
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        await CheckAll(kit.Engine);

        Assert.Empty(await kit.Engine.FindRepeatsToRemoveAsync());
        await kit.Engine.RemoveRepeatsAsync([a.Id, b.Id]);

        Assert.True(bin.Calls.IsEmpty, "3 hours were removed because of a fingerprint of 10 minutes");
        var info = Info(kit.Engine, b)!;
        Assert.Equal((RepeatState.Failed, "Only the first 0:09:59 of 3:00:00 could be read."), (info.State, info.Problem));
        Assert.Single(kit.Engine.Activity, x => x.Level == ActivityLevel.Warning && x.Message.Contains("b.mkv"));
    }

    [Theory]
    [InlineData(1000, 961, true)]    // the limit for 1000 s is 960 s
    [InlineData(1000, 959, false)]
    [InlineData(1000, 1200, true)]
    [InlineData(0, 5, true)]         // unknown length: not judged here (a removal asks for it)
    [InlineData(double.PositiveInfinity, 5000, false)]
    [InlineData(86394, 86394, true)]
    [InlineData(86396, 86396, false)]   // the 24 hour cap was reached
    [InlineData(0, 86396, false)]
    public void The_limit_of_a_whole_fingerprint(double noted, double printed, bool whole) =>
        Assert.Equal(whole, RecorderEngine.IsWholeRepeatPrint(Entry("a.mkv", 1) with { DurationSeconds = noted }, new Fingerprint(new uint[Items(printed)])));

    [Fact]
    public async Task A_recording_of_unknown_length_is_checked_but_never_removed()
    {
        var set = Part(1, 900);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2) with { DurationSeconds = 0 };
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, b)!.Percent > 95);
        Assert.Empty(await kit.Engine.FindRepeatsToRemoveAsync());
        Assert.Equal(new CleanupResult(0, 1), await kit.Engine.RemoveRepeatsAsync([b.Id]));
        Assert.Empty(bin.Calls);
    }

    [Fact]
    public async Task A_recording_that_is_not_whole_is_no_source_for_a_later_one()
    {
        var set = Part(1, 600);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        var a = Entry("a.mkv", 1) with { DurationSeconds = 3 * 3600 };
        var b = Entry("b.mkv", 2) with { DurationSeconds = 600 };
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        await CheckAll(kit.Engine);
        await CheckAll(kit.Engine);   // the second time the fingerprint comes from the cache

        Assert.Equal(RepeatState.Failed, Info(kit.Engine, a)!.State);
        var later = Info(kit.Engine, b)!;
        Assert.Equal((RepeatState.Checked, 0d, 0), (later.State, later.Percent, later.Origins.Count));
        Assert.Equal(new CleanupResult(0, 2), await kit.Engine.RemoveRepeatsAsync([a.Id, b.Id]));
        Assert.Empty(bin.Calls);
        Assert.Single(kit.Engine.Activity, x => x.Level == ActivityLevel.Warning && x.Message.Contains("a.mkv"));   // said once
    }

    [Fact]
    public async Task A_short_fingerprint_that_is_already_stored_is_refused_by_Clean_up_now()
    {
        var set = Part(1, 600);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        var a = Entry("a.mkv", 1) with { DurationSeconds = 600 };
        var b = Entry("b.mkv", 2) with { DurationSeconds = 600 };
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        await CheckAll(kit.Engine);
        Assert.Equal([b.Id], await kit.Engine.FindRepeatsToRemoveAsync());
        await kit.Engine.DisposeAsync();
        WriteHistory(kit, a, b with { DurationSeconds = 3 * 3600 });   // as an older version left it: a stored result of a short print
        var engine = kit.Create();
        Assert.Equal(RepeatState.Checked, Info(engine, b)!.State);
        var reads = prints.Calls.Count;

        Assert.Equal(new CleanupResult(0, 1), await engine.RemoveRepeatsAsync([b.Id]));

        Assert.Empty(bin.Calls);
        Assert.Equal(RepeatState.Failed, Info(engine, b)!.State);
        Assert.Equal(reads, prints.Calls.Count);
    }

    [Fact]
    public async Task A_cut_recording_is_compared_with_its_new_length()
    {
        var set = Part(1, 600);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = Join(set, Part(2, 900));
        var cutter = new FakeCutter { Answer = _ => new SilenceCutResult(SilenceCutKind.Cut, null, 900, 600, 100_000, 1) };
        var a = Entry("a.mkv", 1) with { DurationSeconds = 1500 };
        await using var kit = await KitWith(prints, [a], cutter: cutter);
        await kit.Engine.CutSilenceAsync(a.Id);
        prints.Audio["a.mkv"] = set;   // the new file

        await CheckAll(kit.Engine);

        Assert.Equal(RepeatState.Checked, Info(kit.Engine, a)!.State);
    }

    [Fact]
    public async Task A_cut_that_stays_done_when_the_app_closes_keeps_its_new_length()
    {
        var probe = new RepairProbe { Gate = new TaskCompletionSource() };   // the conversion after the cut does not end
        var cutter = new FakeCutter { Answer = _ => new SilenceCutResult(SilenceCutKind.Cut, null, 400, 600, 100_000, 1) };
        await using var kit = new EngineKit(postProcess: probe.Run, silenceCutter: cutter);
        kit.Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0, CutSilence = true, Format = OutputFormat.Mp4 });
        kit.Live = true;
        var channel = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await kit.Engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        var session = kit.Backend.Sessions[0];
        var bytes = MkvFixtures.Finished();
        File.WriteAllBytes(session.Request.FilePath, bytes);
        session.Feed(bytes.Length, TimeSpan.FromSeconds(1000));
        await Wait(() => kit.Engine.GetStatus(channel.Id).State == ChannelState.Recording);
        kit.Live = false;
        session.End(SessionEnd.StreamEnded);
        await Wait(() => probe.Jobs.Count == 1);

        await kit.Engine.DisposeAsync();

        Assert.Equal(600, Assert.Single(kit.Create().Recordings).DurationSeconds);
    }

    // ---- sound that the times do not show ----

    private static Task MakeSound(string file, int seconds, int seed) =>
        Ffmpeg("-f", "lavfi", "-i", $"anoisesrc=r=48000:d={seconds}:c=pink:seed={seed}", "-c:a", "aac", "-b:a", "96k", file);

    private static RecorderEngine RealEngine(AppPaths paths, IRecycleBin bin) => new(paths, new EngineOptions
    {
        Locator = new ToolLocator(new AppPaths(AppContext.BaseDirectory), pathVariable: "", walkUp: true), RecycleBin = bin,
    });

    /// <summary>
    /// The sender of an FLV/RTMP stream connects again and its times start at 0. The recorder's own ffmpeg arguments write 600 s that were played
    /// before and then 560 s that exist nowhere else. All of it is in the file, but the noted length and the fingerprint both end at 600 s or less.
    /// </summary>
    [FfmpegFact]
    [Trait("Category", "Integration")]
    public async Task A_recording_whose_times_started_again_is_not_removed()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var folder = Path.Combine(dir.Path, "Recordings");
        Directory.CreateDirectory(folder);
        paths.EnsureCreated();
        var first = Path.Combine(folder, "first.mkv");
        var rest = Path.Combine(dir.Path, "rest.mkv");
        var later = Path.Combine(folder, "later.mkv");
        await MakeSound(first, 600, 11);
        await MakeSound(rest, 560, 22);
        await Ffmpeg("-i", first, "-c", "copy", "-f", "flv", first + ".flv");
        await Ffmpeg("-i", rest, "-c", "copy", "-f", "flv", rest + ".flv");
        var stream = Path.Combine(dir.Path, "live.flv");
        File.WriteAllBytes(stream, [.. File.ReadAllBytes(first + ".flv"), .. File.ReadAllBytes(rest + ".flv").Skip(13)]);   // without its FLV header
        File.Delete(first + ".flv");

        // the recorder's arguments; only the network options and the link are replaced
        var args = FfmpegArgs.Record("rtmp://host/live/x", later, OutputFormat.Mkv);
        args.RemoveRange(args.IndexOf("-rw_timeout"), 2);
        args[args.IndexOf("-i") + 1] = stream;
        var start = new ProcessStartInfo(TestTools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var parser = new FfmpegProgressParser();
        TimeSpan? noted = null;
        using (var process = Process.Start(start)!)
        {
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            while (await process.StandardOutput.ReadLineAsync() is { } line)
                if (parser.Feed(line) is { } progress) noted = progress.Duration;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        var a = Entry("first.mkv", 1) with { FilePath = first, DurationSeconds = 600 };
        var b = Entry("later.mkv", 2) with { FilePath = later, DurationSeconds = noted!.Value.TotalSeconds };   // as FfmpegRecorder notes it
        File.WriteAllText(Path.Combine(paths.Data, "history.json"), JsonSerializer.Serialize(
            new HistoryFile { Recordings = [StoredRecording.From(a, paths), StoredRecording.From(b, paths)] }, JsonStore<HistoryFile>.Options));
        var bin = new FakeRecycleBin();
        await using var engine = RealEngine(paths, bin);
        engine.CheckRepeatsNow();
        await Wait(() => !engine.IsRepeatWorkerRunning, 180);
        var info = engine.Repeats.Single(r => r.RecordingId == b.Id);
        await engine.RemoveRepeatsAsync([.. await engine.FindRepeatsToRemoveAsync(), b.Id]);

        Assert.True(bin.Calls.IsEmpty, $"1160 s of sound, 560 s of it nowhere else, went to the bin: {info.State} {info.Percent:0} %, noted length {b.DurationSeconds:0} s");
        Assert.Equal(RepeatState.Failed, info.State);
        Assert.Matches(@"^Only the first 0:(09|10):\d\d of 0:19:\d\d could be read\.$", info.Problem!);
    }

    /// <summary>
    /// A .ts that "Find recordings" adds: the sender came back with another PID and with times from 0, so its length is read as 600 s too. With a
    /// picture before, the new sound takes the picture's place, and joining the parts of the file misses it.
    /// </summary>
    [FfmpegTheory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_found_ts_with_a_second_track_from_zero_is_not_removed(bool picture)
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        var folder = Path.Combine(dir.Path, "Recordings", "Mix");
        Directory.CreateDirectory(folder);
        paths.EnsureCreated();
        var first = Path.Combine(folder, "Mix - 2026-12-01 20-00-00.mkv");
        var rest = Path.Combine(dir.Path, "rest.mkv");
        var later = Path.Combine(folder, "Mix - 2026-12-02 20-00-00.ts");
        await MakeSound(first, 600, 11);
        await MakeSound(rest, 560, 22);
        if (picture)
            await Ffmpeg("-i", first, "-f", "lavfi", "-i", "testsrc2=s=320x240:r=10:d=600", "-map", "1:v", "-map", "0:a", "-c:v", "mpeg2video", "-b:v", "300k",
                "-c:a", "copy", "-f", "mpegts", "-streamid", "0:256", "-streamid", "1:257", Path.Combine(dir.Path, "1.ts"));
        else
            await Ffmpeg("-i", first, "-c", "copy", "-f", "mpegts", "-streamid", "0:256", Path.Combine(dir.Path, "1.ts"));
        await Ffmpeg("-i", rest, "-c", "copy", "-f", "mpegts", "-streamid", "0:300", Path.Combine(dir.Path, "2.ts"));
        File.WriteAllBytes(later, [.. File.ReadAllBytes(Path.Combine(dir.Path, "1.ts")), .. File.ReadAllBytes(Path.Combine(dir.Path, "2.ts"))]);
        foreach (var file in new[] { first, later }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-5));
        var bin = new FakeRecycleBin();
        await using var engine = RealEngine(paths, bin);
        Assert.Equal(2, await engine.FindRecordingsAsync());
        engine.CheckRepeatsNow();
        await Wait(() => !engine.IsRepeatWorkerRunning, 180);
        var entry = engine.Recordings.Single(e => e.FilePath == later);
        var info = engine.Repeats.Single(r => r.RecordingId == entry.Id);
        await engine.RemoveRepeatsAsync([.. await engine.FindRepeatsToRemoveAsync(), entry.Id]);

        Assert.True(bin.Calls.IsEmpty, $"1160 s of sound, 560 s of it nowhere else, went to the bin: {info.State} {info.Percent:0} %, noted length {entry.DurationSeconds:0} s");
        Assert.Equal(RepeatState.Failed, info.State);
    }

    [Theory]
    [InlineData(1000d, true)]
    [InlineData(1155d, true)]     // the limit for a fingerprint of 1000 s is 1160 s
    [InlineData(1165d, false)]
    [InlineData(500d, true)]      // gaps in the times are filled with silence: more fingerprint than sound is fine
    [InlineData(null, true)]      // not counted: not judged here (a removal asks for it)
    public void The_limit_of_the_counted_sound(double? sound, bool whole) => Assert.Equal(whole,
        RecorderEngine.IsWholeRepeatPrint(Entry("a.mkv", 1) with { DurationSeconds = 1000 }, new Fingerprint(new uint[Items(1000)]) { SoundSeconds = sound }));

    [Fact]
    public async Task A_recording_whose_sound_was_not_counted_is_never_removed()
    {
        var (prints, a, b) = (new FakePrints(), Entry("a.mkv", 1), Entry("b.mkv", 2));
        var set = Part(1, 900);
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        prints.Sound["b.mkv"] = null;
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, b)!.Percent > 95);
        Assert.Empty(await kit.Engine.FindRepeatsToRemoveAsync());
        Assert.Equal(new CleanupResult(0, 1), await kit.Engine.RemoveRepeatsAsync([b.Id]));
        Assert.Empty(bin.Calls);
    }

    /// <summary>Sound that shows up only in the middle of a .ts can be missed by both counts, and the length of a found file says nothing.</summary>
    [Theory]
    [InlineData("b.ts", "Found in the recordings folder", false)]
    [InlineData("b.ts", "Found in the recordings folder. Silence cut out", false)]
    [InlineData("b.ts", "Stream ended", true)]                        // noted by the clock while it was recorded
    [InlineData("b.mkv", "Found in the recordings folder", true)]
    public async Task A_found_ts_is_never_removed(string file, string note, bool removed)
    {
        var prints = SameAudio("a.mkv", file);
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [Entry("a.mkv", 1), Entry(file, 2) with { Note = note }], bin);
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.Equal(removed ? 1 : 0, bin.Calls.Count);
    }

    /// <summary>A repair writes its own note: the protection must not hang on the text.</summary>
    [Theory]
    [InlineData("b.ts", "Repaired", false)]
    [InlineData("b.ts", "The seek index could not be rebuilt: x", false)]
    [InlineData("b.ts", null, false)]
    [InlineData("b.mkv", "Repaired", true)]
    public async Task A_found_ts_stays_protected_when_its_note_changes(string file, string? note, bool removed)
    {
        var prints = SameAudio("a.mkv", file);
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [Entry("a.mkv", 1), Entry(file, 2) with { Found = true, Note = note }], bin);
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.Equal(removed ? 1 : 0, bin.Calls.Count);
    }

    /// <summary>The counted sound may be 15 % + 10 s longer than the fingerprint. That part is new for all we know.</summary>
    [Theory]
    [InlineData(1040d, false)]   // 900 of 1030 s: 87 % at most was played before
    [InlineData(905d, true)]     // a few seconds more are normal
    public async Task Sound_that_is_not_in_the_fingerprint_counts_as_new(double sound, bool removed)
    {
        var prints = SameAudio("a.mkv", "b.mkv");      // 900 s, all of it played before
        prints.Sound["b.mkv"] = sound;
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [Entry("a.mkv", 1), Entry("b.mkv", 2)], bin);
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.Equal(removed ? 1 : 0, bin.Calls.Count);
    }

    // ---- the noted length of a recording ----

    [Fact]
    public async Task The_wait_at_the_end_of_a_stalled_recording_is_not_noted_as_its_length()
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { MinFreeDiskGb = 0 });
        kit.Live = true;
        var channel = kit.Engine.AddChannel("DJ", DjUrl, true, RecorderChoice.Auto);
        await kit.Engine.StartAsync();
        await Wait(() => kit.Backend.Sessions.Length == 1);
        var session = kit.Backend.Sessions[0];
        var bytes = MkvFixtures.Finished();
        File.WriteAllBytes(session.Request.FilePath, bytes);
        session.DataDuration = TimeSpan.FromSeconds(600);
        session.Feed(bytes.Length, TimeSpan.FromSeconds(645));
        await Wait(() => kit.Engine.GetStatus(channel.Id).State == ChannelState.Recording);
        kit.Live = false;
        session.End(SessionEnd.Stalled);

        await Wait(() => kit.Engine.Recordings is [{ Status: RecordingStatus.Completed }]);

        Assert.Equal(600, kit.Engine.Recordings.Single().DurationSeconds);
    }

    [Fact]
    public async Task A_repair_after_a_crash_takes_the_length_from_the_file()
    {
        await using var kit = new EngineKit(postProcess: new RepairProbe().Run);
        kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(600));
        await kit.Engine.DisposeAsync();
        // as after a crash: the length is from the start of the try to the last write, with the time to connect in it
        var crashed = Entry("a.mkv", 1, status: RecordingStatus.Recording) with { DurationSeconds = 0 };
        WriteHistory(kit, crashed);
        File.SetLastWriteTimeUtc(Make(kit, "a.mkv", MkvFixtures.Finished()), crashed.StartedUtc.AddSeconds(645));
        var engine = kit.Create();
        await engine.StartAsync();
        Assert.Equal(645, engine.Recordings.Single().DurationSeconds, 1);

        await engine.RepairRecordingAsync(crashed.Id);

        Assert.Equal((RecordingStatus.Completed, 600d), (engine.Recordings.Single().Status, engine.Recordings.Single().DurationSeconds));
    }

    // ---- repeats.json ----

    [Theory]
    [InlineData("\"WithinSeconds\": 1e999")]
    [InlineData("\"LoopSeconds\": -1")]
    [InlineData("\"All\": { \"Percent\": 101 }")]
    [InlineData("\"All\": { \"Percent\": -1 }")]
    [InlineData("\"SameRecording\": { \"Seconds\": 1e999 }")]
    [InlineData("\"All\": { \"Spans\": [ { \"Start\": 0.5, \"End\": 0.4 } ] }")]
    [InlineData("\"All\": { \"Spans\": [ { \"Start\": 0, \"End\": 1.5 } ] }")]
    [InlineData("\"All\": { \"Origins\": [ { \"Seconds\": -1e999 } ] }")]
    public async Task A_stored_result_with_a_number_out_of_range_is_not_checked_and_keeps_its_mark(string number)
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        await kit.Engine.DisposeAsync();
        var rest = number.StartsWith("\"All\"") ? "\"SameRecording\": {}" : number.StartsWith("\"Same") ? "\"All\": {}" : "\"All\": {}, \"SameRecording\": {}";
        File.WriteAllText(Path.Combine(kit.Paths.Data, "repeats.json"),
            $$"""{ "Recordings": [ { "Id": "{{b.Id}}", "State": "Checked", "Keep": true, {{number}}, {{rest}} } ] }""");

        var engine = kit.Create();

        var info = Info(engine, b)!;
        Assert.Equal((RepeatState.NotChecked, true), (info.State, info.Keep));
        Assert.Null(await Record.ExceptionAsync(() => engine.StopAsync(TimeSpan.FromSeconds(5))));
        Assert.Contains(b.Id.ToString(), kit.Read("repeats.json"));
    }

    [Fact]
    public async Task A_number_without_end_in_repeats_json_does_not_break_saving()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        await kit.Engine.DisposeAsync();
        var file = Path.Combine(kit.Paths.Data, "repeats.json");
        File.WriteAllText(file, $$"""{ "Recordings": [ { "Id": "{{a.Id}}", "State": "Checked", "WithinSeconds": 1e999, "All": { "Percent": 1 }, "SameRecording": { "Percent": 1 } } ] }""");
        var engine = kit.Create();

        engine.SetRepeatKeep(b.Id, true);   // in the app the timer writes 0.5 s later, and what it throws ends the process
        var error = await Record.ExceptionAsync(() => engine.StopAsync(TimeSpan.FromSeconds(5)));

        Assert.True(error == null, $"Saving repeats.json threw {error?.GetType().Name}: {error?.Message}");
    }

    [Fact]
    public async Task A_number_that_is_too_big_in_a_failed_result_does_not_break_the_next_save()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "repeats.json"),
            $$"""{ "Recordings": [ { "Id": "{{b.Id}}", "State": "Failed", "Problem": "x", "WithinSeconds": 1e999 } ] }""");
        var engine = kit.Create();
        engine.SetRepeatKeep(b.Id, true);

        var error = await Record.ExceptionAsync(async () => await engine.StopAsync(TimeSpan.FromSeconds(5)));

        File.Delete(Path.Combine(kit.Paths.Data, "repeats.json"));
        Assert.Null(error);
    }

    [Fact]
    public async Task A_save_on_the_timer_that_cannot_be_written_is_only_logged()
    {
        using var dir = new TempDir();
        var log = new ConcurrentQueue<string>();
        using var store = new JsonStore<RepeatsFile>(dir.Combine("repeats.json"), () => new RepeatsFile(), log.Enqueue, TimeSpan.FromMilliseconds(20));

        store.SaveDebounced(new RepeatsFile { Recordings = [new StoredRepeat { WithinSeconds = double.PositiveInfinity }] });

        await Wait(() => !log.IsEmpty);   // an exception on the timer thread would end the test process
        Assert.StartsWith("Could not save repeats.json: ", log.First());
    }

    private const string KeepMarksLost = "The repeat results could not be read. Keep marks are lost.";

    [Fact]
    public async Task Lost_keep_marks_are_said()
    {
        var set = Part(1, 900);
        var prints = new FakePrints();
        prints.Audio["a.mkv"] = set;
        prints.Audio["b.mkv"] = Again(set);
        var a = Entry("a.mkv", 1);
        var b = Entry("b.mkv", 2);
        await using var kit = await KitWith(prints, [a, b]);
        Assert.DoesNotContain(kit.Engine.Activity, x => x.Message.Contains("Keep marks"));   // no file yet: nothing is lost
        kit.Engine.SetRepeatKeep(b.Id, true);
        await kit.Engine.DisposeAsync();
        var file = Path.Combine(kit.Paths.Data, "repeats.json");
        File.WriteAllText(file, File.ReadAllText(file)[..^5]);   // cut off at the end

        var engine = kit.Create();

        var said = Assert.Single(engine.Activity, x => x.Level == ActivityLevel.Warning);
        Assert.Equal($"{KeepMarksLost} A copy of the old file is in the data folder.", said.Message);
        Assert.Single(Directory.GetFiles(kit.Paths.Data, "repeats.corrupt-*.json"));
    }

    [Fact]
    public async Task A_held_repeats_file_is_not_called_lost()
    {
        var (prints, a, b) = Pair();
        await using var kit = await KitWith(prints, [a, b]);
        await kit.Engine.DisposeAsync();
        var file = Path.Combine(kit.Paths.Data, "repeats.json");
        RecorderEngine engine;
        using (new FileStream(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None))   // held by another program at start
            engine = kit.Create();

        // nothing is lost: the file is not written over, so no keep mark is gone
        Assert.Equal("Could not read repeats.json. Another program is using it. Changes are not saved until you restart the app."
            + " Keep marks are not known until then, so repeats are not removed.",
            Assert.Single(engine.Activity, x => x.Level == ActivityLevel.Warning).Message);
    }

    [Fact]
    public async Task A_kept_recording_is_not_cleaned_up_while_repeats_json_is_held()
    {
        var (prints, a, b) = Pair();
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b], bin);
        kit.Engine.UpdateSettings(s => s with { RepeatRemovePercent = 50 });
        kit.Engine.SetRepeatKeep(b.Id, true);
        await kit.Engine.DisposeAsync();
        RecorderEngine engine;
        using (new FileStream(Path.Combine(kit.Paths.Data, "repeats.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            engine = kit.Create();

        await CheckAll(engine);
        Assert.False(Info(engine, b)!.Keep);   // the mark is not loaded

        Assert.Empty(await engine.FindRepeatsToRemoveAsync());
        Assert.Equal(new CleanupResult(0, 1), await engine.RemoveRepeatsAsync([b.Id]));
        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(kit.Paths.ToAbsolute(b.FilePath)));
    }

    [Fact]
    public async Task Found_recordings_are_not_cleaned_up_while_history_json_is_held()
    {
        // the list cannot be read, and "Find recordings" puts the files back into it without their keep marks
        const string first = "Moonwave - 2026-12-01 20-00-00.mkv", second = "Moonwave - 2026-12-02 20-00-00.mkv";
        var prints = SameAudio(first, second);
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [], bin);
        await kit.Engine.DisposeAsync();
        foreach (var name in new[] { first, second })
            File.SetLastWriteTimeUtc(Make(kit, name), DateTime.UtcNow.AddHours(-1));   // a fresh file may still be written
        kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(150));
        RecorderEngine engine;
        using (new FileStream(Path.Combine(kit.Paths.Data, "history.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            engine = kit.Create();

        Assert.Equal(2, await engine.FindRecordingsAsync());
        await CheckAll(engine);
        var later = engine.Recordings.MaxBy(r => r.StartedUtc)!;
        Assert.True(Info(engine, later)!.Percent > 90);

        Assert.Empty(await engine.FindRepeatsToRemoveAsync());
        Assert.Equal(new CleanupResult(0, 1), await engine.RemoveRepeatsAsync([later.Id]));
        Assert.Empty(bin.Calls);
        Assert.True(File.Exists(later.FilePath));
    }

    // ---- who is the same DJ ----

    /// <summary>A kit whose streams were set up by the given step; then these recordings, made from the streams, are put into the list.</summary>
    private static async Task<(EngineKit Kit, RecordingEntry[] Entries)> KitWithStreams(FakePrints prints,
        Func<RecorderEngine, RecordingEntry[]> setUp, IRecycleBin? bin = null)
    {
        var kit = await KitWith(prints, [], bin);
        var entries = setUp(kit.Engine);
        await kit.Engine.DisposeAsync();
        WriteHistory(kit, entries);
        foreach (var entry in entries) Make(kit, Path.GetFileName(entry.FilePath));
        kit.Create();
        return (kit, entries);
    }

    private static Channel Stream(RecorderEngine engine, string name, string url = DjUrl) => engine.AddChannel(name, url, false, RecorderChoice.Auto);

    /// <summary>The same 900 seconds in every one of these files.</summary>
    private static FakePrints SameAudio(params string[] names)
    {
        var prints = new FakePrints();
        var set = Part(1, 900);
        for (var i = 0; i < names.Length; i++) prints.Audio[names[i]] = Again(set, 2 + i);
        return prints;
    }

    [Fact]
    public async Task A_stream_that_was_deleted_and_added_again_is_still_the_same_DJ()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var old = Stream(engine, "Mix");
            engine.RemoveChannel(old.Id);
            var again = Stream(engine, "Mix");
            return [Entry("a.mkv", 1, old.Id, "Mix"), Entry("b.mkv", 2, again.Id, "Mix")];
        });
        await using var _ = kit;

        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95);
    }

    [Fact]
    public async Task Two_streams_with_one_name_are_one_DJ()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        var (kit, entries) = await KitWithStreams(prints, engine =>
            [Entry("a.mkv", 1, Stream(engine, "Mix").Id, "Mix"), Entry("b.mkv", 2, Stream(engine, "MIX", SecondDjUrl).Id, "MIX")]);
        await using var _ = kit;

        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95);
    }

    /// <summary>Links that were added without a name get one from the link, and that name can be the same for two different people.</summary>
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=aaaaaaaaaaa", "https://www.youtube.com/watch?v=bbbbbbbbbbb")]
    [InlineData("https://radio.example.com/alice.ts", "https://radio.example.com/bob.ts")]
    [InlineData("rtmp://192.168.1.20/live/alice", "rtmp://192.168.1.20/live/bob")]
    public async Task Two_streams_without_a_typed_name_are_not_one_DJ(string one, string two)
    {
        foreach (var deleted in new[] { false, true })
        {
            var prints = SameAudio("a.mkv", "b.mkv", "c.mkv");
            var bin = new FakeRecycleBin();
            var (kit, entries) = await KitWithStreams(prints, engine =>
            {
                var first = Stream(engine, "", one);
                var second = Stream(engine, "", two);
                if (deleted)
                {
                    engine.RemoveChannel(first.Id);
                    engine.RemoveChannel(second.Id);
                }
                return [Entry("a.mkv", 1, first.Id, first.Name), Entry("b.mkv", 2, second.Id, second.Name), Entry("c.mkv", 3, second.Id, second.Name)];
            }, bin);
            await using var _ = kit;
            await CheckAll(kit.Engine);

            await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

            // only the second one of the same stream goes
            Assert.Equal([FullPath(kit, entries[2])], bin.Calls);
        }
    }

    /// <summary>The derived name of the old server must still name nobody when both links lead somewhere else.</summary>
    [Theory]
    [InlineData("https://radio.example.com/alice.ts", "https://radio.example.com/bob.ts", "https://other.example.net/alice.ts", "https://other.example.net/bob.ts")]
    [InlineData("rtmp://192.168.1.20/live/alice", "rtmp://192.168.1.20/live/bob", "rtmp://10.0.0.5/live/alice", "rtmp://10.0.0.5/live/bob")]
    public async Task Two_streams_without_a_typed_name_stay_apart_when_both_links_change(string one, string two, string movedOne, string movedTwo)
    {
        foreach (var removed in new[] { 0, 1, 2 })   // none, the first, the second stream
        {
            var prints = SameAudio("a.mkv", "b.mkv", "c.mkv");
            var bin = new FakeRecycleBin();
            // the engine is restarted after this step: the mark comes from channels.json
            var (kit, entries) = await KitWithStreams(prints, engine =>
            {
                var first = Stream(engine, "", one);
                var second = Stream(engine, "", two);
                engine.UpdateChannel(first with { Url = movedOne });
                engine.UpdateChannel(second with { Url = movedTwo });
                engine.UpdateChannel(second with { Url = movedTwo, AutoRecord = true });   // a later change keeps the mark
                if (removed > 0) engine.RemoveChannel(removed == 1 ? first.Id : second.Id);
                return [Entry("a.mkv", 1, first.Id, first.Name), Entry("b.mkv", 2, second.Id, second.Name), Entry("c.mkv", 3, second.Id, second.Name)];
            }, bin);
            await using var _ = kit;
            await CheckAll(kit.Engine);

            await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

            Assert.Equal([FullPath(kit, entries[2])], bin.Calls);
        }
    }

    [Fact]
    public async Task After_a_rename_the_tab_and_the_clean_up_agree()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        Channel second = null!;
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            second = Stream(engine, "Second", SecondDjUrl);
            return [Entry("a.mkv", 1, Stream(engine, "First").Id, "First"), Entry("b.mkv", 2, second.Id, "Second")];
        });
        await using var _ = kit;
        await CheckAll(kit.Engine);
        Assert.Equal(0, Info(kit.Engine, entries[1])!.Percent);

        kit.Engine.UpdateChannel(second with { Name = "First" });   // two groups are one now
        await Idle(kit.Engine);

        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95);
        Assert.Equal([entries[1].Id], await kit.Engine.FindRepeatsToRemoveAsync());

        kit.Engine.UpdateChannel(second with { Name = "Second" });   // and apart again
        await Idle(kit.Engine);

        Assert.Equal((RepeatState.Checked, 0d), (Info(kit.Engine, entries[1])!.State, Info(kit.Engine, entries[1])!.Percent));
        Assert.Empty(await kit.Engine.FindRepeatsToRemoveAsync());
    }

    [Fact]
    public async Task A_removed_stream_that_was_renamed_takes_its_old_name_back_in_the_tab()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        Channel second = null!;
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            second = Stream(engine, "First", SecondDjUrl);
            return [Entry("a.mkv", 1, Stream(engine, "First").Id, "First"), Entry("b.mkv", 2, second.Id, "Second")];
        });
        await using var _ = kit;
        await CheckAll(kit.Engine);
        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95);

        kit.Engine.RemoveChannel(second.Id);   // its recording is known by the recorded name again
        await Idle(kit.Engine);

        Assert.Equal((RepeatState.Checked, 0d), (Info(kit.Engine, entries[1])!.State, Info(kit.Engine, entries[1])!.Percent));
    }

    [Fact]
    public async Task A_rename_does_not_lose_the_check_of_a_recording_that_just_ended()
    {
        var old = Entry("old.mkv", 1, OtherDj, "Other");
        await using var rig = new Rig(check: true, old: old);
        var engine = rig.Engine;
        rig.Prints.Audio["old.mkv"] = Part(2, 200);
        rig.Prints.Hold("old.mkv");
        await engine.RepairRecordingAsync(old.Id);   // fails with the empty ffmpeg; the check of the other DJ now keeps the worker busy
        await Wait(() => rig.Prints.Count("old.mkv") == 1);
        var entry = await rig.RecordAndEnd();
        await Wait(() => Info(engine, entry) is { State: RepeatState.Waiting });

        engine.UpdateChannel(engine.Channels.Single() with { Name = "Renamed" });
        rig.Prints.Release("old.mkv");
        await Wait(() => rig.NewOnes.Count == 1);
        await Idle(engine);

        Assert.Equal(entry.Id, Assert.Single(rig.NewOnes).RecordingId);
        Assert.Equal(RepeatState.Checked, Info(engine, entry)!.State);
    }

    [Fact]
    public async Task A_renamed_stream_keeps_its_old_recordings()
    {
        var prints = SameAudio("a.mkv", "b.mkv", "c.mkv");
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var stream = Stream(engine, "Old name");
            var recorded = Entry("a.mkv", 1, stream.Id, "Old name");
            engine.UpdateChannel(stream with { Name = "New name" });
            // b: recorded under the new name by a stream that is gone. c: a gone stream with the old name, somebody else by now.
            return [recorded, Entry("b.mkv", 2, Guid.NewGuid(), " new name "), Entry("c.mkv", 3, Guid.NewGuid(), "Old name")];
        });
        await using var _ = kit;

        await CheckAll(kit.Engine);

        Assert.Equal(entries[0].Id, Assert.Single(Info(kit.Engine, entries[1])!.Origins).RecordingId);
        Assert.Equal(0, Info(kit.Engine, entries[2])!.Percent);
    }

    /// <summary>Other links whose derived name names nobody.</summary>
    [Theory]
    [InlineData("https://www.youtube.com/embed/live_stream?channel=UCaaaaaaaaaaaaaaaaaaaaaa", "https://www.youtube.com/embed/live_stream?channel=UCbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("https://www.youtube.com/embed/aaaaaaaaaaa", "https://www.youtube.com/embed/bbbbbbbbbbb")]
    [InlineData("https://www.twitch.tv/popout/alice/chat", "https://www.twitch.tv/popout/bob/chat")]
    [InlineData("https://www.youtube.com/results?search_query=alice", "https://www.youtube.com/results?search_query=bob")]
    public async Task Two_page_links_without_a_typed_name_are_not_one_DJ(string one, string two)
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        var bin = new FakeRecycleBin();
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var first = Stream(engine, "", one);
            var second = Stream(engine, "", two);
            return [Entry("a.mkv", 1, first.Id, first.Name), Entry("b.mkv", 2, second.Id, second.Name)];
        }, bin);
        await using var _ = kit;
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.True(bin.Calls.IsEmpty, $"A recording went to the bin because of another stream's recording (both are named \"{entries[0].ChannelName}\")");
    }

    [Theory]
    [InlineData("embed")]
    [InlineData("popout")]
    [InlineData("streams")]
    public async Task A_kind_of_page_of_a_stream_that_is_gone_names_nobody(string name)
    {
        var (a, b) = (Entry("a.mkv", 1, Guid.NewGuid(), name), Entry("b.mkv", 2, Guid.NewGuid(), name));
        await using var kit = await KitWith(SameAudio("a.mkv", "b.mkv"), [a, b]);

        await CheckAll(kit.Engine);

        Assert.Equal(0, Info(kit.Engine, b)!.Percent);
    }

    /// <summary>The query of a Twitch channel page is only tracking: such a link does name its DJ.</summary>
    [Fact]
    public async Task A_tracking_query_does_not_take_the_name_from_a_channel_page()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        const string link = "https://www.twitch.tv/alice?referrer=raid";
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var old = Stream(engine, "", link);
            engine.RemoveChannel(old.Id);
            var again = Stream(engine, "", link);
            return [Entry("a.mkv", 1, old.Id, old.Name), Entry("b.mkv", 2, again.Id, again.Name)];
        });
        await using var _ = kit;

        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95);
    }

    /// <summary>A link to a sub page of a channel does name its DJ.</summary>
    [Fact]
    public async Task A_sub_page_of_a_channel_does_not_take_its_name()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        const string link = "https://www.twitch.tv/alice/videos";
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var old = Stream(engine, "", link);
            engine.RemoveChannel(old.Id);
            var again = Stream(engine, "", link);
            return [Entry("a.mkv", 1, old.Id, old.Name), Entry("b.mkv", 2, again.Id, again.Name)];
        });
        await using var _ = kit;

        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95);
    }

    /// <summary>"Find recordings" must not give every file of the shared folder to the first stream with that name.</summary>
    [Fact]
    public async Task Found_files_of_two_streams_with_the_same_derived_name_are_not_one_DJ()
    {
        var prints = SameAudio("radio.example.com - 2026-12-01 20-00-00.mkv", "radio.example.com - 2026-12-02 20-00-00.mkv");
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [], bin);
        await kit.Engine.DisposeAsync();
        kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(900));
        kit.Create();
        Stream(kit.Engine, "", "https://radio.example.com/alice.ts");
        Stream(kit.Engine, "", "https://radio.example.com/bob.ts");
        var folder = Path.Combine(kit.Engine.RecordingsFolderPath, "radio.example.com");
        Directory.CreateDirectory(folder);
        foreach (var name in prints.Audio.Keys)
        {
            File.WriteAllBytes(Path.Combine(folder, name), new byte[100 * 1024]);
            File.SetLastWriteTimeUtc(Path.Combine(folder, name), DateTime.UtcNow.AddHours(-5));
        }
        Assert.Equal(2, await kit.Engine.FindRecordingsAsync());
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.True(bin.Calls.IsEmpty, "Which of the two streams the files belong to is not known, and one was removed because of the other");
    }

    /// <summary>A second stream with that derived name may have been deleted: its files must not count as the remaining one's.</summary>
    [Fact]
    public async Task A_found_file_with_a_derived_name_is_compared_with_nothing_even_with_one_stream_left()
    {
        const string found = "radio.example.com - 2026-12-01 20-00-00.mkv";
        var prints = SameAudio("a.mkv", found);
        var bin = new FakeRecycleBin();
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var stream = Stream(engine, "", "https://radio.example.com/alice.ts");
            return [Entry("a.mkv", 1, stream.Id, stream.Name)];
        }, bin);
        await using var _ = kit;
        await kit.Engine.DisposeAsync();
        kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(900));
        kit.Create();
        var folder = Path.Combine(kit.Engine.RecordingsFolderPath, "radio.example.com");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, found), new byte[100 * 1024]);
        File.SetLastWriteTimeUtc(Path.Combine(folder, found), DateTime.UtcNow.AddHours(-5));
        Assert.Equal(1, await kit.Engine.FindRecordingsAsync());
        var added = kit.Engine.Recordings.Single(e => e.Id != entries[0].Id);
        Assert.True(added.DjUnknown);
        await kit.Engine.DisposeAsync();
        kit.Create();   // the mark comes from history.json now
        Assert.True(kit.Engine.Recordings.Single(e => e.Id == added.Id).DjUnknown);
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.Equal(0, Info(kit.Engine, added)!.Percent);
        Assert.Empty(Info(kit.Engine, entries[0])!.Origins);
        Assert.Empty(bin.Calls);
    }

    /// <summary>The removed stream's file is listed under the remaining one's name. A rename must not make the two one DJ.</summary>
    [Fact]
    public async Task A_found_file_of_a_removed_stream_stays_nobodys_when_the_other_one_is_renamed()
    {
        const string found = "nas - 2026-12-05 20-00-00.mkv";
        var prints = SameAudio("a.mkv", "b.mkv", found);
        var bin = new FakeRecycleBin();
        Channel alice = null!;
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            alice = Stream(engine, "", "rtsp://nas/live/alice");
            var bob = Stream(engine, "", "rtsp://nas/live/bob");
            // Alice has an earlier recording with the same audio: the found file must not join it after the rename
            RecordingEntry[] recorded = [Entry("a.mkv", 1, alice.Id, alice.Name), Entry("b.mkv", 2, bob.Id, bob.Name)];
            engine.RemoveChannel(bob.Id);
            return recorded;
        }, bin);
        await using var _ = kit;
        await kit.Engine.DisposeAsync();
        kit.MediaDuration = (_, _) => Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(900));
        kit.Create();
        var folder = Path.Combine(kit.Engine.RecordingsFolderPath, "nas");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, found), new byte[100 * 1024]);
        File.SetLastWriteTimeUtc(Path.Combine(folder, found), DateTime.UtcNow.AddHours(-5));
        Assert.Equal(1, await kit.Engine.FindRecordingsAsync());
        var added = kit.Engine.Recordings.Single(e => entries.All(x => x.Id != e.Id));

        kit.Engine.UpdateChannel(alice with { Name = "Alice" });
        await CheckAll(kit.Engine);
        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.Empty(bin.Calls);
        Assert.Equal(0, Info(kit.Engine, added)!.Percent);
    }

    /// <summary>A real repair that fails writes its own note over the found text.</summary>
    [Fact]
    public async Task A_found_ts_is_still_not_removed_after_a_failed_repair()
    {
        var bin = new FakeRecycleBin();
        var found = Entry("b.ts", 2) with { Found = true, Note = "Found in the recordings folder" };
        await using var kit = await KitWith(SameAudio("a.mkv", "b.ts"), [Entry("a.mkv", 1), found], bin);
        await kit.Engine.RepairRecordingAsync(found.Id);
        await Wait(() => kit.Engine.Recordings.Single(e => e.Id == found.Id).Note?.StartsWith("Repair failed") == true);
        await CheckAll(kit.Engine);

        await kit.Engine.RemoveRepeatsAsync(await kit.Engine.FindRepeatsToRemoveAsync());

        Assert.True(kit.Engine.Recordings.Single(e => e.Id == found.Id).Found);
        Assert.Empty(bin.Calls);
    }

    /// <summary>A typed name with a dot looks like a server once the stream is gone, unless a stream has that name again.</summary>
    [Theory]
    [InlineData("Mix")]        // control
    [InlineData("Mr.Smith")]
    public async Task A_typed_name_with_a_dot_is_still_the_same_DJ_after_delete_and_add(string name)
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            var old = Stream(engine, name);
            engine.RemoveChannel(old.Id);
            var again = Stream(engine, name, SecondDjUrl);
            return [Entry("a.mkv", 1, old.Id, name), Entry("b.mkv", 2, again.Id, name)];
        });
        await using var _ = kit;
        await CheckAll(kit.Engine);

        Assert.True(Info(kit.Engine, entries[1])!.Percent > 95, $"{Info(kit.Engine, entries[1])!.Percent} %");
    }

    [Fact]
    public async Task Adding_the_stream_again_checks_the_recordings_of_its_name_again()
    {
        var (a, b) = (Entry("a.mkv", 1, Guid.NewGuid(), "Mr.Smith"), Entry("b.mkv", 2, Guid.NewGuid(), "Mr.Smith"));
        await using var kit = await KitWith(SameAudio("a.mkv", "b.mkv"), [a, b]);
        await CheckAll(kit.Engine);
        Assert.Equal(0, Info(kit.Engine, b)!.Percent);

        Stream(kit.Engine, "Mr.Smith");
        await Idle(kit.Engine);

        Assert.True(Info(kit.Engine, b)!.Percent > 95);
    }

    [Fact]
    public async Task Recordings_without_a_DJ_name_are_compared_with_nothing()
    {
        var prints = SameAudio("a.mkv", "b.mkv", "c.mkv", "d.mkv");
        var a = Entry("a.mkv", 1, Guid.Empty, "Unknown");
        var b = Entry("b.mkv", 2, Guid.Empty, "unknown ");
        var c = Entry("c.mkv", 3, Guid.NewGuid(), "");
        var d = Entry("d.mkv", 4, Guid.Empty, "  ");
        var bin = new FakeRecycleBin();
        await using var kit = await KitWith(prints, [a, b, c, d], bin);

        await CheckAll(kit.Engine);

        Assert.All(new[] { a, b, c, d }, e => Assert.Equal((RepeatState.Checked, 0d), (Info(kit.Engine, e)!.State, Info(kit.Engine, e)!.Percent)));
        Assert.Equal(new CleanupResult(0, 4), await kit.Engine.RemoveRepeatsAsync([a.Id, b.Id, c.Id, d.Id]));
        Assert.Empty(bin.Calls);
    }

    [Fact]
    public async Task Different_names_are_never_compared()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        var gone = Guid.NewGuid();
        var a = Entry("a.mkv", 1, gone, "One");
        var b = Entry("b.mkv", 2, gone, "Two");   // the same stream id, but it is gone: only the names count
        await using var kit = await KitWith(prints, [a, b]);

        await CheckAll(kit.Engine);

        Assert.Equal(0, Info(kit.Engine, b)!.Percent);
    }

    [Fact]
    public async Task A_rename_while_a_check_waits_takes_the_check_to_the_new_name()
    {
        var prints = SameAudio("a.mkv", "b.mkv");
        Channel second = null!;
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            second = Stream(engine, "Second", SecondDjUrl);
            return [Entry("a.mkv", 1, Stream(engine, "First").Id, "First"), Entry("b.mkv", 2, second.Id, "Second")];
        });
        await using var _ = kit;
        var engine = kit.Engine;
        prints.Hold("a.mkv");
        engine.CheckRepeatsNow();
        await Wait(() => prints.Count("a.mkv") == 1);
        Assert.Equal(RepeatState.Waiting, Info(engine, entries[1])!.State);

        engine.UpdateChannel(second with { Name = "Renamed" });
        prints.Release("a.mkv");
        await Idle(engine);

        Assert.Equal(RepeatState.Checked, Info(engine, entries[1])!.State);
        Assert.Equal((false, 0, 0), (engine.RepeatScan.Running, engine.RepeatScan.Done, engine.RepeatScan.Total));
    }

    [Fact]
    public async Task A_stream_that_is_renamed_during_a_removal_no_longer_holds_what_counts()
    {
        var prints = SameAudio("a.mkv", "b.mkv", "c.mkv");
        Channel first = null!;
        RecorderEngine? running = null;
        var bin = new WatchingBin(_ => running!.UpdateChannel(first with { Name = "Somebody else" }));
        var (kit, entries) = await KitWithStreams(prints, engine =>
        {
            first = Stream(engine, "Mix");
            var other = Stream(engine, "mix", SecondDjUrl);
            return [Entry("a.mkv", 1, first.Id, "Mix"), Entry("b.mkv", 2, other.Id, "mix"), Entry("c.mkv", 3, other.Id, "mix")];
        }, bin);
        await using var _ = kit;
        running = kit.Engine;
        await CheckAll(running);

        var result = await running.RemoveRepeatsAsync([entries[1].Id, entries[2].Id]);

        Assert.Equal(new CleanupResult(1, 1), result);   // B goes; then A is another DJ, and nothing that stays holds what C has
        Assert.True(File.Exists(FullPath(kit, entries[2])));
        await Idle(running);
    }
}
