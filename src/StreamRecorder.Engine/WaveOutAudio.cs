using System.Runtime.InteropServices;

namespace StreamRecorder.Engine;

/// <summary>
/// The real sound output: winmm waveOut on the default device, 48000 Hz stereo 16 bit. A pool of 8 buffers of 50 ms
/// lives in unmanaged memory. The driver never calls back into managed code (CALLBACK_NULL); a buffer that is
/// free again is found by its done flag.
/// </summary>
internal sealed class WaveOutAudio : IAudioOutput
{
    public const int SampleRate = 48000;
    public const int BytesPerSecond = SampleRate * PcmVolume.FrameBytes;

    private const int BufferCount = 8;
    private const int BufferBytes = BytesPerSecond / 20;   // 50 ms
    private const int HeaderSize = 48;                     // sizeof(WAVEHDR) on x64
    private const int FlagsOffset = 24;
    private const int Done = 0x1, Prepared = 0x2, InQueue = 0x10;
    private const uint WaveMapper = 0xFFFFFFFF;
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly IntPtr[] _headers = new IntPtr[BufferCount];
    private readonly IntPtr[] _data = new IntPtr[BufferCount];
    private readonly bool[] _queued = new bool[BufferCount];
    private readonly byte[] _scratch = new byte[BufferBytes];
    private IntPtr _device;
    private int _current = -1;   // the buffer being filled
    private int _filled;
    private bool _closed;

    private WaveOutAudio() { }

    /// <summary>False on a machine without a sound device.</summary>
    public static bool HasDevice => waveOutGetNumDevs() > 0;

    /// <summary>Opens the default device. Throws <see cref="ListenException"/> when that is not possible.</summary>
    public static WaveOutAudio Open()
    {
        var output = new WaveOutAudio();
        try
        {
            output.OpenDevice();
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void OpenDevice()
    {
        if (!HasDevice) throw new ListenException("No sound device found");
        var format = new WaveFormat
        {
            FormatTag = 1,   // WAVE_FORMAT_PCM
            Channels = 2,
            SamplesPerSec = SampleRate,
            AvgBytesPerSec = BytesPerSecond,
            BlockAlign = PcmVolume.FrameBytes,
            BitsPerSample = 16,
        };
        if (waveOutOpen(out var device, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            throw new ListenException("The sound device could not be opened");
        _device = device;

        for (var i = 0; i < BufferCount; i++)
        {
            _data[i] = Marshal.AllocHGlobal(BufferBytes);
            _headers[i] = Marshal.AllocHGlobal(HeaderSize);
            for (var offset = 0; offset < HeaderSize; offset += 8) Marshal.WriteInt64(_headers[i], offset, 0);
            Marshal.WriteIntPtr(_headers[i], 0, _data[i]);   // lpData
            Marshal.WriteInt32(_headers[i], 8, BufferBytes); // dwBufferLength
            if (waveOutPrepareHeader(_device, _headers[i], HeaderSize) != 0)
                throw new ListenException("The sound device could not be prepared");
        }
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        while (pcm.Length > 0)
        {
            lock (_gate)
            {
                if (_closed) return;
                if (_current < 0) _current = FreeBuffer();
                if (_current >= 0)
                {
                    var take = Math.Min(pcm.Length, BufferBytes - _filled);
                    pcm[..take].CopyTo(_scratch);
                    Marshal.Copy(_scratch, 0, _data[_current] + _filled, take);
                    _filled += take;
                    pcm = pcm[take..];
                    if (_filled == BufferBytes) Submit();
                    continue;
                }
            }
            Thread.Sleep(5);   // all buffers are queued: about 400 ms is waiting
        }
    }

    /// <summary>Caller holds the lock. A buffer the driver has played, or -1.</summary>
    private int FreeBuffer()
    {
        for (var i = 0; i < BufferCount; i++)
        {
            if (_queued[i] && (Marshal.ReadInt32(_headers[i], FlagsOffset) & Done) == 0) continue;
            _queued[i] = false;
            _filled = 0;
            return i;
        }
        return -1;
    }

    /// <summary>Caller holds the lock. Hands the current buffer, as far as it is filled, to the driver.</summary>
    private void Submit()
    {
        var header = _headers[_current];
        Marshal.WriteInt32(header, 8, _filled);
        Marshal.WriteInt32(header, FlagsOffset, Marshal.ReadInt32(header, FlagsOffset) & ~Done);
        var written = waveOutWrite(_device, header, HeaderSize) == 0;
        if (written) _queued[_current] = true;
        _current = -1;
        _filled = 0;
        if (!written) throw new ListenException("The sound could not be played");   // e.g. the device is gone
    }

    public void Drain()
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_current >= 0 && _filled >= PcmVolume.FrameBytes)
            {
                _filled -= _filled % PcmVolume.FrameBytes;
                Submit();
            }
        }

        var end = DateTime.UtcNow + DrainLimit;
        while (DateTime.UtcNow < end)
        {
            lock (_gate)
            {
                if (_closed) return;
                var playing = false;
                for (var i = 0; i < BufferCount; i++)
                    playing |= _queued[i] && (Marshal.ReadInt32(_headers[i], FlagsOffset) & Done) == 0;
                if (!playing) return;
            }
            Thread.Sleep(10);
        }
    }

    public void Stop() => Dispose();

    /// <summary>Reset (every queued buffer comes back as done), unprepare, close, free: each exactly once.
    /// A buffer the driver does not give back (unprepare fails) is left alone: a small leak is safer than freeing it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            if (_device != IntPtr.Zero) waveOutReset(_device);
            for (var i = 0; i < BufferCount; i++)
            {
                if (_headers[i] != IntPtr.Zero)
                {
                    var owned = _device != IntPtr.Zero && (Marshal.ReadInt32(_headers[i], FlagsOffset) & Prepared) != 0
                        && waveOutUnprepareHeader(_device, _headers[i], HeaderSize) != 0;
                    if (!owned)
                    {
                        Marshal.FreeHGlobal(_headers[i]);
                        if (_data[i] != IntPtr.Zero) Marshal.FreeHGlobal(_data[i]);
                    }
                    _headers[i] = _data[i] = IntPtr.Zero;
                }
                if (_data[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_data[i]);
                    _data[i] = IntPtr.Zero;
                }
            }
            if (_device != IntPtr.Zero)
            {
                waveOutClose(_device);
                _device = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(out IntPtr device, uint deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(IntPtr device, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(IntPtr device, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(IntPtr device, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr device);
}
