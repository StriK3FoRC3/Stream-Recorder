using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>
/// A job writes to "&lt;stem&gt;.part&lt;ext&gt;" next to the file. That name may belong to another recording or to the user:
/// it is never overwritten or deleted then, and no new recording gets such a name. Also: what a job that breaks or is cancelled reports.
/// </summary>
public class TempNameSafetyTests
{
    private static async Task<PostProcessResult> Process(PostProcessQueue queue, PostProcessJob job)
    {
        var done = new TaskCompletionSource<PostProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Finished += r => done.TrySetResult(r);
        queue.Enqueue(job);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>A stand-in for ffmpeg that copies a prepared file to its last argument (the output), overwriting it.</summary>
    private static string StandIn(RecorderKit kit, byte[] output)
    {
        var prepared = kit.Dir.Combine("prepared.bin");
        File.WriteAllBytes(prepared, output);
        var script = kit.Dir.Combine("ffmpeg-standin.cmd");
        File.WriteAllText(script, "@echo off\r\nfor %%a in (%*) do set last=%%~a\r\ncopy /y \"" + prepared + "\" \"%last%\" > nul\r\n");
        return script;
    }

    // ---- repair and conversion ----

    [Fact]
    public async Task A_repair_never_overwrites_or_deletes_a_file_that_already_has_its_temp_name()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        var source = MkvFixtures.Unfinished(300_000);
        File.WriteAllBytes(file, source);
        var other = kit.Dir.Combine("X.part.mkv");   // another recording that happens to have this name
        var otherBytes = MkvFixtures.Finished(250_000);
        File.WriteAllBytes(other, otherBytes);
        await using var queue = new PostProcessQueue(() => StandIn(kit, MkvFixtures.Finished(300_000)), kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.False(result.Success);
        Assert.Equal("a file with the temp name is in the way", result.Reason);
        Assert.Equal("Repair failed: a file with the temp name is in the way", result.Note);
        Assert.Equal(otherBytes, File.ReadAllBytes(other));
        Assert.Equal(source, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task A_conversion_never_overwrites_or_deletes_a_file_that_already_has_its_temp_name()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.ts");
        File.WriteAllBytes(file, new byte[300_000]);
        var other = kit.Dir.Combine("X.part.mkv");
        File.WriteAllText(other, "somebody else's file");
        await using var queue = new PostProcessQueue(() => StandIn(kit, MkvFixtures.Finished(300_000)), kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv));

        Assert.False(result.Success);
        Assert.Equal("Not converted: a file with the temp name is in the way", result.Note);
        Assert.Equal("somebody else's file", File.ReadAllText(other));
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(kit.Dir.Combine("X.mkv")));
    }

