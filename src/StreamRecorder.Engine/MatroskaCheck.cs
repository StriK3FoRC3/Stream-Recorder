namespace StreamRecorder.Engine;

/// <summary>Whether the end of a Matroska file was written. Unknown is never a reason to touch a file.</summary>
internal enum MatroskaState { Unknown, Finished, Unfinished }

/// <summary>
/// Tells a finished .mkv from one whose writer was killed. ffmpeg writes the Segment of a Matroska file with an
/// "unknown size" first and fills in the real size, the duration and the seek index only when it ends cleanly.
/// A killed file therefore keeps the unknown size (01 FF FF FF FF FF FF FF at offset 44) and cannot be skipped in.
/// Reads only the first few KB, never throws.
/// </summary>
internal static class MatroskaCheck
{
    public const int HeadBytes = 4096;

    private static ReadOnlySpan<byte> SegmentId => [0x18, 0x53, 0x80, 0x67];

    /// <summary>Only .mkv files are looked at. Any problem with the file (missing, locked, too short, not Matroska) is Unknown.</summary>
    public static MatroskaState Inspect(string path)
    {
        try
        {
            if (!string.Equals(Path.GetExtension(path), ".mkv", StringComparison.OrdinalIgnoreCase)) return MatroskaState.Unknown;
            // ReadWrite: the file may still be open in a player or another tool. Delete: never keep anyone from replacing it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var head = new byte[HeadBytes];
            var read = 0;
            while (read < head.Length)
            {
                var n = stream.Read(head, read, head.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return Inspect(head.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return MatroskaState.Unknown;
        }
    }

    /// <summary>The same judgement for the first bytes of a file.</summary>
    public static MatroskaState Inspect(ReadOnlySpan<byte> head)
    {
        if (!MatroskaScanner.IsEbml(head)) return MatroskaState.Unknown;

        // EBML header: id (4 bytes), size, content. The Segment follows it directly.
        if (!TryReadSize(head, 4, out var headerSize, out var headerLength, out var headerUnknown) || headerUnknown)
            return MatroskaState.Unknown;
        var segment = 4L + headerLength + headerSize;
        if (segment + SegmentId.Length >= head.Length) return MatroskaState.Unknown;
        if (!head.Slice((int)segment, SegmentId.Length).SequenceEqual(SegmentId)) return MatroskaState.Unknown;

        if (!TryReadSize(head, (int)segment + SegmentId.Length, out _, out _, out var unknownSize)) return MatroskaState.Unknown;
        return unknownSize ? MatroskaState.Unfinished : MatroskaState.Finished;
    }

    /// <summary>An EBML size field at <paramref name="index"/>. False when it is not valid or cut off by the end of the data.</summary>
    private static bool TryReadSize(ReadOnlySpan<byte> data, int index, out long value, out int length, out bool unknown)
    {
        value = 0;
        unknown = false;
        length = 0;
        if (index < 0 || index >= data.Length) return false;
        length = MatroskaScanner.SizeLength(data[index]);
        if (length == 0 || index + length > data.Length) return false;

        value = data[index] & (0xFF >> length);   // drop the length marker bit
        var allOnes = value == (0xFF >> length);
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | data[index + i];
            allOnes &= data[index + i] == 0xFF;
        }
        unknown = allOnes;   // every value bit set: the size is not known (yet)
        return true;
    }
}
