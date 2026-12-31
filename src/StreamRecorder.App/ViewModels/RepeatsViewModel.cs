using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>
/// The Repeats page: its settings and one row per finished recording, highest percent first, updated in place from the engine's events.
/// Events may arrive on any thread; they are applied on the UI thread.
/// </summary>
public sealed partial class RepeatsViewModel : ObservableObject, IDisposable
{
    private const string AllDjs = RecordingsViewModel.AllDjs;

    private readonly IRecorderEngine _engine;
    private readonly DialogService _dialogs;
    private readonly IShellActions _shell;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<Guid, RepeatRowViewModel> _all = [];
    private RepeatScanStatus _scan = new(false, 0, 0, null, null, null);
    private int _refreshQueued;
    private bool _loading;
    private bool _cleaning;
    private bool _disposed;

    public RepeatsViewModel(IRecorderEngine engine, DialogService dialogs, IShellActions shell)
    {
        _engine = engine;
        _dialogs = dialogs;
        _shell = shell;
        _engine.RepeatsChanged += QueueRefresh;
        _engine.RecordingsChanged += QueueRefresh;
        _engine.SettingsChanged += OnSettingsChanged;
        _engine.ToolsChanged += QueueRefresh;   // the "FFmpeg was not found" text goes away once it is found
        DjOptions.Add(AllDjs);
        Refresh();
    }

    /// <summary>The visible rows, already sorted and filtered.</summary>
    public ObservableCollection<RepeatRowViewModel> Rows { get; } = [];

    /// <summary>"All DJs" and the name of every DJ that has a finished recording.</summary>
    public ObservableCollection<string> DjOptions { get; } = [];

    [ObservableProperty] private string? _selectedDj = AllDjs;
    [ObservableProperty] private bool _repeatsOnly = true;

    // ---- header and list state ----

    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private bool _summaryIsProblem;

    public bool IsChecking => _scan.Running;
    public string CheckButtonText => IsChecking ? "Stop" : "Check all now";

    private bool HasData => _all.Values.Any(r => r.State != RepeatState.NotChecked);
    public bool IsEmpty => !HasData && !IsChecking;
    public bool ShowList => !IsEmpty;
    public bool NoMatches => ShowList && Rows.Count == 0;
    public string NoMatchesText => IsChecking ? "No repeats found yet." : "No repeats found.";

    /// <summary>Counts the rows, which are not all repeats: problems are listed too.</summary>
    public string CardTitle => Rows.Count == 1 ? "1 recording" : $"{Rows.Count} recordings";

    partial void OnRepeatsOnlyChanged(bool value) => Reorder();

    partial void OnSelectedDjChanged(string? value) => Reorder();

    // ---- settings (saved at once) ----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoveRepeatsShown))] private bool _checkRepeats;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoveRepeatsShown))] private bool _removeRepeats;
    [ObservableProperty] private double _repeatRemovePercent;
    [ObservableProperty] private bool _repeatCountSameTracks;

    /// <summary>The switch shows off while nothing is checked, because nothing is moved then.</summary>
    public bool RemoveRepeatsShown
    {
        get => CheckRepeats && RemoveRepeats;
        set => RemoveRepeats = value;
    }

    /// <summary>The user's own choice to open or close the Settings card. Until there is one, a short page keeps it closed.</summary>
    private bool? _settingsOpen;
    private bool _pageIsShort;

    public bool SettingsOpen
    {
        get => _settingsOpen ?? !_pageIsShort;
        set
        {
            if (value == SettingsOpen) return;
            _settingsOpen = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Called by the page: with little height the list would have no room under an open Settings card.</summary>
    public void SetPageIsShort(bool isShort)
    {
        if (_pageIsShort == isShort) return;
        _pageIsShort = isShort;
        OnPropertyChanged(nameof(SettingsOpen));
    }

    partial void OnCheckRepeatsChanged(bool value) => Apply(s => s with { CheckRepeats = value });
    partial void OnRemoveRepeatsChanged(bool value) => Apply(s => s with { RemoveRepeats = value });
    partial void OnRepeatRemovePercentChanged(double value) => Apply(s => s with { RepeatRemovePercent = (int)value });
    partial void OnRepeatCountSameTracksChanged(bool value) => Apply(s => s with { RepeatCountSameTracks = value });

    private void Apply(Func<AppSettings, AppSettings> change)
    {
        if (!_loading) _engine.UpdateSettings(change);
    }

    private void LoadSettings()
    {
        var s = _engine.Settings;
        _loading = true;
        CheckRepeats = s.CheckRepeats;
        RemoveRepeats = s.RemoveRepeats;
        RepeatRemovePercent = s.RepeatRemovePercent;
        RepeatCountSameTracks = s.RepeatCountSameTracks;
        _loading = false;
    }

    // ---- keeping the rows in step (UI thread) ----

    private void OnSettingsChanged(AppSettings _) => QueueRefresh();

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0) _dispatcher.BeginInvoke(Refresh);
    }

