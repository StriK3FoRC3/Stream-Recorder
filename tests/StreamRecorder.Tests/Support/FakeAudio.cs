using System.Diagnostics;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>
/// A sound output that plays nothing. It keeps the bytes it was given and paces Write like a real device
/// (blocks while more than 400 ms is queued), so a test can see whether the sound arrives at real-time speed.
/// Tests never use the real sound device.
/// </summary>
internal sealed class FakeAudioOutput : IAudioOutput
{
    private const double BytesPerSecond = 192000;
    private const double QueueSeconds = 0.4;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private readonly List<(TimeSpan At, long Bytes)> _timeline = [];
    private readonly CancellationTokenSource _stop = new();
    private double _queuedAhead;   // seconds of sound written but not yet "played", measured at _measuredAt
    private TimeSpan _measuredAt;
    private long _bytes;
    private bool _anySound;
    private long _lastSoundBytes;

    public long Bytes { get { lock (_gate) return _bytes; } }
    public bool AnySound { get { lock (_gate) return _anySound; } }

    /// <summary>The byte count at the end of the last Write that held a non-zero sample.</summary>
    public long LastSoundBytes { get { lock (_gate) return _lastSoundBytes; } }
    public bool Stopped => _stop.IsCancellationRequested;
    public bool Disposed { get; private set; }
    public bool Drained { get; private set; }

    /// <summary>Total bytes received at each Write, with the time since the first one.</summary>
    public (TimeSpan At, long Bytes)[] Timeline { get { lock (_gate) return [.. _timeline]; } }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        double wait;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            if (!_clock.IsRunning) _clock.Start();
            var now = _clock.Elapsed;
            _queuedAhead = Math.Max(0, _queuedAhead - (now - _measuredAt).TotalSeconds) + pcm.Length / BytesPerSecond;
            _measuredAt = now;
            _bytes += pcm.Length;
            if (pcm.ContainsAnyExcept((byte)0))
            {
                _anySound = true;
                _lastSoundBytes = _bytes;
            }
            _timeline.Add((now, _bytes));
            wait = _queuedAhead - QueueSeconds;
        }
        if (wait > 0) _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(wait));
    }

    public void Drain()
    {
        double wait;
        lock (_gate) wait = Math.Max(0, _queuedAhead - (_clock.Elapsed - _measuredAt).TotalSeconds);
        if (wait > 0) _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(wait, 1)));
        Drained = true;
    }

    public void Stop() => _stop.Cancel();

    public void Dispose()
    {
        Disposed = true;
        _stop.Cancel();
    }
}

/// <summary>Hands out <see cref="FakeAudioOutput"/>s and remembers them.</summary>
internal sealed class FakeAudio
{
    private readonly List<FakeAudioOutput> _outputs = [];

    /// <summary>When set, opening fails with this message (no sound device).</summary>
    public string? OpenFails { get; set; }

    public FakeAudioOutput[] Outputs
    {
        get { lock (_outputs) return [.. _outputs]; }
    }

    public IAudioOutput Open()
    {
        if (OpenFails != null) throw new ListenException(OpenFails);
        var output = new FakeAudioOutput();
        lock (_outputs) _outputs.Add(output);
        return output;
    }
}
