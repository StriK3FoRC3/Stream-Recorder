using System.Buffers.Binary;
using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>
/// A repair (or a conversion to MP4) of an unfinished .mkv whose AAC track had no config: the new file gets the label AAC-LC.
/// With a stand-in for ffmpeg (what is written where, in which order, what a failing check does) and with the real ffmpeg.
/// </summary>
public class AacRepairTests
{
    private const int Size = 300_000;

    private static byte[] Padded(byte[] head, int size = Size)
    {
        var bytes = new byte[size];
        head.CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>An unfinished file from ffmpeg: no AAC config in its header.</summary>
    private static byte[] UnfinishedNoConfig() => Padded(AacFixtures.Unfinished48);

    /// <summary>What the remux of that file gives: ffmpeg's guess 21 90, a CRC-32 on the Tracks element.</summary>
    private static byte[] RemuxedGuess() => Padded(AacFixtures.Repaired48);

    /// <summary>An unfinished file whose AAC config WAS in its header (11 90): the Segment of a finished file with the unknown size.</summary>
    private static byte[] UnfinishedWithConfig()
    {
        var bytes = Padded(AacFixtures.Finished48);
        MkvFixtures.UnknownSize.CopyTo(bytes, 44);
        return bytes;
    }

    private static int FirstConfig(byte[] file)
    {
        for (var i = 0; i + 4 < file.Length && i < 4000; i++)
            if (file[i] == 0x63 && file[i + 1] == 0xA2 && file[i + 2] == 0x82) return i + 3;
        return -1;
    }

    private static async Task<PostProcessResult> Process(PostProcessQueue queue, PostProcessJob job)
    {
        var done = new TaskCompletionSource<PostProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Finished += r => done.TrySetResult(r);
        queue.Enqueue(job);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// A stand-in for ffmpeg. Every call is written to calls.txt. The check of the sound (the last argument is "-") exits with
    /// <paramref name="checkExit"/> (from the second check on with <paramref name="laterCheckExit"/>, when that is given), the look at a file
    /// ("-hide_banner -i file") fails like ffmpeg does, everything else copies a prepared file to its last argument.
    /// </summary>
    private static (string Script, string Calls) StandIn(RecorderKit kit, byte[] output, int checkExit = 0, int? laterCheckExit = null)
    {
        var prepared = kit.Dir.Combine("prepared.bin");
        File.WriteAllBytes(prepared, output);
        var calls = kit.Dir.Combine("calls.txt");
        var checkedOnce = kit.Dir.Combine("checked-once.flag");
        var script = kit.Dir.Combine("ffmpeg-standin.cmd");
        File.WriteAllText(script,
            "@echo off\r\n" +
            $"echo %* >> \"{calls}\"\r\n" +
            "for %%a in (%*) do set last=%%~a\r\n" +
            "if \"%last%\"==\"-\" goto check\r\n" +
            "if \"%~1 %~2\"==\"-hide_banner -i\" exit /b 1\r\n" +
            $"copy /y \"{prepared}\" \"%last%\" > nul\r\n" +
            "exit /b 0\r\n" +
            ":check\r\n" +
            $"if exist \"{checkedOnce}\" exit /b {laterCheckExit ?? checkExit}\r\n" +
            $"echo x > \"{checkedOnce}\"\r\n" +
            $"exit /b {checkExit}\r\n");
        return (script, calls);
    }

    private static string[] Calls(string calls) => File.Exists(calls) ? File.ReadAllLines(calls) : [];

    private static void AssertLabelFixed(byte[] guess, byte[] file)
    {
        Assert.Equal(guess.Length, file.Length);
        var cfg = FirstConfig(guess);
        Assert.Equal(0x21, guess[cfg]);
        Assert.Equal(0x11, file[cfg]);
        Assert.Equal(0x90, file[cfg + 1]);
        // nothing else but the CRC-32 of the Tracks element (it sits 4+ bytes in front of the config)
        var diff = Enumerable.Range(0, file.Length).Where(i => file[i] != guess[i]).ToList();
        Assert.Contains(cfg, diff);
        Assert.All(diff, i => Assert.InRange(i, cfg - 400, cfg));
        Assert.True(diff.Count <= 5);
    }

    // ---- repair ----

    [Fact]
    public async Task A_repair_labels_the_AAC_track_LC_in_the_new_file_before_it_replaces_the_original()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedNoConfig());
        var (script, calls) = StandIn(kit, RemuxedGuess());
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        AssertLabelFixed(RemuxedGuess(), File.ReadAllBytes(file));
        Assert.Equal(new FileInfo(file).Length, result.SizeBytes);
        var log = Calls(calls);
        Assert.Equal(2, log.Length);                                  // the remux, then the check of the sound
        Assert.Contains("-i " + file, log[0]);
        Assert.Contains("-xerror", log[1]);
        Assert.Contains(kit.Dir.Combine("X.part.mkv"), log[1]);       // the check looks at the NEW file
        Assert.Empty(Directory.EnumerateFiles(kit.Dir.Path, "*.part.*"));
    }

