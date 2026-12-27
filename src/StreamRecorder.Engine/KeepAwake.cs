using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace StreamRecorder.Engine;

/// <summary>
/// Keeps Windows from sleeping while recordings run (spec 6.1). SetThreadExecutionState with ES_CONTINUOUS
/// belongs to the thread that called it, so one dedicated long-lived thread makes every call.
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;

    private readonly Func<uint, uint> _setState;
    private readonly BlockingCollection<bool> _commands = new();
    private readonly Thread _thread;
    private readonly object _gate = new();
    private bool _awake;
    private bool _disposed;

    /// <param name="setState">Replaces SetThreadExecutionState in tests.</param>
    public KeepAwake(Func<uint, uint>? setState = null)
    {
        _setState = setState ?? SetThreadExecutionState;
        _thread = new Thread(Loop) { IsBackground = true, Name = "KeepAwake" };
        _thread.Start();
    }

    /// <summary>True while the PC must stay awake. Returns at once; the thread applies it.</summary>
    public void Set(bool awake)
    {
        lock (_gate)
        {
            if (_disposed || _awake == awake) return;
            _awake = awake;
            _commands.Add(awake);
        }
    }

    private void Loop()
    {
        foreach (var awake in _commands.GetConsumingEnumerable())
            _setState(awake ? Continuous | SystemRequired : Continuous);
        _setState(Continuous);   // let go for good
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _commands.CompleteAdding();
        }
        _thread.Join(TimeSpan.FromSeconds(2));
        _commands.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint state);
}
