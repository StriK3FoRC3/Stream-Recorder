using System.Diagnostics;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Recorder parts that need no real tool: formats, arguments, missing programs, KeepAwake, queue rules.</summary>
public class RecorderTests
{
    [Theory]
    [InlineData(SourceKind.Direct, OutputFormat.Mkv, ".mkv")]
    [InlineData(SourceKind.Direct, OutputFormat.Mp4, ".mkv")]   // converted afterwards
    [InlineData(SourceKind.Direct, OutputFormat.Ts, ".ts")]
    [InlineData(SourceKind.Page, OutputFormat.Mkv, ".ts")]      // streamlink always writes .ts
    [InlineData(SourceKind.Page, OutputFormat.Mp4, ".ts")]
    [InlineData(SourceKind.Page, OutputFormat.Ts, ".ts")]
    public void Recorders_write_mkv_or_ts(SourceKind kind, OutputFormat format, string extension) =>
        Assert.Equal(extension, RecordingFormats.Extension(kind, format));

    [Theory]
    [InlineData(SourceKind.Direct, OutputFormat.Mkv, false)]
    [InlineData(SourceKind.Direct, OutputFormat.Mp4, true)]
    [InlineData(SourceKind.Direct, OutputFormat.Ts, false)]
    [InlineData(SourceKind.Page, OutputFormat.Mkv, true)]
    [InlineData(SourceKind.Page, OutputFormat.Mp4, true)]
    [InlineData(SourceKind.Page, OutputFormat.Ts, false)]
    public void Conversion_is_needed_when_the_file_is_not_in_the_chosen_format(SourceKind kind, OutputFormat format, bool needed) =>
        Assert.Equal(needed, RecordingFormats.NeedsConversion(kind, format));

    [Theory]
    [InlineData(@"C:\r\a.MKV", OutputFormat.Mkv)]
    [InlineData(@"C:\r\a.mp4", OutputFormat.Mp4)]
    [InlineData(@"C:\r\a.Ts", OutputFormat.Ts)]
    [InlineData(@"C:\r\a.part.mp4", OutputFormat.Mp4)]
    public void Format_comes_from_the_extension(string path, OutputFormat format) =>
        Assert.Equal(format, RecordingFormats.FromPath(path));

    [Fact]
    public void Default_timeouts_are_the_spec_values()
    {
        var t = RecorderTimeouts.Default;
        Assert.Equal(TimeSpan.FromSeconds(30), t.StartWindow);
        Assert.Equal(TimeSpan.FromSeconds(45), t.Stall);
        Assert.Equal(TimeSpan.FromSeconds(10), t.StopWait);
        Assert.Equal(TimeSpan.FromSeconds(1), t.Tick);
        Assert.Equal(15, t.ReconnectDelayMax);
    }

    [Fact]
    public void Streamlink_arguments_follow_the_spec()
    {
        var args = StreamlinkRecorder.BuildArgs("https://www.twitch.tv/some dj", @"C:\app\tools\ffmpeg\ffmpeg.exe", @"C:\rec\a b.ts");

        Assert.Equal(
        [
            "--loglevel", "info", "--progress", "no", "--force", "--retry-open", "3",
            "--stream-segment-attempts", "5", "--stream-segment-timeout", "20", "--stream-timeout", "60",
            "--ffmpeg-ffmpeg", @"C:\app\tools\ffmpeg\ffmpeg.exe",
            "--output", @"C:\rec\a b.ts", "https://www.twitch.tv/some dj", "best",
        ], args);
        Assert.DoesNotContain("--twitch-disable-ads", args);
    }

    [Fact]
    public void Streamlink_output_path_escapes_template_braces()
    {
        var args = StreamlinkRecorder.BuildArgs("https://twitch.tv/x", null, @"C:\rec\DJ {Kai\DJ {author} x}.ts");
        Assert.Equal(@"C:\rec\DJ {{Kai\DJ {{author}} x}}.ts", args[args.IndexOf("--output") + 1]);
    }

    [Fact]
    public void Streamlink_arguments_leave_out_the_ffmpeg_flag_when_ffmpeg_is_unknown() =>
        Assert.DoesNotContain("--ffmpeg-ffmpeg", StreamlinkRecorder.BuildArgs("https://twitch.tv/x", null, "a.ts"));