    [Fact]
    public async Task When_the_sound_only_fails_to_decode_with_the_new_label_ffmpegs_guess_is_put_back_and_the_repair_goes_on()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedNoConfig());
        var (script, calls) = StandIn(kit, RemuxedGuess(), checkExit: 1, laterCheckExit: 0);   // fails with LC, decodes with the guess
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        Assert.Equal(RemuxedGuess(), File.ReadAllBytes(file));   // exactly what ffmpeg wrote
        Assert.Equal(3, Calls(calls).Length);                    // the remux, the check with the new label, the check with the guess
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(file));
    }

    [Fact]
    public async Task Sound_that_decodes_with_neither_label_keeps_the_right_label_because_the_label_is_not_the_reason()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedNoConfig());
        var (script, calls) = StandIn(kit, RemuxedGuess(), checkExit: 1);   // a damaged first minute: the check fails whatever the label is
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        AssertLabelFixed(RemuxedGuess(), File.ReadAllBytes(file));   // Windows can play it
        Assert.Equal(3, Calls(calls).Length);
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(file));
    }

    [Fact]
    public async Task A_config_that_was_in_the_source_is_never_changed_and_nothing_is_checked()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedWithConfig());
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
        // the new file holds 21 90 although the source had a config: that is the source's own label (a real LTP track, say)
        var (script, calls) = StandIn(kit, RemuxedGuess());
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        Assert.Equal(RemuxedGuess(), File.ReadAllBytes(file));
        Assert.Single(Calls(calls));
    }

    [Fact]
    public async Task A_repair_of_a_file_that_is_not_unfinished_or_has_no_AAC_is_not_looked_at()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, MkvFixtures.Unfinished(Size));   // no tracks at all
        var (script, calls) = StandIn(kit, MkvFixtures.Finished(Size));
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        Assert.Equal(MkvFixtures.Finished(Size), File.ReadAllBytes(file));
        Assert.Single(Calls(calls));
    }

    [Fact]
    public async Task The_original_is_never_written_by_the_label_step()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        var source = UnfinishedNoConfig();
        File.WriteAllBytes(file, source);
        // a stand-in that fails the repair after the remux: the original must be as it was
        var prepared = kit.Dir.Combine("prepared.bin");
        File.WriteAllBytes(prepared, RemuxedGuess().AsSpan(0, 100_000).ToArray());   // too small: "the new file is too small"
        var script = kit.Dir.Combine("ffmpeg-small.cmd");
        File.WriteAllText(script, "@echo off\r\nfor %%a in (%*) do set last=%%~a\r\ncopy /y \"" + prepared + "\" \"%last%\" > nul\r\n");
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.False(result.Success);
        Assert.Equal(source, File.ReadAllBytes(file));
        Assert.Empty(Directory.EnumerateFiles(kit.Dir.Path, "*.part.*"));
    }

    // ---- conversion to MP4 ----

    [Fact]
    public async Task An_unfinished_mkv_goes_to_MP4_through_a_repaired_mkv_with_the_right_label()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedNoConfig());
        var (script, calls) = StandIn(kit, RemuxedGuess());
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mp4));

        Assert.True(result.Success, result.Note);
        Assert.Equal(kit.Dir.Combine("X.mp4"), result.FilePath);
        var log = Calls(calls);
        var middle = kit.Dir.Combine("X.part.mkv");
        Assert.Equal(4, log.Length);   // repair to the temp .mkv, check of its sound, the look for HEVC, the conversion
        Assert.Contains("-i " + file, log[0]);
        Assert.Contains(middle, log[0]);
        Assert.Contains("-xerror", log[1]);
        Assert.Contains(middle, log[1]);
        Assert.Contains("-i " + middle, log[3]);   // the MP4 is made from the repaired file, not from the unfinished one
        Assert.Contains("-movflags", log[3]);
        Assert.False(File.Exists(file));            // the source goes after a good conversion, as always
        Assert.False(File.Exists(middle));
        Assert.Empty(Directory.EnumerateFiles(kit.Dir.Path, "*.part.*"));
    }

    [Fact]
    public async Task A_conversion_to_MP4_of_a_file_without_a_guessed_label_is_one_step()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedWithConfig());
        var (script, calls) = StandIn(kit, RemuxedGuess());
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mp4));

        Assert.True(result.Success, result.Note);
        var log = Calls(calls);
        Assert.Equal(2, log.Length);   // the look for HEVC, the conversion
        Assert.Contains("-i " + file, log[1]);
        Assert.DoesNotContain(log, l => l.Contains(".part.mkv"));
    }

    [Fact]
    public async Task A_conversion_to_MP4_never_touches_a_file_that_has_the_temp_name_of_the_repaired_mkv()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        var source = UnfinishedNoConfig();
        File.WriteAllBytes(file, source);
        var other = kit.Dir.Combine("X.part.mkv");
        File.WriteAllText(other, "somebody else's file");
        var (script, _) = StandIn(kit, RemuxedGuess());
        await using var queue = new PostProcessQueue(() => script, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mp4));

        Assert.False(result.Success);
        Assert.Equal("Not converted: a file with the temp name is in the way", result.Note);
        Assert.Equal("somebody else's file", File.ReadAllText(other));
        Assert.Equal(source, File.ReadAllBytes(file));
        Assert.False(File.Exists(kit.Dir.Combine("X.part.mp4")));
        Assert.False(File.Exists(kit.Dir.Combine("X.mp4")));
    }

    // ---- the silence job repairs through the same step ----

    [Fact]
    public async Task The_repair_step_of_a_silence_job_labels_the_AAC_track_too()
    {
        using var kit = new RecorderKit();
        var file = kit.Dir.Combine("X.mkv");
        File.WriteAllBytes(file, UnfinishedNoConfig());
        var (script, _) = StandIn(kit, RemuxedGuess());
        var cutter = new FakeCutter();
        await using var queue = new PostProcessQueue(() => script, kit.Job, cutter: cutter);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Silence: new SilenceCutOptions(120, -50), Convert: false));

        Assert.True(result.Success, result.Note);
        AssertLabelFixed(RemuxedGuess(), File.ReadAllBytes(file));
    }
}

