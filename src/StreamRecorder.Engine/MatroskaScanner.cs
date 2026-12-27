using System.Numerics;

namespace StreamRecorder.Engine;

/// <summary>
/// Finds Cluster starts in Matroska bytes. The bytes come from a network stream, so they are untrusted:
/// every offset is checked, every search moves forward and nothing is allocated.
/// </summary>
internal static class MatroskaScanner
{
    private static ReadOnlySpan<byte> ClusterId => [0x1F, 0x43, 0xB6, 0x75];

    private const byte Timestamp = 0xE7;
    private const byte Crc32 = 0xBF;

    /// <summary>The EBML magic every Matroska file starts with.</summary>
    public static bool IsEbml(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3;

    /// <summary>Length (1 to 8) of an EBML size field, judged by the leading bits of its first byte. 0 = not valid.</summary>
    public static int SizeLength(byte first) => first == 0 ? 0 : BitOperations.LeadingZeroCount((uint)first) - 23;

    /// <summary>
    /// A Cluster starts at <paramref name="index"/>: its id, a valid size field (any value, the unknown-size one too), and directly after it the
    /// Timestamp (E7) or CRC-32 (BF) element. A candidate that the end of the data cuts off is not accepted.
    /// </summary>
    public static bool IsClusterStart(ReadOnlySpan<byte> data, int index)
    {
        if (index < 0 || (long)index + ClusterId.Length >= data.Length) return false;
        if (!data.Slice(index, ClusterId.Length).SequenceEqual(ClusterId)) return false;
        var length = SizeLength(data[index + ClusterId.Length]);
        if (length == 0) return false;
        var next = (long)index + ClusterId.Length + length;
        return next < data.Length && data[(int)next] is Timestamp or Crc32;
    }

    /// <summary>Index of the first valid Cluster start, or -1. Everything before it is the header.</summary>
    public static int FindFirstCluster(ReadOnlySpan<byte> data)
    {
        var from = 0;
        while (from < data.Length)
        {
            var found = data[from..].IndexOf(ClusterId);
            if (found < 0) return -1;
            var at = from + found;
            if (IsClusterStart(data, at)) return at;
            from = at + 1;
        }
        return -1;
    }

    /// <summary>
    /// Where to start listening: the second-to-last valid Cluster start in the data (a cushion against drop-outs),
    /// or the only one. -1 when there is none.
    /// </summary>
    public static int FindStartCluster(ReadOnlySpan<byte> data)
    {
        int last = -1, previous = -1;
        var from = 0;
        while (from < data.Length)
        {
            var found = data[from..].IndexOf(ClusterId);
            if (found < 0) break;
            var at = from + found;
            if (IsClusterStart(data, at))
            {
                previous = last;
                last = at;
            }
            from = at + 1;
        }
        return previous >= 0 ? previous : last;
    }
}
