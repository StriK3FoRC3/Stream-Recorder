using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Screenshots;
using StreamRecorder.App.Services;
using StreamRecorder.App.ViewModels;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.App;

public partial class App : Application
{
    private SingleInstance? _instance;
    private RecorderEngine? _engine;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private bool _autoStart;
    private int _themePending;
    private bool _crashDialogOpen;

    protected override async void OnStartup(StartupEventArgs e)
    {
#if DEBUG
        // Binding errors are silent in WPF by default; in Debug they go to stderr.
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(new ConsoleTraceListener(useErrorStream: true));
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
#endif
        // Every ffmpeg or streamlink we run with redirected output keeps pool threads in blocking pipe reads for its
        // whole life. With the default minimum (one thread per core) many recordings or checks starting at once can
        // make timers, status updates and the listening sound seconds late. A higher minimum lets the pool grow at
        // once when it has to; nothing is created before it is needed.
        ThreadPool.GetMinThreads(out var poolWorkers, out var poolPorts);
        ThreadPool.SetMinThreads(Math.Max(poolWorkers, 128), poolPorts);
        // WPF's hardware path (Direct3D) commits about 600 MB of driver memory and starts about 40 driver threads in
        // every process that shows a window, even an empty one (measured: blank window 663 MB / 52 threads, the same
        // window in software mode 80 MB / 14 threads). This app draws flat panels and text, so the software renderer
        // is plenty and keeps the idle footprint small. Must be set before the first window exists.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        // Toggles and tab pills answer to Enter as well as Space.
        EventManager.RegisterClassHandler(typeof(ToggleButton), Keyboard.KeyDownEvent, new KeyEventHandler(OnToggleKeyDown));
        TextFields.Register();   // leaving a field, Enter, Esc, right click
        base.OnStartup(e);
        // The app ends only through the exit flow (or a failed start), never because a window closed.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var shotIndex = Array.IndexOf(e.Args, "--screenshot");
        if (shotIndex >= 0)
        {
            var code = 0;
            try
            {
                if (shotIndex + 1 >= e.Args.Length) throw new ArgumentException("--screenshot needs a folder.");
                await ScreenshotRunner.RunAsync(e.Args[shotIndex + 1]);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                code = 1;
            }
            Shutdown(code);
            return;
        }

        // Normal start only (the screenshot branch above returned): new bubble patterns on every start, as in OVR.
        // Screenshot mode and tests never get here / never call it, so their salt stays 0. Before any window or pattern exists.
        PatternSeed.Randomize();

        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
            CrashLog.Write("unhandled", a.ExceptionObject as Exception ?? new InvalidOperationException(a.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            CrashLog.Write("task", a.Exception);
            a.SetObserved();
        };

        try
        {
            await StartAppAsync(e.Args);
        }
        catch (Exception ex)
        {
            CrashLog.Write("startup", ex);
            MessageBox.Show("Stream Recorder could not start. The details are in logs\\crash.log.", "Stream Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>The composition root: paths, engine, window, tray and the wiring between them.</summary>
    private async Task StartAppAsync(string[] args)
    {
        var minimized = args.Contains("--minimized");
        var paths = new AppPaths(AppContext.BaseDirectory);
        // A second copy only asks the first one to show itself (an autostart copy with --minimized stays quiet).
        _instance = SingleInstance.TryAcquire(paths.Root, signalExisting: !minimized, () => Dispatcher.BeginInvoke(() => _window?.ShowFromTray()));
        if (_instance is null)
        {
            Shutdown();
            return;
        }
        if (!paths.IsWritable())
        {
            MessageBox.Show("This folder is read-only. Move Stream Recorder to a folder you can write to.", "Stream Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var engine = await Task.Run(() => RecorderEngine.Create(paths));   // reads the data files: keep it off the UI thread
        _engine = engine;
        var settings = engine.Settings;
        _autoStart = settings.StartWithWindows;
        AutoStart.Repair(_autoStart);

        ThemeService.Apply(settings.AccentColor, settings.Accent2Color);   // before any control exists
        LitPattern.SetAnimated(settings.AnimatePatterns);   // off by default: the bubbles are still images, with no clock and no timer
        var window = new MainWindow(engine);
        _window = window;
        window.RestorePlacement(settings);
        window.Tray = _tray = CreateTray(engine, window);
        engine.Notification += n => Dispatcher.BeginInvoke(() => _tray?.Notify(n.Title, n.Message, n.Kind == NotificationKind.Problem));
        engine.SettingsChanged += OnSettingsChanged;

        // Without a tray icon a hidden window could not be reached again, so it is shown then.
        if (_tray is null || !(minimized || settings.StartMinimized)) window.Show();
        await engine.StartAsync();
    }

    private TrayIcon? CreateTray(RecorderEngine engine, MainWindow window)
    {
        try
        {
            var tray = new TrayIcon(engine, new ShellActions(engine), window.ShowFromTray, window.ToggleFromTray, () => _ = window.ExitAsync());
            void Update() => tray.SetCounts(window.ViewModel.RecordingCount, window.ViewModel.LiveCount);
            window.ViewModel.PropertyChanged += (_, a) =>
            {
                if (a.PropertyName is nameof(MainViewModel.RecordingCount) or nameof(MainViewModel.LiveCount)) Update();
            };
            Update();
            return tray;
        }
        catch (Exception ex)
        {
            CrashLog.Write("tray", ex);
            return null;
        }
    }

    /// <summary>Any thread. Keeps the Run value in step with the setting.</summary>
    private void OnSettingsChanged(AppSettings settings)
    {
        // Reads the current settings when it runs (events can arrive out of order) and collapses a burst (slider drag) into one apply.
        if (Interlocked.Exchange(ref _themePending, 1) == 0)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref _themePending, 0);
                var current = _engine?.Settings ?? settings;
                ThemeService.Apply(current.AccentColor, current.Accent2Color);   // does nothing when the colours are the same
                LitPattern.SetAnimated(current.AnimatePatterns);                 // applies live, does nothing when it is the same
            });
        if (settings.StartWithWindows == _autoStart) return;
        _autoStart = settings.StartWithWindows;
        if (AutoStart.Set(_autoStart) || !_autoStart) return;
        Dispatcher.BeginInvoke(async () =>
        {
            _engine?.UpdateSettings(s => s with { StartWithWindows = false });
            if (_window is not null)
                await _window.Dialogs.MessageAsync("Could not turn this on", "Windows did not allow Stream Recorder to add its start entry.");
        });
    }

    private void OnDispatcherException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write("ui", e.Exception);
        e.Handled = true;   // recordings run in the engine; the app keeps going
        if (_crashDialogOpen) return;
        _crashDialogOpen = true;
        try
        {
            MessageBox.Show("Something unexpected happened. Running recordings are not affected.\nThe details are in logs\\crash.log.",
                "Stream Recorder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _crashDialogOpen = false; }
    }

    private static void OnToggleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.OriginalSource != sender) return;
        switch (sender)
        {
            case System.Windows.Controls.CheckBox box: box.IsChecked = box.IsChecked != true; break;
            case System.Windows.Controls.RadioButton radio: radio.IsChecked = true; break;
            default: return;
        }
        e.Handled = true;
    }

    // Windows logoff or shutdown: WPF closes the windows right after this, so the window must not hide or ask then.
    // Its place is saved first. Nothing is stopped here, OnExit does that.
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel || _window is null) return;
        _window.SavePlacement();
        _window.AllowClose();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Windows gives a few seconds: stop the recordings cleanly so their files are complete (a no-op after a normal exit).
        if (_engine is { } engine) Task.Run(() => engine.StopAsync(TimeSpan.FromSeconds(4))).Wait(TimeSpan.FromSeconds(5));
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
