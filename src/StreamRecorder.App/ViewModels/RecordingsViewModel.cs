using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>
/// The recordings list: newest first, filtered by the search box and the DJ filter, updated in place from the engine's events.
/// Events may arrive on any thread; they are applied on the UI thread.
/// </summary>
public sealed partial class RecordingsViewModel : ObservableObject, IDisposable
{
    public const string AllDjs = "All DJs";

    private readonly IRecorderEngine _engine;
    private readonly DialogService _dialogs;
    private readonly IShellActions _shell;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<Guid, RecordingRowViewModel> _all = [];
    private readonly HashSet<Guid> _selected = [];
    private int _syncQueued;
    private int _scanning;
    private bool _reordering;
    private bool _disposed;

    public RecordingsViewModel(IRecorderEngine engine, DialogService dialogs, IShellActions shell)
    {
        _engine = engine;
        _dialogs = dialogs;
        _shell = shell;
        _engine.RecordingsChanged += OnRecordingsChanged;
        _engine.StatusChanged += OnStatusChanged;
        DjOptions.Add(AllDjs);
        Sync();
        // File sizes and missing files may have changed since the list was loaded; the check touches the disk.
        RefreshFiles();
    }

    /// <summary>Looks at the disk again (in the background) for missing or changed files. A scan that is still running is not doubled.</summary>
    public void RefreshFiles()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try { _engine.RefreshRecordingFiles(); }
            finally { Interlocked.Exchange(ref _scanning, 0); }
        });
    }

    /// <summary>The visible rows, already sorted and filtered.</summary>
    public ObservableCollection<RecordingRowViewModel> Rows { get; } = [];

    /// <summary>"All DJs" and the name of every DJ that has a recording.</summary>
    public ObservableCollection<string> DjOptions { get; } = [];

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string? _selectedDj = AllDjs;

    public int Total => _all.Count;
    public bool IsEmpty => Total == 0;
    public bool ShowList => Total > 0;
    public bool NoMatches => Total > 0 && Rows.Count == 0;
    public string CardTitle => Rows.Count == Total ? $"Recordings ({Total})" : $"Recordings ({Rows.Count} of {Total})";

    /// <summary>Entries whose file is not there but whose drive is (not auto-removed: unplugged drives, offline shares).</summary>
    public int MissingCount => _all.Values.Count(r => r.Entry.FileMissing && !IsActive(r));
    public bool HasMissing => MissingCount > 0;

    public int SelectedCount => _selected.Count;
    public bool ShowSelectionBar => SelectedCount >= 2;
    public string SelectionText => $"{SelectedCount} selected";

    /// <summary>True while <see cref="Rows"/> is being rearranged; the list's own selection events are noise then.</summary>
    public bool IsReordering => _reordering;

    /// <summary>The page should make the list's selection equal <see cref="SelectedRows"/>.</summary>
    public event Action? SelectionSyncRequested;

    public IReadOnlyList<RecordingRowViewModel> SelectedRows => [.. Rows.Where(r => _selected.Contains(r.Id))];

    public bool IsSelected(RecordingRowViewModel row) => _selected.Contains(row.Id);

    /// <summary>Called by the page for each user change of the list's selection.</summary>
    public void UpdateSelection(IEnumerable<RecordingRowViewModel> added, IEnumerable<RecordingRowViewModel> removed)
    {
        if (_reordering) return;
        foreach (var row in removed) _selected.Remove(row.Id);
        foreach (var row in added) _selected.Add(row.Id);
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(ShowSelectionBar));
        OnPropertyChanged(nameof(SelectionText));
    }

    private static bool IsActive(RecordingRowViewModel row) => row.Entry.Status is RecordingStatus.Recording or RecordingStatus.Converting;

    public string SummaryText
    {
        get
        {
            if (Rows.Count == 0) return "No files";
            var size = Format.Size(Rows.Sum(r => r.CurrentBytes));
            return Rows.Count == 1 ? $"1 file · {size}" : $"{Rows.Count} files · {size}";
        }
    }

    partial void OnFilterTextChanged(string value) => Reorder();

    partial void OnSelectedDjChanged(string? value) => Reorder();

    private void OnRecordingsChanged()
    {
        if (Interlocked.Exchange(ref _syncQueued, 1) == 0) _dispatcher.BeginInvoke(Sync);
    }

    private void OnStatusChanged(ChannelStatus status) => _dispatcher.BeginInvoke(() => ApplyStatus(status));

    private void ApplyStatus(ChannelStatus status)
    {
        if (_disposed) return;
        foreach (var row in _all.Values)
            if (row.Entry.ChannelId == status.ChannelId) row.ApplyProgress(status.Recording);
        OnPropertyChanged(nameof(SummaryText));
    }

    // ---- keeping the rows in step (UI thread) ----

    private void Sync()
    {
        Interlocked.Exchange(ref _syncQueued, 0);
        if (_disposed) return;
        var ids = new HashSet<Guid>();
        foreach (var entry in _engine.Recordings)
        {
            ids.Add(entry.Id);
            if (_all.TryGetValue(entry.Id, out var row)) row.Apply(entry);
            else _all[entry.Id] = new RecordingRowViewModel(entry);
        }
        foreach (var gone in _all.Keys.Where(id => !ids.Contains(id)).ToList()) _all.Remove(gone);
        foreach (var row in _all.Values)
            if (row.Entry.Status == RecordingStatus.Recording) row.ApplyProgress(_engine.GetStatus(row.Entry.ChannelId).Recording);
        SyncDjOptions();
        Reorder();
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
        _reordering = true;
        try { ReorderRows(); }
        finally { _reordering = false; }
        // the list may have dropped or kept selected rows while they moved; the view model is the truth
        _selected.RemoveWhere(id => !Rows.Any(r => r.Id == id));
        SelectionChanged();
        SelectionSyncRequested?.Invoke();
        OnPropertyChanged(nameof(MissingCount));
        OnPropertyChanged(nameof(HasMissing));
    }

    private void ReorderRows()
    {
        var filter = FilterText.Trim();
        var dj = SelectedDj is null or AllDjs ? null : SelectedDj;
        var wanted = _all.Values
            .Where(r => dj is null || r.ChannelName == dj)
            .Where(r => filter.Length == 0 || r.Matches(filter))
            .OrderByDescending(r => r.Entry.StartedUtc)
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

        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(CardTitle));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(NoMatches));
    }

    // ---- commands ----

    [RelayCommand]
    private void OpenFolder() => Shell(() => _shell.OpenFolder(_engine.RecordingsFolderPath));

    [RelayCommand]
    private void Play(RecordingRowViewModel? row)
    {
        if (row is { CanPlay: true }) Shell(() => _shell.PlayFile(row.Entry.FilePath));
    }

    [RelayCommand]
    private void ShowInFolder(RecordingRowViewModel? row)
    {
        if (row is null) return;
        var path = row.Entry.FilePath;
        var folder = Path.GetDirectoryName(path);
        if (File.Exists(path)) Shell(() => _shell.ShowInFolder(path));
        else Shell(() => _shell.OpenFolder(folder is not null && Directory.Exists(folder) ? folder : _engine.RecordingsFolderPath));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]   // a second repair queues in the engine instead of being ignored
    private async Task RepairAsync(RecordingRowViewModel? row)
    {
        if (row is not { CanRepair: true }) return;
        row.IsBusy = true;
        try { await _engine.RepairRecordingAsync(row.Id); }
        catch (Exception ex) when (ex is UserInputException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not repair this file", ex.Message);
        }
        finally { row.IsBusy = false; }
    }

    /// <summary>Cuts the silent parts out of one finished recording with the current silence settings. The engine marks the row busy; the task ends when the job has reported.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]   // a second one queues in the engine instead of being ignored
    private async Task CutSilenceAsync(RecordingRowViewModel? row)
    {
        if (row is not { CanCutSilence: true }) return;
        try { await _engine.CutSilenceAsync(row.Id); }
        catch (Exception ex) when (ex is UserInputException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync("Could not cut the silence", ex.Message);
        }
    }

    [RelayCommand]
    private void RemoveFromList(RecordingRowViewModel? row)
    {
        if (row is not null) RemoveRowsFromList([row]);
    }

    [RelayCommand]
    private Task DeleteFileAsync(RecordingRowViewModel? row) => row is null ? Task.CompletedTask : DeleteRowsAsync([row]);

    [RelayCommand]
    private void RemoveSelectedFromList() => RemoveRowsFromList(SelectedRows);

    [RelayCommand]
    private Task DeleteSelectedAsync() => DeleteRowsAsync(SelectedRows);

    [RelayCommand]
    private void ClearSelection()
    {
        _selected.Clear();
        SelectionChanged();
        SelectionSyncRequested?.Invoke();
    }

    /// <summary>Takes the rows out of the list (files stay). Running recordings and conversions are skipped, as the engine does.</summary>
    public void RemoveRowsFromList(IReadOnlyList<RecordingRowViewModel> rows)
    {
        var ids = rows.Where(r => !IsActive(r)).Select(r => r.Id).ToList();
        if (ids.Count > 0) _engine.RemoveRecordings(ids, false);
    }

    /// <summary>Moves the files of the rows to the Recycle Bin after one confirm. Running recordings and conversions are skipped.</summary>
    public async Task DeleteRowsAsync(IReadOnlyList<RecordingRowViewModel> rows)
    {
        var doable = rows.Where(r => !IsActive(r)).ToList();
        var skipped = rows.Count - doable.Count;
        if (doable.Count == 0)
        {
            if (skipped > 0) await _dialogs.MessageAsync("Nothing to delete", "Recordings that are still running or converting cannot be deleted.");
            return;
        }

        var skippedNote = skipped == 0 ? "" : skipped == 1 ? " 1 running recording is skipped." : $" {skipped} running recordings are skipped.";
        var ok = doable.Count == 1
            ? await _dialogs.ConfirmAsync("Delete this file?",
                $"{doable[0].FileName} is moved to the Recycle Bin and removed from the list.{skippedNote}", "Delete", danger: true)
            : await _dialogs.ConfirmAsync($"Delete {doable.Count} files?",
                $"The files are moved to the Recycle Bin and removed from the list.{skippedNote}", "Delete", danger: true);
        if (!ok) return;
        var ids = doable.Select(r => r.Id).ToList();
        try { await Task.Run(() => _engine.RemoveRecordings(ids, true)); }
        catch (Exception ex) when (ex is UserInputException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.MessageAsync(doable.Count == 1 ? "Could not delete this file" : "Could not delete these files", ex.Message);
        }
    }

    /// <summary>The short answer of the last "Find recordings", shown next to the summary for a few seconds. Empty = nothing to show.</summary>
    [ObservableProperty] private string _findResult = "";

    public bool HasFindResult => FindResult.Length > 0;

    public bool ShowSummary => FindResult.Length == 0;

    partial void OnFindResultChanged(string value)
    {
        OnPropertyChanged(nameof(HasFindResult));
        OnPropertyChanged(nameof(ShowSummary));
    }

    private int _findResultStamp;

    /// <summary>Adds the recordings of the recordings folder that are not in the list. Disabled while it runs (an async command does not run twice).</summary>
    [RelayCommand]
    private async Task FindRecordingsAsync()
    {
        string result;
        try
        {
            var count = await _engine.FindRecordingsAsync();
            result = count == 0 ? "No new recordings found" : count == 1 ? "1 recording added" : $"{count} recordings added";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result = "Could not read the recordings folder";
        }
        var stamp = ++_findResultStamp;
        FindResult = result;
        _ = ClearFindResultLaterAsync(stamp);   // not awaited: the button is free again at once
    }

    private async Task ClearFindResultLaterAsync(int stamp)
    {
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (!_disposed && stamp == _findResultStamp) FindResult = "";
    }

    /// <summary>Removes the entries whose file is missing (unplugged drive leftovers). Never deletes files.</summary>
    [RelayCommand]
    private async Task RemoveMissingAsync()
    {
        var ids = _all.Values.Where(r => r.Entry.FileMissing && !IsActive(r)).Select(r => r.Id).ToList();
        if (ids.Count == 0) return;
        var ok = await _dialogs.ConfirmAsync(ids.Count == 1 ? "Remove 1 missing recording?" : $"Remove {ids.Count} missing recordings?",
            "Their files were not found, for example because a drive is unplugged. They are removed from the list only; no files are deleted.", "Remove");
        if (!ok) return;
        // the scan may have run while the dialog was open (drive replugged): remove only what is still missing
        ids = ids.Where(id => _all.TryGetValue(id, out var r) && r.Entry.FileMissing && !IsActive(r)).ToList();
        if (ids.Count > 0) _engine.RemoveRecordings(ids, false);
    }

    private static void Shell(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _engine.RecordingsChanged -= OnRecordingsChanged;
        _engine.StatusChanged -= OnStatusChanged;
    }
}
