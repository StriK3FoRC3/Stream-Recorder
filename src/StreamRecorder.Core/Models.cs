namespace StreamRecorder.Core;

/// <summary>A watched stream link.</summary>
public sealed record Channel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";               // as the user entered it (trimmed)
    public bool AutoRecord { get; init; } = true;
    public RecorderChoice Recorder { get; init; } = RecorderChoice.Auto;
    public DateTime AddedUtc { get; init; }
    public DateTime? LastLiveUtc { get; init; }          // updated by the engine
    public bool? RemoveShortOverride { get; init; }      // null = use the global "remove short recordings" switch
    public int? ShortMinutesOverride { get; init; }      // null = use the global minimum minutes; clamp 1..600
    public bool NameIsOnlyLink { get; init; }            // set by the engine: the name only said where the link led (server, kind of page) when the link was changed, so it still names nobody
}

/// <summary>A recording that the clean-up would remove: shorter than the limit of its stream.</summary>
public sealed record ShortRecording(Guid Id, Guid ChannelId, string ChannelName, string FileName, double DurationSeconds);

/// <summary>Outcome of "Clean up now": how many recordings were removed and how many were skipped (changed, busy, could not be removed).</summary>
public sealed record CleanupResult(int Removed, int Skipped);

/// <summary>Live numbers of a running recording.</summary>
public sealed record RecordingProgress(Guid RecordingId, string FilePath, DateTime StartedUtc,
    TimeSpan Duration, long Bytes, double BitrateKbps, string? MediaSummary);   // MediaSummary e.g. "1080p60 · H.264 · AAC"

/// <summary>Current state of one channel.</summary>
public sealed record ChannelStatus(Guid ChannelId, ChannelState State, bool IsChecking, string? Detail,
    DateTime? LastCheckedUtc, DateTime? LiveSinceUtc, DateTime? NextCheckUtc, RecordingProgress? Recording)
{
    /// <summary>The <see cref="Detail"/> of a channel that is not checked because its auto-record switch is off.</summary>
    public const string NotCheckedDetail = "Not checked, auto-record is off";
}

/// <summary>One recording in the history.</summary>
public sealed record RecordingEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ChannelId { get; init; }
    public string ChannelName { get; init; } = "";
    public string FilePath { get; init; } = "";          // absolute in memory; relative in JSON when inside the root
    public DateTime StartedUtc { get; init; }
    public DateTime? EndedUtc { get; init; }
    public double DurationSeconds { get; init; }
    public long SizeBytes { get; init; }
    public OutputFormat Format { get; init; }
    public RecordingStatus Status { get; init; }
    public string? Note { get; init; }                   // "Stream ended", "Stopped by you", error text, "Not converted"
    public bool Found { get; init; }                     // added by "Find recordings" (stored)
    public bool DjUnknown { get; init; }                 // found under a name that names nobody: whose recording it is, is not known (stored)
    public bool FileMissing { get; init; }               // computed on load / refresh, not stored
    public string? BusyText { get; init; }               // what post-processing does now ("Cutting silence"); only while Converting, not stored
}

