namespace StreamRecorder.Engine;

/// <summary>Live check by letting ffmpeg open the stream: rtmp/srt, or any direct link in FFmpeg mode (spec 5).</summary>
internal sealed class FfmpegProber(Func<string?> ffmpegPath, ChildProcessJob? job = null) : IProber
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
    {
        var ffmpeg = ffmpegPath();
        if (ffmpeg == null)
            return new ProbeResult(false, "FFmpeg not found");

        var result = await ProcessRunner.RunAsync(ffmpeg, FfmpegArgs.Probe(url), Timeout, ct: ct, job: job).ConfigureAwait(false);
        if (!result.Started) return new ProbeResult(false, "FFmpeg could not start");
        if (result.TimedOut) return new ProbeResult(false, "Timed out");
        return result.ExitCode == 0
            ? new ProbeResult(true, "Live")
            : new ProbeResult(false, ProbeText.LastLine(result.StdErr, $"FFmpeg exit {result.ExitCode}"));
    }
}
