using System.Text;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>One row of the streams list. The engine's channel and status are copied into it, so the row is updated in place.</summary>
public sealed partial class StreamRowViewModel : ObservableObject, ICardPiece
{
    /// <summary>True for the last row of its group card (set by the list, see <see cref="ICardPiece"/>).</summary>
    [ObservableProperty] private bool _isLast;

    private readonly Action<StreamRowViewModel, bool> _autoChanged;
    private bool _autoRecord;
    private bool _applying;
    private string _sourceLabel = "";

    private readonly PictureStore _pictures;
    private string? _pictureFor;

    public StreamRowViewModel(Channel channel, string sourceLabel, Action<StreamRowViewModel, bool> autoChanged, PictureStore pictures)
    {
        _autoChanged = autoChanged;
        _pictures = pictures;
        Channel = channel;
        ApplyChannel(channel, sourceLabel);
    }

    public Channel Channel { get; private set; }
    public Guid Id => Channel.Id;

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private string _subText = "";
    /// <summary>The manual picture of this name (shared by all streams with the name), or null: the initials show.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPicture))] private ImageSource? _picture;
    public bool HasPicture => Picture is not null;

    /// <summary>Per-stream auto-record switch. Changing it in the UI is reported to the owner, which tells the engine.</summary>
    public bool AutoRecord
    {
        get => _autoRecord;
        set
        {
            if (_autoRecord == value) return;
            _autoRecord = value;
            OnPropertyChanged();
            if (!_applying) _autoChanged(this, value);
        }
    }

    // ---- status ----

    [ObservableProperty] private ChannelState _state = ChannelState.Unknown;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private bool _isError;
    /// <summary>True while a recording runs or is starting or stopping: the Stop button is shown instead of Record.</summary>
    [ObservableProperty] private bool _showStop;
    [ObservableProperty] private bool _canToggleRecord = true;
    [ObservableProperty] private string _chipText = "Checking…";
    [ObservableProperty] private ChipKind _chipKind = ChipKind.Pending;
    [ObservableProperty] private bool _chipPulse;
    [ObservableProperty] private bool _chipShowDot = true;
    [ObservableProperty] private string _chipTooltip = "";
    [ObservableProperty] private string _statsText = "";

    public string SourceLabel => _sourceLabel;

    public StreamSection Section => StreamRules.SectionOf(State);

    /// <summary>True while this row is the one being listened to (the headphones button is lit).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ListenTooltip), nameof(ListenAutomationName))]
    private bool _isListening;

    public string ListenTooltip => IsListening ? "Stop listening" : "Listen";
    public string ListenAutomationName => (IsListening ? "Stop listening to " : "Listen to ") + Name;

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(ListenAutomationName));

    public void ApplyChannel(Channel channel, string sourceLabel)
    {
        Channel = channel;
        _sourceLabel = sourceLabel;
        Name = channel.Name;
        Initials = MakeInitials(channel.Name);
        if (_pictureFor != channel.Name) RefreshPicture();
        _applying = true;
        AutoRecord = channel.AutoRecord;
        _applying = false;
        RefreshSubText();
    }

    /// <summary>Loads the picture of the current name again (after a picture changed, or the name changed).</summary>
    public void RefreshPicture()
    {
        _pictureFor = Name;
        Picture = _pictures.Load(Name);
    }

    /// <summary>Copies the status into the row. Returns true when the row has to change its section.</summary>
    public bool ApplyStatus(ChannelStatus s)
    {
        var oldSection = Section;
        State = s.State;
        IsRecording = s.State == ChannelState.Recording;
        IsLive = s.State == ChannelState.Live;
        IsError = s.State == ChannelState.Error;
        ShowStop = s.State is ChannelState.Recording or ChannelState.Starting or ChannelState.Stopping;
        CanToggleRecord = s.State != ChannelState.Stopping;

        var r = s.Recording;
        (ChipText, ChipKind, ChipPulse, ChipShowDot) = s.State switch
        {
            ChannelState.Offline => ("Offline", ChipKind.Neutral, false, true),
            ChannelState.Live => ("Live", ChipKind.Ok, false, true),
            ChannelState.Starting => ("Starting…", ChipKind.Pending, false, true),
            ChannelState.Recording => ("REC " + Format.Duration(r?.Duration ?? TimeSpan.Zero), ChipKind.Rec, true, true),
            ChannelState.Stopping => ("Stopping…", ChipKind.Pending, false, true),
            ChannelState.Error => (ShortError(s.Detail), ChipKind.Warning, false, false),
            ChannelState.Unknown when !s.IsChecking && s.Detail == ChannelStatus.NotCheckedDetail => ("Not checked", ChipKind.Neutral, false, true),
            _ => ("Checking…", ChipKind.Pending, false, true),
        };

        StatsText = s.State switch
        {
            ChannelState.Recording or ChannelState.Stopping when r is not null => string.Join(" · ",
                new[] { Format.Size(r.Bytes), r.BitrateKbps > 0 ? Format.Bitrate(r.BitrateKbps) : null, r.MediaSummary }
                    .Where(x => !string.IsNullOrEmpty(x))),
            ChannelState.Error => s.Detail ?? "",
            _ => "",
        };

        var tip = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(s.Detail)) tip.AppendLine(s.Detail);
        tip.Append(s.IsChecking ? "Checking now…"
            : s.LastCheckedUtc is { } t ? "Last check: " + t.ToLocalTime().ToString("HH:mm:ss")
            : s.Detail == ChannelStatus.NotCheckedDetail ? "" : "Not checked yet");
        ChipTooltip = tip.ToString().TrimEnd();

        RefreshSubText();
        return Section != oldSection;
    }

    /// <summary>Source label and relative "last live" text. Called again now and then so the text ages.</summary>
    public void RefreshSubText()
    {
        var live = State is ChannelState.Live or ChannelState.Recording or ChannelState.Starting or ChannelState.Stopping;
        var seen = live ? "live now" : Channel.LastLiveUtc is { } t ? "last live " + Format.Ago(t) : "never seen live";
        SubText = _sourceLabel.Length > 0 ? _sourceLabel + " · " + seen : seen;
    }

    public bool Matches(string filter) =>
        Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) || _sourceLabel.Contains(filter, StringComparison.CurrentCultureIgnoreCase);

    private static string ShortError(string? detail) =>
        string.IsNullOrWhiteSpace(detail) || detail.Length > 18 ? "Error" : detail;

    /// <summary>One word: its first two letters or digits. Several words: the first one of each of the first two.</summary>
    internal static string MakeInitials(string name)
    {
        // Only words that start with a letter or digit count as words.
        var words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => Rune.IsLetterOrDigit(w.EnumerateRunes().First())).ToList();
        var picked = new StringBuilder();
        if (words.Count > 1)
        {
            picked.Append(words[0].EnumerateRunes().First().ToString());
            picked.Append(words[1].EnumerateRunes().First().ToString());
        }
        else
        {
            var n = 0;
            foreach (var rune in (words.Count == 1 ? words[0] : name).EnumerateRunes())
            {
                if (!Rune.IsLetterOrDigit(rune)) continue;
                picked.Append(rune.ToString());
                if (++n == 2) break;
            }
        }
        return picked.Length == 0 ? "?" : picked.ToString().ToUpperInvariant();
    }
}
