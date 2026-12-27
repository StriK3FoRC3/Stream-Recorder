namespace StreamRecorder.Engine;

/// <summary>
/// The average speed of the last seconds, from the size of a growing file. Twitch and YouTube send chunks of a few seconds: from one
/// second to the next the file grows by a whole chunk or not at all, so only an average over several chunks is a useful number.
/// </summary>
internal sealed class SpeedWindow
{
    public static readonly TimeSpan Length = TimeSpan.FromSeconds(10);

    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
    private long _lastBytes;

    /// <summary>Adds the size at this moment and returns the average in kbit/s. 0 until the first data, and when nothing came for the whole window.</summary>
    public double Add(TimeSpan now, long bytes)
    {
        // the wait before the first data is not part of the average: only the last empty sample stays, as the starting point
        if (_lastBytes == 0)
            while (_samples.Count > 1) _samples.Dequeue();
        _samples.Enqueue((now, bytes));
        _lastBytes = bytes;
        while (_samples.Count > 2 && now - _samples.Peek().At > Length) _samples.Dequeue();

        var (at, before) = _samples.Peek();
        var seconds = (now - at).TotalSeconds;
        return seconds > 0 ? Math.Max(0, bytes - before) * 8 / 1000.0 / seconds : 0;
    }
}