    [Fact]
    public async Task A_missing_tool_gives_a_failed_session_at_once()
    {
        using var kit = new RecorderKit();
        var backend = new RecorderBackend(kit.Paths, () => null, () => null, kit.Job, kit.Timeouts);
        using var log = kit.Log.OpenRecording("x");

        using var ffmpeg = backend.Start(new RecordingRequest(Guid.NewGuid(), "http://127.0.0.1:1/a.ts", SourceKind.Direct,
            kit.Dir.Combine("a.mkv"), OutputFormat.Mkv, DateTime.UtcNow, log), _ => { });
        using var streamlink = backend.Start(new RecordingRequest(Guid.NewGuid(), "https://twitch.tv/x", SourceKind.Page,
            kit.Dir.Combine("b.ts"), OutputFormat.Mkv, DateTime.UtcNow, log), _ => { });

        var first = await ffmpeg.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await streamlink.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionEnd.Failed, first.End);
        Assert.Equal("FFmpeg not found", first.LastError);
        Assert.Equal(SessionEnd.Failed, second.End);
        Assert.Equal("Streamlink not found", second.LastError);
        await ffmpeg.StopAsync();   // stopping a finished session is fine
    }

    [Fact]
    public async Task A_program_that_cannot_start_gives_a_failed_session()
    {
        using var kit = new RecorderKit();
        using var log = kit.Log.OpenRecording("x");
        var request = new RecordingRequest(Guid.NewGuid(), "http://127.0.0.1:1/a.ts", SourceKind.Direct,
            kit.Dir.Combine("a.mkv"), OutputFormat.Mkv, DateTime.UtcNow, log);

        var recorder = new FfmpegRecorder(kit.Dir.Combine("no-such-ffmpeg.exe"), request, kit.Timeouts, kit.Job, _ => { });
        recorder.Start();
        using var _ = recorder;

        var result = await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionEnd.Failed, result.End);
        Assert.False(string.IsNullOrWhiteSpace(result.LastError));
    }

    /// <summary>A recorder that goes by the clock, like streamlink: its "output" grows for half a second and then stops.</summary>
    private sealed class StallingSession(RecordingRequest request, RecorderTimeouts timeouts, ChildProcessJob job)
        : ProcessSession(Path.Combine(System.Environment.SystemDirectory, "PING.EXE"), request, timeouts, job, _ => { })
    {
        private readonly Stopwatch _since = Stopwatch.StartNew();

        protected override string ToolName => "ping";
        protected override IEnumerable<string> Arguments => ["-n", "60", "127.0.0.1"];
        protected override long ReadBytes() => 1 + Math.Min(_since.ElapsedMilliseconds, 500);
        protected override void OnLine(string line, bool isError) { }

        protected override async Task RequestStopAsync(TimeSpan wait)
        {
            Kill();
            await WaitForExitAsync(wait);
        }
    }

    [Fact]
    public async Task A_stall_at_the_end_is_not_in_the_length_of_the_data()
    {
        using var kit = new RecorderKit();
        using var log = kit.Log.OpenRecording("x");
        var request = new RecordingRequest(Guid.NewGuid(), "https://twitch.tv/x", SourceKind.Page, kit.Dir.Combine("a.ts"), OutputFormat.Ts,
            DateTime.UtcNow, log);
        var timeouts = kit.Timeouts with { Stall = TimeSpan.FromSeconds(2), Tick = TimeSpan.FromMilliseconds(50) };
        using var session = new StallingSession(request, timeouts, kit.Job);

        session.Start();
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(SessionEnd.Stalled, result.End);
        Assert.True(result.Duration >= TimeSpan.FromSeconds(2), $"{result.Duration}");
        Assert.InRange(result.DataDuration!.Value, TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task KeepAwake_sets_and_clears_the_state_on_one_dedicated_thread()
    {
        var calls = new List<(uint State, int Thread)>();
        using (var awake = new KeepAwake(state => { lock (calls) calls.Add((state, Environment.CurrentManagedThreadId)); return 0; }))
        {
            awake.Set(true);
            awake.Set(true);    // no change: no call
            awake.Set(false);
            awake.Set(true);
            await JsonStoreTests.WaitFor(() => { lock (calls) return calls.Count == 3; });
        }

        const uint on = 0x80000001, off = 0x80000000;   // ES_CONTINUOUS (| ES_SYSTEM_REQUIRED)
        lock (calls)
        {
            Assert.Equal([on, off, on, off], calls.Select(c => c.State));   // the last one is the release on dispose
            Assert.Single(calls.Select(c => c.Thread).Distinct());
            Assert.NotEqual(Environment.CurrentManagedThreadId, calls[0].Thread);
        }
    }

    [Fact]
    public void KeepAwake_ignores_calls_after_dispose()
    {
        var awake = new KeepAwake(_ => 0);
        awake.Dispose();
        awake.Set(true);
        awake.Dispose();
    }

    [Fact]
    public void RecycleBin_says_no_for_a_missing_file()
    {
        using var dir = new TempDir();
        Assert.False(RecycleBin.Move(dir.Combine("nothing.mkv")));
    }

    [Fact]
    public void RecycleBin_never_deletes_for_good_without_asking()
    {
        Assert.Equal(0x0040, RecycleBin.UndoSilently & 0x0040);   // ALLOWUNDO
        Assert.Equal(0x4000, RecycleBin.UndoSilently & 0x4000);   // WANTNUKEWARNING
    }

    [Fact]
    public void Leftover_part_files_of_unfinished_jobs_are_deleted_but_nothing_else()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Combine("DJ"));
        Directory.CreateDirectory(dir.Combine("Movies"));
        // a.ts -> mp4 conversion, b.mkv repair, c.mkv -> mp4 conversion where c.mp4 already existed (FreeName)
        var leftovers = new[] { "DJ/a.part.mp4", "DJ/b.part.mkv", "DJ/c (2).part.mp4" };
        var keep = new[]
        {
            "DJ/a.ts", "DJ/b.mkv", "DJ/c.mkv", "DJ/c.mp4", "notes.part.txt",
            "DJ/Mix.Part.2 - 2026-12-13 21-04-10.mkv", "Movies/Movie.2010.Part.1.1080p.mkv", "DJ/x.part.mkv",
        };
        foreach (var file in leftovers.Concat(keep)) File.WriteAllText(dir.Combine(file), "x");
        var jobs = new[]
        {
            (dir.Combine("DJ/a.ts"), OutputFormat.Mp4), (dir.Combine("DJ/b.mkv"), OutputFormat.Mkv),
            (dir.Combine("DJ/c.mkv"), OutputFormat.Mp4), (dir.Combine("DJ/gone.mkv"), OutputFormat.Mp4),
        };

        Assert.Equal(3, PostProcessQueue.DeleteLeftovers(jobs));

        Assert.All(leftovers, f => Assert.False(File.Exists(dir.Combine(f)), f));
        Assert.All(keep, f => Assert.True(File.Exists(dir.Combine(f)), f));
        Assert.Equal(0, PostProcessQueue.DeleteLeftovers([]));
    }

    private static async Task<PostProcessResult> Process(PostProcessQueue queue, PostProcessJob job, Action? before = null)
    {
        var done = new TaskCompletionSource<PostProcessResult>();
        queue.Finished += done.SetResult;
        before?.Invoke();
        queue.Enqueue(job);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Without_ffmpeg_the_source_stays_and_the_note_says_why()
    {
        using var kit = new RecorderKit();
        var source = kit.Dir.Combine("a.mkv");
        File.WriteAllText(source, "data");
        await using var queue = new PostProcessQueue(() => null, kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mp4));

        Assert.False(result.Success);
        Assert.Equal(source, result.FilePath);
        Assert.Equal(OutputFormat.Mkv, result.Format);
        Assert.Equal("Not converted: FFmpeg not found", result.Note);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task A_missing_source_is_reported_not_thrown()
    {
        using var kit = new RecorderKit();
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job);

        var result = await Process(queue, new PostProcessJob(Guid.NewGuid(), kit.Dir.Combine("gone.mkv"), OutputFormat.Mp4));

        Assert.False(result.Success);
        Assert.Equal("Not converted: the file is missing", result.Note);
        Assert.Equal(0, result.SizeBytes);
    }

    [Fact]
    public async Task A_cancelled_job_keeps_its_source_and_reports_it()
    {
        using var kit = new RecorderKit();
        var source = kit.Dir.Combine("a.ts");
        File.WriteAllText(source, "data");
        var job = new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mkv);
        await using var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job);

        var result = await Process(queue, job, before: () => queue.Cancel(job.RecordingId));

        Assert.False(result.Success);
        Assert.Equal("Not converted: cancelled", result.Note);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task Disposing_the_queue_reports_every_job_and_keeps_every_source()
    {
        using var kit = new RecorderKit();
        var results = new List<PostProcessResult>();
        var queue = new PostProcessQueue(() => "ffmpeg.exe", kit.Job);
        queue.Finished += r => { lock (results) results.Add(r); };
        var sources = Enumerable.Range(0, 3).Select(i => kit.Dir.Combine($"{i}.ts")).ToList();
        foreach (var source in sources)
        {
            File.WriteAllText(source, "data");
            queue.Enqueue(new PostProcessJob(Guid.NewGuid(), source, OutputFormat.Mkv));
        }

        await queue.DisposeAsync();

        lock (results)
        {
            Assert.Equal(3, results.Count);
            Assert.All(results, r => Assert.StartsWith("Not converted:", r.Note));   // the first may have been tried already
        }
        Assert.All(sources, s => Assert.True(File.Exists(s)));
    }
}
