namespace StreamRecorder.Core;

/// <summary>How a link is recorded. Direct: ffmpeg opens the URL. Page: streamlink resolves a channel page.</summary>
public enum SourceKind { Direct, Page }

/// <summary>Which recorder a channel uses.</summary>
public enum RecorderChoice { Auto, Ffmpeg, Streamlink }

/// <summary>Container of the finished recording.</summary>
public enum OutputFormat { Mkv, Mp4, Ts }

/// <summary>How Direct links are probed.</summary>
public enum LiveCheckMode { Fast, Ffmpeg }

/// <summary>Live state of a channel.</summary>
public enum ChannelState { Unknown, Offline, Live, Starting, Recording, Stopping, Error }

/// <summary>Status of a history entry.</summary>
public enum RecordingStatus { Recording, Converting, Completed, Interrupted, Failed }

/// <summary>Severity of an activity entry.</summary>
public enum ActivityLevel { Info, Success, Warning, Error }

/// <summary>Kind of tray notification.</summary>
public enum NotificationKind { WentLive, RecordingStarted, RecordingEnded, Problem }

/// <summary>Whether the user hears a recording. Waiting: the recording ended and may come back.</summary>
public enum ListenState { Off, Starting, Playing, Waiting }

/// <summary>Where one recording is in the repeat check.</summary>
public enum RepeatState { NotChecked, Waiting, Checking, Checked, Failed }

/// <summary>Why a stretch repeats. Earlier: played in an earlier recording. Within: plays again inside this one. Loop: a waiting loop.</summary>
public enum RepeatSpanKind { Earlier, Within, Loop }

/// <summary>How much of a recording was played before.</summary>
public enum RepeatGrade { New, Partly, Mostly, Repeat }
