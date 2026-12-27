namespace StreamRecorder.Tests;

/// <summary>
/// The first bytes of Matroska files as ffmpeg 9.1 writes them (copied from real files). The Segment starts at offset 40:
/// its size is 01 FF FF FF FF FF FF FF while ffmpeg runs or when it was killed, and the real size after a clean end.
/// </summary>
internal static class MkvFixtures
{
    /// <summary>The EBML header (40 bytes) of every file ffmpeg writes with "-f matroska".</summary>
    public static readonly byte[] EbmlHeader =
    [
        0x1A, 0x45, 0xDF, 0xA3, 0xA3, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81, 0x01, 0x42, 0xF2, 0x81, 0x04, 0x42, 0xF3, 0x81,
        0x08, 0x42, 0x82, 0x88, 0x6D, 0x61, 0x74, 0x72, 0x6F, 0x73, 0x6B, 0x61, 0x42, 0x87, 0x81, 0x04, 0x42, 0x85, 0x81, 0x02,
    ];

    public static readonly byte[] SegmentId = [0x18, 0x53, 0x80, 0x67];
    public static readonly byte[] UnknownSize = [0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
    public static readonly byte[] KnownSize = [0x01, 0x00, 0x00, 0x00, 0x00, 0x25, 0x5B, 0xD3];

    /// <summary>A file that was killed: the Segment has the unknown size, the rest is filler.</summary>
    public static byte[] Unfinished(int total = 200_000) => Build(UnknownSize, total);

    /// <summary>A file that ended cleanly: the Segment has its real size and a SeekHead follows.</summary>
    public static byte[] Finished(int total = 200_000) => Build(KnownSize, total);

    private static byte[] Build(byte[] segmentSize, int total)
    {
        byte[] seekHead = [0x11, 0x4D, 0x9B, 0x74, 0xC1];
        byte[] head = [.. EbmlHeader, .. SegmentId, .. segmentSize];
        var bytes = new byte[Math.Max(total, head.Length)];
        head.CopyTo(bytes, 0);
        if (segmentSize == KnownSize) seekHead.CopyTo(bytes, head.Length);
        return bytes;
    }
}