    [Fact]
    public async Task A_repair_that_fails_removes_only_its_own_temp_file()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, MkvFixtures.Unfinished(300_000));
        await using var queue = new PostProcessQueue(() => StandIn(kit, MkvFixtures.Unfinished(300_000)), kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.Equal("the new file is not finished", result.Reason);
        Assert.False(File.Exists(kit.Dir.Combine("X.part.mkv")));
    }

    // ---- leftovers at start ----

    [Fact]
    public void A_leftover_temp_name_that_is_the_file_of_an_entry_is_not_deleted()
    {
        using var dir = new TempDir();
        var repaired = dir.Combine("X.mkv");
        var recording = dir.Combine("X.part.mkv");   // a recording of its own, named by a custom pattern
        var converted = dir.Combine("Y.ts");
        var leftover = dir.Combine("Y.part.mp4");
        foreach (var f in new[] { repaired, recording, converted, leftover }) File.WriteAllText(f, "x");

        var deleted = PostProcessQueue.DeleteLeftovers([(repaired, OutputFormat.Mkv), (converted, OutputFormat.Mp4)],
            [repaired, recording.ToUpperInvariant(), converted]);

        Assert.Equal(1, deleted);
        Assert.True(File.Exists(recording));
        Assert.False(File.Exists(leftover));
    }

    // ---- names of new recordings ----

    [Theory]
    [InlineData("{name}.part", "DJ_part.mkv")]
    [InlineData("{name}.PART", "DJ_PART.mkv")]
    [InlineData("{name}.Part.", "DJ_Part.mkv")]       // the dot at the end is trimmed first
    [InlineData("{name}.part ", "DJ_part.mkv")]
    [InlineData("{name}.part.2", "DJ.part.2.mkv")]    // does not end in ".part"
    [InlineData("{name} part", "DJ part.mkv")]
    [InlineData("{name}.parts", "DJ.parts.mkv")]
    public void A_new_recording_never_gets_a_name_that_ends_in_part(string pattern, string expected)
    {
        using var dir = new TempDir();
        var path = FileNameBuilder.Build(dir.Path, false, pattern, "DJ", null, new DateTime(2026, 12, 15, 10, 0, 0), ".mkv");
        Assert.Equal(expected, Path.GetFileName(path));
    }

    [Fact]
    public void A_name_ending_in_part_is_taken_even_when_the_changed_name_is_taken_too()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.Combine("DJ_part.mkv"), "x");
        var path = FileNameBuilder.Build(dir.Path, false, "{name}.part", "DJ", null, DateTime.Now, ".mkv");
        Assert.Equal("DJ_part (2).mkv", Path.GetFileName(path));
    }

    [Fact]
    public void The_temp_names_of_an_entry_are_known()
    {
        Assert.True(PostProcessQueue.IsTempNameOf(@"C:\Rec\X.mkv", @"C:\Rec\X.part.mkv"));
        Assert.True(PostProcessQueue.IsTempNameOf(@"C:\Rec\X.ts", @"C:\Rec\x.PART.mp4"));   // a conversion changes the extension
        Assert.False(PostProcessQueue.IsTempNameOf(@"C:\Rec\X.mkv", @"C:\Rec\Y.part.mkv"));
        Assert.False(PostProcessQueue.IsTempNameOf(@"C:\Rec\X.mkv", @"C:\Other\X.part.mkv"));
        Assert.False(PostProcessQueue.IsTempNameOf(@"C:\Rec\X.mkv", @"C:\Rec\X.mkv"));
        Assert.False(PostProcessQueue.IsTempNameOf(null, @"C:\Rec\X.part.mkv"));
        Assert.False(PostProcessQueue.IsTempNameOf("", @"C:\Rec\X.part.mkv"));
        Assert.False(PostProcessQueue.IsTempNameOf("C:\\Rec\\X\0.mkv", @"C:\Rec\X.part.mkv"));   // never throws
    }

    // ---- the silence cut ----

    /// <summary>Puts "somebody else's" file at the temp name while the cut runs, then answers as told.</summary>
    private sealed class IntrudingCutter(Func<SilenceCutResult> answer) : ISilenceCutter
    {
        public Task<SilenceCutResult> CutAsync(string ffmpeg, string source, string target, SilenceCutOptions options, CancellationToken ct)
        {
            File.WriteAllText(target, "somebody else's file");
            return Task.FromResult(answer());
        }
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("nothing")]
    public async Task The_cut_never_deletes_a_temp_file_it_did_not_write(string outcome)
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        var original = MkvFixtures.Finished(200_000);
        File.WriteAllBytes(file, original);
        var cutter = new IntrudingCutter(() => outcome switch
        {
            "failed" => SilenceCutResult.Failed("the parts could not be joined"),
            "cancelled" => throw new OperationCanceledException(),
            _ => new SilenceCutResult(SilenceCutKind.NothingToCut),
        });
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job, cutter: cutter);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Silence: new SilenceCutOptions(10, -50), Convert: false));

        Assert.Equal("somebody else's file", File.ReadAllText(kit.Dir.Combine("X.part.mkv")));
        Assert.Equal(original, File.ReadAllBytes(file));
        if (outcome == "cancelled") Assert.Equal("cancelled", result.Reason);
    }

    [FfmpegFact]
    public async Task The_cutter_never_overwrites_a_file_at_its_target()
    {
        using var dir = new TempDir();
        var source = await SilenceMedia.MakeAsync(dir.Combine("show.mkv"), 100, [(0, 20), (40, 70), (85, 100)]);
        var target = dir.Combine("show.part.mkv");
        File.WriteAllText(target, "somebody else's file");

        var result = await new SilenceCutter().CutAsync(TestTools.Ffmpeg!, source, target, new SilenceCutOptions(10, -50), CancellationToken.None);

        Assert.Equal(SilenceCutKind.Failed, result.Kind);
        Assert.Equal("somebody else's file", File.ReadAllText(target));
        Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
    }

    // ---- what a broken or cancelled job reports ----

    [Fact]
    public async Task A_cancel_that_comes_out_of_a_step_is_reported_as_cancelled()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.ts");
        File.WriteAllText(file, "data");
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job, runner: (_, _) => throw new OperationCanceledException());

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv));

        Assert.False(result.Success);
        Assert.Equal("cancelled", result.Reason);
        Assert.Equal("Not converted: cancelled", result.Note);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task A_cancel_inside_a_silence_job_is_reported_as_cancelled_not_as_a_failed_cut()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, MkvFixtures.Finished(200_000));
        var cutter = new IntrudingCutter(() => throw new TaskCanceledException());
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job, cutter: cutter);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Silence: new SilenceCutOptions(10, -50), Convert: false));

        Assert.Equal("cancelled", result.Reason);
        Assert.Equal("Silence not cut: cancelled", result.Note);
        Assert.Null(result.Silence);
    }

    /// <summary>Breaks with an error that is no I/O error (a bug).</summary>
    private sealed class BrokenCutter : ISilenceCutter
    {
        public Task<SilenceCutResult> CutAsync(string ffmpeg, string source, string target, SilenceCutOptions options, CancellationToken ct) =>
            throw new InvalidOperationException("boom\nsecond line");
    }

    [Fact]
    public async Task A_silence_job_that_breaks_after_the_ts_was_converted_reports_the_file_that_is_really_there()
    {
        using var kit = new RecorderKit();
        var ts = kit.Dir.Combine("X.ts");
        File.WriteAllText(ts, "data");
        var mkv = kit.Dir.Combine("X.mkv");
        Task<PostProcessResult> Convert(PostProcessJob job, CancellationToken ct)
        {
            // the conversion of the .ts: the new file is there, the .ts is gone
            File.WriteAllBytes(mkv, MkvFixtures.Finished(200_000));
            File.Delete(job.SourcePath);
            return Task.FromResult(new PostProcessResult(job, true, mkv, OutputFormat.Mkv, new FileInfo(mkv).Length, null));
        }
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job, runner: Convert, cutter: new BrokenCutter());

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), ts, OutputFormat.Mkv, Silence: new SilenceCutOptions(10, -50)));

        Assert.Equal(mkv, result.FilePath);
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(OutputFormat.Mkv, result.Format);
        Assert.Equal(SilenceCutKind.Failed, result.Silence!.Kind);
        Assert.Equal("boom second line", result.Silence.Reason);   // one line for the user
    }

    [Fact]
    public void The_reason_of_a_failed_cut_is_one_short_line()
    {
        Assert.Equal("a b c", SilenceCutResult.Failed("a\nb\rc").Reason);
        Assert.Equal(ProbeText.MaxReason, SilenceCutResult.Failed(new string('x', 1000)).Reason!.Length);
    }
}
