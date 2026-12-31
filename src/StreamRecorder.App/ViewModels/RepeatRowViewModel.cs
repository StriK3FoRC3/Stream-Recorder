using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>One finished recording on the Repeats page. The entry and the check's result are copied into it, so the row is updated in place.</summary>
public sealed partial class RepeatRowViewModel : ObservableObject
{
    private const int TooltipOrigins = 8;

    public RepeatRowViewModel(RecordingEntry entry, RepeatInfo? info)
    {
        Entry = entry;
        Apply(entry, info);
    }

    public RecordingEntry Entry { get; private set; }
    public Guid Id => Entry.Id;
    public string ChannelName => Entry.ChannelName;

    public RepeatState State { get; private set; }
    public RepeatGrade Grade { get; private set; }
    public bool Keep { get; private set; }
    /// <summary>What the page calls a repeat: the header and "Repeats only" must mean the same.</summary>
    public bool IsRepeat => Grade is RepeatGrade.Mostly or RepeatGrade.Repeat;
    /// <summary>0 while the recording is not checked.</summary>
    public double Percent { get; private set; }

    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _infoText = "";
    [ObservableProperty] private string _pathTooltip = "";
    [ObservableProperty] private IReadOnlyList<RepeatSpan> _spans = [];
    [ObservableProperty] private string _percentText = "";
    /// <summary>Null = nothing to say, so no tooltip shows.</summary>
    [ObservableProperty] private string? _detailTooltip;
    [ObservableProperty] private bool _showChip;
    [ObservableProperty] private string _chipText = "";
    [ObservableProperty] private ChipKind _chipKind = ChipKind.Neutral;
    [ObservableProperty] private bool _chipPulse;
    [ObservableProperty] private string? _chipTooltip;
    [ObservableProperty] private bool _canPlay;

    public void Apply(RecordingEntry e, RepeatInfo? info)
    {
        Entry = e;
        var isChecked = info?.State == RepeatState.Checked;
        State = info?.State ?? RepeatState.NotChecked;
        Keep = info?.Keep == true;
        Percent = isChecked ? info!.Percent : 0;
        Grade = isChecked ? RepeatRules.Grade(info!.Percent, info.RepeatedSeconds) : RepeatGrade.New;

        FileName = Path.GetFileName(e.FilePath);
        var parts = new List<string> { e.ChannelName, e.StartedUtc.ToLocalTime().ToString("d MMM yyyy HH:mm"), Format.Duration(TimeSpan.FromSeconds(e.DurationSeconds)) };
        if (isChecked && info!.Origins.Count > 0)
        {
            var biggest = info.Origins[0];
            var more = info.Origins.Count > 1 ? $" +{info.Origins.Count - 1} more" : "";
            parts.Add($"{Kind(biggest)} as {biggest.StartedUtc.ToLocalTime():d MMM HH:mm}{more}");
        }
        if (RepeatRules.IsFoundTs(e)) parts.Add("Not removed as a repeat: found .ts file, its real length is not known");
        if (State == RepeatState.Failed && info!.Problem is { } problem) parts.Add(problem);   // readable without hovering the chip
        InfoText = string.Join(" · ", parts);
        PathTooltip = e.FilePath;

        var spans = info?.Spans ?? [];
        if (!Spans.SequenceEqual(spans)) Spans = spans;   // the same spans again must not redraw the bar
        PercentText = isChecked ? Format.Percent(info!.Percent) : "";
        DetailTooltip = Details(info);

        (ShowChip, ChipText, ChipKind, ChipPulse) = ChipFor();
        ChipTooltip = State == RepeatState.Failed ? info?.Problem : null;
        CanPlay = !e.FileMissing;
    }

    private static string Kind(RepeatOrigin origin) => origin.SameRecording ? "Same recording" : "Same tracks";

    private static string? Details(RepeatInfo? info)
    {
        if (info is null) return null;
        var lines = info.Origins.Take(TooltipOrigins)
            .Select(o => $"{Kind(o)} as {o.StartedUtc.ToLocalTime():d MMM yyyy HH:mm} ({Minutes(o.Seconds)} min)")
            .ToList();
        if (info.Origins.Count > TooltipOrigins) lines.Add($"+{info.Origins.Count - TooltipOrigins} more");
        if (info.WithinSeconds >= 60) lines.Add($"Plays again inside this recording: {Minutes(info.WithinSeconds)} min");
        if (info.LoopSeconds >= 60) lines.Add($"Waiting loop: {Minutes(info.LoopSeconds)} min (not counted)");
        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    private static string Minutes(double seconds) => Math.Round(seconds / 60).ToString("0");

    private (bool Show, string Text, ChipKind Kind, bool Pulse) ChipFor()
    {
        if (Entry.FileMissing) return (true, "File missing", ChipKind.Neutral, false);
        if (State == RepeatState.Checking) return (true, "Checking…", ChipKind.Pending, true);
        if (State == RepeatState.Waiting) return (true, "Waiting", ChipKind.Neutral, false);
        if (State == RepeatState.Failed) return (true, "Problem", ChipKind.Warning, false);
        if (Keep) return (true, "Kept", ChipKind.Ok, false);
        return Grade switch
        {
            RepeatGrade.Repeat => (true, "Repeat", ChipKind.Warning, false),
            RepeatGrade.Mostly => (true, "Mostly repeat", ChipKind.Pending, false),
            RepeatGrade.Partly => (true, "Partly repeat", ChipKind.Neutral, false),
            _ => (false, "", ChipKind.Neutral, false),
        };
    }
}
