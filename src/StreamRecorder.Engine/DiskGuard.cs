namespace StreamRecorder.Engine;

internal enum DiskChange { None, BecameLow, Recovered }

/// <summary>Watches the free space of the recordings drive (spec 6.1). The engine calls <see cref="Check"/> every 15 s.</summary>
internal sealed class DiskGuard(Func<long?> freeBytes, Func<int> minFreeGb)
{
    private const long Gb = 1024L * 1024 * 1024;

    private readonly object _gate = new();
    private bool _low;

    /// <summary>True while free space is below the limit. New recordings must not start then.</summary>
    public bool IsLow
    {
        get { lock (_gate) return _low; }
    }

    /// <summary>Reads the free space and reports whether the state flipped. Unknown free space counts as fine.</summary>
    public DiskChange Check()
    {
        lock (_gate)
        {
            var limit = minFreeGb() * Gb;
            var low = limit > 0 && freeBytes() is { } free && free < limit;
            if (low == _low) return DiskChange.None;
            _low = low;
            return low ? DiskChange.BecameLow : DiskChange.Recovered;
        }
    }
}