/// <summary>A real ffmpeg records a live MPEG-TS with ADTS AAC with the app's own arguments and is killed; then the app repairs the file. Skipped without ffmpeg.</summary>
[Trait("Category", "Integration")]
public class AacRepairIntegrationTests
{
    /// <summary>Records the live test stream to <paramref name="file"/> with <see cref="FfmpegArgs.Record"/> and kills ffmpeg once the file has some data.</summary>
    private static async Task RecordAndKill(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await using var server = new TestStreamServer();
        server.SetLive("/live/aac.live.ts");
        var psi = new ProcessStartInfo(TestTools.Ffmpeg!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var arg in FfmpegArgs.Record(server.Url("/live/aac.live.ts"), file, OutputFormat.Mkv)) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        try
        {
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            await JsonStoreTests.WaitFor(() => File.Exists(file) && new FileInfo(file).Length > 150_000, 40);
            Assert.False(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);   // our own process, by handle
            process.WaitForExit(10_000);
        }
    }

    private static byte[] Head(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[8192];
        return head.AsSpan(0, stream.Read(head, 0, head.Length)).ToArray();
    }

    /// <summary>Object type of the first 2-byte AAC config of an .mkv (63 A2 82 b0 b1), -1 when there is none.</summary>
    private static int MkvObjectType(string file)
    {
        var head = Head(file);
        for (var i = 0; i + 4 < head.Length; i++)
            if (head[i] == 0x63 && head[i + 1] == 0xA2 && head[i + 2] == 0x82) return head[i + 3] >> 3;
        return -1;
    }

