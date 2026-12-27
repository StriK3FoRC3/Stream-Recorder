using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Records a Page link (Twitch, YouTube, Kick, ...) with streamlink into an MPEG-TS file (spec 6.3).</summary>
internal sealed class StreamlinkRecorder : ProcessSession
{
    private readonly AppPaths _paths;
    private readonly string? _ffmpegPath;

    public StreamlinkRecorder(AppPaths paths, string? streamlinkPath, string? ffmpegPath, RecordingRequest request,
        RecorderTimeouts timeouts, ChildProcessJob job, Action<RecordingProgress> onProgress)
        : base(streamlinkPath, request, timeouts, job, onProgress)
    {
        _paths = paths;
        _ffmpegPath = ffmpegPath;
    }

    /// <summary>"best" is the highest quality the platform offers. Streamlink filters Twitch ads by itself.</summary>
    public static List<string> BuildArgs(string url, string? ffmpegPath, string outputFile)
    {
        List<string> args = ["--loglevel", "info", "--progress", "no", "--force", "--retry-open", "3",
            "--stream-segment-attempts", "5", "--stream-segment-timeout", "20", "--stream-timeout", "60"];
        if (ffmpegPath != null) args.AddRange(["--ffmpeg-ffmpeg", ffmpegPath]);
        // streamlink treats --output as a template ("{author}", "{time:%H}"): a "{" or "}" in a name must stay literal
        args.AddRange(["--output", outputFile.Replace("{", "{{").Replace("}", "}}"), url, "best"]);
        return args;
    }

    protected override string ToolName => "Streamlink";
    protected override IEnumerable<string> Arguments => BuildArgs(Request.Url, _ffmpegPath, Request.FilePath);
    protected override IReadOnlyDictionary<string, string>? Environment => StreamlinkEnvironment.Variables(_paths);
    protected override bool LogStdout => true;

    // Nothing to tell streamlink on stdin.
    protected override void AfterStart() => Process.StandardInput.Close();

    protected override void OnLine(string line, bool isError) =>
        MediaSummary ??= MediaSummaryParser.FromStreamlinkLine(line);

    /// <summary>Streamlink has no stop command. Killing the tree leaves a playable MPEG-TS.</summary>
    protected override async Task RequestStopAsync(TimeSpan wait)
    {
        Kill();
        await WaitForExitAsync(wait).ConfigureAwait(false);
    }
}
