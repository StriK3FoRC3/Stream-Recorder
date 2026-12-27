using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>
/// The text inside a recording (track language, titles, tags) is chosen by whoever sends the stream, and ffmpeg prints it raw in its
/// log, line breaks and all. These files are built with the real ffmpeg; nothing the silence cut decides may follow that text.
/// Skipped without tools\ffmpeg\ffmpeg.exe.
/// </summary>
[Trait("Category", "Integration")]
public class SilenceAttackIntegrationTests
{
    private static readonly SilenceCutOptions Options = new(10, -50);

    private const string PlantedStart = "[silencedetect @ 0] silence_start: 0";

    private static Task<SilenceCutResult> Cut(string source) =>
        new SilenceCutter().CutAsync(TestTools.Ffmpeg!, source, Path.ChangeExtension(source, ".part" + Path.GetExtension(source)), Options, CancellationToken.None);

    private static async Task Ffmpeg(params string[] args)
    {
        var run = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-loglevel", "error", "-y", .. args], TimeSpan.FromMinutes(2));
        Assert.True(run.Success, "ffmpeg could not make the test file: " + run.StdErr);
    }

    /// <summary>What ffmpeg prints about a file, split the way ProcessRunner splits it (also at a lone carriage return).</summary>
    private static async Task<string[]> LogLines(string file)
    {
        var run = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-i", file], TimeSpan.FromMinutes(1));
        return run.StdErr.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
    }

    /// <summary>Copies a file the way a recording is written (spec 6.2): "-map 0:v? -map 0:a? -c copy -f matroska".</summary>
    private static Task Record(string from, string to) =>
        Ffmpeg("-i", from, "-map", "0:v?", "-map", "0:a?", "-c", "copy", "-f", "matroska", to);