/// <summary>User settings, saved as data\settings.json.</summary>
public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public string RecordingsFolder { get; init; } = "Recordings";   // relative to root, or absolute
    public OutputFormat Format { get; init; } = OutputFormat.Mkv;
    public bool FolderPerChannel { get; init; } = true;
    public string FileNamePattern { get; init; } = "{name} - {date} {time}";
    // 120 by default: VRCDN refuses all checks when too many different names are asked in a short time
    public int DirectCheckSeconds { get; init; } = 120;   // clamp 5..600
    public int PageCheckSeconds { get; init; } = 120;     // clamp 30..900
    public LiveCheckMode LiveCheck { get; init; } = LiveCheckMode.Fast;
    public bool AutoRecordEnabled { get; init; } = true;  // master switch
    public bool AutoRecordNewChannels { get; init; } = true;
    public int MinFreeDiskGb { get; init; } = 50;         // 0 = off, clamp 0..500
    public bool KeepAwakeWhileRecording { get; init; } = true;
    public bool StartWithWindows { get; init; }
    public bool StartMinimized { get; init; }
    public bool CloseToTray { get; init; } = true;
    public bool MinimizeToTray { get; init; }
    public bool NotifyOnLive { get; init; } = true;
    public bool NotifyOnRecordingEnd { get; init; }
    public double WindowWidth { get; init; } = 1120;
    public double WindowHeight { get; init; } = 740;
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public bool WindowMaximized { get; init; }
    public int ListenVolume { get; init; } = 70;          // listening volume, clamp 0..100
    public string AccentColor { get; init; } = DefaultAccentColor;   // Color 1, "#RRGGBB"
    public string Accent2Color { get; init; } = DefaultAccent2Color; // Color 2, "#RRGGBB"; a stored null or invalid value is resolved when the settings are loaded (Color 1 with the hue turned by 20 degrees)
    public bool AnimatePatterns { get; init; } = DefaultAnimatePatterns;   // the lit bubble patterns drift slowly (off = still image)
    public bool CutSilence { get; init; }                                  // cut the silent parts out of a finished recording (no re-encoding)
    public int SilenceMinSeconds { get; init; } = 120;                     // a silence must last at least this long to be cut, clamp 10..3600
    public int SilenceThresholdDb { get; init; } = -50;                    // quieter than this counts as silence, clamp -80..-20
    public bool TrashSilentRecordings { get; init; } = true;               // a recording that is silent from start to end goes to the Recycle Bin (never deleted for good)

    public bool RemoveShortRecordings { get; init; }                       // remove recordings shorter than the limit when they are finished
    public int ShortRecordingMinutes { get; init; } = 5;                   // the limit in minutes, clamp 1..600
    public bool ShortRecordingsToRecycleBin { get; init; } = true;         // true = Recycle Bin, false = deleted for good

    public bool CheckRepeats { get; init; } = false;          // check a recording when it is finished
    public bool RemoveRepeats { get; init; } = false;         // move a NEW repeat to the Recycle Bin (only works while CheckRepeats is on)
    public int RepeatRemovePercent { get; init; } = 90;       // 50 to 100
    public bool RepeatCountSameTracks { get; init; } = true;  // false: only the very same audio counts
    public const int RepeatPercentLow = 50;
    public const int RepeatPercentHigh = 100;

    public const int ShortMinutesLow = 1;
    public const int ShortMinutesHigh = 600;
    public const int SilenceMinSecondsLow = 10;
    public const int SilenceMinSecondsHigh = 3600;
    public const int SilenceThresholdDbLow = -80;
    public const int SilenceThresholdDbHigh = -20;

    // This app's own default colours; AnimatePatterns off as in OVR Space Control.
    public const string DefaultAccentColor = "#3A009C";
    public const string DefaultAccent2Color = "#680091";
    public const bool DefaultAnimatePatterns = false;

    /// <summary>The colour of the first versions of this app: a stored file that still has exactly this was never customized.</summary>
    public const string OldDefaultAccentColor = "#7200D3";

    /// <summary>The defaults before the current ones (OVR Space Control's). Only the migration of old files needs them.</summary>
    public const string EarlierDefaultAccentColor = "#6000FF";
    public const string EarlierDefaultAccent2Color = "#CC00FF";

    /// <summary>
    /// A stored file that still has the old default (Color 1 "#7200D3" with no Color 2) gets the new default colours.
    /// Every other stored colour stays as it is.
    /// </summary>
    public AppSettings MigrateAccentDefaults()
    {
        if (AccentColorsMigrated) return this;   // one-shot: a later own choice of the old colour is kept
        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        // A file without Color 2 reads as the property default; an older one may hold the earlier default magenta.
        var color2IsDefault = Same(Accent2Color, DefaultAccent2Color) || Same(Accent2Color, EarlierDefaultAccent2Color);
        if (Same(AccentColor, OldDefaultAccentColor) && (string.IsNullOrEmpty(Accent2Color) || color2IsDefault))
            return this with { AccentColor = DefaultAccentColor, Accent2Color = DefaultAccent2Color, AccentColorsMigrated = true };
        // The earlier default Color 1 keeps the magenta it showed before.
        if (color2IsDefault && Same(AccentColor, EarlierDefaultAccentColor))
            return this with { Accent2Color = EarlierDefaultAccent2Color, AccentColorsMigrated = true };
        // With an own Color 1 the file gets the colour it showed before: Color 1 with the hue turned by 20 degrees.
        if (color2IsDefault && !Same(AccentColor, DefaultAccentColor))
            return this with { Accent2Color = AccentMath.AutoColor2Hex(AccentColor), AccentColorsMigrated = true };
        return this with { AccentColorsMigrated = true };
    }

    /// <summary>True once <see cref="MigrateAccentDefaults"/> has run on this file (written to the file when it is saved).</summary>
    public bool AccentColorsMigrated { get; init; }

    /// <summary>The colour as upper-case "#RRGGBB", or null when <paramref name="hex"/> is not exactly that form.</summary>
    public static string? NormalizeHex(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#') return null;
        for (var i = 1; i < 7; i++)
            if (!Uri.IsHexDigit(hex[i])) return null;
        return hex.ToUpperInvariant();
    }
}

