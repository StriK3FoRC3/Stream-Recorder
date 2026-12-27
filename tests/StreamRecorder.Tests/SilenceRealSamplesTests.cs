using System.Diagnostics;
using StreamRecorder.Engine;
using Xunit.Abstractions;

namespace StreamRecorder.Tests;

/// <summary>A test that needs the real recordings: the env var SR_SAMPLES must point to the folder that holds them. Skipped otherwise.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SamplesFactAttribute : FactAttribute
{
    public SamplesFactAttribute()
    {
        if (TestTools.Ffmpeg == null) Skip = "tools\\ffmpeg\\ffmpeg.exe is missing";
        else if (SilenceRealSamplesTests.SamplesFolder == null) Skip = "SR_SAMPLES does not point to a folder";
    }
}

/// <summary>
/// The silence cutter on real recordings made by this app (about 1.5 GB in total): SR_SAMPLES = the folder with real-mixed-19min.mkv,
/// real-silent-5min.mkv and real-music-5min.mkv. The files are copied into a work folder first (SR_WORK, default: the system temp folder);
/// the samples themselves are only read.
/// </summary>
[Trait("Category", "Integration")]
public class SilenceRealSamplesTests(ITestOutputHelper output)
{
    internal static string? SamplesFolder =>
        Environment.GetEnvironmentVariable("SR_SAMPLES") is { Length: > 0 } folder && Directory.Exists(folder) ? folder : null;

    private static string WorkFolder =>
        Environment.GetEnvironmentVariable("SR_WORK") is { Length: > 0 } folder ? folder : Path.GetTempPath();

    private static readonly SilenceCutOptions Options = new(120, -50);

    /// <summary>Copies a sample into a fresh folder (its name is the recording's name) and returns the path.</summary>
    private static string Copy(string sample, out string folder)
    {
        folder = Path.Combine(WorkFolder, "sr-silence-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "Sample - 2026-12-15 10-00-00.mkv");
        File.Copy(Path.Combine(SamplesFolder!, sample), file);
        return file;
    }

    private static async Task<string> Info(string file) =>
        (await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-i", file], TimeSpan.FromSeconds(60))).StdErr;

    [SamplesFact]
    public async Task The_mixed_recording_loses_its_two_silent_blocks()
    {
        var source = Copy("real-mixed-19min.mkv", out var folder);
        try
        {
            var target = Path.Combine(folder, "cut.part.mkv");
            var cutter = new SilenceCutter();
            var watch = Stopwatch.StartNew();
            var result = await cutter.CutAsync(TestTools.Ffmpeg!, source, target, Options, CancellationToken.None);
            watch.Stop();
            output.WriteLine($"mixed: {result.Kind}, removed {result.RemovedSeconds:0.0} s, new length {result.NewDurationSeconds:0.0} s, {result.NewBytes / 1048576.0:0.0} MB, cuts {result.Cuts}, took {watch.Elapsed.TotalSeconds:0.0} s, reason {result.Reason}");

            Assert.Equal(SilenceCutKind.Cut, result.Kind);
            Assert.Equal(2, result.Cuts);
            // kept: about 151-635 s and 1054 s to the end = 9.4 min; a part starts on the key frame before it (1 s apart in this recording)
            Assert.InRange(result.NewDurationSeconds, 560, 580);
            Assert.True(File.Exists(target));
            Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));   // the temp folder is gone
            Assert.Equal(MatroskaState.Finished, MatroskaCheck.Inspect(target));
            Assert.Contains("Duration: 00:09:", await Info(target));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [SamplesFact]
    public async Task The_silent_recording_is_reported_as_silent_and_nothing_is_written()
    {
        var source = Copy("real-silent-5min.mkv", out var folder);
        try
        {
            var target = Path.Combine(folder, "cut.part.mkv");
            var watch = Stopwatch.StartNew();
            var result = await new SilenceCutter().CutAsync(TestTools.Ffmpeg!, source, target, Options, CancellationToken.None);
            watch.Stop();
            output.WriteLine($"silent: {result.Kind}, took {watch.Elapsed.TotalSeconds:0.0} s");

            Assert.Equal(SilenceCutKind.Silent, result.Kind);
            Assert.False(File.Exists(target));
            Assert.False(Directory.Exists(SilenceCutter.TempFolderFor(source)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [SamplesFact]
    public async Task The_music_recording_has_nothing_to_cut()
    {
        var source = Copy("real-music-5min.mkv", out var folder);
        try
        {
            var target = Path.Combine(folder, "cut.part.mkv");
            var watch = Stopwatch.StartNew();
            var result = await new SilenceCutter().CutAsync(TestTools.Ffmpeg!, source, target, Options, CancellationToken.None);
            watch.Stop();
            output.WriteLine($"music: {result.Kind}, took {watch.Elapsed.TotalSeconds:0.0} s");

            Assert.Equal(SilenceCutKind.NothingToCut, result.Kind);
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
