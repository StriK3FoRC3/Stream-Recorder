using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>One row of the recordings list. The engine's entry is copied into it, so the row is updated in place.</summary>
public sealed partial class RecordingRowViewModel : ObservableObject
{
    public RecordingRowViewModel(RecordingEntry entry)
    {
        Entry = entry;
        Apply(entry);
    }

    public RecordingEntry Entry { get; private set; }
    public Guid Id => Entry.Id;
    public string ChannelName => Entry.ChannelName;

    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _infoText = "";
    [ObservableProperty] private string _infoTooltip = "";
    [ObservableProperty] private bool _showChip;
    [ObservableProperty] private string _chipText = "";
    [ObservableProperty] private ChipKind _chipKind = ChipKind.Neutral;
    [ObservableProperty] private bool _chipPulse;
    [ObservableProperty] private string _chipTooltip = "";
    [ObservableProperty] private bool _canPlay;
    [ObservableProperty] private bool _canRepair;
    [ObservableProperty] private bool _canCutSilence;

    /// <summary>True while a repair runs. The chip says so and Repair is off.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            Refresh();
        }
    }
    private bool _isBusy;

    public void Apply(RecordingEntry e)
    {
        Entry = e;
        OnPropertyChanged(nameof(ChannelName));
        Refresh();
    }

    /// <summary>Sets the live numbers of a running recording from the engine's status.</summary>
    public void ApplyProgress(RecordingProgress? progress)
    {
        if (Entry.Status != RecordingStatus.Recording) progress = null;
        if (progress is not null && progress.RecordingId != Id) progress = null;
        if (Equals(_live, progress)) return;
        _live = progress;
        Refresh();
    }
    private RecordingProgress? _live;

    /// <summary>The size now: the live size while the recording runs.</summary>
    public long CurrentBytes => _live?.Bytes ?? Entry.SizeBytes;

    private void Refresh()
    {
        var e = Entry;
        FileName = Path.GetFileName(e.FilePath);

        var parts = new List<string> { e.ChannelName, e.StartedUtc.ToLocalTime().ToString("d MMM yyyy HH:mm") };
        if (e.Status != RecordingStatus.Recording)
        {
            parts.Add(Format.Duration(TimeSpan.FromSeconds(e.DurationSeconds)));
            parts.Add(Format.Size(e.SizeBytes));
        }
        else if (_live is { } live)
        {
            parts.Add(Format.Duration(live.Duration));
            parts.Add(Format.Size(live.Bytes));
        }
        parts.Add(Path.GetExtension(e.FilePath).TrimStart('.').ToUpperInvariant());
        InfoText = string.Join(" · ", parts);
        InfoTooltip = string.IsNullOrWhiteSpace(e.Note) ? e.FilePath : e.Note + Environment.NewLine + e.FilePath;

        (ShowChip, ChipText, ChipKind, ChipPulse) = ChipFor(e);
        ChipTooltip = e.Note ?? "";

        var active = e.Status is RecordingStatus.Recording or RecordingStatus.Converting;
        CanPlay = !e.FileMissing && !active;
        CanRepair = e.Status == RecordingStatus.Interrupted && !e.FileMissing && !IsBusy;
        // "Cut silence": a finished MKV or MP4 that has its file and is not busy
        CanCutSilence = e.Status == RecordingStatus.Completed && !e.FileMissing && !IsBusy
            && Path.GetExtension(e.FilePath).ToLowerInvariant() is ".mkv" or ".mp4";
    }

    private (bool Show, string Text, ChipKind Kind, bool Pulse) ChipFor(RecordingEntry e)
    {
        if (IsBusy) return (true, "Repairing…", ChipKind.Pending, false);
        if (e.Status == RecordingStatus.Recording) return (true, "Recording…", ChipKind.Rec, true);
        if (e.Status == RecordingStatus.Converting)
            return (true, string.IsNullOrWhiteSpace(e.BusyText) ? "Converting…" : e.BusyText + "…", ChipKind.Pending, false);
        if (e.FileMissing) return (true, "File missing", ChipKind.Neutral, false);
        return e.Status switch
        {
            RecordingStatus.Interrupted => (true, "Interrupted", ChipKind.Warning, false),
            RecordingStatus.Failed => (true, "Failed", ChipKind.Warning, false),
            _ => (false, "", ChipKind.Neutral, false),
        };
    }

    public bool Matches(string filter) =>
        FileName.Contains(filter, StringComparison.CurrentCultureIgnoreCase) || Entry.ChannelName.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
}
