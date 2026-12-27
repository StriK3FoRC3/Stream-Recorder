using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The silence cutter with the real ffmpeg on generated recordings with known silent blocks. Skipped without tools\ffmpeg\ffmpeg.exe.</summary>
[Trait("Category", "Integration")]
public class SilenceCutterIntegrationTests
{
    private static readonly SilenceCutOptions Options = new(10, -50);

    /// <summary>100 s: sound from 20 to 40 and from 70 to 85, silence everywhere else.</summary>
    private static readonly (double, double)[] Blocks = [(0, 20), (40, 70), (85, 100)];

    private static Task<SilenceCutResult> Cut(string source, string target, SilenceCutOptions? options = null, CancellationToken ct = default,
        Func<string, long?>? free = null) =>
        new SilenceCutter(freeBytes: free).CutAsync(TestTools.Ffmpeg!, source, target, options ?? Options, ct);

    [FfmpegTheory]
    [InlineData("mkv", 0.0, 0.0)]
    [InlineData("mkv", 0.5, 0.0)]   // the picture starts after the sound, as in the real recordings
    [InlineData("mkv", 0.0, 5.0)]   // the file does not start at 0
    [InlineData("mp4", 0.0, 0.0)]
    public async Task The_silent_blocks_are_cut_out_and_all_sound_is_kept(string container, double videoOffset, double fileOffset)
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine($"show.{container}"), 100, Blocks, videoOffset, fileOffset);
        var target = dir.Combine($"show.part.{container}");

        var result = await Cut(source, target);

        Assert.True(result.Kind == SilenceCutKind.Cut, "kind " + result.Kind + ": " + result.Reason);
        Assert.Equal(3, result.Cuts);   // the head, the middle and the tail
        // kept: 17..43 and 67..88 = 47 s; each part starts on the key frame before its start (up to 1 s earlier)
        Assert.InRange(result.NewDurationSeconds, 46, 50);
        Assert.InRange(result.RemovedSeconds, 50, 54);
        Assert.True(File.Exists(target));
        Assert.Equal(new FileInfo(target).Length, result.NewBytes);
        Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
        Assert.True(File.Exists(source));   // the cutter never touches the original
        if (container == "mkv") Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(target));

        // nothing audible was lost: the 20 s + 15 s of tone are all in the new file
        Assert.InRange(await SilenceMedia.SoundSecondsAsync(target) - await SilenceMedia.SoundSecondsAsync(source), -1.5, 1.5);
        var now = await SilenceMedia.AnalyseAsync(target);
        Assert.Equal(result.NewDurationSeconds, now.Duration!.Value, 1);
        // the timeline of the analysis and of "-ss" are the same: the first part starts about 3 s (the margin) before its sound
        var firstSilence = now.Silences[0];
        Assert.Equal(0, firstSilence.Start, 1);
        Assert.InRange(firstSilence.End, 2.8, 4.6);
    }

    /// <summary>100 s of picture and two sound tracks: the first one is silent from 20 to 100 (or all the time), the second one never.</summary>
    private static async Task<string> MakeTwoTracksAsync(string file, bool firstTrackSilentAllTheTime)
    {
        var mute = firstTrackSilentAllTheTime ? "volume=0" : "volume=enable='between(t,20,100)':volume=0";
        List<string> args = ["-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=100",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=100",
            "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=100",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-filter:a:0", mute,
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-keyint_min", "25", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "64k", file];
        var run = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, args, TimeSpan.FromMinutes(2));
        Assert.True(run.Success, "ffmpeg could not make the test file: " + run.StdErr);
        return file;
    }

    [FfmpegFact]
    public async Task A_file_with_more_than_one_sound_track_is_not_cut_because_the_other_track_may_have_sound()
    {
        using var dir = new TempDir();
        var source = await MakeTwoTracksAsync(dir.Combine("show.mkv"), firstTrackSilentAllTheTime: false);
        var target = dir.Combine("show.part.mkv");

        var result = await Cut(source, target);

        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.Contains("more than one sound track", result.Reason);
        Assert.False(File.Exists(target));
    }

    [FfmpegFact]
    public async Task A_file_whose_first_track_is_silent_but_the_second_has_sound_is_not_called_silent()
    {
        using var dir = new TempDir();
        var source = await MakeTwoTracksAsync(dir.Combine("show.mkv"), firstTrackSilentAllTheTime: true);

        var result = await Cut(source, dir.Combine("show.part.mkv"));

        Assert.NotEqual(SilenceCutKind.Silent, result.Kind);
        Assert.Equal(SilenceCutKind.Failed, result.Kind);
    }

    [FfmpegFact]
    public async Task A_silent_head_is_cut_in_one_piece()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, [(0, 60)]);
        var target = dir.Combine("show.part.mkv");

        var result = await Cut(source, target);

        Assert.Equal(SilenceCutKind.Cut, result.Kind);
        Assert.Equal(1, result.Cuts);
        Assert.InRange(result.NewDurationSeconds, 43, 45);   // 57..100
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(target));
    }

    [FfmpegFact]
    public async Task A_click_does_not_split_a_long_silence()
    {
        using var dir = new TempDir();
        // silence, a 1 s beep, silence, then real sound: the beep is a click, so the two silences are one
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, [(0, 40), (41, 80)]);
        var target = dir.Combine("show.part.mkv");

        var result = await Cut(source, target);

        Assert.Equal(SilenceCutKind.Cut, result.Kind);
        Assert.Equal(1, result.Cuts);
        Assert.InRange(result.NewDurationSeconds, 23, 25);   // 77..100
    }

    [FfmpegFact]
    public async Task A_recording_without_silence_is_left_alone()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 30, []);
        var target = dir.Combine("show.part.mkv");

        var result = await Cut(source, target);

        Assert.Equal(SilenceCutKind.NothingToCut, result.Kind);
        Assert.False(File.Exists(target));
        Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
    }

    [FfmpegFact]
    public async Task A_recording_that_is_silent_from_start_to_end_is_reported_and_not_touched()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 60, [(0, 60)]);
        var bytes = File.ReadAllBytes(source);

        var result = await Cut(source, dir.Combine("show.part.mkv"));

        Assert.Equal(SilenceCutKind.Silent, result.Kind);
        Assert.False(File.Exists(dir.Combine("show.part.mkv")));
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [FfmpegTheory]
    [InlineData(7, 0.0)]
    [InlineData(28, 0.0)]
    [InlineData(28, 0.5)]
    [InlineData(60, 0.5)]
    public async Task A_silent_recording_shorter_than_the_shortest_silence_to_cut_is_silent(int seconds, double videoOffset)
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), seconds, [(0, seconds)], videoOffset);

        var result = await Cut(source, dir.Combine("show.part.mkv"), new SilenceCutOptions(60, -50));

        Assert.True(result.Kind == SilenceCutKind.Silent, "kind " + result.Kind + ": " + result.Reason);
        Assert.True(File.Exists(source));
    }

    [FfmpegTheory]
    [InlineData(7, 0, 0)]     // sound all the time
    [InlineData(7, 0, 5)]     // 2 s of sound at the end
    [InlineData(28, 2, 28)]   // 2 s of sound at the start
    [InlineData(28, 0, 25)]   // 3 s of sound at the end
    public async Task A_short_recording_with_any_sound_is_kept(int seconds, int silentFrom, int silentTo)
    {
        using var dir = new TempDir();
        (double, double)[] blocks = silentTo > silentFrom ? [(silentFrom, silentTo)] : [];
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), seconds, blocks);

        var result = await Cut(source, dir.Combine("show.part.mkv"), new SilenceCutOptions(60, -50));

        Assert.Equal(SilenceCutKind.NothingToCut, result.Kind);
    }

    [FfmpegFact]
    public async Task Less_than_10_seconds_of_sound_in_a_long_silence_is_silent_too()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 60, [(0, 52)]);   // 8 s of tone at the end

        Assert.Equal(SilenceCutKind.Silent, (await Cut(source, dir.Combine("show.part.mkv"))).Kind);
    }

    [FfmpegFact]
    public async Task A_recording_without_a_sound_track_has_nothing_to_cut()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 30, [], audio: false);

        var result = await Cut(source, dir.Combine("show.part.mkv"));

        Assert.Equal(SilenceCutKind.NothingToCut, result.Kind);
        Assert.Equal("no sound track", result.Reason);
    }

    [FfmpegFact]
    public async Task A_file_that_is_no_recording_fails_and_leaves_nothing_behind()
    {
        using var dir = new TempDir();
        var source = dir.Combine("show.mkv");
        File.WriteAllBytes(source, new byte[5000]);

        var result = await Cut(source, dir.Combine("show.part.mkv"));

        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal(["show.mkv"], Directory.GetFileSystemEntries(dir.Path).Select(Path.GetFileName));
    }

    [FfmpegFact]
    public async Task A_missing_file_fails()
    {
        using var dir = new TempDir();
        var result = await Cut(dir.Combine("gone.mkv"), dir.Combine("gone.part.mkv"));
        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.Equal("the file is missing", result.Reason);
    }

    [FfmpegFact]
    public async Task The_new_file_may_not_be_the_original()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 30, []);
        var result = await Cut(source, source);
        Assert.Equal(SilenceCutKind.Failed, result.Kind);
    }

    [FfmpegFact]
    public async Task Not_enough_free_space_fails_before_anything_is_written()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, Blocks);

        var result = await Cut(source, dir.Combine("show.part.mkv"), free: _ => 1000);

        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.Equal("there is not enough free disk space for a copy", result.Reason);
        Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
    }

    [FfmpegFact]
    public async Task Enough_free_space_is_the_new_file_twice_plus_1_GB()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, Blocks);

        var result = await Cut(source, dir.Combine("show.part.mkv"), free: _ => 1L << 40);

        Assert.Equal(SilenceCutKind.Cut, result.Kind);
    }

    [FfmpegFact]
    public async Task A_cancelled_cut_throws_and_leaves_no_temp_folder_and_no_new_file()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, Blocks);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cut(source, dir.Combine("show.part.mkv"), ct: cts.Token));

        Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
        Assert.False(File.Exists(dir.Combine("show.part.mkv")));
        Assert.True(File.Exists(source));
    }

    [FfmpegFact]
    public async Task A_cut_in_the_middle_of_its_work_that_is_cancelled_cleans_up()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, Blocks);
        using var cts = new CancellationTokenSource();
        // cancel as soon as the temp folder shows up: the cutter is then copying the parts
        var watcher = Task.Run(async () =>
        {
            var folder = SilenceCutter.TempFolderFor(source);
            await JsonStoreTests.WaitFor(() => Directory.Exists(folder), 20);
            await cts.CancelAsync();
        });

        try
        {
            var result = await Cut(source, dir.Combine("show.part.mkv"), ct: cts.Token);
            Assert.Equal(SilenceCutKind.Cut, result.Kind);   // it was quicker than the cancel: fine
        }
        catch (OperationCanceledException) { }
        await watcher.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
        Assert.True(File.Exists(source));
    }

    [FfmpegFact]
    public async Task A_leftover_temp_folder_of_an_earlier_run_is_cleaned_before_the_cut()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, Blocks);
        var temp = SilenceCutter.TempFolderFor(source);
        Directory.CreateDirectory(temp);
        File.WriteAllText(Path.Combine(temp, "seg-000.mkv"), "old");
        File.WriteAllText(Path.Combine(temp, "list.txt"), "old");

        var result = await Cut(source, dir.Combine("show.part.mkv"));

        Assert.Equal(SilenceCutKind.Cut, result.Kind);
        Assert.False(Directory.Exists(temp));
    }

    [FfmpegFact]
    public async Task The_names_of_the_recording_never_reach_a_filter_or_the_list_file()
    {
        using var dir = new TempDir();
        // a name with quotes, a comma, a colon-like character, brackets and a percent sign: all are plain argument text
        var source = await SilenceMedia.MakeAsync(dir.Combine("DJ 'Quote' [x], 100% - 2026-12-15 10-00-00.mkv"), 100, Blocks);
        var target = dir.Combine("DJ 'Quote' [x], 100% - 2026-12-15 10-00-00.part.mkv");

        var result = await Cut(source, target);

        Assert.Equal(SilenceCutKind.Cut, result.Kind);
        Assert.True(File.Exists(target));
    }
}
