namespace StreamRecorder.Engine;

/// <summary>
/// Scales 16-bit little-endian stereo samples. The bytes arrive in any chunk size: a rest of less than one frame
/// (4 bytes) waits for the next chunk, so no sample or channel is ever split.
/// </summary>
internal sealed class PcmVolume
{
    public const int FrameBytes = 4;

    private readonly byte[] _rest = new byte[FrameBytes];
    private int _restLength;

    /// <summary>Writes the scaled whole frames to <paramref name="output"/> (at least input + 3 bytes). Returns the byte count.</summary>
    public int Process(ReadOnlySpan<byte> input, Span<byte> output, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        var written = 0;
        if (_restLength > 0)
        {
            var take = Math.Min(FrameBytes - _restLength, input.Length);
            input[..take].CopyTo(_rest.AsSpan(_restLength));
            _restLength += take;
            input = input[take..];
            if (_restLength < FrameBytes) return 0;
            _rest.CopyTo(output);
            written = FrameBytes;
            _restLength = 0;
        }

        var whole = input.Length / FrameBytes * FrameBytes;
        input[..whole].CopyTo(output[written..]);
        input[whole..].CopyTo(_rest);
        _restLength = input.Length - whole;
        Scale(output.Slice(0, written + whole), percent);
        return written + whole;
    }

    /// <summary>100 leaves the samples as they are, 0 gives exact silence. Whole samples only.</summary>
    public static void Scale(Span<byte> pcm, int percent)
    {
        if (percent >= 100) return;
        if (percent <= 0)
        {
            pcm.Clear();
            return;
        }
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            var scaled = sample * percent / 100;
            pcm[i] = (byte)scaled;
            pcm[i + 1] = (byte)(scaled >> 8);
        }
    }
}
