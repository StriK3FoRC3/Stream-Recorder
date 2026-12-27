using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>The real backend: ffmpeg for Direct links, streamlink for Page links. Every process joins the job object.</summary>
internal sealed class RecorderBackend(AppPaths paths, Func<string?> ffmpegPath, Func<string?> streamlinkPath,
    ChildProcessJob job, RecorderTimeouts? timeouts = null) : IRecorderBackend
{
    private readonly RecorderTimeouts _timeouts = timeouts ?? RecorderTimeouts.Default;

    public IRecordingSession Start(RecordingRequest request, Action<RecordingProgress> onProgress)
    {
        ProcessSession session = request.Kind == SourceKind.Page
            ? new StreamlinkRecorder(paths, streamlinkPath(), ffmpegPath(), request, _timeouts, job, onProgress)
            : new FfmpegRecorder(ffmpegPath(), request, _timeouts, job, onProgress);
        session.Start();
        return session;
    }
}
