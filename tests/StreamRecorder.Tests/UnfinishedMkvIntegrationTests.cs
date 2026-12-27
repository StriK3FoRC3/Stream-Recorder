using System.Diagnostics;
using System.Text.Json;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>A real ffmpeg that is killed leaves an .mkv without an end. The engine finds it at start and repairs it. Skipped without ffmpeg.</summary>
[Trait("Category", "Integration")]
public class UnfinishedMkvIntegrationTests
{
    private static readonly byte[] SeekHeadId = [0x11, 0x4D, 0x9B, 0x74];

    private static bool HasSeekHead(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[4096];
        var read = stream.Read(head, 0, head.Length);
        return head.AsSpan(0, read).IndexOf(SeekHeadId) >= 0;
    }

    /// <summary>Runs ffmpeg with generated picture and sound into a .mkv and kills it after a few seconds, like the app does when ffmpeg does not end.</summary>
    private static async Task KillWhileRecording(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var psi = new ProcessStartInfo(TestTools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-re",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25", "-f", "lavfi", "-i", "sine=frequency=440",
            "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "600k", "-c:a", "aac", "-f", "matroska", "-y", file,
        }) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        try
        {
            process.BeginErrorReadLine();
            await JsonStoreTests.WaitFor(() => File.Exists(file) && new FileInfo(file).Length > 80_000, 30);   // about 2 s of video
            Assert.False(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);   // our own process, by handle
            process.WaitForExit(10_000);
        }
    }

    private static async Task<string> Info(string file) =>
        (await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-hide_banner", "-i", file], TimeSpan.FromSeconds(30))).StdErr;

    [FfmpegFact]
    public async Task A_killed_ffmpeg_leaves_an_unfinished_mkv_and_the_engine_repairs_it_at_start()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path);
        paths.EnsureCreated();
        var file = Path.Combine(paths.Recordings, "DJ", "show.mkv");

        await KillWhileRecording(file);

        // what a killed file looks like
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
        Assert.False(HasSeekHead(file));
        Assert.Contains("Duration: N/A", await Info(file));

        var entry = new RecordingEntry
        {
            ChannelId = Guid.NewGuid(), ChannelName = "DJ", FilePath = file, Status = RecordingStatus.Completed,
            Format = OutputFormat.Mkv, StartedUtc = DateTime.UtcNow.AddHours(-1), EndedUtc = DateTime.UtcNow.AddMinutes(-50),
            DurationSeconds = 3, SizeBytes = new FileInfo(file).Length, Note = "The stream stopped sending data",
        };
        var history = new HistoryFile { Recordings = [StoredRecording.From(entry, paths)] };
        File.WriteAllText(Path.Combine(paths.Data, "history.json"), JsonSerializer.Serialize(history, JsonStore<HistoryFile>.Options));
        var unfinishedSize = new FileInfo(file).Length;

        // ffmpeg only: looking for streamlink would make the start slow
        await using var engine = new RecorderEngine(paths, new EngineOptions
        {
            Locator = new ToolLocator(paths, pathVariable: Path.GetDirectoryName(TestTools.Ffmpeg!)!, walkUp: false),
            FirstCheckSpread = TimeSpan.Zero, Jitter = 0, AudioOutput = new FakeAudio().Open,
        });
        await engine.StartAsync();
        await JsonStoreTests.WaitFor(() => engine.Recordings.Single().Status == RecordingStatus.Completed
            && MatroskaCheck.Inspect(file) == MatroskaState.Finished, 30);

        var repaired = engine.Recordings.Single();
        Assert.Equal("The stream stopped sending data", repaired.Note);   // not replaced by "Repaired"
        Assert.Equal(file, repaired.FilePath);
        Assert.True(HasSeekHead(file));
        Assert.InRange(new FileInfo(file).Length, unfinishedSize * 0.9, unfinishedSize * 1.1);
        Assert.Equal(new FileInfo(file).Length, repaired.SizeBytes);
        Assert.DoesNotContain("Duration: N/A", await Info(file));
        var decoded = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, ["-v", "error", "-i", file, "-f", "null", "-"], TimeSpan.FromSeconds(60));
        Assert.True(decoded.Success, decoded.StdErr);
        Assert.Empty(Directory.EnumerateFiles(paths.Recordings, "*.part.*", SearchOption.AllDirectories));
        Assert.DoesNotContain(engine.Activity, a => a.Level is ActivityLevel.Warning or ActivityLevel.Error);
    }

    /// <summary>The stream is cut for good; the stall watchdog fires after 1 s; ffmpeg gives up connecting by itself about 4 s after the cut.</summary>
    private static async Task<(SessionResult Result, MatroskaState State)> StallAfterCut(TimeSpan? stallStopWait)
    {
        await using var server = new TestStreamServer();
        server.SetLive("/live/dj.live.ts");
        using var kit = new RecorderKit();
        kit.Timeouts = new RecorderTimeouts(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500),
            TimeSpan.FromMilliseconds(200), ReconnectDelayMax: 3, StallStopWait: stallStopWait);
        var file = kit.Dir.Combine("dj.mkv");
        var run = kit.Start(server.Url("/live/dj.live.ts"), file);
        await JsonStoreTests.WaitFor(() => run.Last?.Duration >= TimeSpan.FromSeconds(1), 40);

        server.Cut("/live/dj.live.ts", away: true);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        return (result, MatroskaCheck.Inspect(file));
    }

    [FfmpegFact]
    public async Task After_the_stall_watchdog_ffmpeg_gets_the_time_to_finish_its_file()
    {
        // before: killed 0.5 s after the watchdog while it still tried to connect again: no end in the file
        var killed = await StallAfterCut(null);
        Assert.Equal(SessionEnd.Stalled, killed.Result.End);
        Assert.NotEqual(0, killed.Result.ExitCode);
        Assert.Equal(MatroskaState.Unfinished, killed.State);

        // now: it gives up by itself, ends with exit code 0 and a finished file
        var waited = await StallAfterCut(TimeSpan.FromSeconds(30));
        Assert.Equal(SessionEnd.Stalled, waited.Result.End);
        Assert.Equal(0, waited.Result.ExitCode);
        Assert.Equal(MatroskaState.Finished, waited.State);
    }
}