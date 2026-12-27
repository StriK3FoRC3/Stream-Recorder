using System.Buffers.Binary;

namespace StreamRecorder.Engine;

/// <summary>
/// The 2 bytes of an AAC config that matter here, and the bytes that were changed to fix them (see <see cref="MatroskaAacLabel.Fix"/>).
/// </summary>
/// <param name="Path">The file that was changed.</param>
/// <param name="Offset">Where the changed span starts.</param>
/// <param name="Before">The bytes of the span as ffmpeg wrote them.</param>
/// <param name="After">The bytes of the span as they are now.</param>
internal sealed record AacLabelFix(string Path, long Offset, byte[] Before, byte[] After)
{
    /// <summary>Puts ffmpeg's bytes back, in one write. Never throws; false when it did not work.</summary>
    public bool Undo() => MatroskaAacLabel.WriteSpan(Path, Offset, Before);
}

/// <summary>
/// An unfinished .mkv keeps the Tracks element of its header, and for AAC from MPEG-TS or HLS that header has no CodecPrivate
/// (ffmpeg only learns the AAC config with the first packet and writes it at the end). When ffmpeg repairs such a file it has to
/// guess a config and takes the object type from the CodecID text "A_AAC": 4 (AAC-LTP). The sound is AAC-LC (2). VLC and ffmpeg
/// play it anyway, Windows reports "UnsupportedEncoderProperties". This changes the guess to AAC-LC in the NEW file:
/// 1 config byte, and the 4 bytes of the CRC-32 of the Tracks element when there is one.
/// <para>
/// The bytes come from a file, so they are untrusted: only the first <see cref="HeadBytes"/> are read, every id, size and offset is
/// checked against them, unknown and oversized elements end the walk, and nothing throws. Anything unclear means "do nothing".
/// </para>
/// </summary>
internal static class MatroskaAacLabel
{
    /// <summary>The header part that is read. The Tracks element of an ffmpeg file is far inside it.</summary>
    public const int HeadBytes = 64 * 1024;

    private const int MaxElements = 10_000;   // a walk never takes more steps than this, whatever the bytes say
    private const int MaxTracks = 256;
    private const int AacLtp = 4;
    private const int AacLc = 2;

    private const uint IdEbml = 0x1A45DFA3;
    private const uint IdSegment = 0x18538067;
    private const uint IdCluster = 0x1F43B675;
    private const uint IdTracks = 0x1654AE6B;
    private const uint IdTrackEntry = 0xAE;
    private const uint IdTrackType = 0x83;
    private const uint IdCodecId = 0x86;
    private const uint IdCodecPrivate = 0x63A2;
    private const uint IdCrc32 = 0xBF;

    private static ReadOnlySpan<byte> CodecAac => "A_AAC"u8;

    private readonly record struct Track(long TrackType, bool IsAac, bool IsPlainAacId, int PrivateOffset, int PrivateLength);

    /// <param name="CrcOffset">Where the 4 bytes of the CRC-32 are (the first element of the payload), or -1 when there is none.
    /// The check sum covers everything after them up to <paramref name="PayloadEnd"/>.</param>
    private sealed record Tracks(int PayloadStart, int PayloadEnd, int CrcOffset, List<Track> Entries);

    // ---- the source file: which sound tracks only get a guessed label? ----

    /// <summary>
    /// Looks at a file that is about to be repaired. One entry per sound track in file order: true when the track is AAC with the plain
    /// CodecID "A_AAC" and has no CodecPrivate, so that the repair has to guess its config. Null when the file is not an unfinished
    /// .mkv, has no such track, or the header is not clear. Never throws.
    /// </summary>
    public static bool[]? FindGuessed(string path)
    {
        try
        {
            if (MatroskaCheck.Inspect(path) != MatroskaState.Unfinished) return null;
            var head = ReadHead(path);
            var tracks = head == null ? null : Parse(head);
            if (tracks == null) return null;
            var audio = AudioTracks(tracks);
            if (audio == null) return null;
            var guessed = audio.Select(t => t.IsPlainAacId && t.PrivateLength == 0).ToArray();
            return guessed.Any(g => g) ? guessed : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)   // the contract is "never throws"; the parser itself does not either
        {
            return null;
        }
    }

    // ---- the new file: fix the guess ----