    /// <summary>Object type of the AudioSpecificConfig in the esds box of an .mp4 (05 80 80 80 02 b0 b1), -1 when there is none.</summary>
    private static int Mp4ObjectType(string file)
    {
        var bytes = File.ReadAllBytes(file);
        ReadOnlySpan<byte> marker = [0x05, 0x80, 0x80, 0x80, 0x02];
        var at = bytes.AsSpan().IndexOf(marker);
        return at < 0 ? -1 : bytes[at + marker.Length] >> 3;
    }

    /// <summary>The CodecPrivate (63 A2, size, bytes) of the sound track in the header of an .mkv: the one with a size of 2 to 8 (the video one is longer). Null when there is none.</summary>
    private static byte[]? AudioConfig(string file)
    {
        var head = Head(file);
        for (var i = 0; i + 12 < head.Length; i++)
            if (head[i] == 0x63 && head[i + 1] == 0xA2 && head[i + 2] is >= 0x82 and <= 0x88) return head.AsSpan(i, 3 + (head[i + 2] & 0x7F)).ToArray();
        return null;
    }

    private static async Task<bool> Decodes(string file) =>
        (await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-v", "error", "-xerror", "-i", file, "-f", "null", "-"], TimeSpan.FromSeconds(60))).Success;

    private static async Task<PostProcessResult> Run(PostProcessJob job)
    {
        using var job2 = new ChildProcessJob();
        await using var queue = new PostProcessQueue(() => TestTools.Ffmpeg, job2);
        var done = new TaskCompletionSource<PostProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Finished += r => done.TrySetResult(r);
        queue.Enqueue(job);
        return await done.Task.WaitAsync(TimeSpan.FromMinutes(2));
    }

    [FfmpegFact]
    public async Task A_killed_recording_of_ADTS_AAC_is_repaired_with_the_label_AAC_LC()
    {
        using var dir = new TempDir();
        var file = dir.Combine("show.mkv");
        await RecordAndKill(file);

        // what a killed file looks like: no end, and no AAC config in the header
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
        Assert.Equal(-1, MkvObjectType(file));
        Assert.Equal([true], MatroskaAacLabel.FindGuessed(file)!);
        var unfinished = File.ReadAllBytes(file);

        var result = await Run(new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(file));
        Assert.Equal(2, MkvObjectType(file));   // AAC-LC, not ffmpeg's guess 4
        Assert.True(await Decodes(file));
        Assert.NotEqual(unfinished.Length, new FileInfo(file).Length);
        Assert.Empty(Directory.EnumerateFiles(dir.Path, "*.part.*"));
    }

    [FfmpegFact]
    public async Task A_killed_recording_converted_to_MP4_has_the_label_AAC_LC_too()
    {
        using var dir = new TempDir();
        var file = dir.Combine("show.mkv");
        await RecordAndKill(file);
        Assert.Equal([true], MatroskaAacLabel.FindGuessed(file)!);

        var result = await Run(new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mp4));

        Assert.True(result.Success, result.Note);
        Assert.Equal(dir.Combine("show.mp4"), result.FilePath);
        Assert.Equal(2, Mp4ObjectType(result.FilePath));
        Assert.True(await Decodes(result.FilePath));
        Assert.False(File.Exists(file));
        Assert.Empty(Directory.EnumerateFiles(dir.Path, "*.part.*"));
    }

