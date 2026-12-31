using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

public class LibraryTests
{
    [Fact]
    public void Cache_key_changes_with_size_and_write_time()
    {
        var time = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        string key = FingerprintCache.Key(@"C:\a\x.mkv", 100, time);

        Assert.Equal(32, key.Length);
        Assert.Equal(key, FingerprintCache.Key(@"c:\A\X.MKV", 100, time));
        Assert.NotEqual(key, FingerprintCache.Key(@"C:\a\x.mkv", 101, time));
        Assert.NotEqual(key, FingerprintCache.Key(@"C:\a\x.mkv", 100, time.AddTicks(1)));
        Assert.NotEqual(key, FingerprintCache.Key(@"C:\a\y.mkv", 100, time));
    }

    [Theory]
    [InlineData("DJ Moonwave - 2026-12-16 18-00-01.mkv")]
    [InlineData("VelvetPaws ^ω^ - 2026-12-16 18-00-01.mkv")]
    [InlineData("Pixel` - 2026-12-16 18-00-01.mkv")]
    [InlineData("a - b (2) - 2026-12-16 18-00-01.mp4")]
    public void Start_time_comes_from_the_file_name(string name)
    {
        Assert.Equal(new DateTime(2026, 12, 16, 18, 0, 1), LibraryScanner.ParseStartTime(name, DateTime.MinValue));
    }

    [Theory]
    [InlineData("set.mkv")]
    [InlineData("DJ - 2026-13-40 18-00-01.mkv")]
    [InlineData("DJ - 2026-12-16 18-00-01 copy.mkv")]
    public void Other_names_use_the_fallback(string name)
    {
        var fallback = new DateTime(2000, 1, 2);
        Assert.Equal(fallback, LibraryScanner.ParseStartTime(name, fallback));
    }

