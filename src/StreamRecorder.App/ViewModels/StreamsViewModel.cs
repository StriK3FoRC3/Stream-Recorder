using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamRecorder.App.Dialogs;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>
/// The streams list: an Active and an Offline section (rows by name), filtered by the search box and updated in place
/// from the engine's events. Events may arrive on any thread; they are collected and applied on the UI thread.
/// </summary>
public sealed partial class StreamsViewModel : ObservableObject, IDisposable
{
    private readonly IRecorderEngine _engine;
    private readonly DialogService _dialogs;
    private readonly IShellActions _shell;
    private readonly PictureStore _pictures;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<Guid, StreamRowViewModel> _all = [];
    private readonly ConcurrentDictionary<Guid, ChannelStatus> _pending = new();
    private readonly DispatcherTimer _agoTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly SectionViewModel _active;
    private readonly SectionViewModel _offline;
    private readonly EmptySectionNote _emptyNote = new();
    private int _matchCount;
    private bool _searching;
    private bool _applyingSearch;
    private bool _activeWasOpen, _offlineWasOpen, _activeTouched, _offlineTouched;
    private int _syncQueued;
    private int _statusQueued;
    private bool _applyingSettings;
    private bool _disposed;

    public StreamsViewModel(IRecorderEngine engine, DialogService dialogs, IShellActions shell, PictureStore pictures)
    {
        _pictures = pictures;
        _pictures.Changed += OnPictureChanged;
        _engine = engine;
        _dialogs = dialogs;
        _shell = shell;
        _autoRecordOn = engine.Settings.AutoRecordEnabled;
        _engine.ChannelsChanged += OnChannelsChanged;
        _engine.StatusChanged += OnStatusChanged;
        _engine.SettingsChanged += OnSettingsChanged;
        _engine.ListeningChanged += OnListeningChanged;
        _active = new SectionViewModel(StreamSection.Active, true, () => OnSectionToggled(true));
        _offline = new SectionViewModel(StreamSection.Offline, false, () => OnSectionToggled(false));
        _agoTimer.Tick += (_, _) => { foreach (var row in _all.Values) row.RefreshSubText(); };
        _agoTimer.Start();
        Sync();
    }

    /// <summary>What the list shows, top to bottom: a section header, then its rows (none while it is closed).
    /// Rows, headers and the empty note are updated in place; a row only moves when its state changes the section.</summary>
    public ObservableCollection<object> Items { get; } = [];

    public SectionViewModel ActiveSection => _active;
    public SectionViewModel OfflineSection => _offline;

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private bool _autoRecordOn;

    public int Total => _all.Count;
    /// <summary>The line above the group cards: "10 streams", or "3 of 10 streams" while a search is typed.</summary>
    public string CountText => FilterText.Trim().Length == 0
        ? $"{Total} {(Total == 1 ? "stream" : "streams")}"
        : $"{_matchCount} of {Total} streams";
    public bool IsEmpty => Total == 0;
    public bool ShowList => Total > 0;
    public bool NoMatches => Total > 0 && _matchCount == 0;
    public string NoMatchText => $"No streams match “{FilterText}”.";

    partial void OnFilterTextChanged(string value)
    {
        var searching = value.Trim().Length > 0;
        if (searching != _searching)
        {
            // a search shows the matching rows of both sections; the open states come back when it is cleared,
            // except for a section whose header was clicked meanwhile
            _applyingSearch = true;
            if (searching)
            {
                _activeWasOpen = _active.IsOpen;
                _offlineWasOpen = _offline.IsOpen;
                _activeTouched = _offlineTouched = false;
                _active.IsOpen = _offline.IsOpen = true;
            }
            else
            {
                if (!_activeTouched) _active.IsOpen = _activeWasOpen;
                if (!_offlineTouched) _offline.IsOpen = _offlineWasOpen;
            }
            _searching = searching;
            _applyingSearch = false;
        }
        Reorder();
    }

    private void OnSectionToggled(bool active)
    {
        if (_searching && !_applyingSearch)
        {
            if (active) _activeTouched = true;
            else _offlineTouched = true;
        }
        Reorder();
    }

    partial void OnAutoRecordOnChanged(bool value)
    {
        if (!_applyingSettings) _engine.UpdateSettings(s => s with { AutoRecordEnabled = value });
    }

    // ---- engine events (any thread) ----

    private void OnChannelsChanged()
    {
        if (Interlocked.Exchange(ref _syncQueued, 1) == 0) _dispatcher.BeginInvoke(Sync);
    }

    private void OnStatusChanged(ChannelStatus status)
    {
        _pending[status.ChannelId] = status;
        if (Interlocked.Exchange(ref _statusQueued, 1) == 0) _dispatcher.BeginInvoke(FlushStatus);
    }

