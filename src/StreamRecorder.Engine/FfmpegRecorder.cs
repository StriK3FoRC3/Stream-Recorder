using System.ComponentModel;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Records a Direct link with ffmpeg, stream copy only (spec 6.2).</summary>
internal sealed class FfmpegRecorder : ProcessSession
{
    private readonly FfmpegProgressParser _progressParser = new();
    private readonly MediaSummaryParser _summaryParser = new();
    private volatile FfmpegProgress? _latest;
    private readonly object _reconnectGate = new();
    private int _reconnects;
    private bool _cut;       // ffmpeg lost the connection and has not shown yet that the file grows again
    private bool _grew;
    private long _lastSize;

    public FfmpegRecorder(string? ffmpegPath, RecordingRequest request, RecorderTimeouts timeouts,
        ChildProcessJob job, Action<RecordingProgress> onProgress)
        : base(ffmpegPath, request, timeouts, job, onProgress) { }

    protected override string ToolName => "FFmpeg";

    protected override IEnumerable<string> Arguments => FfmpegArgs.Record(Request.Url, Request.FilePath, Request.Format, Timeouts.ReconnectDelayMax);

    protected override void OnLine(string line, bool isError)
    {
        if (isError)
        {
            _summaryParser.Feed(line);
            MediaSummary = _summaryParser.Summary;
            // The first try after a cut says "in 0 second(s)"; the later tries of the same cut say 1, 3, 7, 15.
            if (line.Contains("Will reconnect at", StringComparison.Ordinal)
                && line.Contains(" in 0 second(s), error=", StringComparison.Ordinal))
                Cut();
        }
        else if (_progressParser.Feed(line) is { } progress)
        {
            _latest = progress;
            if (!progress.Ended) Grown(progress.TotalSize ?? 0);
        }
    }

    private void Cut()
    {
        lock (_reconnectGate)
        {
            if (_cut && _grew) _reconnects++;   // the last cut was over, the next one came before the check below
            _cut = true;
            _grew = false;
        }
    }

    /// <summary>
    /// A cut counts as an interruption when the file grows in two progress blocks in a row afterwards. A cut that ended
    /// the stream for good does not grow it; one block can still show data that was in ffmpeg's buffers.
    /// </summary>
    private void Grown(long size)
    {
        lock (_reconnectGate)
        {
            if (_cut)
            {
                if (size <= _lastSize) _grew = false;
                else if (_grew) { _reconnects++; _cut = false; }
                else _grew = true;
            }
            _lastSize = size;
        }
    }

    protected override int Reconnects
    {
        get { lock (_reconnectGate) return _reconnects; }
    }

    protected override long ReadBytes() => _latest?.TotalSize ?? base.ReadBytes();
    protected override TimeSpan? MediaDuration => _latest?.Duration;
    protected override double? BitrateKbps => _latest?.BitrateKbps;

    /// <summary>
    /// "q" on stdin lets ffmpeg finish the file. Kill only when it does not end within <paramref name="wait"/>.
    /// While ffmpeg tries to connect again to a cut stream it does not look at "q": it ends when it gives up by itself.
    /// A killed file has no seek index; the engine repairs it afterwards.
    /// </summary>
    protected override async Task RequestStopAsync(TimeSpan wait)
    {
        try
        {
            await Process.StandardInput.WriteAsync("q").ConfigureAwait(false);
            await Process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception) { }   // already gone

        if (!await WaitForExitAsync(wait).ConfigureAwait(false))
            Kill();
    }
}
