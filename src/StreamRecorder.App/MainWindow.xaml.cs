using System.Windows.Automation;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Pages;
using StreamRecorder.App.Services;
using StreamRecorder.App.ViewModels;
using StreamRecorder.Core;

namespace StreamRecorder.App;

public partial class MainWindow : Window
{
    private readonly IRecorderEngine _engine;
    private WindowState _shownState = WindowState.Normal;   // maximized or normal, whichever the window had last
    private bool _forceClose;
    private bool _exiting;
    private bool _trayHintShown;

    public MainViewModel ViewModel { get; }
    public DialogService Dialogs { get; }
    public StreamsViewModel Streams { get; }
    private readonly RecordingsViewModel _recordings;
    private readonly RepeatsViewModel _repeats;
    private readonly ActivityViewModel _activity;
    private readonly SettingsViewModel _settings;

    /// <summary>The tray icon, once the app has one. Without it the window never hides, closing it exits.</summary>
    public TrayIcon? Tray { get; set; }

    /// <summary>The pictures of the streamers. The demo engine (screenshots) never uses the real data folder.</summary>
    public PictureStore Pictures { get; }

    public MainWindow(IRecorderEngine engine, PictureStore? pictures = null)
    {
        InitializeComponent();
        _engine = engine;
        Pictures = pictures ?? (engine is Demo.DemoEngine ? PictureStore.CreateTemporary() : new PictureStore(engine.Paths.Pictures));
        var shell = new ShellActions(engine);
        ViewModel = new MainViewModel(engine, shell);
        DataContext = ViewModel;
        Dialogs = new DialogService(OverlayHost);
        Streams = new StreamsViewModel(engine, Dialogs, shell, Pictures);
        _recordings = new RecordingsViewModel(engine, Dialogs, shell);
        _repeats = new RepeatsViewModel(engine, Dialogs, shell);
        _activity = new ActivityViewModel(engine, shell);
        _settings = new SettingsViewModel(engine, Dialogs, shell);

        ViewModel.AddTab(new TabItem("Streams", "Streams", (Geometry)FindResource("IconBroadcast"), () => new StreamsPage(Streams)));
        ViewModel.AddTab(new TabItem("Recordings", "Recordings", (Geometry)FindResource("IconFolder"), () => new RecordingsPage(_recordings)));
        ViewModel.AddTab(new TabItem("Repeats", "Repeats", (Geometry)FindResource("IconRepeat"), () => new RepeatsPage(_repeats)));
        ViewModel.AddTab(new TabItem("Activity", "Activity", (Geometry)FindResource("IconList"), () => new ActivityPage(_activity)));
        ViewModel.AddTab(new TabItem("Settings", "Settings", (Geometry)FindResource("IconGear"), () => new SettingsPage(_settings)));
        ViewModel.PropertyChanged += OnViewModelChanged;
        ShowPage(false);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeWindow.UseRoundedCorners(hwnd);
            var source = HwndSource.FromHwnd(hwnd);
            NativeWindow.FitMaximizedToWorkArea(source);
            NativeWindow.OnFramePress(source, () => TextFields.LeaveFieldIn(this));
        };
        StateChanged += OnStateChanged;
        Closed += (_, _) =>
        {
            Streams.Dispose();
            _recordings.Dispose();
            _repeats.Dispose();
            _activity.Dispose();
            _settings.Dispose();
            ViewModel.Dispose();
        };
    }

    /// <summary>Shows a page that is not a tab (the gallery for screenshots) until another tab is selected.</summary>
    public void ShowExtraPage(FrameworkElement page) => PageHost.Content = page;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTab)) ShowPage(true);
    }

    private void ShowPage(bool fade)
    {
        PageHost.Content = ViewModel.SelectedTab?.Page;
        if (fade) PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) _shownState = WindowState;
        else if (Tray is not null && _engine.Settings.MinimizeToTray) Dispatcher.BeginInvoke(HideToTray);

        var maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry)FindResource(maximized ? "IconRestore" : "IconMaximize");
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ---- tray, close and exit ----

    /// <summary>Brings the window back from the tray (or from the taskbar) in front of everything.</summary>
    public void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = _shownState;
        Activate();
        Topmost = true;   // Activate alone only flashes the taskbar button when another window has the focus
        Topmost = false;
        Focus();
    }

    public void ToggleFromTray()
    {
        if (IsVisible && WindowState != WindowState.Minimized) HideToTray();
        else ShowFromTray();
    }

    private void HideToTray()
    {
        SavePlacement();
        Hide();
        WindowState = _shownState;   // so it opens as it was, not minimized
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_forceClose) return;   // exit flow, screenshots, or Windows ending the session (App.OnSessionEnding)
        e.Cancel = true;
        if (_exiting) return;
        if (Tray is not null && _engine.Settings.CloseToTray)
        {
            HideToTray();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                Tray.Notify("Stream Recorder", "Still running in the tray", isProblem: false);
            }
        }
        else _ = ExitAsync();
    }

    /// <summary>Closes the window for real, without asking (screenshots and the end of the exit flow).</summary>
    public void CloseNow()
    {
        AllowClose();
        Close();
    }

    /// <summary>From now on closing the window really closes it (the app is shutting down).</summary>
    public void AllowClose() => _forceClose = true;

    /// <summary>
    /// Exit flow: confirm when recordings run, stop them cleanly (15 s at most) behind a small overlay, then quit the app.
    /// </summary>
    public async Task ExitAsync()
    {
        if (_exiting) return;
        var running = _engine.ActiveRecordingCount;
        if (running > 0)
        {
            _exiting = true;   // a second click on Exit must not open a second confirm
            ShowFromTray();
            var text = running == 1 ? "1 recording is running. Stop it and exit?" : $"{running} recordings are running. Stop them and exit?";
            var ok = await Dialogs.ConfirmAsync("Exit Stream Recorder?", text, "Stop and exit", danger: true);
            if (!ok)
            {
                _exiting = false;
                return;
            }
        }
        _exiting = true;
        try
        {
            SavePlacement();
            using (running > 0 ? Dialogs.ShowBusy("Finishing recordings…") : null)
            {
                await _engine.StopAsync(TimeSpan.FromSeconds(15));
                await _engine.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("exit", ex);
        }
        finally
        {
            AllowClose();
            Application.Current.Shutdown();
        }
    }

    // ---- window placement ----

    /// <summary>Applies the saved size and position. A position that is no longer on any screen is replaced by the centre of the main screen.</summary>
    public void RestorePlacement(AppSettings settings)
    {
        var area = SystemParameters.WorkArea;   // the main screen only
        // the whole desktop is the limit: a second screen can be larger than the main one
        Width = Math.Min(Math.Max(settings.WindowWidth, MinWidth), SystemParameters.VirtualScreenWidth);
        Height = Math.Min(Math.Max(settings.WindowHeight, MinHeight), SystemParameters.VirtualScreenHeight);
        if (settings.WindowLeft is { } left && settings.WindowTop is { } top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FitMainScreen();
        }

        var hwnd = new WindowInteropHelper(this).EnsureHandle();   // the real position is known once the window exists
        if (!NativeWindow.IsTitleStripOnScreen(hwnd))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            FitMainScreen();
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
        }
        if (settings.WindowMaximized) WindowState = WindowState.Maximized;

        void FitMainScreen()
        {
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
        }
    }

    internal void SavePlacement()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (bounds.IsEmpty || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)) return;
        var maximized = (WindowState == WindowState.Minimized ? _shownState : WindowState) == WindowState.Maximized;
        _engine.UpdateSettings(s => s with
        {
            WindowLeft = bounds.Left, WindowTop = bounds.Top, WindowWidth = bounds.Width, WindowHeight = bounds.Height, WindowMaximized = maximized,
        });
    }

    // ---- drag and drop: a .txt file or text with links is imported like the Import button does ----

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override async void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        string? dropped = null;
        var isFile = false;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            dropped = files.FirstOrDefault(f => f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
            isFile = true;
        }
        else if (e.Data.GetData(DataFormats.UnicodeText) is string text)
            dropped = text;
        if (dropped is not null) await Streams.ImportDroppedAsync(dropped, isFile);
    }
}