    private void OnSettingsChanged(AppSettings settings) => _dispatcher.BeginInvoke(() =>
    {
        _applyingSettings = true;
        AutoRecordOn = settings.AutoRecordEnabled;
        _applyingSettings = false;
    });

    // a picture was stored or deleted: every row with that name updates at once
    private void OnPictureChanged(string key) => _dispatcher.BeginInvoke(() =>
    {
        if (_disposed) return;
        foreach (var row in _all.Values) row.RefreshPicture();
    });

    // the current state, not the event's: events can arrive out of order
    private void OnListeningChanged(ListenStatus status) => _dispatcher.BeginInvoke(() =>
    {
        if (_disposed) return;
        var now = _engine.Listening;
        foreach (var row in _all.Values) row.IsListening = StreamRules.IsListeningTo(now, row.Id);
    });

    // ---- keeping the rows in step (UI thread) ----

    private void Sync()
    {
        Interlocked.Exchange(ref _syncQueued, 0);
        if (_disposed) return;
        var channels = _engine.Channels;
        var ids = new HashSet<Guid>();
        foreach (var ch in channels)
        {
            ids.Add(ch.Id);
            var label = LabelOf(ch);
            if (_all.TryGetValue(ch.Id, out var row)) row.ApplyChannel(ch, label);
            else
            {
                row = new StreamRowViewModel(ch, label, OnRowAutoChanged, _pictures);
                row.ApplyStatus(_engine.GetStatus(ch.Id));
                row.IsListening = StreamRules.IsListeningTo(_engine.Listening, ch.Id);
                _all[ch.Id] = row;
            }
        }
        foreach (var gone in _all.Keys.Where(id => !ids.Contains(id)).ToList()) _all.Remove(gone);
        Reorder();
    }

    private void FlushStatus()
    {
        Interlocked.Exchange(ref _statusQueued, 0);
        if (_disposed) return;
        var regroup = false;
        foreach (var id in _pending.Keys.ToList())
            if (_pending.TryRemove(id, out var status) && _all.TryGetValue(id, out var row))
                regroup |= row.ApplyStatus(status);
        if (regroup) Reorder();
    }

    private string LabelOf(Channel ch)
    {
        var info = _engine.DescribeLink(ch.Url, ch.Recorder);
        return info.IsValid ? info.Label : "";
    }

    /// <summary>Brings <see cref="Items"/> into the wanted order with moves, inserts and removes, so the list is never rebuilt.</summary>
    private void Reorder()
    {
        var filter = FilterText.Trim();
        var matching = _all.Values
            .Where(r => filter.Length == 0 || r.Matches(filter))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Id)
            .ToList();
        var active = matching.Where(r => r.Section == StreamSection.Active).ToList();
        var offline = matching.Where(r => r.Section == StreamSection.Offline).ToList();
        _matchCount = matching.Count;
        _active.Count = active.Count;
        _offline.Count = offline.Count;