    /// <summary>The guess that ffmpeg makes when it reads such a file is the wrong one: that is what the code has to undo (documents the problem).</summary>
    [FfmpegFact]
    public async Task ffmpegs_own_remux_of_such_a_file_holds_the_guess_LTP()
    {
        using var dir = new TempDir();
        var file = dir.Combine("show.mkv");
        await RecordAndKill(file);
        var copy = dir.Combine("plain.mkv");

        var run = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, FfmpegArgs.Remux(file, copy), TimeSpan.FromSeconds(60));

        Assert.True(run.Success, run.StdErr);
        Assert.Equal(4, MkvObjectType(copy));
    }

    /// <summary>
    /// Measured with the bundled ffmpeg 9.1: the decode check (exit code only) fails for a config the decoder cannot work with, but ffmpeg
    /// decodes AAC-LC sound with the label LC and with the label LTP alike, so no ffmpeg check can tell the right label from ffmpeg's wrong guess.
    /// The check therefore only guards against a label step that broke the file.
    /// </summary>
    [FfmpegFact]
    public async Task The_decode_check_catches_a_broken_config_but_cannot_tell_LC_from_LTP()
    {
        using var dir = new TempDir();
        var ts = dir.Combine("a.ts");
        var make = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", "3", "-c:a", "aac", "-ac", "2", "-f", "mpegts", ts], TimeSpan.FromSeconds(60));
        Assert.True(make.Success, make.StdErr);
        var good = dir.Combine("good.mkv");
        var remux = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, FfmpegArgs.Remux(ts, good), TimeSpan.FromSeconds(60));
        Assert.True(remux.Success, remux.StdErr);
        var bytes = File.ReadAllBytes(good);
        var at = bytes.AsSpan().IndexOf<byte>([0x63, 0xA2, 0x82]) + 3;
        Assert.Equal(0x11, bytes[at]);   // 48 kHz stereo AAC-LC, as ffmpeg writes it when it knows the config

        async Task<int> Check(byte first, byte second)
        {
            var copy = (byte[])bytes.Clone();
            copy[at] = first;
            copy[at + 1] = second;
            var path = dir.Combine($"t{first:X2}{second:X2}.mkv");
            File.WriteAllBytes(path, copy);
            var run = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, FfmpegArgs.AudioDecodeCheck(path), TimeSpan.FromSeconds(60));
            Assert.True(run.Started && !run.TimedOut);
            return run.ExitCode;
        }

        Assert.Equal(0, await Check(0x11, 0x90));   // LC
        Assert.Equal(0, await Check(0x21, 0x90));   // LTP: decodes just the same
        Assert.NotEqual(0, await Check(0x31, 0x90));   // object type 6: no decoder for it
        Assert.NotEqual(0, await Check(0x00, 0x00));   // nothing
    }

    [FfmpegFact]
    public async Task A_config_that_is_in_the_source_file_stays_as_it_is()
    {
        using var dir = new TempDir();
        var file = dir.Combine("show.mkv");
        // ffmpeg encodes the sound itself, so the header has the config; killed like a recording
        Directory.CreateDirectory(dir.Path);
        var psi = new ProcessStartInfo(TestTools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25", "-f", "lavfi", "-i", "sine=frequency=440",
            "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "1500k", "-c:a", "aac", "-f", "matroska", "-y", file,
        }) psi.ArgumentList.Add(arg);
        using (var process = Process.Start(psi)!)
        {
            try
            {
                process.BeginErrorReadLine();
                await JsonStoreTests.WaitFor(() => File.Exists(file) && new FileInfo(file).Length > 150_000, 40);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
        }
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
        Assert.Null(MatroskaAacLabel.FindGuessed(file));
        var before = AudioConfig(file);
        Assert.NotNull(before);

        var result = await Run(new PostProcessJob(Guid.NewGuid(), file, OutputFormat.Mkv, Repair: true));

        Assert.True(result.Success, result.Note);
        Assert.Equal(before, AudioConfig(file));
    }
}
