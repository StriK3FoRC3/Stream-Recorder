using System.ComponentModel;
using System.Diagnostics;

namespace StreamRecorder.Engine;

/// <summary>Listening cannot go on. The message is shown to the user as is.</summary>
internal sealed class ListenException(string message) : Exception(message);

/// <summary>
/// One run of listening to one recording file: <see cref="TailReader"/> (the file) feeds a second ffmpeg (stdin),
/// which decodes the first audio track to PCM (stdout); that is scaled by the volume and played. Nothing in here
/// touches the recording: every failure ends this session only.
/// </summary>
internal sealed class ListenSession
{
    private const int LastLinesKept = 10;
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FeedGrace = TimeSpan.FromMilliseconds(500);

    private readonly string _ffmpegPath;
    private readonly ChildProcessJob _job;
    private readonly Func<IAudioOutput> _openOutput;
    private readonly Func<int> _volume;
    private readonly Action _firstSound;
    private readonly TailReader _tail;
    private readonly CancellationTokenSource _cts = new();
    private readonly Queue<string> _lastLines = new();
    private volatile IAudioOutput? _output;
    private volatile Process? _process;
    private volatile bool _stopped;

    public ListenSession(Guid recordingId, string ffmpegPath, string file, DateTime recordingStartedUtc, ChildProcessJob job,
        Func<IAudioOutput> openOutput, Func<int> volume, Action firstSound)
    {
        RecordingId = recordingId;
        _ffmpegPath = ffmpegPath;
        _job = job;
        _openOutput = openOutput;
        _volume = volume;
        _firstSound = firstSound;
        _tail = new TailReader(file, recordingStartedUtc);
    }

    /// <summary>The recording this session listens to.</summary>
    public Guid RecordingId { get; }

    /// <summary>The listener's ffmpeg, once it runs.</summary>
    public int? ProcessId { get; private set; }

    /// <summary>Completes when everything is over: the process is gone, the device is closed, no thread is left.
    /// The result is null after a normal end or a stop, else the reason it failed. Never faults.</summary>
    public Task<string?> Completion { get; private set; } = Task.FromResult<string?>(null);

    /// <summary>Completes when the recording file is no longer open here.</summary>
    public Task FileReleased => _tail.Released;

    /// <summary>The last line ffmpeg complained about, for the log.</summary>
    public string? LastErrorLine
    {
        get
        {
            lock (_lastLines) return _lastLines.LastOrDefault(l => l.Trim().Length > 0)?.Trim();
        }
    }

    public void Start() => Completion = Task.Run(RunAsync);

    /// <summary>The recording is over: read the rest of the file, close it at once, let the sound play out.</summary>
    public void RecordingEnded() => _tail.Finish();

    /// <summary>Stops everything at once. Does not wait: <see cref="Completion"/> says when it is over.</summary>
    public void Stop()
    {
        _stopped = true;
        _cts.Cancel();
        try { _output?.Stop(); }
        catch (Exception) { }
        Kill();
    }

    private async Task<string?> RunAsync()
    {
        var ct = _cts.Token;
        Task? feed = null;
        try
        {
            _output = _openOutput();
            ct.ThrowIfCancellationRequested();
            await _tail.OpenAsync(ct).ConfigureAwait(false);
            var process = StartProcess();
            ct.ThrowIfCancellationRequested();

            feed = Task.Run(async () =>
            {
                try { await _tail.RunAsync(process.StandardInput.BaseStream, ct).ConfigureAwait(false); }
                finally { CloseInput(process); }
            }, CancellationToken.None);
            var played = await Task.Factory.StartNew(() => Pump(process.StandardOutput.BaseStream, ct),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);

            if (!_stopped) _output.Drain();   // the sound that is already queued plays out

            // ffmpeg is over. After a normal end the feeder is over too; if not, ffmpeg died on its own.
            await Task.WhenAny(feed, Task.Delay(FeedGrace)).ConfigureAwait(false);
            var died = !feed.IsCompleted && !_stopped;
            if (died) _cts.Cancel();
            try { await feed.ConfigureAwait(false); }   // a failure of the file reading ends up here
            catch (OperationCanceledException) when (died) { }
            if (_stopped) return null;
            return played == 0 ? NoSoundReason() : died ? "The sound stopped" : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ListenException ex)
        {
            return _stopped ? null : ex.Message;
        }
        catch (Exception)
        {
            return _stopped ? null : "The sound stopped";   // whatever it was, it ends listening and nothing else
        }
        finally
        {
            await CleanupAsync(feed).ConfigureAwait(false);
        }
    }

    private Process StartProcess()
    {
        var psi = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in FfmpegArgs.Listen(_tail.Container)) psi.ArgumentList.Add(arg);
        var process = new Process { StartInfo = psi };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (_lastLines)
            {
                if (_lastLines.Count == LastLinesKept) _lastLines.Dequeue();
                _lastLines.Enqueue(e.Data);
            }
        };
        _process = process;
        try
        {
            process.Start();
            ProcessId = process.Id;
            _job.Assign(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Kill();
            throw new ListenException("FFmpeg could not be started");
        }
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>Reads the PCM, scales it and plays it. Returns how many bytes were played.</summary>
    private long Pump(Stream pcm, CancellationToken ct)
    {
        var output = _output!;
        var read = new byte[32 * 1024];
        var scaled = new byte[read.Length + PcmVolume.FrameBytes];
        var volume = new PcmVolume();
        long total = 0;
        int n;
        while (!ct.IsCancellationRequested && (n = pcm.Read(read, 0, read.Length)) > 0)
        {
            var count = volume.Process(read.AsSpan(0, n), scaled, _volume());
            if (count == 0) continue;
            output.Write(scaled.AsSpan(0, count));
            if (total == 0) _firstSound();
            total += count;
        }
        return total;
    }

    private string NoSoundReason()
    {
        string[] lines;
        lock (_lastLines) lines = [.. _lastLines];
        return lines.Any(l => l.Contains("matches no streams", StringComparison.OrdinalIgnoreCase))
            ? "The recording has no audio track"
            : "The sound could not be played";
    }

    private static void CloseInput(Process process)
    {
        try { process.StandardInput.Close(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }   // already gone
    }

    private void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }   // already gone
    }

    /// <summary>Process gone, device closed, file closed, no task left.</summary>
    private async Task CleanupAsync(Task? feed)
    {
        _cts.Cancel();
        Kill();
        if (feed != null)
        {
            try { await feed.ConfigureAwait(false); }
            catch (Exception) { }   // the reason was already reported
        }
        var process = _process;
        if (process != null)
        {
            try
            {
                using var limit = new CancellationTokenSource(ExitWait);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
            process.Dispose();
        }
        try { _output?.Dispose(); }
        catch (Exception) { }
        _tail.Close();
    }
}
