using System.Diagnostics;
using StreamRecorder.Repeats.Cli;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Proofs for the findings of the code review. Each test fails until its defect is fixed.</summary>
public sealed class ReviewFindingsTests : IDisposable
{
    // Inside the test output folder, so nothing is written outside the project.
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "review-" + Guid.NewGuid().ToString("N"));

    private static readonly string Ffmpeg = TestFfmpeg.FullPath;

    public ReviewFindingsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- Repeated material: the chunks jump between the copies and the segments fall apart ----

    [Fact]
    public void A_set_that_the_other_recording_holds_twice_is_still_found()
    {
        uint[] a = Noise(1, 6000);
        uint[] b = Join(Flip(a, 0.03, 20), Noise(50, 500), Flip(a, 0.03, 21), Noise(51, 500));

        PairMatch m = Compare(a, b);

        Assert.True(m.FractionA >= 0.95, $"all of A is in B, found {m.FractionA:0.00} in {m.Segments.Count} segments");
        Assert.Equal(PairKind.SameRecording, m.Kind);
    }

    [Fact]
    public void A_replay_is_a_repeat_also_when_the_earlier_set_played_it_often()
    {
        uint[] later = Noise(1, 6000);
        uint[] earlier = Join(Enumerable.Range(0, 6).Select(i => Join(Flip(later, 0.03, 20 + i), Noise(50 + i, 500))).ToArray());
        PairMatch m = Compare(earlier, later);
        var pair = new PairResult(1, 2, true, m.Verdict, m.SharedSecondsA, m.SharedSecondsB, m.FractionA, m.FractionB,
            m.SameOrder, m.MeanBitError, m.Segments) { ReverseSegments = m.ReverseSegments };
        SetInfo Set(int id, int items) =>
            new(id, "DJ", "x", "x", new DateTime(2026, 12, id), Seconds(items), SetStatus.Ok, null);

        SetRepeat repeat = RepeatAnalyzer.Analyze(
            [Set(1, earlier.Length), Set(2, later.Length)], [pair], new Dictionary<int, IReadOnlyList<Segment>>())[2];

        Assert.True(repeat.Level == RepeatLevel.Repeat, $"all of set 2 was played before, got {repeat.Level} {repeat.Fraction:0.00}");
    }

    [Fact]
    public void A_block_played_three_times_in_one_set_is_found_both_times()
    {
        uint[] block = Noise(1, 4000);
        int lag = Items(900);
        uint[] x = Join(Flip(block, 0.03, 1), Noise(2, lag - 4000), Flip(block, 0.03, 2), Noise(3, lag - 4000), Flip(block, 0.03, 3));

        double found = SetMatcher.FindSelfRepeats(new Fingerprint(x)).Sum(s => s.AEnd - s.AStart);

        Assert.True(found >= 0.95 * Seconds(8000), $"found {found:0} of {Seconds(8000):0} s");
    }

    // ---- Recording files ----

    [Fact]
    public async Task A_file_that_is_still_being_written_is_skipped()
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "DJ")).FullName;
        string file = Path.Combine(dj, "DJ - 2026-12-01 10-00-00.wav");
        var random = new Random(1);
        var second = new byte[11025 * 2];
        using var recording = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        recording.Write(WavHeader(sampleRate: 11025));
        void Record(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                random.NextBytes(second);
                recording.Write(second);
            }
            recording.Flush();
        }

        Record(20);
        await Task.Delay(TimeSpan.FromSeconds(5));
        Record(20); // written just now; the writer still has the file open

        ScanResult result = await ScanRunner.RunAsync(new ScanSettings
        {
            RecordingsFolder = Path.Combine(_folder),
            CacheDirectory = Path.Combine(_folder, "cache"),
            FfmpegPath = Ffmpeg,
            MinFileAge = TimeSpan.FromSeconds(3),
        });

        Assert.Equal(SetStatus.Skipped, Assert.Single(result.Report.Sets).Status);
    }

    private static byte[] WavHeader(int sampleRate)
    {
        var bytes = new MemoryStream();
        var w = new BinaryWriter(bytes);
        w.Write("RIFF"u8); w.Write(uint.MaxValue); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(sampleRate); w.Write(sampleRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(uint.MaxValue);
        return bytes.ToArray();
    }

    [FfmpegFact]
    public async Task Times_follow_the_recording_when_the_audio_has_a_gap()
    {
        // 20 s of audio with a 30 s hole in the timestamps after 10 s: the recording is 50 s long.
        string media = Path.Combine(_folder, "gap.mkv");
        await Make("-f", "lavfi", "-i", "anoisesrc=d=20:r=48000:seed=1", "-af", "asetpts=PTS+gte(T\\,10)*30/TB",
            "-c:a", "aac", media);
        string print = Path.Combine(_folder, "gap.fp");

        await new Fingerprinter(Ffmpeg).RunAsync(media, print);

        double seconds = (await Fingerprint.LoadAsync(print)).DurationSeconds;
        Assert.True(seconds > 45, $"the recording is 50 s long, the fingerprint covers {seconds:0.0} s");
    }

    [FfmpegFact]
    public async Task A_file_without_audio_gets_a_clear_message()
    {
        string media = Path.Combine(_folder, "video.mkv");
        await Make("-f", "lavfi", "-i", "testsrc=d=2:s=64x64", "-c:v", "mpeg4", media);

        FingerprintException error = await Assert.ThrowsAsync<FingerprintException>(
            () => new Fingerprinter(Ffmpeg).RunAsync(media, Path.Combine(_folder, "video.fp")));

        Assert.Contains("audio", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task Make(params string[] arguments)
    {
        var start = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. arguments])
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    // ---- Command line and summary ----

    [FfmpegFact]
    public async Task A_scan_where_every_file_fails_is_not_a_success()
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "rec", "DJ")).FullName;
        string file = Path.Combine(dj, "DJ - 2026-12-01 10-00-00.mkv");
        await File.WriteAllBytesAsync(file, []);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));

        int code = await new ScanCommand().RunAsync(
        [
            Path.Combine(_folder, "rec"), "--ffmpeg", Ffmpeg,
            "--cache", Path.Combine(_folder, "cache"), "--out", Path.Combine(_folder, "out"),
        ], CancellationToken.None);

        Assert.NotEqual(0, code); // a script would open "0 of 0 sets are repeats"
    }

    [Fact]
    public void A_dj_without_a_checked_set_is_not_listed_as_without_repeats()
    {
        var failed = new SetInfo(1, "Broken DJ", "a.mkv", "a.mkv", new DateTime(2026, 12, 1), 0, SetStatus.Error, "x");
        var report = new ScanReport(DateTime.UtcNow, "x", new MatchOptions(), [failed], [], []);

        Assert.DoesNotContain(ScanCommand.Summary(report),
            line => line.StartsWith("No repeats:", StringComparison.Ordinal) && line.Contains("Broken DJ"));
    }

    [Fact]
    public void Console_counts_repeats_like_the_report_does()
    {
        // The html headline and the README count Repeat and MostlyRepeat only.
        var set = new SetInfo(1, "DJ", "a.mkv", "a.mkv", new DateTime(2026, 12, 1), 1000, SetStatus.Ok, null)
        {
            Repeat = new SetRepeat(RepeatLevel.PartlyRepeat, 200, 0.2, 200, 0, [], []),
        };
        var report = new ScanReport(DateTime.UtcNow, "x", new MatchOptions(), [set], [], []);

        Assert.DoesNotContain(ScanCommand.Summary(report), line => line.Contains("1 repeat)"));
    }

    [Fact]
    public async Task An_empty_path_option_is_a_usage_error()
    {
        string file = Path.Combine(_folder, "a.wav");
        await File.WriteAllBytesAsync(file, []);

        await Assert.ThrowsAsync<UsageException>(() =>
            new CompareCommand().RunAsync([file, file, "--cache", ""], CancellationToken.None));
    }
}
