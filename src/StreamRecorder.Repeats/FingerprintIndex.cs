namespace StreamRecorder.Repeats;

/// <summary>
/// Where does a 16 bit part of an item occur? Four bands per item, so one wrong bit
/// does not break all four lookups. Each band is stored as starts + positions (CSR).
/// </summary>
public sealed class FingerprintIndex
{
    public const int BandCount = 4;
    private const int KeyCount = 1 << 16;

    private readonly int[][] _starts = new int[BandCount][];
    private readonly int[][] _positions = new int[BandCount][];

    public FingerprintIndex(ReadOnlySpan<uint> items)
    {
        var next = new int[KeyCount];
        for (int band = 0; band < BandCount; band++)
        {
            var starts = new int[KeyCount + 1];
            foreach (uint item in items)
                starts[Key(item, band) + 1]++;
            for (int key = 0; key < KeyCount; key++)
                starts[key + 1] += starts[key];

            var positions = new int[items.Length];
            Array.Copy(starts, next, KeyCount);
            for (int i = 0; i < items.Length; i++)
                positions[next[Key(items[i], band)]++] = i;

            _starts[band] = starts;
            _positions[band] = positions;
        }
    }

    /// <summary>All positions whose item has this key in this band, ascending.</summary>
    public ReadOnlySpan<int> Positions(int band, int key)
    {
        int start = _starts[band][key];
        return _positions[band].AsSpan(start, _starts[band][key + 1] - start);
    }

    /// <summary>Band 0: low half. Band 1: high half. Band 2: bits 0x33333333. Band 3: bits 0xCCCCCCCC.</summary>
    public static int Key(uint item, int band) => band switch
    {
        0 => (int)(item & 0xFFFF),
        1 => (int)(item >> 16),
        2 => Pack(item),
        _ => Pack(item >> 2),
    };

    // Packs the bits selected by 0x33333333 into 16 bits.
    private static int Pack(uint value)
    {
        value &= 0x33333333;
        value = (value | (value >> 2)) & 0x0F0F0F0F;
        value = (value | (value >> 4)) & 0x00FF00FF;
        return (int)((value | (value >> 8)) & 0xFFFF);
    }
}
