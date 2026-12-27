using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>One line of the activity list.</summary>
public sealed record ActivityRow(string Time, string TimeTooltip, ActivityLevel Level, string Channel, string Message)
{
    public static ActivityRow From(ActivityEntry e)
    {
        var local = e.TimeUtc.ToLocalTime();
        return new ActivityRow(local.ToString("HH:mm:ss"), local.ToString("f"), e.Level, e.ChannelName ?? "", e.Message);
    }
}

/// <summary>The activity list, newest first. New entries arrive from the engine on any thread and are inserted on top on the UI thread.</summary>
public sealed partial class ActivityViewModel : ObservableObject, IDisposable
{
    private const int MaxRows = 1000;

    private readonly IRecorderEngine _engine;
    private readonly IShellActions _shell;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ConcurrentQueue<ActivityEntry> _incoming = new();
    private HashSet<ActivityEntry>? _initial;
    private int _flushQueued;
    private bool _disposed;

    public ActivityViewModel(IRecorderEngine engine, IShellActions shell)
    {
        _engine = engine;
        _shell = shell;
        _engine.ActivityAdded += OnActivityAdded;
        // Subscribed first, so nothing is missed; entries that are in the snapshot too are skipped on the first flush.
        var snapshot = _engine.Activity;
        _initial = [.. snapshot];
        foreach (var entry in snapshot.TakeLast(MaxRows).Reverse()) Rows.Add(ActivityRow.From(entry));
    }

    public ObservableCollection<ActivityRow> Rows { get; } = [];

    public bool IsEmpty => Rows.Count == 0;
    public string CardTitle => $"Activity ({Rows.Count})";

    private void OnActivityAdded(ActivityEntry entry)
    {
        _incoming.Enqueue(entry);
        if (Interlocked.Exchange(ref _flushQueued, 1) == 0) _dispatcher.BeginInvoke(Flush);
    }

    private void Flush()
    {
        Interlocked.Exchange(ref _flushQueued, 0);
        if (_disposed) return;
        while (_incoming.TryDequeue(out var entry))
            if (_initial?.Contains(entry) != true) Rows.Insert(0, ActivityRow.From(entry));
        _initial = null;
        while (Rows.Count > MaxRows) Rows.RemoveAt(Rows.Count - 1);
        Changed();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CardTitle));
    }

    [RelayCommand]
    private void Clear()
    {
        _engine.ClearActivity();
        Rows.Clear();
        Changed();
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        try { _shell.OpenFolder(_engine.Paths.Logs); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _engine.ActivityAdded -= OnActivityAdded;
    }
}