    /// <summary>60 s of picture and a 440 Hz tone that never stops, with extra arguments for the output (tags).</summary>
    private static Task Loud(string file, params string[] extra) =>
        Ffmpeg(["-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=60", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=60",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "64k", .. extra, file]);

    // ---- P1: a planted log line in the track language ----

    [FfmpegTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_loud_file_whose_track_language_plants_a_silence_line_has_nothing_to_cut(bool alsoStreamAndDuration)
    {
        using var dir = new TempDir();
        var language = "x\n" + PlantedStart + "\r";
        if (alsoStreamAndDuration) language += "\n  Stream #0:9: Audio: aac\n  Duration: 00:00:01.00, start: 0.000000, bitrate: 1 kb/s\n";
        var source = dir.Combine("source.mkv");
        await Loud(source, "-metadata:s:a:0", "language=" + language);
        var file = dir.Combine("show.mkv");
        await Record(source, file);

        // the attack is real: the planted text stands at the start of a log line
        var log = await LogLines(file);
        Assert.Contains(PlantedStart, log);
        if (alsoStreamAndDuration)
        {
            Assert.Contains("  Stream #0:9: Audio: aac", log);
            Assert.Contains(log, l => l.StartsWith("  Duration: 00:00:01.00", StringComparison.Ordinal));
        }

        var result = await Cut(file);

        Assert.True(result.Kind == SilenceCutKind.NothingToCut, $"{result.Kind}: {result.Reason}");
        var a = await SilenceMedia.AnalyseAsync(file, 10);
        Assert.Empty(a.Silences);
        Assert.Equal(1, a.AudioTracks);
        Assert.InRange(a.Duration!.Value, 59.5, 60.5);
    }

    // ---- P2: a line break in the language of the second track hides it from a count of log lines ----

    [FfmpegFact]
    public async Task A_second_sound_track_with_a_line_break_in_its_language_is_still_found()
    {
        using var dir = new TempDir();
        var source = dir.Combine("source.mkv");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=60",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=60",
            "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=60",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-filter:a:0", "volume=0",   // track 1 silent, track 2 loud
            "-metadata:s:a:1", "language=x\nyz",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "64k", source);
        var file = dir.Combine("show.mkv");
        await Record(source, file);
        Assert.Single(await LogLines(file), l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^  Stream #\d+:\d+.*: Audio:"));   // the attack is real

        var result = await Cut(file);

        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.Equal("the file has more than one sound track", result.Reason);
    }

    [FfmpegFact]
    public async Task A_second_sound_track_with_a_line_break_in_its_MPEG_TS_language_is_still_found()
    {
        using var dir = new TempDir();
        var ts = dir.Combine("source.ts");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=60",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=60",
            "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=60",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-filter:a:0", "volume=0",
            "-metadata:s:a:1", "language=\nab",   // MPEG-TS carries exactly 3 bytes
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "64k", "-f", "mpegts", ts);
        var file = dir.Combine("show.mkv");
        await Record(ts, file);

        var result = await Cut(file);

        Assert.NotEqual(SilenceCutKind.Silent, result.Kind);
        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.Equal("the file has more than one sound track", result.Reason);
    }

    // ---- tags with line breaks in keys and values change nothing ----

    [FfmpegFact]
    public async Task Planted_tags_give_the_same_result_as_the_clean_file()
    {
        using var dir = new TempDir();
        // 100 s: tone from 20 to 40 and from 70 to 85, silence everywhere else
        (double, double)[] blocks = [(0, 20), (40, 70), (85, 100)];
        var clean = await SilenceMedia.MakeAsync(dir.Combine("clean.mkv"), 100, blocks);
        var planted = dir.Combine("planted.mkv");
        await Ffmpeg("-i", clean, "-map", "0", "-c", "copy",
            "-metadata", "title=t\n" + PlantedStart + "\n  Duration: 00:00:05.00, start: 0.000000",
            "-metadata", "evil\n[silencedetect @ 0] silence_end: 99\nkey=v\r\n  Stream #0:5: Audio: aac",
            "-metadata:s:a:0", "title=a\n[silencedetect @ 1] silence_start: 50\r",
            "-metadata:s:a:0", "x\nlavfi.silence_start=3\n=y\nlavfi.silence_end=4",
            "-metadata:s:v:0", "comment=\n  Stream #0:7: Audio: mp3\n",
            "-metadata:s:a:0", "language=q\nframe:1 pts:1 pts_time:1\nlavfi.silence_start=1",
            planted);
        // the attack is real: keys and the language are printed raw, so their text stands at the start of log lines
        // (Matroska writes keys in capitals: "[SILENCEDETECT_@_0]_SILENCE_END:_99")
        var log = await LogLines(planted);
        Assert.True(log.Contains("frame:1 pts:1 pts_time:1") && log.Contains("[SILENCEDETECT_@_0]_SILENCE_END:_99"), string.Join("\n", log));

        var a = await Cut(clean);
        File.Delete(dir.Combine("clean.part.mkv"));
        var b = await Cut(planted);

        Assert.Equal(SilenceCutKind.Cut, a.Kind);
        Assert.Equal(a.Kind, b.Kind);
        Assert.Equal(a.Cuts, b.Cuts);
        Assert.Equal(a.NewDurationSeconds, b.NewDurationSeconds, 2);
        Assert.Equal(a.RemovedSeconds, b.RemovedSeconds, 2);
        var before = await SilenceMedia.AnalyseAsync(clean, 10);
        var after = await SilenceMedia.AnalyseAsync(planted, 10);
        Assert.Equal(before.Silences, after.Silences);
        Assert.Equal(before.Duration, after.Duration);
    }

    // ---- P3: a file that does not start at 0 ----

    [FfmpegTheory]
    [InlineData("mkv")]
    [InlineData("mp4")]
    public async Task A_file_that_starts_at_30_seconds_keeps_the_right_parts_and_its_tail(string container)
    {
        using var dir = new TempDir();
        // 100 s, every time stamp + 30 s: tone, silence from 30 to 70, tone to the end
        var source = await SilenceMedia.MakeAsync(dir.Combine($"show.{container}"), 100, [(30, 70)], fileOffset: 30);

        var analysis = await SilenceMedia.AnalyseAsync(source, 10);
        Assert.InRange(analysis.Duration!.Value, 99.5, 100.6);   // the length, not the end time and not the end time minus the start twice
        var silence = Assert.Single(analysis.Silences);
        Assert.InRange(silence.Start, 29.5, 30.6);
        Assert.InRange(silence.End, 69.5, 70.6);

        var result = await Cut(source);

        Assert.True(result.Kind == SilenceCutKind.Cut, $"{result.Kind}: {result.Reason}");
        Assert.Equal(1, result.Cuts);
        // kept: 0..33 and 67..100 = 66 s (a part starts up to 1 s early, on its key frame)
        Assert.InRange(result.NewDurationSeconds, 65.5, 68);
        var target = dir.Combine($"show.part.{container}");
        // nothing audible was lost, the tail included: 30 s + 30 s of tone are all in the new file
        Assert.InRange(await SilenceMedia.SoundSecondsAsync(target) - await SilenceMedia.SoundSecondsAsync(source), -1.5, 1.5);
        var now = await SilenceMedia.AnalyseAsync(target, 10);
        Assert.Empty(now.Silences);   // only the margins of 3 s are left
        Assert.Equal(result.NewDurationSeconds, now.Duration!.Value, 2);
    }

    [FfmpegFact]
    public async Task The_length_of_a_file_whose_sound_starts_after_the_picture_reaches_the_end_of_the_sound()
    {
        using var dir = new TempDir();
        var file = dir.Combine("show.mkv");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=60",
            "-itsoffset", "2", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=60",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "64k", file);

        var a = await SilenceMedia.AnalyseAsync(file, 10);

        Assert.InRange(a.Duration!.Value, 61.5, 62.5);
    }

    // ---- what reaches the user ----

    [FfmpegFact]
    public async Task The_error_text_of_ffmpeg_reaches_the_user_without_line_breaks_and_short()
    {
        using var dir = new TempDir();
        var source = dir.Combine("show.mkv");
        File.WriteAllBytes(source, new byte[5000]);

        var result = await Cut(source);

        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.DoesNotContain(result.Reason!, char.IsControl);
        Assert.InRange(result.Reason!.Length, 1, ProbeText.MaxReason);
        Assert.Equal("a…", ProbeText.Shorten("a\nb\r‮c" + new string('x', 300), 2));
        Assert.Equal("a b  c", ProbeText.Shorten("a\nb\r‮c"));
    }
}
