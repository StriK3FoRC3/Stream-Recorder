using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Shape of data\channels.json.</summary>
internal sealed record ChannelsFile
{
    public int SchemaVersion { get; init; } = 1;
    public List<Channel> Channels { get; init; } = [];
}

/// <summary>A history entry as stored: the path is relative when it lies inside the app folder, FileMissing is not stored.</summary>
internal sealed record StoredRecording
{
    public Guid Id { get; init; }
    public Guid ChannelId { get; init; }
    public string ChannelName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public DateTime StartedUtc { get; init; }
    public DateTime? EndedUtc { get; init; }
    public double DurationSeconds { get; init; }
    public long SizeBytes { get; init; }
    public OutputFormat Format { get; init; }
    public RecordingStatus Status { get; init; }
    public string? Note { get; init; }
    public bool Found { get; init; }
    public bool DjUnknown { get; init; }

    public static StoredRecording From(RecordingEntry entry, AppPaths paths) => new()
    {
        Id = entry.Id, ChannelId = entry.ChannelId, ChannelName = entry.ChannelName,
        FilePath = paths.ToStored(entry.FilePath), StartedUtc = entry.StartedUtc, EndedUtc = entry.EndedUtc,
        DurationSeconds = entry.DurationSeconds, SizeBytes = entry.SizeBytes, Format = entry.Format,
        Status = entry.Status, Note = entry.Note, Found = entry.Found, DjUnknown = entry.DjUnknown,
    };

    public RecordingEntry ToEntry(AppPaths paths) => new()
    {
        Id = Id, ChannelId = ChannelId, ChannelName = ChannelName,
        FilePath = paths.ToAbsolute(FilePath), StartedUtc = StartedUtc, EndedUtc = EndedUtc,
        DurationSeconds = DurationSeconds, SizeBytes = SizeBytes, Format = Format, Status = Status, Note = Note,
        // files of older versions only have the note
        Found = Found || Note?.StartsWith(RecorderEngine.FoundNote, StringComparison.Ordinal) == true,
        DjUnknown = DjUnknown,
    };
}

/// <summary>One way of counting of a repeat check. Percent is 0 to 100.</summary>
internal sealed record StoredRepeatResult
{
    public double Percent { get; init; }
    public double Seconds { get; init; }
    public List<RepeatSpan> Spans { get; init; } = [];
    public List<RepeatOrigin> Origins { get; init; } = [];
}

/// <summary>
/// What data\repeats.json keeps about one recording. State is NotChecked (only the keep mark), Checked or Failed. Both ways of counting are
/// stored, so switching the setting needs no new check.
/// </summary>
internal sealed record StoredRepeat
{
    public Guid Id { get; init; }
    public bool Keep { get; init; }
    public RepeatState State { get; init; }
    public string? Problem { get; init; }
    public DateTime? CheckedUtc { get; init; }

    /// <summary>The result no longer holds (an origin is gone, the file is being changed): it is not shown until the DJ is checked again.</summary>
    public bool Stale { get; init; }

    public StoredRepeatResult? All { get; init; }
    public StoredRepeatResult? SameRecording { get; init; }
    public double WithinSeconds { get; init; }
    public double LoopSeconds { get; init; }
}

/// <summary>Shape of data\repeats.json.</summary>
internal sealed record RepeatsFile
{
    public int SchemaVersion { get; init; } = 1;
    public List<StoredRepeat> Recordings { get; init; } = [];
}

/// <summary>Shape of data\history.json.</summary>
internal sealed record HistoryFile
{
    public int SchemaVersion { get; init; } = 1;
    public List<StoredRecording> Recordings { get; init; } = [];
}
