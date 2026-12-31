using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>One helper tool in the Tools card.</summary>
public sealed partial class ToolRowViewModel(string name) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty] private string _chipText = "";
    [ObservableProperty] private ChipKind _chipKind = ChipKind.Neutral;
    [ObservableProperty] private string _version = "";
    [ObservableProperty] private string _pathText = "";
    [ObservableProperty] private string _pathTooltip = "";

    public void Apply(ToolInfo info)
    {
        ChipText = info.Found ? "Found" : "Missing";
        ChipKind = info.Found ? ChipKind.Ok : ChipKind.Warning;
        Version = info.Version ?? "";
        PathText = info.Path is null ? "Not found" : Format.MiddleEllipsis(info.Path, 52);
        PathTooltip = info.Path ?? "";
    }
}

/// <summary>
/// The settings page. Every change goes to the engine at once; the engine's answer (it may clamp values) is read back,
/// so the page always shows what is really in effect.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IRecorderEngine _engine;
    private readonly DialogService _dialogs;
    private readonly IShellActions _shell;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private bool _loading;
    private bool _patternEdited;
    private bool _disposed;

    public SettingsViewModel(IRecorderEngine engine, DialogService dialogs, IShellActions shell)
    {
        _engine = engine;
        _dialogs = dialogs;
        _shell = shell;
        _engine.SettingsChanged += OnEngineChanged;
        _engine.ToolsChanged += OnEngineChanged;
        Load();
    }

    public string Version { get; } = AppVersion.Text;
    public string AppFolder => _engine.Paths.Root;
    public string AppFolderText => Format.MiddleEllipsis(AppFolder, 52);
    public ToolRowViewModel Ffmpeg { get; } = new("FFmpeg");
    public ToolRowViewModel Streamlink { get; } = new("Streamlink");

    // ---- Recording ----

    [ObservableProperty] private string _recordingsFolderText = "";
    [ObservableProperty] private string _recordingsFolderTooltip = "";
    [ObservableProperty] private int _formatIndex;
    [ObservableProperty] private bool _folderPerChannel;
    [ObservableProperty] private string _fileNamePattern = "";
    [ObservableProperty] private string _previewText = "";
    [ObservableProperty] private double _minFreeDiskGb;
    [ObservableProperty] private bool _keepAwakeWhileRecording;

    // ---- Short recordings ----

    [ObservableProperty] private bool _removeShortRecordings;
    [ObservableProperty] private double _shortRecordingMinutes;
    [ObservableProperty] private bool _shortRecordingsToRecycleBin;

    // ---- Silence ----

    [ObservableProperty] private bool _cutSilence;
    [ObservableProperty] private double _silenceMinSeconds;
    [ObservableProperty] private double _silenceThresholdDb;
    [ObservableProperty] private bool _trashSilentRecordings;

    /// <summary>The lengths the "Silence longer than" stepper walks through (seconds, ascending, from 10 s to 60 min).</summary>
    public IReadOnlyList<double> SilenceLengthSteps { get; } = [10, 15, 20, 30, 45, 60, 120, 180, 240, 300, 420, 600, 900, 1200, 1800, 2700, 3600];

    // ---- Watching ----

    [ObservableProperty] private double _directCheckSeconds;
    [ObservableProperty] private double _pageCheckSeconds;
    [ObservableProperty] private int _liveCheckIndex;
    [ObservableProperty] private bool _autoRecordNewChannels;

    // ---- App ----

    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _notifyOnLive;
    [ObservableProperty] private bool _notifyOnRecordingEnd;

    // ---- Accent colors ----

    /// <summary>0 = Color 1 is edited, 1 = Color 2.</summary>
    [ObservableProperty] private int _accentTargetIndex;
    [ObservableProperty] private double _accentRed;
    [ObservableProperty] private double _accentGreen;
    [ObservableProperty] private double _accentBlue;
    [ObservableProperty] private string _accentHex = "";
    [ObservableProperty] private Brush _accentPreview = Brushes.Transparent;
    /// <summary>The lit bubble patterns drift slowly (off: they are still images).</summary>
    [ObservableProperty] private bool _animatePatterns;

    /// <summary>
    /// The Accent colors card is open. Starts closed at every app start and is not saved. It lives here (the view-model is created once
    /// per window), so it survives switching tabs.
    /// </summary>
    [ObservableProperty] private bool _isAccentExpanded;

    private bool _syncingAccent;

    partial void OnFormatIndexChanged(int value)
    {
        Apply(s => s with { Format = (OutputFormat)value });
        RefreshPreview();
    }

    partial void OnFolderPerChannelChanged(bool value) => Apply(s => s with { FolderPerChannel = value });

    partial void OnFileNamePatternChanged(string value)
    {
        if (!_loading) _patternEdited = true;
        Apply(s => s with { FileNamePattern = value });
        RefreshPreview();
    }

    partial void OnMinFreeDiskGbChanged(double value) => Apply(s => s with { MinFreeDiskGb = (int)value });
    partial void OnKeepAwakeWhileRecordingChanged(bool value) => Apply(s => s with { KeepAwakeWhileRecording = value });
    partial void OnRemoveShortRecordingsChanged(bool value) => Apply(s => s with { RemoveShortRecordings = value });
    partial void OnShortRecordingMinutesChanged(double value) => Apply(s => s with { ShortRecordingMinutes = (int)value });
    partial void OnShortRecordingsToRecycleBinChanged(bool value) => Apply(s => s with { ShortRecordingsToRecycleBin = value });
    partial void OnCutSilenceChanged(bool value) => Apply(s => s with { CutSilence = value });
    partial void OnSilenceMinSecondsChanged(double value) => Apply(s => s with { SilenceMinSeconds = (int)value });
    partial void OnSilenceThresholdDbChanged(double value) => Apply(s => s with { SilenceThresholdDb = (int)value });
    partial void OnTrashSilentRecordingsChanged(bool value) => Apply(s => s with { TrashSilentRecordings = value });
    partial void OnDirectCheckSecondsChanged(double value) => Apply(s => s with { DirectCheckSeconds = (int)value });
    partial void OnPageCheckSecondsChanged(double value) => Apply(s => s with { PageCheckSeconds = (int)value });
    partial void OnLiveCheckIndexChanged(int value) => Apply(s => s with { LiveCheck = (LiveCheckMode)value });
    partial void OnAutoRecordNewChannelsChanged(bool value) => Apply(s => s with { AutoRecordNewChannels = value });
    partial void OnStartWithWindowsChanged(bool value) => Apply(s => s with { StartWithWindows = value });
    partial void OnStartMinimizedChanged(bool value) => Apply(s => s with { StartMinimized = value });
    partial void OnCloseToTrayChanged(bool value) => Apply(s => s with { CloseToTray = value });
    partial void OnMinimizeToTrayChanged(bool value) => Apply(s => s with { MinimizeToTray = value });
    partial void OnNotifyOnLiveChanged(bool value) => Apply(s => s with { NotifyOnLive = value });
    partial void OnNotifyOnRecordingEndChanged(bool value) => Apply(s => s with { NotifyOnRecordingEnd = value });

    partial void OnAnimatePatternsChanged(bool value) => Apply(s => s with { AnimatePatterns = value });

    partial void OnAccentTargetIndexChanged(int value) => ShowEditedAccent();

    partial void OnAccentRedChanged(double value) => OnAccentChannelChanged();
    partial void OnAccentGreenChanged(double value) => OnAccentChannelChanged();
    partial void OnAccentBlueChanged(double value) => OnAccentChannelChanged();

    private void OnAccentChannelChanged()
    {
        if (_syncingAccent || _loading) return;
        var color = Color.FromRgb(ToByte(AccentRed), ToByte(AccentGreen), ToByte(AccentBlue));
        ShowAccent(color);
        SetEditedAccent(ThemeService.ToHex(color));
    }

    partial void OnAccentHexChanged(string value)
    {
        if (_syncingAccent || _loading) return;
        if (TypedText.Hex(value) is not { } hex) return;   // still being typed
        var color = ThemeService.ParseHex(hex)!.Value;
        ShowAccent(color, keepHex: true);
        SetEditedAccent(hex);
    }

    private static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    /// <summary>The hex box was left: it shows the applied colour as "#RRGGBB" again.</summary>
    public void ShowAppliedHex()
    {
        var was = _syncingAccent;
        _syncingAccent = true;
        AccentHex = ThemeService.ToHex(Color.FromRgb(ToByte(AccentRed), ToByte(AccentGreen), ToByte(AccentBlue)));
        _syncingAccent = was;
    }

    private static Color ColorOf(string? hex) =>
        ThemeService.ParseHex(hex) ?? ThemeService.ParseHex(AppSettings.DefaultAccentColor)!.Value;

    private void SetEditedAccent(string hex)
    {
        if (AccentTargetIndex == 0) Apply(s => s with { AccentColor = hex });
        else Apply(s => s with { Accent2Color = hex });
    }

    /// <summary>Shows a colour in the sliders and the hex box without sending it to the engine.</summary>
    private void ShowAccent(Color color, bool keepHex = false)
    {
        var was = _syncingAccent;
        _syncingAccent = true;
        AccentRed = color.R;
        AccentGreen = color.G;
        AccentBlue = color.B;
        var hex = ThemeService.ToHex(color);
        if (!keepHex && TypedText.Hex(AccentHex) != hex) AccentHex = hex;
        _syncingAccent = was;
    }

    /// <summary>The colour that the sliders edit now: Color 1 or Color 2.</summary>
    private void ShowEditedAccent() => ShowAccent(EditedAccent(_engine.Settings));

    private Color EditedAccent(AppSettings s) => ColorOf(AccentTargetIndex == 0 ? s.AccentColor : s.Accent2Color);

    private void ShowAccentPreview(AppSettings s)
    {
        var palette = ThemeService.Derive(ColorOf(s.AccentColor), ColorOf(s.Accent2Color));
        AccentPreview = ThemeService.Gradient(palette.LitStart, palette.LitEnd);
    }

    [RelayCommand]
    private void ResetAccent() =>
        _engine.UpdateSettings(s => s with { AccentColor = AppSettings.DefaultAccentColor, Accent2Color = AppSettings.DefaultAccent2Color });

    private void Apply(Func<AppSettings, AppSettings> change)
    {
        if (!_loading) _engine.UpdateSettings(change);
    }

    private void RefreshPreview() => PreviewText = _engine.PreviewFileName(FileNamePattern);

    // ---- reading the engine (UI thread) ----

    private void OnEngineChanged() => _dispatcher.BeginInvoke(Load);

    private void OnEngineChanged(AppSettings _) => _dispatcher.BeginInvoke(Load);

    /// <summary>Copies the current settings and tool state into the page. Reads the engine now, not the event's snapshot, so a late event cannot undo a newer change.</summary>
    private void Load()
    {
        if (_disposed) return;
        var s = _engine.Settings;
        _loading = true;
        RecordingsFolderTooltip = _engine.Paths.ToAbsolute(s.RecordingsFolder);
        RecordingsFolderText = Format.MiddleEllipsis(RecordingsFolderTooltip, 52);
        FormatIndex = (int)s.Format;
        FolderPerChannel = s.FolderPerChannel;
        // The engine trims the pattern and refuses an empty one: do not overwrite what is being typed (a trailing space, a cleared box).
        var typed = FileNamePattern.Trim();
        if (!_patternEdited || (typed.Length > 0 && typed != s.FileNamePattern)) FileNamePattern = s.FileNamePattern;
        MinFreeDiskGb = s.MinFreeDiskGb;
        KeepAwakeWhileRecording = s.KeepAwakeWhileRecording;
        RemoveShortRecordings = s.RemoveShortRecordings;
        ShortRecordingMinutes = s.ShortRecordingMinutes;
        ShortRecordingsToRecycleBin = s.ShortRecordingsToRecycleBin;
        CutSilence = s.CutSilence;
        SilenceMinSeconds = s.SilenceMinSeconds;
        SilenceThresholdDb = s.SilenceThresholdDb;
        TrashSilentRecordings = s.TrashSilentRecordings;
        DirectCheckSeconds = s.DirectCheckSeconds;
        PageCheckSeconds = s.PageCheckSeconds;
        LiveCheckIndex = (int)s.LiveCheck;
        AutoRecordNewChannels = s.AutoRecordNewChannels;
        StartWithWindows = s.StartWithWindows;
        StartMinimized = s.StartMinimized;
        CloseToTray = s.CloseToTray;
        MinimizeToTray = s.MinimizeToTray;
        NotifyOnLive = s.NotifyOnLive;
        NotifyOnRecordingEnd = s.NotifyOnRecordingEnd;
        AnimatePatterns = s.AnimatePatterns;
        ShowAccentPreview(s);
        var edited = EditedAccent(s);
        // The sliders may be mid-drag, and the hex box mid-typing: only touch them when the engine has a different colour
        var shown = Color.FromRgb(ToByte(AccentRed), ToByte(AccentGreen), ToByte(AccentBlue));
        if (shown != edited || AccentHex.Length == 0) ShowAccent(edited);
        _loading = false;
        RefreshPreview();

        var tools = _engine.Tools;
        Ffmpeg.Apply(tools.Ffmpeg);
        Streamlink.Apply(tools.Streamlink);
    }

    // ---- commands ----

    public string RecordingsFolderPath => RecordingsFolderTooltip;

    /// <summary>Takes the folder from the picker. Folders inside the app folder are stored relative.</summary>
    public async Task SetRecordingsFolderAsync(string folder)
    {
        try { _engine.UpdateSettings(s => s with { RecordingsFolder = _engine.Paths.ToStored(folder) }); }
        catch (UserInputException ex) { await _dialogs.MessageAsync("This folder cannot be used", ex.Message); }
    }

    [RelayCommand]
    private void OpenRecordingsFolder() => Shell(() => _shell.OpenFolder(RecordingsFolderPath));

    [RelayCommand]
    private void OpenToolsFolder() => Shell(() => _shell.OpenFolder(_engine.Paths.Tools));

    [RelayCommand]
    private void OpenAppFolder() => Shell(() => _shell.OpenFolder(AppFolder));

    [RelayCommand]
    private void CheckAllNow() => _engine.CheckAllNow();

    private bool _cleaning;

    /// <summary>"Clean up now": looks for short recordings, asks with the count and the streams, then removes them and reports.</summary>
    [RelayCommand]
    private async Task CleanUpNowAsync()
    {
        if (_cleaning) return;
        _cleaning = true;
        try
        {
            IReadOnlyList<ShortRecording> found;
            using (_dialogs.ShowBusy("Looking for short recordings…"))
                found = await _engine.FindShortRecordingsAsync();
            if (found.Count == 0)
            {
                await _dialogs.MessageAsync("Nothing to remove", "No finished recording is shorter than its limit.");
                return;
            }

            var toBin = _engine.Settings.ShortRecordingsToRecycleBin;
            var names = found.GroupBy(r => r.ChannelName).Select(g => $"{g.Key} ({g.Count()})").Order().ToList();
            var shown = string.Join(", ", names.Take(8)) + (names.Count > 8 ? $" and {names.Count - 8} more" : "");
            var what = found.Count == 1 ? "1 recording" : $"{found.Count} recordings";
            var ok = await _dialogs.ConfirmAsync($"Remove {what}?",
                $"Streams: {shown}.\n{(toBin ? "The files go to the Recycle Bin." : "The files are deleted for good. This cannot be undone.")}",
                toBin ? "Move to Recycle Bin" : "Delete", danger: !toBin);
            if (!ok) return;

            CleanupResult result;
            using (_dialogs.ShowBusy("Removing short recordings…"))
                result = await _engine.RemoveShortRecordingsAsync([.. found.Select(r => r.Id)]);
            await _dialogs.MessageAsync("Clean-up done",
                $"{result.Removed} removed, {result.Skipped} skipped." + (result.Skipped > 0 ? " Skipped ones changed, are in use or could not be removed. See Activity." : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not clean up", ex.Message);
        }
        finally
        {
            _cleaning = false;
        }
    }

    [RelayCommand]
    private async Task CheckToolsAgainAsync()
    {
        try { await _engine.RefreshToolsAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not check the tools", ex.Message);
        }
    }

    /// <summary>Writes the stream list (name and link per line) to a file the user picked.</summary>
    public async Task ExportStreamListAsync(string path)
    {
        try
        {
            var text = _engine.ExportLinks();
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not save the file", ex.Message);
        }
    }

    private static void Shell(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _engine.SettingsChanged -= OnEngineChanged;
        _engine.ToolsChanged -= OnEngineChanged;
    }
}
