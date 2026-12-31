using System.Diagnostics;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats.Cli.Report;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>File age, gaps that are too long, paths in messages and warnings.</summary>
public sealed class LastFixesTests : IDisposable
{
    // Inside the test output folder, so nothing is written outside the project.
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "last-" + Guid.NewGuid().ToString("N"));

    private static readonly string Ffmpeg = TestFfmpeg.FullPath;

    public LastFixesTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(0, true)]
    [InlineData(-10, true)]
    [InlineData(-16, false)]
    [InlineData(10, true)]
    [InlineData(16, false)] // a wrong clock: not skipped for ever
    [InlineData(525600, false)]
    public void A_file_is_too_new_for_15_minutes(int writtenMinutesFromNow, bool tooNew)
    {
        string file = Path.Combine(_folder, "a.mkv");
        File.WriteAllText(file, "x");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(writtenMinutesFromNow));

        Assert.Equal(tooNew, RecordingFile.IsStillRecording(file, ScanSettings.DefaultMinFileAge));
    }

    [FfmpegFact]
    public async Task A_scan_skips_a_new_file_but_not_one_dated_in_the_future()
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "rec", "DJ")).FullName;
        string young = Path.Combine(dj, "DJ - 2026-12-01 10-00-00.wav"), future = Path.Combine(dj, "DJ - 2026-12-02 10-00-00.wav");
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:seed=11", young);
        File.Copy(young, future);
        File.SetLastWriteTimeUtc(young, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(future, DateTime.UtcNow.AddDays(30));

        ScanResult result = await Scan(Path.Combine(_folder, "rec"), Path.Combine(_folder, "cache"));

        Assert.Equal([SetStatus.Skipped, SetStatus.Ok], result.Report.Sets.Select(s => s.Status));
        Assert.Equal("Too new (still recording or being finished).", result.Report.Sets[0].Error);
    }

    [FfmpegTheory]
    [InlineData(3600, null)]
    [InlineData(7200, "The recording has a gap that is too long.")]
    public async Task A_gap_is_filled_completely_or_the_set_is_an_error(int gap, string? error)
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "rec", "DJ")).FullName;
        string media = Path.Combine(dj, "DJ - 2026-12-01 10-00-00.mkv");
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:r=48000:seed=12",
            "-af", FormattableString.Invariant($"asetpts=PTS+gte(T\\,10)*{gap}/TB"), "-c:a", "aac", media);
        File.SetLastWriteTimeUtc(media, DateTime.UtcNow.AddDays(-1));
        string cache = Path.Combine(_folder, "cache");

        SetInfo set = Assert.Single((await Scan(Path.Combine(_folder, "rec"), cache)).Report.Sets);

        Assert.Equal(error, set.Error);
        Assert.Equal(error is null ? 2 : 0, Directory.GetFiles(cache).Length);   // the fingerprint and its ".sound"
        if (error is null)
            Assert.InRange(set.DurationSeconds, gap + 10, gap + 21);
    }

    [Theory]
    [InlineData("Error opening '//srv/share/dir/f.mkv': bad", "Error opening 'f.mkv': bad")]
    [InlineData("//srv/share: not found", "network path: not found")]
    [InlineData(@"\\srv\share/dir\f.mkv: bad", "f.mkv: bad")]
    [InlineData(@"\\nas\DJ's Music\a set.mkv: bad", "a set.mkv: bad")]
    [InlineData("//nas/DJ's Music/sets/a.mkv: bad", "a.mkv: bad")]
    [InlineData(@"'\\nas\share\a.mkv' and '\\nas\share\b.mkv': bad", "'a.mkv' and 'b.mkv': bad")]
    [InlineData("see https://example.org/a/b and file:///x/y", "see https://example.org/a/b and file:///x/y")]
    public void Network_paths_are_shortened_in_both_places(string line, string shown)
    {
        Assert.Equal(shown, ReportData.Clean(line));
        Assert.Equal(shown, FfmpegRunner.Clean(line, []));
    }

    [Fact]
    public void A_leading_number_starts_no_list()
    {
        Assert.Equal(@"1\) x", MarkdownReport.Escape("1) x"));
        Assert.Equal(@"12\. x (1)", MarkdownReport.Escape("12. x (1)"));
    }

    [Fact]
    public void A_warning_is_named_in_the_summary_and_counted_in_the_short_report()
    {
        var set = new SetInfo(1, "DJ", "a.mkv", "a.mkv", new DateTime(2026, 12, 1), 3600, SetStatus.Ok, null);
        ScanReport Report(string? warning) => new(
            DateTime.UtcNow, "x", new MatchOptions(), [set with { Warning = warning }], [], []);

        Assert.Contains("Warning: a.mkv  Only a part.", ScanCommand.Summary(Report("Only a part.")));
        Assert.Contains("Sets with a warning: 1 (see report.html).", MarkdownReport.Render(Report("Only a part.")));
        Assert.DoesNotContain(ScanCommand.Summary(Report(null)), line => line.StartsWith("Warning", StringComparison.Ordinal));
        Assert.DoesNotContain("warning", MarkdownReport.Render(Report(null)));
    }

    private Task<ScanResult> Scan(string recordings, string cache) => ScanRunner.RunAsync(new ScanSettings
    {
        RecordingsFolder = recordings,
        CacheDirectory = cache,
        FfmpegPath = Ffmpeg,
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
