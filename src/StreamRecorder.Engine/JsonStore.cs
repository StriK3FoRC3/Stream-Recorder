using System.Text.Json;
using System.Text.Json.Serialization;

namespace StreamRecorder.Engine;

/// <summary>
/// One JSON file with safe reads and atomic writes (spec 7). Thread-safe.
/// A corrupt file is copied to "&lt;name&gt;.corrupt-&lt;timestamp&gt;.json" and defaults are used.
/// A file that cannot be opened is not corrupt: defaults are used and it is not written over.
/// </summary>
internal sealed class JsonStore<T> : IDisposable where T : class
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly int[] ReadRetryWaits = [100, 200, 400, 800];   // ms, 1.5 s in total
    private const int SaveRetries = 8;   // each wait is twice the one before

    private readonly string _path;
    private readonly Func<T> _defaults;
    private readonly Action<string>? _log;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private T? _pending;
    private bool _readOnly;
    private int _retries;
    private bool _disposed;

    public JsonStore(string path, Func<T> defaults, Action<string>? log = null, TimeSpan? debounce = null)
    {
        _path = path;
        _defaults = defaults;
        _log = log;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(500);
        _timer = new Timer(_ => FlushSafe(retry: true));
    }

    /// <summary>The last <see cref="Load"/> found a damaged file.</summary>
    public bool Unreadable { get; private set; }

    /// <summary>...and a copy of that file could be kept.</summary>
    public bool CopyKept { get; private set; }

    /// <summary><see cref="Load"/> could not open the file: another program holds it, or access is denied.</summary>
    public bool Held { get; private set; }

    /// <summary>...because access is denied.</summary>
    public bool AccessDenied { get; private set; }

    /// <summary>No save writes the file any more in this run.</summary>
    public void StopWriting()
    {
        lock (_gate)
        {
            _readOnly = true;
            _pending = null;
        }
    }

    public T Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return _defaults();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var stream = File.OpenRead(_path);
                    return JsonSerializer.Deserialize<T>(stream, Options) ?? throw new JsonException("The file is empty.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // a sync or antivirus tool often lets go a moment later
                    if (attempt < ReadRetryWaits.Length)
                    {
                        Thread.Sleep(ReadRetryWaits[attempt]);
                        continue;
                    }
                    _log?.Invoke($"Could not read {Path.GetFileName(_path)}: {ex.Message}");
                    Held = true;
                    AccessDenied = ex is UnauthorizedAccessException;
                    StopWriting();   // the file may be fine: defaults must not land on top of it
                    return _defaults();
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    _log?.Invoke($"Could not read {Path.GetFileName(_path)}: {ex.Message}");
                    Unreadable = true;
                    CopyKept = KeepCorruptCopy();
                    return _defaults();
                }
            }
        }
    }

    /// <summary>Writes now. Replaces a waiting debounced write. A value that cannot be written waits and is tried again.</summary>
    public void Save(T value)
    {
        lock (_gate)
        {
            if (_readOnly) return;
            _pending = value;
            _retries = 0;
            try { Flush(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the caller is told all the same. The timer counts its tries and gives up after a while.
                if (!_disposed) _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
                throw;
            }
        }
    }

    /// <summary>Writes about 500 ms from now; newer values replace older ones that did not get written yet.</summary>
    public void SaveDebounced(T value)
    {
        lock (_gate)
        {
            if (_readOnly) return;
            _pending = value;
            _retries = 0;
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Writes a waiting debounced value at once.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_pending is not { } value) return;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            Write(value);
            _pending = null;   // only now: a value that could not be written is still waiting
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            FlushSafe(retry: false);
            _disposed = true;
            _timer.Dispose();
        }
    }

    private void FlushSafe(bool retry)
    {
        lock (_gate)
        {
            if (_disposed) return;   // a timer call that was already on its way
            try { Flush(); }
            // the last three: a value JSON cannot hold. A save on a timer must never end the recorder.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
            {
                _log?.Invoke($"Could not save {Path.GetFileName(_path)}: {ex.Message}");
                // only a busy or locked file can work later. The count ends it for a file that stays locked.
                if (retry && ex is IOException or UnauthorizedAccessException && _retries < SaveRetries)
                    _timer.Change(_debounce * (1 << _retries++), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Write(T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Options);
            stream.Flush(true);
        }
        File.Move(temp, _path, overwrite: true);
    }

    private bool KeepCorruptCopy()
    {
        try
        {
            var stem = Path.Combine(Path.GetDirectoryName(_path)!, Path.GetFileNameWithoutExtension(_path));
            File.Copy(_path, $"{stem}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json", overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Could not keep a copy of {Path.GetFileName(_path)}: {ex.Message}");
            return false;
        }
    }
}
