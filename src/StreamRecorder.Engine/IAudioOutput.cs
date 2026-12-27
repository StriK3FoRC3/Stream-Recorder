namespace StreamRecorder.Engine;

/// <summary>A sound output that plays 48000 Hz, stereo, 16 bit PCM. Tests use a fake; the real one is <see cref="WaveOutAudio"/>.</summary>
internal interface IAudioOutput : IDisposable
{
    /// <summary>Queues the samples. Blocks while more than about 400 ms is queued. Returns at once after <see cref="Stop"/>.</summary>
    void Write(ReadOnlySpan<byte> pcm);

    /// <summary>Plays what is queued (also the last partial buffer), but waits at most about a second.</summary>
    void Drain();

    /// <summary>Silences and closes the device at once. Safe to call from another thread; a blocked Write returns.</summary>
    void Stop();
}
