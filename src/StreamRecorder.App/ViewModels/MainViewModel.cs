using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>Tabs plus the header and footer state of the main window, all taken from the engine.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IRecorderEngine _engine;
    private readonly IShellActions _shell;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _refreshQueued;
    private long? _freeDisk;   // read on a worker thread: a slow or offline drive must not freeze the window
    private int _diskBusy;
    private DateTime _diskReadUtc;   // the free space changes slowly: it is read again every 10 s, not every tick
    private TabItem? _selectedTab;
    private readonly DispatcherTimer _listenHideTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private bool _applyingVolume;
    private string _listenChannelName = "";

    public MainViewModel(IRecorderEngine engine, IShellActions shell)
    {
        _engine = engine;
        _shell = shell;
        _engine.ChannelsChanged += QueueRefresh;
        _engine.SettingsChanged += OnSettingsChanged;
        _engine.ToolsChanged += QueueRefresh;
        _engine.ListeningChanged += OnListeningChanged;
        _listenHideTimer.Tick += (_, _) => { _listenHideTimer.Stop(); ListenVisible = false; };
        _listenVolume = engine.Settings.ListenVolume;
        ApplyListening(engine.Listening);
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    public string Version { get; } = AppVersion.Text;
    public ObservableCollection<TabItem> Tabs { get; } = [];

    public TabItem? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is null || _selectedTab == value) return;
            if (_selectedTab is not null) _selectedTab.IsSelected = false;
            _selectedTab = value;
            value.IsSelected = true;
            OnPropertyChanged();
        }
    }

    public void AddTab(TabItem tab)
    {
        Tabs.Add(tab);
        tab.PropertyChanged += OnTabChanged;
        SelectedTab ??= tab;
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabItem.IsSelected) && sender is TabItem { IsSelected: true } tab) SelectedTab = tab;
    }

    /// <summary>Opens the tab with this key (for example "Settings" from the tool chips).</summary>
    public void Select(string key)
    {
        if (Tabs.FirstOrDefault(t => t.Key == key) is { } tab) SelectedTab = tab;
    }

    // ---- header ----

    [ObservableProperty] private int _recordingCount;
    [ObservableProperty] private int _liveCount;

    public string RecordingText => $"{RecordingCount} recording";
    public string LiveText => $"{LiveCount} live";
    public bool HasRecording => RecordingCount > 0;
    public bool HasLive => LiveCount > 0;

    // ---- footer ----

    [ObservableProperty] private bool _autoRecordOn;
    [ObservableProperty] private string _watchingText = "";
    [ObservableProperty] private string _nextCheckText = "";
    public ToolChip Ffmpeg { get; } = new("FFmpeg");
    public ToolChip Streamlink { get; } = new("Streamlink");
    [ObservableProperty] private string _freeDiskText = "";
    [ObservableProperty] private bool _diskLow;

    // ---- the now-listening bar ----

    /// <summary>The bar shows while listening, and for a few seconds after a failure.</summary>
    [ObservableProperty] private bool _listenVisible;
    /// <summary>False while the bar only shows a failure: no volume, no Stop.</summary>
    [ObservableProperty] private bool _listenActive;
    [ObservableProperty] private string _listenTitle = "";
    [ObservableProperty] private string _listenSubText = "";
    [ObservableProperty] private bool _listenFailed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ListenVolumeText))] private int _listenVolume;

    public string ListenVolumeText => $"{ListenVolume}%";

    partial void OnListenVolumeChanged(int value)
    {
        if (!_applyingVolume) _engine.UpdateSettings(s => s with { ListenVolume = value });
    }

    [RelayCommand]
    private void StopListening() => _engine.StopListening();

    private void ApplyListening(ListenStatus status)
    {
        _listenHideTimer.Stop();
        if (status.ChannelId is { } id && _engine.Channels.FirstOrDefault(c => c.Id == id) is { } ch) _listenChannelName = ch.Name;
        if (status.State == ListenState.Off)
        {
            // a failure stays in the bar for a few seconds; a normal stop hides it at once
            ListenFailed = status.Detail is not null;
            ListenActive = false;
            ListenTitle = $"Could not listen to {_listenChannelName}";
            ListenSubText = status.Detail ?? "";
            ListenVisible = ListenFailed;
            if (ListenFailed) _listenHideTimer.Start();
            return;
        }
        ListenFailed = false;
        ListenActive = true;
        ListenTitle = $"Listening: {_listenChannelName}";
        ListenSubText = StreamRules.ListenSubText(status.State, status.Detail);
        ListenVisible = true;
    }

    [RelayCommand]
    private void OpenRecordingsFolder()
    {
        try { _shell.OpenFolder(_engine.RecordingsFolderPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    [RelayCommand]
    private void OpenSettings() => Select("Settings");

    partial void OnRecordingCountChanged(int value)
    {
        OnPropertyChanged(nameof(RecordingText));
        OnPropertyChanged(nameof(HasRecording));
    }

    partial void OnLiveCountChanged(int value)
    {
        OnPropertyChanged(nameof(LiveText));
        OnPropertyChanged(nameof(HasLive));
    }

    // ---- engine events (any thread); status changes are picked up by the one-second timer ----

    private void OnSettingsChanged(AppSettings settings)
    {
        _dispatcher.BeginInvoke(() =>
        {
            _applyingVolume = true;
            ListenVolume = settings.ListenVolume;
            _applyingVolume = false;
        });
        QueueRefresh();
    }

    // the current state, not the event's: events can arrive out of order
    private void OnListeningChanged(ListenStatus status) => _dispatcher.BeginInvoke(() => ApplyListening(_engine.Listening));

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        _dispatcher.BeginInvoke(Refresh);
    }

    private void Refresh()
    {
        _refreshQueued = false;
        var channels = _engine.Channels;
        var now = DateTime.UtcNow;
        int recording = 0, live = 0;
        DateTime? next = null;
        foreach (var ch in channels)
        {
            var s = _engine.GetStatus(ch.Id);
            switch (s.State)
            {
                case ChannelState.Recording: recording++; live++; break;
                case ChannelState.Live or ChannelState.Starting or ChannelState.Stopping: live++; break;
            }
            if (s.State != ChannelState.Recording && s.NextCheckUtc is { } n && (next is null || n < next)) next = n;
        }
        RecordingCount = recording;
        LiveCount = live;

        var settings = _engine.Settings;
        AutoRecordOn = settings.AutoRecordEnabled;
        var watched = channels.Count(c => c.AutoRecord);   // the others are not checked
        WatchingText = !settings.AutoRecordEnabled ? "Auto-record is off"
            : watched == 1 ? "Watching 1 stream" : $"Watching {watched} streams";
        NextCheckText = next is null || channels.Count == 0 ? ""
            : next <= now ? "Checking…" : $"Next check in {Math.Ceiling((next.Value - now).TotalSeconds):0} s";

        Ffmpeg.Found = _engine.Tools.Ffmpeg.Found;
        Streamlink.Found = _engine.Tools.Streamlink.Found;

        RefreshDisk();
        if (_freeDisk is { } free)
        {
            FreeDiskText = Format.Size(free) + " free";
            DiskLow = settings.MinFreeDiskGb > 0 && free < settings.MinFreeDiskGb * 3L * 1024 * 1024 * 1024;
        }
        else
        {
            FreeDiskText = "";
            DiskLow = false;
        }
    }

    private void RefreshDisk()
    {
        if (_freeDisk is not null && DateTime.UtcNow - _diskReadUtc < TimeSpan.FromSeconds(10)) return;
        if (Interlocked.Exchange(ref _diskBusy, 1) == 1) return;
        _ = Task.Run(() => _engine.FreeDiskBytes).ContinueWith(t =>
        {
            var first = _freeDisk is null;
            _diskReadUtc = DateTime.UtcNow;
            _freeDisk = t.IsCompletedSuccessfully ? t.Result : null;
            Volatile.Write(ref _diskBusy, 0);
            if (first && _freeDisk is not null) QueueRefresh();   // the first read finished: show it now, not at the next tick
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        _timer.Stop();
        _engine.ChannelsChanged -= QueueRefresh;
        _engine.SettingsChanged -= OnSettingsChanged;
        _engine.ToolsChanged -= QueueRefresh;
        _engine.ListeningChanged -= OnListeningChanged;
        _listenHideTimer.Stop();
    }
}

/// <summary>Footer chip for one helper tool: green with a check, or a warning when it is missing.</summary>
public sealed partial class ToolChip(string name) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Text))]
    private bool _found;

    public string Text => Found ? name : name + " missing";
}
