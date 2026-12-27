using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace StreamRecorder.App.Services;

/// <summary>
/// One running copy per app folder. The first copy owns a named mutex and waits on a named event;
/// a second copy sets that event (so the first one shows its window) and exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showEvent;
    private readonly RegisteredWaitHandle _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle showEvent, Action onShowRequested)
    {
        _mutex = mutex;
        _showEvent = showEvent;
        _wait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) => onShowRequested(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>
    /// Returns the instance when this is the first copy for <paramref name="folder"/>. Otherwise it signals the first copy
    /// (unless <paramref name="signalExisting"/> is false) and returns null.
    /// </summary>
    public static SingleInstance? TryAcquire(string folder, bool signalExisting, Action onShowRequested)
    {
        var name = "Local\\StreamRecorder-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16];
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show");
        var mutex = new Mutex(true, name, out var isFirst);
        if (isFirst) return new SingleInstance(mutex, showEvent, onShowRequested);

        if (signalExisting)
        {
            AllowSetForegroundWindow(-1);   // lets the first copy bring its window to the front
            showEvent.Set();
        }
        mutex.Dispose();
        showEvent.Dispose();
        return null;
    }

    public void Dispose()
    {
        _wait.Unregister(null);
        _mutex.Dispose();
        _showEvent.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
