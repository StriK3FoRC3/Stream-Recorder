using System.Text.Json;
using System.Text.Json.Serialization;

namespace StreamRecorder.Engine;

/// <summary>
/// One JSON file with safe reads and atomic writes (spec 7). Thread-safe.
/// A corrupt file is copied to "&lt;name&gt;.corrupt-&lt;timestamp&gt;.json" and defaults are used.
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

    private readonly string _path;
    private readonly Func<T> _defaults;
    private readonly Action<string>? _log;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private T? _pending;

    public JsonStore(string path, Func<T> defaults, Action<string>? log = null, TimeSpan? debounce = null)
    {
        _path = path;
        _defaults = defaults;
        _log = log;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(500);
        _timer = new Timer(_ => FlushSafe());
    }

    public T Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return _defaults();
            try
            {
                using var stream = File.OpenRead(_path);
                return JsonSerializer.Deserialize<T>(stream, Options) ?? throw new JsonException("The file is empty.");
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _log?.Invoke($"Could not read {Path.GetFileName(_path)}: {ex.Message}");
                KeepCorruptCopy();
                return _defaults();
            }
        }
    }

    /// <summary>Writes now. Replaces a waiting debounced write.</summary>
    public void Save(T value)
    {
        lock (_gate)
        {
            _pending = null;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            Write(value);
        }
    }

    /// <summary>Writes about 500 ms from now; newer values replace older ones that did not get written yet.</summary>
    public void SaveDebounced(T value)
    {
        lock (_gate)
        {
            _pending = value;
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Writes a waiting debounced value at once.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_pending is not { } value) return;
            _pending = null;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            Write(value);
        }
    }

    public void Dispose()
    {
        FlushSafe();
        _timer.Dispose();
    }

    private void FlushSafe()
    {
        try { Flush(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Could not save {Path.GetFileName(_path)}: {ex.Message}");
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

    private void KeepCorruptCopy()
    {
        try
        {
            var stem = Path.Combine(Path.GetDirectoryName(_path)!, Path.GetFileNameWithoutExtension(_path));
            File.Copy(_path, $"{stem}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Could not keep a copy of {Path.GetFileName(_path)}: {ex.Message}");
        }
    }
}