    private void Refresh()
    {
        Interlocked.Exchange(ref _refreshQueued, 0);
        if (_disposed) return;
        LoadSettings();
        var infos = new Dictionary<Guid, RepeatInfo>();
        foreach (var info in _engine.Repeats) infos[info.RecordingId] = info;
        var ids = new HashSet<Guid>();
        foreach (var entry in _engine.Recordings)
        {
            if (entry.Status is RecordingStatus.Recording or RecordingStatus.Converting) continue;   // finished recordings only
            ids.Add(entry.Id);
            var info = infos.GetValueOrDefault(entry.Id);
            if (_all.TryGetValue(entry.Id, out var row)) row.Apply(entry, info);
            else _all[entry.Id] = new RepeatRowViewModel(entry, info);
        }
        foreach (var gone in _all.Keys.Where(id => !ids.Contains(id)).ToList()) _all.Remove(gone);
        _scan = _engine.RepeatScan;
        SyncDjOptions();
        Reorder();
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(CheckButtonText));
    }

    private void SyncDjOptions()
    {
        var wanted = _all.Values.Select(r => r.ChannelName).Distinct().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = DjOptions.Count - 1; i >= 1; i--)
            if (!wanted.Contains(DjOptions[i])) DjOptions.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
            if (i + 1 >= DjOptions.Count || DjOptions[i + 1] != wanted[i]) DjOptions.Insert(i + 1, wanted[i]);
        if (SelectedDj is null || !DjOptions.Contains(SelectedDj)) SelectedDj = AllDjs;
    }

    /// <summary>Brings <see cref="Rows"/> into the wanted order with moves, inserts and removes, so the list is never rebuilt.</summary>
    private void Reorder()
    {
        var dj = SelectedDj is null or AllDjs ? null : SelectedDj;
        var ofDj = _all.Values.Where(r => dj is null || r.ChannelName == dj).ToList();
        var wanted = ofDj
            .Where(r => !RepeatsOnly || r.IsRepeat || r.State == RepeatState.Failed)   // a problem must be seen
            .OrderByDescending(r => r.Percent)
            .ThenByDescending(r => r.Entry.StartedUtc)
            .ThenBy(r => r.Id)
            .ToList();
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < Rows.Count && ReferenceEquals(Rows[i], wanted[i])) continue;
            var at = Rows.IndexOf(wanted[i]);
            if (at >= 0) Rows.Move(at, i);
            else Rows.Insert(i, wanted[i]);
        }
        while (Rows.Count > wanted.Count) Rows.RemoveAt(Rows.Count - 1);

        ShowSummaryFor(ofDj);
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(NoMatchesText));
        OnPropertyChanged(nameof(CardTitle));
    }

    private void ShowSummaryFor(IReadOnlyList<RepeatRowViewModel> rows)
    {
        SummaryIsProblem = _scan.Problem is not null;
        if (_scan.Problem is not null) SummaryText = _scan.Problem;
        else if (_scan.Running) SummaryText = _scan.Total > 0 ? $"Checking {_scan.Done} of {_scan.Total}…" : "Checking…";
        else
        {
            var done = rows.Count(r => r.State == RepeatState.Checked);
            var failed = rows.Count(r => r.State == RepeatState.Failed);
            var repeats = rows.Count(r => r.IsRepeat);
            var what = done == 1 ? "recording" : "recordings";
            var text = $"{repeats} of {done} checked {what} {(repeats == 1 ? "is a repeat" : "are repeats")}";
            if (done > 0) SummaryText = failed > 0 ? $"{text} · {failed} could not be checked" : text;
            else if (failed > 0) SummaryText = $"{failed} {(failed == 1 ? "recording" : "recordings")} could not be checked";
            else SummaryText = "Nothing checked yet";
        }
    }

    // ---- commands ----

    [RelayCommand]
    private void ToggleCheck()
    {
        if (_engine.RepeatScan.Running) _engine.StopRepeatCheck();
        else _engine.CheckRepeatsNow();
    }

    [RelayCommand]
    private void Play(RepeatRowViewModel? row)
    {
        if (row is { CanPlay: true }) Shell(() => _shell.PlayFile(row.Entry.FilePath));
    }

    [RelayCommand]
    private void ShowInFolder(RepeatRowViewModel? row)
    {
        if (row is null) return;
        var path = row.Entry.FilePath;
        var folder = Path.GetDirectoryName(path);
        if (File.Exists(path)) Shell(() => _shell.ShowInFolder(path));
        else Shell(() => _shell.OpenFolder(folder is not null && Directory.Exists(folder) ? folder : _engine.RecordingsFolderPath));
    }

    [RelayCommand]
    private void ToggleKeep(RepeatRowViewModel? row)
    {
        if (row is not null) _engine.SetRepeatKeep(row.Id, !row.Keep);
    }

    /// <summary>Moves the file of one row to the Recycle Bin after a confirm.</summary>
    [RelayCommand]
    private async Task MoveToBinAsync(RepeatRowViewModel? row)
    {
        if (row is null || row.Keep) return;   // a kept recording is never moved from this tab
        var ok = await _dialogs.ConfirmAsync("Move this file to the Recycle Bin?",
            $"{row.FileName} is moved to the Recycle Bin and removed from the list.", "Move", danger: true);
        if (!ok) return;
        Guid[] ids = [row.Id];
        try { await Task.Run(() => _engine.RemoveRecordings(ids, true)); }
        catch (Exception ex) when (ex is UserInputException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not move this file", ex.Message);
        }
    }

    /// <summary>"Clean up now": asks the engine what would go, asks the user with the count and the size, then moves it and reports.</summary>
    [RelayCommand]
    private async Task CleanUpNowAsync()
    {
        if (_cleaning) return;
        _cleaning = true;
        try
        {
            IReadOnlyList<Guid> ids;
            var again = 0;
            using (_dialogs.ShowBusy("Looking for repeats…"))
            {
                ids = await _engine.FindRepeatsToRemoveAsync();
                if (ids.Count == 0) again = await _engine.CountRepeatsToCheckAgainAsync();
            }
            if (again > 0)
            {
                // moved files: "nothing found" would be wrong while the rows still show their percent
                var them = again == 1 ? "1 recording has" : $"{again} recordings have";
                await _dialogs.MessageAsync("Check again first", $"{them} to be checked again. Press \"Check all now\", then \"Clean up now\".");
                return;
            }
            if (ids.Count == 0)
            {
                await _dialogs.MessageAsync("Nothing to remove",
                    $"No recording has {_engine.Settings.RepeatRemovePercent} % or more that was played before in recordings that stay.");
                return;
            }

            var chosen = ids.ToHashSet();
            var size = Format.Size(_engine.Recordings.Where(r => chosen.Contains(r.Id)).Sum(r => r.SizeBytes));
            var what = ids.Count == 1 ? "1 repeat" : $"{ids.Count} repeats";
            var ok = await _dialogs.ConfirmAsync($"Move {what} to the Recycle Bin?",
                $"Total size: {size}.\nOnly repeats are moved. The earlier recordings stay. Kept recordings are skipped.", "Move", danger: true);
            if (!ok) return;

            CleanupResult result;
            using (_dialogs.ShowBusy("Moving repeats…"))
                result = await _engine.RemoveRepeatsAsync(ids);
            await _dialogs.MessageAsync("Clean-up done", $"{result.Removed} moved, {result.Skipped} skipped.");
        }
        catch (Exception ex) when (ex is UserInputException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not clean up", ex.Message);
        }
        finally
        {
            _cleaning = false;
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
        _engine.RepeatsChanged -= QueueRefresh;
        _engine.RecordingsChanged -= QueueRefresh;
        _engine.SettingsChanged -= OnSettingsChanged;
        _engine.ToolsChanged -= QueueRefresh;
    }
}
