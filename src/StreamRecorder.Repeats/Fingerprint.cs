using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace StreamRecorder.Repeats;

/// <summary>Raw chromaprint items of one recording. The lookup index is built on first use and then reused.</summary>
public sealed class Fingerprint
{
    /// <summary>Chromaprint algorithm 1: 11025 Hz input, one item every 1365 samples.</summary>
    public const double ItemsPerSecond = 11025.0 / 1365.0;

    private readonly uint[] _items;
    private readonly Lazy<FingerprintIndex> _index;

    public Fingerprint(uint[] items)
    {
        _items = items;
        _index = new Lazy<FingerprintIndex>(() => new FingerprintIndex(_items));
    }

    public ReadOnlySpan<uint> Items => _items;

    public int Length => _items.Length;

    public double DurationSeconds => _items.Length / ItemsPerSecond;

    /// <summary>All the sound that ffmpeg decoded from the file, every audio track together. Null: it was not counted.</summary>
    public double? SoundSeconds { get; init; }

    internal FingerprintIndex Index => _index.Value;

    /// <summary>Reads ffmpeg's raw output (little-endian uint32 items).</summary>
    public static async Task<Fingerprint> LoadAsync(string path, CancellationToken cancellationToken = default, double? soundSeconds = null)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (bytes.Length == 0 || bytes.Length % sizeof(uint) != 0)
            throw new InvalidDataException($"Not a fingerprint file: {path}");

        uint[] items = MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
        if (!BitConverter.IsLittleEndian)
            BinaryPrimitives.ReverseEndianness(items, items);
        return new Fingerprint(items) { SoundSeconds = soundSeconds };
    }
}
