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

    public static StoredRecording From(RecordingEntry entry, AppPaths paths) => new()
    {
        Id = entry.Id, ChannelId = entry.ChannelId, ChannelName = entry.ChannelName,
        FilePath = paths.ToStored(entry.FilePath), StartedUtc = entry.StartedUtc, EndedUtc = entry.EndedUtc,
        DurationSeconds = entry.DurationSeconds, SizeBytes = entry.SizeBytes, Format = entry.Format,
        Status = entry.Status, Note = entry.Note,
    };

    public RecordingEntry ToEntry(AppPaths paths) => new()
    {
        Id = Id, ChannelId = ChannelId, ChannelName = ChannelName,
        FilePath = paths.ToAbsolute(FilePath), StartedUtc = StartedUtc, EndedUtc = EndedUtc,
        DurationSeconds = DurationSeconds, SizeBytes = SizeBytes, Format = Format, Status = Status, Note = Note,
    };
}

/// <summary>Shape of data\history.json.</summary>
internal sealed record HistoryFile
{
    public int SchemaVersion { get; init; } = 1;
    public List<StoredRecording> Recordings { get; init; } = [];
}