    [Fact]
    public async Task Scanner_finds_media_files_and_takes_the_dj_from_the_folder()
    {
        // Inside the test output folder, so nothing is written outside the project.
        string root = Path.Combine(AppContext.BaseDirectory, "scan-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(root, "VelvetPaws ^ω^", "VelvetPaws ^ω^ - 2026-12-02 10-00-00.mkv");
            Write(root, "VelvetPaws ^ω^", "VelvetPaws ^ω^ - 2026-12-01 10-00-00.MKV");
            Write(root, "Pixel`", "Pixel` - 2026-12-03 10-00-00.opus");
            Write(root, "Pixel`", "notes.txt");

            IReadOnlyList<MediaFile> files = await LibraryScanner.ScanAsync(root);

            Assert.Equal(["Pixel`", "VelvetPaws ^ω^", "VelvetPaws ^ω^"], files.Select(f => f.Dj));
            Assert.Equal([3, 1, 2], files.Select(f => f.Started.Day));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static void Write(string root, string dj, string file)
        {
            Directory.CreateDirectory(Path.Combine(root, dj));
            File.WriteAllText(Path.Combine(root, dj, file), "x");
        }
    }

    [Fact]
    public void Groups_join_same_sets_of_one_dj()
    {
        SetInfo[] sets = Enumerable.Range(1, 5)
            .Select(id => new SetInfo(id, "DJ", $"{id}.mkv", $"{id}.mkv", default, 100, SetStatus.Ok, null))
            .ToArray();
        PairResult[] pairs =
        [
            Pair(1, 2, Verdict.SameSet),
            Pair(2, 3, Verdict.SameSet),
            Pair(5, 3, Verdict.Contained), // 5 is short and inside 3: that does not join them
            Pair(4, 5, Verdict.LargeOverlap),
            Pair(1, 4, Verdict.SameSet) with { SameDj = false },
        ];

        DjGroup group = Assert.Single(ScanRunner.Group(sets, pairs));
        Assert.Equal([1, 2, 3], group.SetIds);

        static PairResult Pair(int a, int b, Verdict verdict) => new(a, b, true, verdict, 0, 0, 0, 0, true, 0, []);
    }

    [Fact]
    public void Report_has_the_new_names_and_reads_old_reports()
    {
        var repeat = new SetRepeat(
            RepeatLevel.MostlyRepeat, 5, 0.5, 4, 1,
            [new RepeatRange(0, 4, RangeKind.Earlier), new RepeatRange(6, 7, RangeKind.Within)],
            [new RepeatSource(1, 4, PairKind.SameRecording)]);
        var set = new SetInfo(2, "DJ", "b.mkv", "b.mkv", new DateTime(2026, 12, 2), 10, SetStatus.Ok, null) { Repeat = repeat };
        var pair = new PairResult(1, 2, true, Verdict.SameSet, 4, 4, 0.4, 0.4, true, 0.02, [new Segment(0, 100, 0, 102, 0.02)])
        {
            Kind = PairKind.SameRecording,
            ReverseSegments = [new Segment(0, 100, 0, 99, 0.02)],
        };
        var report = new ScanReport(DateTime.UtcNow, @"C:\rec", new MatchOptions(), [set], [pair], []);

        string json = JsonReport.Serialize(report);

        foreach (string part in (string[])
                 ["\"reverseSegments\"", "\"speedPercent\": 2", "\"speedPercent\": -1", "\"kind\": \"SameRecording\"",
                  "\"repeat\"", "\"level\": \"MostlyRepeat\"", "\"repeatedSeconds\": 5", "\"fraction\": 0.5",
                  "\"fromEarlierSeconds\": 4", "\"withinSetSeconds\": 1", "\"ranges\"", "\"kind\": \"earlier\"",
                  "\"kind\": \"within\"", "\"sources\"", "\"setId\": 1", "\"minOverlapSeconds\"", "\"minSelfLagSeconds\""])
            Assert.Contains(part, json);
        Assert.Equal(json, JsonReport.Serialize(JsonReport.Deserialize(json)));

        // A report from before these fields existed.
        ScanReport old = JsonReport.Deserialize("""
            { "generatedUtc": "2026-12-29T10:00:00Z", "recordingsFolder": "x", "options": {},
              "sets": [ { "id": 1, "dj": "DJ", "file": "a", "path": "a", "started": "2026-12-01T00:00:00",
                          "durationSeconds": 10, "status": "ok", "error": null } ],
              "pairs": [ { "a": 1, "b": 2, "sameDj": true, "verdict": "SameSet", "sharedSecondsA": 1, "sharedSecondsB": 1,
                           "fractionA": 1, "fractionB": 1, "sameOrder": true, "meanBitError": 0, "segments": [] } ],
              "groups": [] }
            """);
        Assert.Null(old.Sets[0].Repeat);
        Assert.Empty(old.Pairs[0].ReverseSegments);
    }

    [Fact]
    public void Report_uses_the_stable_names_and_reads_back()
    {
        var report = new ScanReport(
            DateTime.UtcNow,
            @"C:\rec",
            new MatchOptions(),
            [new SetInfo(1, "Pixel`", "a.mkv", @"C:\rec\a.mkv", new DateTime(2026, 12, 1), 10, SetStatus.Skipped, "x")],
            [new PairResult(1, 2, true, Verdict.SameSet, 1, 2, 0.8, 0.9, true, 0.02, [new Segment(1, 2, 3, 4, 0.02)])],
            [new DjGroup("Pixel`", [1, 2])]);

        string json = JsonReport.Serialize(report);

        foreach (string part in (string[])
                 ["\"generatedUtc\"", "\"recordingsFolder\"", "\"options\"", "\"maxChunkBer\"", "\"sets\"", "\"durationSeconds\"",
                  "\"status\": \"skipped\"", "\"pairs\"", "\"sameDj\"", "\"verdict\": \"SameSet\"", "\"sharedSecondsA\"",
                  "\"fractionB\"", "\"sameOrder\"", "\"meanBitError\"", "\"aStart\"", "\"bEnd\"", "\"bitError\"", "\"setIds\""])
            Assert.Contains(part, json);
        Assert.Equal(json, JsonReport.Serialize(JsonReport.Deserialize(json)));
    }
}
