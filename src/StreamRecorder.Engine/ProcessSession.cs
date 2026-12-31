using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>
/// Shared part of a recorder process (spec 6.2, 6.3): start in the job object, read both pipes at all times,
/// log the output, report progress every tick, watch for a stalled output and end with one SessionResult.
/// </summary>
internal abstract class ProcessSession : IRecordingSession
{
    private const int LastLinesKept = 30;

    private readonly string? _exePath;
    private readonly ChildProcessJob _job;
    private readonly Action<RecordingProgress> _onProgress;
    private readonly TaskCompletionSource<SessionResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<string> _lastLines = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Process? _process;
    private Task? _run;
    private volatile bool _stopRequested;
    private bool _stalled;
    private long _bytes;
    private TimeSpan _duration;
    private TimeSpan _lastGrowth;
    private readonly SpeedWindow _speed = new();
    private TimeSpan? _firstData;

    protected ProcessSession(string? exePath, RecordingRequest request, RecorderTimeouts timeouts,
        ChildProcessJob job, Action<RecordingProgress> onProgress)
    {
        _exePath = exePath;
        Request = request;
        Timeouts = timeouts;
        _job = job;
        _onProgress = onProgress;
    }

    protected RecordingRequest Request { get; }
    protected RecorderTimeouts Timeouts { get; }

    /// <summary>"FFmpeg" or "Streamlink", for the message when the program is missing.</summary>
    protected abstract string ToolName { get; }
    protected abstract IEnumerable<string> Arguments { get; }
    protected virtual IReadOnlyDictionary<string, string>? Environment => null;

    /// <summary>Streamlink writes its log to stdout; ffmpeg uses stdout for progress only.</summary>
    protected virtual bool LogStdout => false;

    /// <summary>Set by the subclass when it finds out, e.g. "1080p60 · H.264 · AAC".</summary>
    protected string? MediaSummary { get; set; }

    public Task<SessionResult> Completion => _done.Task;

    /// <summary>Called for every line of stdout and stderr.</summary>
    protected abstract void OnLine(string line, bool isError);

    /// <summary>Asks the process to end. It must end before this returns, or be killed after <paramref name="wait"/>.</summary>
    protected abstract Task RequestStopAsync(TimeSpan wait);

    protected virtual void AfterStart() { }

    /// <summary>Size of the output so far. A subclass may know better than the file system.</summary>
    protected virtual long ReadBytes()
    {
        try { return new FileInfo(Request.FilePath).Length; }
        catch (IOException) { return 0; }   // not created yet
    }

    protected virtual TimeSpan? MediaDuration => null;
    protected virtual double? BitrateKbps => null;
    protected virtual int Reconnects => 0;

    protected Process Process => _process ?? throw new InvalidOperationException("Not started");

