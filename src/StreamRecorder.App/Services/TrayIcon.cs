using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using StreamRecorder.App.Controls;
using StreamRecorder.Core;

namespace StreamRecorder.App.Services;

/// <summary>The notification-area icon: tooltip with the counts, red dot while recording, dark menu and balloons.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly IRecorderEngine _engine;
    private readonly TaskbarIcon _icon;
    private readonly int _iconSize = NativeWindow.SmallIconSize();
    private readonly MenuItem _autoItem;
    private readonly MenuItem _listenItem;
    private bool _showsRecording;

    public TrayIcon(IRecorderEngine engine, IShellActions shell, Action showWindow, Action toggleWindow, Action exit)
    {
        _engine = engine;

        _autoItem = Item("", "IconRecord", () => _engine.UpdateSettings(s => s with { AutoRecordEnabled = !s.AutoRecordEnabled }));
        _listenItem = Item("Stop listening", "IconHeadphones", () => _engine.StopListening());
        var menu = new ContextMenu();
        menu.Items.Add(Item("Open", "IconBroadcast", showWindow));
        menu.Items.Add(_autoItem);
        menu.Items.Add(_listenItem);
        menu.Items.Add(Item("Open recordings folder", "IconFolder", () =>
        {
            try { shell.OpenFolder(_engine.RecordingsFolderPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", "IconClose", exit));
        menu.Opened += (_, _) =>
        {
            RefreshAutoItem();
            _listenItem.Visibility = _engine.Listening.State == ListenState.Off ? Visibility.Collapsed : Visibility.Visible;
        };

        _icon = new TaskbarIcon
        {
            Icon = LoadIcon("app.ico"),
            ToolTipText = "Stream Recorder",
            ContextMenu = menu,
            LeftClickCommand = new RelayCommand(toggleWindow),
            DoubleClickCommand = new RelayCommand(showWindow),
        };
        _icon.ForceCreate(enablesEfficiencyMode: false);   // efficiency mode would slow the recordings down
    }

    /// <summary>Updates tooltip and icon from the header counts.</summary>
    public void SetCounts(int recording, int live)
    {
        _icon.ToolTipText = $"Stream Recorder: {recording} recording, {live} live";
        var wantRecording = recording > 0;
        if (wantRecording == _showsRecording) return;
        _showsRecording = wantRecording;
        _icon.Icon = LoadIcon(wantRecording ? "app-rec.ico" : "app.ico");   // the TaskbarIcon disposes the icon it replaces, so every swap needs a fresh one
    }

    /// <summary>Shows a balloon. The engine has already applied the notification settings.</summary>
    public void Notify(string title, string message, bool isProblem) =>
        _icon.ShowNotification(title, message, isProblem ? NotificationIcon.Warning : NotificationIcon.Info);

    public void Dispose()
    {
        _icon.Dispose();
    }

    private void RefreshAutoItem() =>
        _autoItem.Header = _engine.Settings.AutoRecordEnabled ? "Turn auto-record off" : "Turn auto-record on";

    private static MenuItem Item(string header, string iconKey, Action click)
    {
        var item = new MenuItem { Header = header };
        Ui.SetIcon(item, (Geometry)Application.Current.FindResource(iconKey));
        item.Click += (_, _) => click();
        return item;
    }

    private System.Drawing.Icon LoadIcon(string file)
    {
        using var stream = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{file}")).Stream;
        return new System.Drawing.Icon(stream, new System.Drawing.Size(_iconSize, _iconSize));
    }
}