/// <summary>What is being listened to. Detail is the reason when listening went Off because of a failure, otherwise null.</summary>
public sealed record ListenStatus(Guid? ChannelId, ListenState State, string? Detail);

/// <summary>One line of the activity log.</summary>
public sealed record ActivityEntry(DateTime TimeUtc, ActivityLevel Level, string? ChannelName, string Message);

/// <summary>Detection result for one helper tool.</summary>
public sealed record ToolInfo(string Name, bool Found, string? Path, string? Version);

/// <summary>Detection result for both helper tools.</summary>
public sealed record ToolStatus(ToolInfo Ffmpeg, ToolInfo Streamlink);

/// <summary>Outcome of importing a list of links.</summary>
public sealed record ImportResult(int Added, int Duplicates, IReadOnlyList<string> Rejected);

/// <summary>A message the UI should show as a tray notification.</summary>
public sealed record EngineNotification(NotificationKind Kind, string Title, string Message);

/// <summary>Cheap description of a link for live validation and row labels.</summary>
public sealed record LinkInfo(bool IsValid, string? Error, string Label, SourceKind Kind, string RecorderName);   // RecorderName: "FFmpeg" / "Streamlink"

/// <summary>An error whose message is shown to the user as is.</summary>
public sealed class UserInputException(string message) : Exception(message);

/// <summary>A stretch of a recording, as a share of its length (0 to 1).</summary>
public sealed record RepeatSpan(double Start, double End, RepeatSpanKind Kind);

/// <summary>An earlier recording of the same DJ that holds some of the same audio. SameRecording: the very same audio; false: the same tracks in a new mix.</summary>
public sealed record RepeatOrigin(Guid RecordingId, DateTime StartedUtc, string FileName, double Seconds, bool SameRecording);

/// <summary>What the repeat check knows about one recording.</summary>
public sealed record RepeatInfo
{
    public Guid RecordingId { get; init; }
    public RepeatState State { get; init; }
    public double Percent { get; init; }          // 0 to 100: how much of it was played before in EARLIER recordings of the same DJ, counted the way the settings say
    public double RepeatedSeconds { get; init; }  // the seconds behind Percent
    public double WithinSeconds { get; init; }    // plays again inside this same recording; not part of Percent
    public double LoopSeconds { get; init; }      // waiting loop; not counted
    public IReadOnlyList<RepeatSpan> Spans { get; init; } = [];
    public IReadOnlyList<RepeatOrigin> Origins { get; init; } = [];   // biggest first
    public bool Keep { get; init; }               // the user said: never remove this one automatically
    public string? Problem { get; init; }         // set when State is Failed
    public DateTime? CheckedUtc { get; init; }
}

/// <summary>Where the repeat check is now.</summary>
public sealed record RepeatScanStatus(bool Running, int Done, int Total, string? CurrentFile, DateTime? LastFinishedUtc, string? Problem);

/// <summary>When a recording counts as a repeat. The UI and the engine use the same limits.</summary>
public static class RepeatRules
{
    public const double MinSeconds = 180;                       // below this nothing counts as a repeat
    public const double PartlyPercent = 15, MostlyPercent = 40, RepeatPercent = 75;

    public static RepeatGrade Grade(double percent, double repeatedSeconds)
    {
        // written with >= only: a number that is not a number then counts as new
        if (!(repeatedSeconds >= MinSeconds)) return RepeatGrade.New;
        if (percent >= RepeatPercent) return RepeatGrade.Repeat;
        if (percent >= MostlyPercent) return RepeatGrade.Mostly;
        return percent >= PartlyPercent ? RepeatGrade.Partly : RepeatGrade.New;
    }

    /// <summary>True when the clean-up may move this recording to the Recycle Bin.</summary>
    public static bool MayRemove(RepeatInfo info, int removePercent) =>
        info.State == RepeatState.Checked && !info.Keep && Grade(info.Percent, info.RepeatedSeconds) != RepeatGrade.New && info.Percent >= removePercent;

    /// <summary>
    /// A .ts file added by "Find recordings". The repeat check never removes it: its length is only what the file says, and new sound can hide
    /// in it (a sender that came back).
    /// </summary>
    public static bool IsFoundTs(RecordingEntry entry) =>
        entry.Found && Path.GetExtension(entry.FilePath).Equals(".ts", StringComparison.OrdinalIgnoreCase);
}
