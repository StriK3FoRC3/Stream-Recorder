using System.Threading.Channels;

namespace StreamRecorder.Engine;

/// <summary>
/// Reads a recording file while another process still writes it, and feeds the bytes to the stdin of the listener's
/// ffmpeg. It only reads (FileShare.ReadWrite | Delete), so the recorder is never hindered. The bytes go through
/// a memory queue, so when the recording ends the rest of the file is read at once and the file is closed at once,
/// however slowly the sound plays.
/// </summary>
internal sealed class TailReader
{
    private const int Chunk = 64 * 1024;
    private const int HeaderSearch = 4 * 1024 * 1024;
    private const int StartWindow = 16 * 1024 * 1024;
    private const int MaxQueued = 2 * 1024 * 1024;
    private const long MaxRest = 32L * 1024 * 1024;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FirstData = TimeSpan.FromSeconds(15);

    private readonly string _path;
    private readonly DateTime _startedUtc;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? _file;
    private byte[]? _header;
    private long _position;

    public TailReader(string path, DateTime recordingStartedUtc)
    {
        _path = path;
        _startedUtc = recordingStartedUtc;
    }

    public ListenContainer Container { get; private set; }

    /// <summary>Completes when the file handle is closed (also after a failure or a stop).</summary>
    public Task Released => _released.Task;

    /// <summary>The recording is over: read the rest of the file, close it, then end.</summary>
    public void Finish() => _ended.TrySetResult();

    /// <summary>Opens the file, finds the container and the point to start at. Throws <see cref="ListenException"/>.</summary>
    public async Task OpenAsync(CancellationToken ct)
    {
        try
        {
            // the recording is over before the file was opened: the engine may already use the file, so keep away from it
            if (_ended.Task.IsCompleted) throw new ListenException("The recording has ended");
            _file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var deadline = DateTime.UtcNow + FirstData;
            while (_file.Length < ListenFormats.SniffBytes)
                await WaitAsync(deadline, "The recording has no data yet", ct).ConfigureAwait(false);

            var head = new byte[ListenFormats.SniffBytes];
            _file.Position = 0;
            _file.ReadExactly(head);
            Container = ListenFormats.Sniff(head);
            switch (Container)
            {
                case ListenContainer.Matroska: await FindMatroskaStartAsync(deadline, ct).ConfigureAwait(false); break;
                case ListenContainer.MpegTs: FindTsStart(); break;
                default: throw new ListenException("Listening does not work with this kind of recording");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Release();
            throw new ListenException("The recording file could not be read");
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>Header (every byte before the first Cluster), then a Cluster start near the end of the file.</summary>
    private async Task FindMatroskaStartAsync(DateTime deadline, CancellationToken ct)
    {
        var file = _file!;
        int headerEnd;
        while (true)
        {
            var window = new byte[(int)Math.Min(file.Length, HeaderSearch)];
            file.Position = 0;
            file.ReadExactly(window);
            headerEnd = MatroskaScanner.FindFirstCluster(window);
            if (headerEnd >= 0)
            {
                _header = window[..headerEnd];
                break;
            }
            if (window.Length >= HeaderSearch) throw new ListenException("Listening does not work with this kind of recording");
            await WaitAsync(deadline, "The recording has no sound yet", ct).ConfigureAwait(false);   // just started: no Cluster yet
        }

        var length = file.Length;
        var from = Math.Max(0, length - StartWindow);
        var tail = new byte[length - from];
        file.Position = from;
        file.ReadExactly(tail);
        var start = MatroskaScanner.FindStartCluster(tail);
        if (start < 0) throw new ListenException("Could not find where to start listening");
        _position = Math.Max(from + start, headerEnd);
    }

    /// <summary>A multiple of 188 from the file start, about 6 seconds before the end.</summary>
    private void FindTsStart()
    {
        var file = _file!;
        var start = ListenFormats.TsStart(file.Length, DateTime.UtcNow - _startedUtc);
        if (start > 0)
        {
            file.Position = start;
            if (file.ReadByte() != 0x47) start = 0;
        }
        _position = start;
    }

    private async Task WaitAsync(DateTime deadline, string timeoutMessage, CancellationToken ct)
    {
        if (DateTime.UtcNow >= deadline || _ended.Task.IsCompleted) throw new ListenException(timeoutMessage);
        await Task.Delay(Poll, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Follows the file to the end and writes everything to <paramref name="sink"/>. At the end of the file it waits
    /// about 150 ms and reads again, until <see cref="Finish"/>: then it reads the rest. The file is closed before
    /// the queue is written out.
    /// </summary>
    public async Task RunAsync(Stream sink, CancellationToken ct)
    {
        var queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        long queued = 0;
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await sink.WriteAsync(chunk, ct).ConfigureAwait(false);
                    Interlocked.Add(ref queued, -chunk.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }   // the listener is gone, or stopped
        }, CancellationToken.None);

        try
        {
            var file = _file ?? throw new InvalidOperationException("Not opened");
            if (_header != null)
            {
                Interlocked.Add(ref queued, _header.Length);
                queue.Writer.TryWrite(_header);
            }
            file.Position = _position;

            var buffer = new byte[Chunk];
            long rest = 0;
            while (!ct.IsCancellationRequested && !writer.IsCompleted)
            {
                var ending = _ended.Task.IsCompleted;
                if (!ending && Interlocked.Read(ref queued) > MaxQueued)
                {
                    await Task.Delay(20, ct).ConfigureAwait(false);   // the sound is behind: do not run ahead of it
                    continue;
                }

                var n = file.Read(buffer, 0, buffer.Length);
                if (n > 0)
                {
                    Interlocked.Add(ref queued, n);
                    queue.Writer.TryWrite(buffer.AsSpan(0, n).ToArray());
                    rest += ending ? n : 0;
                    if (rest > MaxRest) break;
                }
                else if (ending)
                {
                    break;
                }
                else
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await Task.WhenAny(Task.Delay(Poll, wake.Token), _ended.Task).ConfigureAwait(false);
                    wake.Cancel();
                }
            }
        }
        catch (IOException)
        {
            throw new ListenException("The recording file could not be read");
        }
        finally
        {
            Release();
            queue.Writer.TryComplete();
        }
        await writer.ConfigureAwait(false);
    }

    /// <summary>Closes the file if it is still open. Only after <see cref="RunAsync"/> ended (or never started).</summary>
    public void Close() => Release();

    private void Release()
    {
        _file?.Dispose();
        _released.TrySetResult();
    }
}
