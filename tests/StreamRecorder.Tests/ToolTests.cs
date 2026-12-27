using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class ToolLocatorTests
{
    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    [Fact]
    public void Finds_the_tools_in_the_app_folder_first()
    {
        using var dir = new TempDir();
        using var pathDir = new TempDir();
        Touch(dir.Combine("tools", "ffmpeg", "ffmpeg.exe"));
        Touch(dir.Combine("tools", "streamlink", "bin", "streamlink.exe"));
        Touch(Path.Combine(pathDir.Path, "ffmpeg.exe"));

        var locator = new ToolLocator(new AppPaths(dir.Path), pathDir.Path, walkUp: false);

        Assert.Equal(dir.Combine("tools", "ffmpeg", "ffmpeg.exe"), locator.FindFfmpeg());
        Assert.Equal(dir.Combine("tools", "streamlink", "bin", "streamlink.exe"), locator.FindStreamlink());
    }

    [Fact]
    public void Falls_back_to_the_path_and_returns_an_absolute_path()
    {
        using var dir = new TempDir();
        using var pathDir = new TempDir();
        Touch(Path.Combine(pathDir.Path, "ffmpeg.exe"));

        var locator = new ToolLocator(new AppPaths(dir.Path), "C:\\does-not-exist;\"" + pathDir.Path + "\";;|bad", walkUp: false);

        Assert.Equal(Path.Combine(pathDir.Path, "ffmpeg.exe"), locator.FindFfmpeg());
        Assert.Null(locator.FindStreamlink());
    }

    [Fact]
    public void Walks_up_to_six_parent_folders_only_when_asked()
    {
        using var dir = new TempDir();
        Touch(dir.Combine("tools", "ffmpeg", "ffmpeg.exe"));
        var deep = dir.Combine("a", "b", "c", "d", "e", "f");
        var tooDeep = dir.Combine("a", "b", "c", "d", "e", "f", "g");

        Assert.Equal(dir.Combine("tools", "ffmpeg", "ffmpeg.exe"), new ToolLocator(new AppPaths(deep), "", walkUp: true).FindFfmpeg());
        Assert.Null(new ToolLocator(new AppPaths(tooDeep), "", walkUp: true).FindFfmpeg());
        Assert.Null(new ToolLocator(new AppPaths(deep), "", walkUp: false).FindFfmpeg());
    }

    [Fact]
    public async Task Missing_tools_are_reported_as_not_found()
    {
        using var dir = new TempDir();
        var status = await new ToolLocator(new AppPaths(dir.Path), "", walkUp: false).DetectAsync();
        Assert.Equal(new ToolInfo("FFmpeg", false, null, null), status.Ffmpeg);
        Assert.Equal(new ToolInfo("Streamlink", false, null, null), status.Streamlink);
    }

    [Theory]
    [InlineData("ffmpeg version 9.1-essentials_build-www.gyan.dev Copyright (c) 2000-2026 the FFmpeg developers\nbuilt with gcc", "9.1-essentials_build-www.gyan.dev")]
    [InlineData("ffmpeg version N-12345-gabcdef\r\n", "N-12345-gabcdef")]
    [InlineData("something else\n", "something else")]
    [InlineData("", null)]
    public void Reads_the_ffmpeg_version_from_the_first_line(string output, string? expected) =>
        Assert.Equal(expected, ToolLocator.FfmpegVersion(output));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Detects_the_real_versions()
    {
        if (TestTools.Ffmpeg == null || TestTools.Streamlink == null) return;
        // the real tools live in the repo; a temp app folder keeps data\streamlink-home out of the test output
        using var dir = new TempDir();
        var toolDirs = string.Join(Path.PathSeparator, Path.GetDirectoryName(TestTools.Ffmpeg), Path.GetDirectoryName(TestTools.Streamlink));
        var status = await new ToolLocator(new AppPaths(dir.Path), toolDirs, walkUp: false).DetectAsync();

        Assert.True(status.Ffmpeg.Found);
        Assert.False(string.IsNullOrEmpty(status.Ffmpeg.Version));
        Assert.True(Path.IsPathRooted(status.Ffmpeg.Path));
        Assert.Equal("streamlink 8.6.3", status.Streamlink.Version);
    }
}

public class ProcessRunnerTests
{
    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");
    private static string Ping => Path.Combine(Environment.SystemDirectory, "ping.exe");

    [Fact]
    public async Task Collects_output_exit_code_and_passes_each_argument_whole()
    {
        var result = await ProcessRunner.RunAsync(Cmd, ["/c", "echo", "hello world"], TimeSpan.FromSeconds(20));

        Assert.True(result.Success);
        Assert.Equal("\"hello world\"", result.StdOut.Trim());   // cmd echoes the quotes it was given
    }

    [Fact]
    public async Task Collects_stderr_and_a_failing_exit_code()
    {
        var result = await ProcessRunner.RunAsync(Cmd, ["/c", "echo oops 1>&2 & exit 3"], TimeSpan.FromSeconds(20));

        Assert.False(result.Success);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("oops", result.StdErr.Trim());
    }

    [Fact]
    public async Task Sets_extra_environment_variables()
    {
        var env = new Dictionary<string, string> { ["SR_TEST_VALUE"] = "from the test" };
        var result = await ProcessRunner.RunAsync(Cmd, ["/c", "echo %SR_TEST_VALUE%"], TimeSpan.FromSeconds(20), env);
        Assert.Equal("from the test", result.StdOut.Trim());
    }

    [Fact]
    public async Task Timeout_kills_the_process()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(Ping, ["-n", "30", "127.0.0.1"], TimeSpan.FromMilliseconds(700));

        Assert.True(result.TimedOut);
        Assert.False(result.Success);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Cancelling_kills_the_process_and_throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessRunner.RunAsync(Ping, ["-n", "30", "127.0.0.1"], TimeSpan.FromSeconds(60), ct: cts.Token));
    }

    [Fact]
    public async Task A_missing_program_is_reported_not_thrown()
    {
        var result = await ProcessRunner.RunAsync(@"C:\no\such\program.exe", [], TimeSpan.FromSeconds(5));
        Assert.False(result.Started);
        Assert.False(result.Success);
        Assert.NotEmpty(result.StdErr);
    }

    [Fact]
    public async Task Large_output_on_both_pipes_does_not_block()
    {
        // 20000 lines on stdout would fill a pipe if nobody read it
        var result = await ProcessRunner.RunAsync(Cmd, ["/c", "for /l %i in (1,1,20000) do @(echo line %i & echo err %i 1>&2)"], TimeSpan.FromSeconds(60));
        Assert.True(result.Success);
        Assert.Equal(20000, result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(20000, result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }
}
