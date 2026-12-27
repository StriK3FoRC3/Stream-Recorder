using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Picks the prober for a channel and limits how many probes run at once (spec 5).</summary>
internal sealed class ProberSelector(IProber http, IProber rtsp, IProber ffmpeg, IProber streamlink,
    IStreamlinkUrlCheck? urlCheck = null, int directLimit = 6, int streamlinkLimit = 2)
{
    private readonly SemaphoreSlim _directGate = new(directLimit);
    private readonly SemaphoreSlim _streamlinkGate = new(streamlinkLimit);

    public IProber Select(string url, RecorderChoice recorder, LiveCheckMode mode)
    {
        if (StreamUrl.Classify(url, recorder, urlCheck) == SourceKind.Page) return streamlink;

        var scheme = StreamUrl.Validate(url).Scheme;
        if (scheme is "rtmp" or "rtmps" or "srt" || mode == LiveCheckMode.Ffmpeg) return ffmpeg;
        return scheme is "rtsp" or "rtsps" ? rtsp : http;
    }

    /// <summary>Waits for a free slot, then probes. A failing prober becomes "not live" with the reason.</summary>
    public async Task<ProbeResult> ProbeAsync(Channel channel, AppSettings settings, CancellationToken ct)
    {
        IProber prober;
        try
        {
            prober = Select(channel.Url, channel.Recorder, settings.LiveCheck);
        }
        catch (UserInputException ex)
        {
            return new ProbeResult(false, ex.Message);
        }

        var gate = prober == streamlink ? _streamlinkGate : _directGate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await prober.ProbeAsync(channel.Url, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProbeResult(false, ProbeText.Shorten(StreamUrl.Mask(ex.Message)));
        }
        finally
        {
            gate.Release();
        }
    }
}
