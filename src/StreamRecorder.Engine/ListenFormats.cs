namespace StreamRecorder.Engine;

internal enum ListenContainer { Unknown, Matroska, MpegTs }

/// <summary>What the recorders write and where listening starts in it.</summary>
internal static class ListenFormats
{
    public const int TsPacket = 188;

    /// <summary>Bytes needed to tell the containers apart (two MPEG-TS sync bytes).</summary>
    public const int SniffBytes = TsPacket + 1;

    private const long TsMinBehind = 256 * 1024;
    private static readonly TimeSpan TsBehind = TimeSpan.FromSeconds(6);

    /// <summary>EBML magic = Matroska (ffmpeg, Mkv and Mp4 settings). Sync byte 0x47 at 0 and at 188 = MPEG-TS (Ts setting, streamlink).</summary>
    public static ListenContainer Sniff(ReadOnlySpan<byte> head)
    {
        if (MatroskaScanner.IsEbml(head)) return ListenContainer.Matroska;
        if (head.Length >= SniffBytes && head[0] == 0x47 && head[TsPacket] == 0x47) return ListenContainer.MpegTs;
        return ListenContainer.Unknown;
    }

    /// <summary>
    /// Offset in a growing MPEG-TS file: a multiple of 188, about 6 seconds before the end (the rate comes from the
    /// size and the age of the recording), at least 256 KB before the end, or 0.
    /// </summary>
    public static long TsStart(long size, TimeSpan age)
    {
        if (size <= TsMinBehind || age < TsBehind) return 0;
        var behind = Math.Max(TsMinBehind, (long)(size / age.TotalSeconds * TsBehind.TotalSeconds));
        var start = size - behind;
        return start <= 0 ? 0 : start / TsPacket * TsPacket;
    }
}