        List<object> wanted = [];
        if (matching.Count > 0)
        {
            if (!_searching || active.Count > 0)
            {
                wanted.Add(_active);
                if (_active.IsOpen) wanted.AddRange(active.Count > 0 ? active : [_emptyNote]);
            }
            if (!_searching || offline.Count > 0)
            {
                wanted.Add(_offline);
                if (_offline.IsOpen) wanted.AddRange(offline);
            }
        }
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < Items.Count && ReferenceEquals(Items[i], wanted[i])) continue;
            var at = IndexOfItem(wanted[i], i);
            if (at >= 0) Items.Move(at, i);
            else Items.Insert(i, wanted[i]);
        }
        while (Items.Count > wanted.Count) Items.RemoveAt(Items.Count - 1);

        // each group is one card: mark where it ends, and which header has a card above it
        for (var i = 0; i < wanted.Count; i++)
        {
            if (wanted[i] is ICardPiece piece) piece.IsLast = i == wanted.Count - 1 || wanted[i + 1] is SectionViewModel;
            if (wanted[i] is SectionViewModel header) header.GapAbove = i > 0;
        }

        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(NoMatchText));
    }

    private int IndexOfItem(object item, int from)
    {
        for (var i = from; i < Items.Count; i++)
            if (ReferenceEquals(Items[i], item)) return i;
        return -1;
    }

    private void OnRowAutoChanged(StreamRowViewModel row, bool value)
    {
        try { _engine.UpdateChannel(row.Channel with { AutoRecord = value }); }
        catch (UserInputException ex)
        {
            // e.g. a link that was edited by hand in channels.json: show the reason and put the switch back
            _dispatcher.BeginInvoke(Sync);
            _ = _dialogs.MessageAsync("Could not change this stream", ex.Message);
        }
    }

    // ---- commands ----

    [RelayCommand]
    private Task AddAsync() => ShowEditAsync(null);

    [RelayCommand]
    private Task EditAsync(StreamRowViewModel? row) => row is null ? Task.CompletedTask : ShowEditAsync(row.Channel);

    private async Task ShowEditAsync(Channel? channel)
    {
        var vm = new StreamEditViewModel(_engine, _pictures, channel);
        await _dialogs.ShowAsync<bool>(vm.Title, h => new StreamEditDialog(vm, h), 520);
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var text = await _dialogs.ShowAsync<string>("Import streams", h => new ImportDialog(h), 560);
        if (!string.IsNullOrWhiteSpace(text)) await RunImportAsync(text);
    }

    /// <summary>
    /// Imports dropped content: the path of a .txt file, or text with links. Meant to be called from a drop handler.
    /// </summary>
    /// <param name="isFileDrop">True for a file dropped from Explorer. Dropped text is only taken as a path when it
    /// names a local drive ("C:\..."), so a "\\server\share" in it never makes Windows connect out.</param>
    public async Task ImportDroppedAsync(string textOrPath, bool isFileDrop = false)
    {
        if (_dialogs.IsOpen || string.IsNullOrWhiteSpace(textOrPath)) return;
        var text = textOrPath.Trim();
        var mayBePath = isFileDrop || (text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/');
        if (mayBePath && !text.Contains('\n') && text.IndexOfAny(Path.GetInvalidPathChars()) < 0 && File.Exists(text))
        {
            if (!string.Equals(Path.GetExtension(text), ".txt", StringComparison.OrdinalIgnoreCase))
            {
                await _dialogs.MessageAsync("This file cannot be imported", "Only .txt files with one stream per line can be imported.");
                return;
            }
            try { text = await LinksFile.ReadAsync(text); }
            catch (UserInputException ex)
            {
                await _dialogs.MessageAsync("This file cannot be imported", ex.Message);
                return;
            }
        }
        await RunImportAsync(text);
    }

    private async Task RunImportAsync(string text)
    {
        ImportResult result;
        try { result = await Task.Run(() => _engine.ImportLinks(text)); }
        catch (UserInputException ex)
        {
            await _dialogs.MessageAsync("Import failed", ex.Message);
            return;
        }
        await _dialogs.ShowAsync<bool>("Import finished", h => new ImportResultDialog(result, h), 520);
    }

    [RelayCommand]
    private async Task RemoveAsync(StreamRowViewModel? row)
    {
        if (row is null) return;
        var ok = await _dialogs.ConfirmAsync("Remove this stream?",
            $"{row.Name} is removed from the list. A running recording is stopped. Recorded files and history are kept.", "Remove", danger: true);
        if (!ok) return;
        _engine.RemoveChannel(row.Id);
        // the picture belongs to the name: it goes when no other stream has that name
        try { _pictures.RemoveIfUnused(row.Name, _engine.Channels.Where(c => c.Id != row.Id).Select(c => c.Name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [RelayCommand]
    private async Task ToggleRecordAsync(StreamRowViewModel? row)
    {
        if (row is null) return;
        if (!row.ShowStop)
        {
            _engine.StartRecording(row.Id);
            return;
        }

        // Stop sits right next to the listen button, so one slip must not end a recording.
        var ok = await _dialogs.ConfirmAsync("Stop this recording?",
            $"The recording of {row.Name} ends here. The file is kept.", "Stop recording", danger: true);
        if (ok && row.ShowStop) _engine.StopRecording(row.Id);   // it may have ended by itself while the question was open
    }

    [RelayCommand]
    private void ToggleListen(StreamRowViewModel? row)
    {
        if (row is null) return;
        if (StreamRules.IsListeningTo(_engine.Listening, row.Id)) _engine.StopListening();
        else _engine.StartListening(row.Id);
    }

    [RelayCommand]
    private void CheckNow(StreamRowViewModel? row)
    {
        if (row is not null) _engine.CheckNow(row.Id);
    }

    [RelayCommand]
    private void OpenFolder(StreamRowViewModel? row)
    {
        if (row is null) return;
        var last = _engine.Recordings.FirstOrDefault(r => r.ChannelId == row.Id);
        var folder = last is null ? null : Path.GetDirectoryName(last.FilePath);
        try { _shell.OpenFolder(folder is not null && Directory.Exists(folder) ? folder : _engine.RecordingsFolderPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    [RelayCommand]
    private void CopyLink(StreamRowViewModel? row)
    {
        if (row is null) return;
        try { Clipboard.SetText(row.Channel.Url); }
        catch (ExternalException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _agoTimer.Stop();
        _pictures.Changed -= OnPictureChanged;
        _engine.ChannelsChanged -= OnChannelsChanged;
        _engine.StatusChanged -= OnStatusChanged;
        _engine.SettingsChanged -= OnSettingsChanged;
        _engine.ListeningChanged -= OnListeningChanged;
    }
}
