using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using StreamRecorder.Repeats.Cli;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Files, the command line and the ffmpeg calls.</summary>
public sealed class SafetyTests : IDisposable
{
    // Inside the test output folder, so nothing is written outside the project.
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "safety-" + Guid.NewGuid().ToString("N"));

    private static readonly string Ffmpeg = TestFfmpeg.FullPath;

    public SafetyTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [FfmpegFact]
    public async Task A_manifest_or_script_with_a_media_name_opens_no_other_file()
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "rec", "DJ")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(_folder, "ok")).FullName;
        string cache = Path.Combine(_folder, "cache");
        await Make("-f", "lavfi", "-i", "anoisesrc=d=60:seed=2", "-c:a", "aac",
            "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "1000000",
            Path.Combine(other, "frag.mp4"));
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:seed=3", "-c:a", "aac", "-f", "mpegts", Path.Combine(dj, "seg.bin"));
        await File.WriteAllTextAsync(Path.Combine(dj, "DJ - 2026-12-01 10-00-00.mp4"),
            """<?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" """ +
            """mediaPresentationDuration="PT60S" profiles="urn:mpeg:dash:profile:isoff-on-demand:2011"><Period>""" +
            """<AdaptationSet mimeType="audio/mp4"><Representation id="1" bandwidth="128000" mimeType="audio/mp4" """ +
            """codecs="mp4a.40.2"><BaseURL>../../ok/frag.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>""");
        await File.WriteAllTextAsync(Path.Combine(dj, "DJ - 2026-12-02 10-00-00.mkv"), "ffconcat version 1.0\nfile seg.bin\n");

        ScanResult result = await Scan(Path.Combine(_folder, "rec"), cache);

        Assert.Equal(2, result.Report.Sets.Count);
        Assert.All(result.Report.Sets, set =>
        {
            Assert.Equal(SetStatus.Error, set.Status);
            Assert.DoesNotContain(_folder, set.Error, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Empty(Directory.Exists(cache) ? Directory.GetFiles(cache) : []);
    }

    [FfmpegTheory]
    [InlineData("a.mkv")]
    [InlineData("a.m4a")]
    [InlineData("a.mp3")]
    public async Task Normal_media_files_still_give_a_fingerprint(string name)
    {
        string media = Path.Combine(_folder, name);
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:seed=4", media);
        string print = media + ".fp";

        await new Fingerprinter(Ffmpeg).RunAsync(media, print);

        Assert.InRange((await Fingerprint.LoadAsync(print)).DurationSeconds, 16, 21);
    }

    [FfmpegFact]
    public async Task A_late_start_of_the_audio_becomes_silence()
    {
        string media = Path.Combine(_folder, "late.mkv");
        await Make("-f", "lavfi", "-i", "testsrc=d=50:s=64x64:r=5", "-itsoffset", "30",
            "-f", "lavfi", "-i", "anoisesrc=d=20:seed=5", "-c:v", "mpeg4", "-c:a", "aac", media);
        string print = media + ".fp";

        await new Fingerprinter(Ffmpeg).RunAsync(media, print);

        Assert.InRange((await Fingerprint.LoadAsync(print)).DurationSeconds, 45, 51);
    }

    [FfmpegTheory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_broken_cache_file_is_written_again(int length)
    {
        string media = Path.Combine(_folder, "a.wav");
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:seed=6", media);
        string directory = Path.Combine(_folder, "cache");
        var cache = new FingerprintCache(directory, new Fingerprinter(Ffmpeg));
        await cache.GetAsync(media);
        string file = Assert.Single(Directory.GetFiles(directory, "*.fp"));
        await File.WriteAllBytesAsync(file, new byte[length]);

        (Fingerprint print, bool cached) = await cache.GetAsync(media);

        Assert.False(cached);
        Assert.True(print.Length > 0);
        Assert.Equal(print.Length * sizeof(uint), new FileInfo(file).Length);
    }

    [Fact]
    public async Task A_scan_deletes_old_temp_files()
    {
        string cache = Directory.CreateDirectory(Path.Combine(_folder, "cache")).FullName;
        // The names the cache makes, and a file of someone else in the same folder.
        string Temp() => Path.Combine(cache, $"{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp");
        string old = Temp(), young = Temp(), foreign = Path.Combine(cache, "my notes.tmp");
        foreach (string file in (string[])[old, young, foreign])
        {
            await File.WriteAllTextAsync(file, "x");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-25));
        }
        File.SetLastWriteTimeUtc(young, DateTime.UtcNow.AddHours(-23));

        await Scan(Directory.CreateDirectory(Path.Combine(_folder, "rec")).FullName, cache);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(young));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public void The_recording_probe_blocks_no_writing_renaming_or_deleting()
    {
        string file = Path.Combine(_folder, "a.mkv"), moved = Path.Combine(_folder, "b.mkv");
        File.WriteAllText(file, "x");

        using SafeFileHandle probe = RecordingFile.Open(file);
        // Like a recorder: it writes and lets others only read.
        using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read))
            writer.WriteByte(1);
        File.Move(file, moved);
        File.Delete(moved);

        Assert.False(File.Exists(file));
    }

    [Fact]
    public void An_ffmpeg_error_line_holds_no_path()
    {
        // Longer than the line limit: cut first, the path would no longer be recognised.
        string media = Path.Combine(_folder, new string('a', 300), new string('b', 300), "set.mkv");

        Assert.Equal("set.mkv: Invalid data", FfmpegRunner.Clean($"{media}: Invalid data", ["-i", media]));
        Assert.Equal(
            "Error opening 'a set.mkv': bad",
            FfmpegRunner.Clean(@"Error opening '\\nas\My Music\DJ sets\a set.mkv': bad", []));
        Assert.Equal("network path: not found", FfmpegRunner.Clean(@"\\nas\music: not found", []));
        Assert.Equal(500, FfmpegRunner.Clean(new string('x', 900), []).Length);
    }

    [FfmpegFact]
    public async Task Audio_after_the_cap_is_not_read()
    {
        // 10 s of audio, then a jump to more than 24 hours.
        string media = Path.Combine(_folder, "jump.mkv");
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:r=48000:seed=7", "-af", "asetpts=PTS+gte(T\\,10)*100000/TB",
            "-c:a", "aac", media);
        string print = media + ".fp";

        await new Fingerprinter(Ffmpeg).RunAsync(media, print);

        Assert.InRange((await Fingerprint.LoadAsync(print)).DurationSeconds, 5, 11);
    }

    [Fact]
    public void A_fingerprint_that_reached_the_cap_gets_a_warning()
    {
        static Fingerprint Long(double seconds) => new(new uint[(int)(seconds * Fingerprint.ItemsPerSecond)]);

        Assert.Equal("Only the first 24 hours were checked.", Fingerprinter.Warning(Long(Fingerprinter.MaxAudioSeconds - 3)));
        Assert.Null(Fingerprinter.Warning(Long(Fingerprinter.MaxAudioSeconds - 60)));
        string json = JsonReport.Serialize(new ScanReport(DateTime.UtcNow, "x", new MatchOptions(),
            [new SetInfo(1, "DJ", "a.mkv", "a.mkv", default, 1, SetStatus.Ok, null) { Warning = "w" }], [], []));
        Assert.Contains("\"warning\": \"w\"", json);
    }

    [Fact]
    public async Task A_stored_error_holds_no_local_path()
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "rec", "DJ")).FullName;
        string media = Path.Combine(dj, "DJ - 2026-12-01 10-00-00.mkv");
        await File.WriteAllTextAsync(media, "x");
        File.SetLastWriteTimeUtc(media, DateTime.UtcNow.AddDays(-1));
        string cache = Path.Combine(_folder, "cache");
        await File.WriteAllTextAsync(cache, "a file where the cache folder should be");

        ScanResult result = await Scan(Path.Combine(_folder, "rec"), cache);

        Assert.Equal("Could not read or write a file.", Assert.Single(result.Report.Sets).Error);
    }

    [Fact]
    public void Io_and_access_errors_get_a_short_reason()
    {
        string path = Path.Combine(_folder, "a.mkv");

        Assert.Equal("File is in use.", ScanRunner.Reason(new IOException(path, unchecked((int)0x80070020))));
        Assert.Equal("No access.", ScanRunner.Reason(new UnauthorizedAccessException(path)));
        Assert.Equal("File not found.", ScanRunner.Reason(new FileNotFoundException(path)));
        Assert.Equal("File not found.", ScanRunner.Reason(new DirectoryNotFoundException(path)));
    }

    [Fact]
    public async Task A_report_that_is_too_large_is_refused()
    {
        string file = Path.Combine(_folder, "report.json");
        await File.WriteAllTextAsync(file, new string(' ', 11));

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
            () => new ReportCommand(maxBytes: 10).RunAsync([file], CancellationToken.None));

        Assert.Contains("too large", error.Message);
    }

    [FfmpegFact]
    public void Ffmpeg_from_the_variable_needs_a_full_path()
    {
        Arguments none = Arguments.Parse([], ["--ffmpeg"]);

        UsageException error = Assert.Throws<UsageException>(() => Locations.Ffmpeg(none, "ffmpeg.exe"));

        Assert.Contains("full path", error.Message);
        Assert.Equal(Path.GetFullPath(Ffmpeg), Locations.Ffmpeg(none, Ffmpeg));
    }

    [Fact]
    public async Task Ffmpeg_must_be_an_exe_file_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        string script = Path.Combine(_folder, "ffmpeg.cmd");
        await File.WriteAllTextAsync(script, "@echo off");

        UsageException option = Assert.Throws<UsageException>(
            () => Locations.Ffmpeg(Arguments.Parse(["--ffmpeg", script], ["--ffmpeg"]), null));
        UsageException variable = Assert.Throws<UsageException>(
            () => Locations.Ffmpeg(Arguments.Parse([], ["--ffmpeg"]), script));

        Assert.Equal("ffmpeg must be an .exe file.", option.Message);
        Assert.Equal("ffmpeg must be an .exe file.", variable.Message);
    }

    private Task<ScanResult> Scan(string recordings, string cache) => ScanRunner.RunAsync(new ScanSettings
    {
        RecordingsFolder = recordings,
        CacheDirectory = cache,
        FfmpegPath = Ffmpeg,
        MinFileAge = TimeSpan.Zero,
    });

    private static async Task Make(params string[] arguments)
    {
        var start = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. arguments])
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
}
