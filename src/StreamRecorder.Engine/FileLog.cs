using System.Globalization;
using System.Text;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Daily app log plus one log file per recording. Thread-safe. Credentials in links are masked.</summary>
internal sealed class FileLog
{
    public const int AppLogDays = 14;
    public const int RecordingLogsKept = 60;

    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private int _cleanedDay = -1;

    public FileLog(AppPaths paths, TimeProvider? time = null)
    {
        _paths = paths;
        _time = time ?? TimeProvider.System;
    }

    public void Info(string message) => Write("INF", message);
    public void Warn(string message) => Write("WRN", message);
    public void Error(string message) => Write("ERR", message);

    public string AppLogPath(DateTime localDate) =>
        Path.Combine(_paths.Logs, $"app-{localDate:yyyyMMdd}.log");

    private void Write(string level, string message)
    {
        var now = _time.GetLocalNow().DateTime;
        var line = $"{now:HH:mm:ss.fff} [{level}] {StreamUrl.Mask(message)}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_paths.Logs);
                File.AppendAllText(AppLogPath(now), line, Encoding.UTF8);
                if (_cleanedDay != now.DayOfYear)
                {
                    _cleanedDay = now.DayOfYear;
                    DeleteOldAppLogs(now);
                }
            }
            catch (IOException) { }   // logging must never break the app
            catch (UnauthorizedAccessException) { }
        }
    }

    private void DeleteOldAppLogs(DateTime now)
    {
        var oldest = now.Date.AddDays(1 - AppLogDays);
        foreach (var file in Directory.EnumerateFiles(_paths.Logs, "app-*.log"))
        {
            var stamp = Path.GetFileNameWithoutExtension(file)[4..];
            if (DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day < oldest)
                TryDelete(file);
        }
    }

    /// <summary>Creates logs/rec/yyyyMMdd-HHmmss-name.log and trims old ones to the newest 60.</summary>
    public RecordingLog OpenRecording(string channelName)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_paths.RecLogs);
            var now = _time.GetLocalNow().DateTime;
            var stem = $"{now:yyyyMMdd-HHmmss}-{FileNameBuilder.SanitizeSegment(channelName, 60)}";
            for (var n = 1; ; n++)
            {
                var path = Path.Combine(_paths.RecLogs, n == 1 ? $"{stem}.log" : $"{stem} ({n}).log");
                try
                {
                    var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    TrimRecordingLogs(path);
                    return new RecordingLog(path, stream);
                }
                catch (IOException) when (File.Exists(path)) { }   // name taken, try the next
            }
        }
    }

    private void TrimRecordingLogs(string keep)
    {
        var old = Directory.EnumerateFiles(_paths.RecLogs, "*.log")
            .Where(f => !string.Equals(f, keep, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(RecordingLogsKept - 1);
        foreach (var file in old.ToList())
            TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Output of one recording's ffmpeg/streamlink process. Thread-safe.</summary>
internal sealed class RecordingLog : IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;

    public string Path { get; }

    internal RecordingLog(string path, FileStream stream)
    {
        Path = path;
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void WriteLine(string line)
    {
        // Called from process output threads: a failing disk must never throw out of here.
        lock (_gate)
        {
            if (_writer == null) return;
            try { _writer.WriteLine(StreamUrl.Mask(line)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                CloseWriter();   // stop logging after the first failure
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
            CloseWriter();
    }

    private void CloseWriter()
    {
        try { _writer?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        _writer = null;
    }
}