    /// <summary>
    /// Changes the object type of the AAC config from LTP (4, ffmpeg's guess) to LC (2) in the sound tracks that <paramref name="guessed"/> names
    /// (<see cref="FindGuessed"/> of the file this one was made from), and fixes the CRC-32 of the Tracks element when there is one.
    /// The length of the file stays. One write over the changed span. A config of another kind (not 2 bytes, another object type)
    /// is not touched. Returns what was changed, or null when nothing was (also when anything was unclear or went wrong). Never throws.
    /// </summary>
    public static AacLabelFix? Fix(string path, IReadOnlyList<bool> guessed)
    {
        try
        {
            var head = ReadHead(path);
            var tracks = head == null ? null : Parse(head);
            if (head == null || tracks == null) return null;
            var audio = AudioTracks(tracks);
            if (audio == null || audio.Count != guessed.Count) return null;

            var offsets = new List<int>();
            for (var i = 0; i < audio.Count; i++)
            {
                var t = audio[i];
                if (!guessed[i] || !t.IsAac || t.PrivateLength != 2) continue;
                if (head[t.PrivateOffset] >> 3 != AacLtp) continue;
                offsets.Add(t.PrivateOffset);
            }
            if (offsets.Count == 0) return null;

            // the CRC only counts when it is right now: a file whose check sum is wrong is not one that ffmpeg just wrote
            if (tracks.CrcOffset >= 0 && Crc(Covered(head, tracks)) != BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(tracks.CrcOffset, 4)))
                return null;

            var patched = (byte[])head.Clone();
            foreach (var offset in offsets) patched[offset] = (byte)((AacLc << 3) | (patched[offset] & 0x07));
            var start = tracks.CrcOffset >= 0 ? Math.Min(tracks.CrcOffset, offsets.Min()) : offsets.Min();
            var end = offsets.Max() + 1;
            if (tracks.CrcOffset >= 0)
                BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(tracks.CrcOffset, 4), Crc(Covered(patched, tracks)));

            var before = head.AsSpan(start..end).ToArray();
            var after = patched.AsSpan(start..end).ToArray();
            return WriteSpan(path, start, after) ? new AacLabelFix(path, start, before, after) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The bytes the CRC-32 of the Tracks element covers: everything after the CRC element.</summary>
    private static ReadOnlySpan<byte> Covered(byte[] data, Tracks tracks) =>
        data.AsSpan(tracks.CrcOffset + 4, tracks.PayloadEnd - (tracks.CrcOffset + 4));