    public void Start()
    {
        if (_exePath == null)
        {
            Finish(SessionEnd.Failed, $"{ToolName} not found", null);
            return;
        }

        var psi = new ProcessStartInfo(_exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) HandleLine(e.Data, isError: false); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) HandleLine(e.Data, isError: true); };
        _process = process;
        try
        {
            foreach (var arg in Arguments) psi.ArgumentList.Add(arg);
            if (Environment != null)
                foreach (var (key, value) in Environment) psi.Environment[key] = value;
            process.Start();
            _job.Assign(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Kill();
            Finish(SessionEnd.Failed, ex.Message, null);
            return;
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        AfterStart();
        _run = Task.Run(Supervise);
    }

    // Completion must always finish, whatever goes wrong in the watching code.
    private async Task Supervise()
    {
        try
        {
            await RunAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Kill();
            Finish(SessionEnd.Failed, ex.Message, null);
        }
    }

    private void HandleLine(string line, bool isError)
    {
        if (isError || LogStdout)
        {
            Request.Log.WriteLine(line);
            lock (_lastLines)
            {
                if (_lastLines.Count == LastLinesKept) _lastLines.Dequeue();
                _lastLines.Enqueue(line);
            }
        }
        try { OnLine(line, isError); }
        catch (Exception) { }   // best effort; runs on a pool thread, an exception here would end the app
    }

    private async Task RunAsync()
    {
        var exit = Process.WaitForExitAsync();
        using var timer = new PeriodicTimer(Timeouts.Tick);
        while (true)
        {
            var tick = timer.WaitForNextTickAsync().AsTask();
            if (await Task.WhenAny(exit, tick).ConfigureAwait(false) == exit) break;

            Sample();
            if (!_stopRequested && !_stalled && IsStalled())
            {
                _stalled = true;
                // The stream is gone and ffmpeg may still be busy to connect again. It ends the file when it gives up, so give it that time.
                // (when no data came at all there is no file worth waiting for: the next link must not wait)
                await RequestStopAsync(_bytes > 0 ? Timeouts.StallStopWaitOrDefault : Timeouts.StopWait).ConfigureAwait(false);
            }
        }
        Sample();

        var exitCode = Process.ExitCode;
        var end = _stalled ? SessionEnd.Stalled
            : _stopRequested ? SessionEnd.Stopped
            : _bytes == 0 ? SessionEnd.Failed
            : SessionEnd.StreamEnded;
        string? error = null;
        if (end is SessionEnd.Stalled or SessionEnd.Failed || (end == SessionEnd.StreamEnded && exitCode != 0))
            error = ErrorLine() ?? (_bytes == 0 ? "No data received" : "The stream stopped sending data");
        Finish(end, error, exitCode);
    }

    /// <summary>Reads the output size, keeps the watchdog's clock and reports progress.</summary>
    private void Sample()
    {
        var bytes = ReadBytes();
        var now = _clock.Elapsed;
        if (bytes > _bytes) _lastGrowth = now;
        if (bytes > 0) _firstData ??= now;

        _bytes = Math.Max(bytes, _bytes);
        var average = _speed.Add(now, _bytes);
        var kbps = BitrateKbps ?? average;
        _duration = MediaDuration ?? (_firstData is { } first ? now - first : TimeSpan.Zero);

        _onProgress(new RecordingProgress(Request.RecordingId, Request.FilePath, Request.StartedUtc,
            _duration, _bytes, kbps, MediaSummary));
    }

    private bool IsStalled() =>
        _clock.Elapsed - _lastGrowth > (_bytes == 0 ? Timeouts.StartWindow : Timeouts.Stall);

    // Words that mark a line as a real problem (case-insensitive). Other lines (stats, "Press [q]...") are not errors.
    private static readonly string[] ErrorWords =
        ["error", "failed", "invalid", "refused", "unauthorized", "forbidden", "not found", "timed out", "unable", "could not"];

    /// <summary>The last line that reports a problem, else null. Masked and short.</summary>
    private string? ErrorLine()
    {
        string[] lines;
        lock (_lastLines) lines = [.. _lastLines];
        return ErrorLine(lines);
    }

    internal static string? ErrorLine(IEnumerable<string> lines)
    {
        var line = lines.LastOrDefault(l => l.Trim().Length > 0
            && ErrorWords.Any(w => l.Contains(w, StringComparison.OrdinalIgnoreCase)));
        return line == null ? null : ProbeText.Shorten(StreamUrl.Mask(line.Trim()));
    }

    private void Finish(SessionEnd end, string? error, int? exitCode) =>
        _done.TrySetResult(new SessionResult(end, error, exitCode, _bytes, _duration, Reconnects,
            MediaDuration == null && _firstData is { } first ? _lastGrowth - first : null));

    public async Task StopAsync()
    {
        if (_done.Task.IsCompleted) return;
        _stopRequested = true;
        await RequestStopAsync(Timeouts.StopWait).ConfigureAwait(false);
        await _done.Task.ConfigureAwait(false);
    }

    /// <summary>For RequestStopAsync: waits for the process to end. False when it is still running after the time.</summary>
    protected async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (InvalidOperationException)   // disposed: it is gone
        {
            return true;
        }
    }

    protected void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }   // already gone
    }

    public void Dispose()
    {
        _stopRequested = true;
        Kill();
        try { _run?.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { }
        _process?.Dispose();
    }
}