    /// <summary>One write of <paramref name="bytes"/> at <paramref name="offset"/>. The file length never changes. False on any problem.</summary>
    internal static bool WriteSpan(string path, long offset, byte[] bytes)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (offset < 0 || offset + bytes.Length > RandomAccess.GetLength(handle)) return false;
            RandomAccess.Write(handle, bytes, offset);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            return false;
        }
    }

    // ---- reading ----

    private static byte[]? ReadHead(string path)
    {
        try
        {
            // ReadWrite and Delete: the file may be open somewhere else; this never keeps anyone from replacing it
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var head = new byte[HeadBytes];
            var read = 0;
            while (read < head.Length)
            {
                var n = stream.Read(head, read, head.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return head.AsSpan(0, read).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>The sound tracks in file order, or null when a track has no type (then the order cannot be trusted).</summary>
    private static List<Track>? AudioTracks(Tracks tracks)
    {
        if (tracks.Entries.Any(t => t.TrackType < 0)) return null;
        return tracks.Entries.Where(t => t.TrackType == 2).ToList();
    }

    /// <summary>EBML id at <paramref name="pos"/>: 1 to 4 bytes, the length is in the leading bits of the first byte.</summary>
    private static bool TryReadId(ReadOnlySpan<byte> data, long pos, out uint id, out int length)
    {
        id = 0;
        length = 0;
        if (pos < 0 || pos >= data.Length) return false;
        var first = data[(int)pos];
        length = first == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
        if (length is < 1 or > 4 || pos + length > data.Length) { length = 0; return false; }
        for (var i = 0; i < length; i++) id = (id << 8) | data[(int)pos + i];
        return true;
    }

    /// <summary>EBML size at <paramref name="pos"/>: 1 to 8 bytes. <paramref name="unknown"/> when every value bit is set.</summary>
    private static bool TryReadSize(ReadOnlySpan<byte> data, long pos, out long size, out int length, out bool unknown)
    {
        size = 0;
        unknown = false;
        length = 0;
        if (pos < 0 || pos >= data.Length) return false;
        var first = data[(int)pos];
        length = MatroskaScanner.SizeLength(first);
        if (length == 0 || pos + length > data.Length) { length = 0; return false; }
        ulong value = (uint)(first & (0xFF >> length));
        var allOnes = value == (uint)(0xFF >> length);
        for (var i = 1; i < length; i++)
        {
            var b = data[(int)pos + i];
            value = (value << 8) | b;
            allOnes &= b == 0xFF;
        }
        unknown = allOnes;
        if (value > long.MaxValue) { unknown = true; return true; }   // nobody can use a size like that
        size = (long)value;
        return true;
    }

    /// <summary>One element header at <paramref name="pos"/>, and where its payload ends. False when anything is off, also when the element reaches past <paramref name="limit"/>.</summary>
    private static bool TryReadElement(ReadOnlySpan<byte> data, long pos, long limit, out uint id, out long payload, out long end)
    {
        payload = end = 0;
        if (!TryReadId(data, pos, out id, out var idLength)) return false;
        if (!TryReadSize(data, pos + idLength, out var size, out var sizeLength, out var unknown) || unknown) return false;
        payload = pos + idLength + sizeLength;
        end = payload + size;   // both are far below long.MaxValue: pos is inside the buffer, size is a long that fits 7 bytes of value
        return size >= 0 && end >= payload && end <= limit;
    }

    // ---- the walk: EBML header, Segment, its children up to Tracks, then the TrackEntry elements ----

    private static Tracks? Parse(byte[] data)
    {
        // EBML header, then the Segment (its size may be unknown: that is a killed file)
        if (!TryReadElement(data, 0, data.Length, out var id, out _, out var pos) || id != IdEbml) return null;
        if (!TryReadId(data, pos, out var segment, out var idLength) || segment != IdSegment) return null;
        if (!TryReadSize(data, pos + idLength, out _, out var sizeLength, out _)) return null;
        pos += idLength + sizeLength;

        for (var count = 0; count < MaxElements && pos < data.Length; count++)
        {
            if (!TryReadElement(data, pos, data.Length, out id, out var payload, out var end)) return null;   // unknown size, or not all of it is here
            if (id == IdCluster) return null;   // the media data: there are no Tracks before it
            if (id == IdTracks) return ParseTracks(data, (int)payload, (int)end);
            pos = end;
        }
        return null;
    }

    private static Tracks? ParseTracks(byte[] data, int start, int end)
    {
        var entries = new List<Track>();
        var crc = -1;
        var pos = (long)start;
        for (var count = 0; count < MaxElements && pos < end; count++)
        {
            if (!TryReadElement(data, pos, end, out var id, out var payload, out var next)) return null;
            if (id == IdCrc32 && pos == start && next - payload == 4) crc = (int)payload;
            else if (id == IdTrackEntry)
            {
                if (entries.Count >= MaxTracks) return null;
                var entry = ParseTrackEntry(data, (int)payload, (int)next);
                if (entry == null) return null;
                entries.Add(entry.Value);
            }
            pos = next;
        }
        return pos == end ? new Tracks(start, end, crc, entries) : null;
    }

    private static Track? ParseTrackEntry(byte[] data, int start, int end)
    {
        long type = -1;
        var aac = false;
        var plainId = false;
        var privateOffset = -1;
        var privateLength = 0;
        var pos = (long)start;
        for (var count = 0; count < MaxElements && pos < end; count++)
        {
            if (!TryReadElement(data, pos, end, out var id, out var payload, out var next)) return null;
            var length = next - payload;
            if (id == IdTrackType && length is >= 1 and <= 8)
            {
                type = 0;
                for (var i = payload; i < next; i++) type = (type << 8) | data[(int)i];
            }
            else if (id == IdCodecId && length <= 64)
            {
                var text = data.AsSpan((int)payload, (int)length);
                plainId = text.SequenceEqual(CodecAac);
                aac = text.StartsWith(CodecAac);
            }
            else if (id == IdCodecPrivate && privateOffset < 0 && length <= int.MaxValue)
            {
                privateOffset = (int)payload;
                privateLength = (int)length;
            }
            pos = next;
        }
        return pos == end ? new Track(type, aac, plainId, privateOffset, privateLength) : null;
    }

    // ---- CRC-32 (zlib, IEEE 802.3), the one Matroska uses ----

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    internal static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ uint.MaxValue;
    }
}
