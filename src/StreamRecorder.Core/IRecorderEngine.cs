namespace StreamRecorder.Core;

/// <summary>What the UI sees of the recording engine.</summary>
public interface IRecorderEngine : IAsyncDisposable
{
    // Events may fire on ANY thread. Subscribers marshal to the UI thread themselves.
    AppSettings Settings { get; }
    void UpdateSettings(Func<AppSettings, AppSettings> change);    // validates/clamps, saves, raises SettingsChanged
    event Action<AppSettings>? SettingsChanged;

    IReadOnlyList<Channel> Channels { get; }                        // snapshot copy
    ChannelStatus GetStatus(Guid channelId);
    event Action? ChannelsChanged;                                  // list or a channel's stored fields changed
    event Action<ChannelStatus>? StatusChanged;                     // at most about once per second per channel

    Channel AddChannel(string name, string url, bool autoRecord, RecorderChoice recorder);   // throws UserInputException
    void UpdateChannel(Channel changed);                            // throws UserInputException
    void RemoveChannel(Guid id);                                    // stops its recording first; keeps files and history
    ImportResult ImportLinks(string text);
    string ExportLinks();                                           // "Name<TAB>Url" per line
    LinkInfo DescribeLink(string url, RecorderChoice recorder);     // cheap, no network, never throws; live validation + row labels
    string PreviewFileName(string pattern);                         // sample file name for the settings preview

    void StartRecording(Guid id);                                   // manual: check now, record if live
    void StopRecording(Guid id);
    void CheckNow(Guid id);
    void CheckAllNow();

    IReadOnlyList<RecordingEntry> Recordings { get; }               // newest first
    event Action? RecordingsChanged;
    void RemoveRecording(Guid id, bool deleteFile);                 // deleteFile = move the file to the Recycle Bin
    void RemoveRecordings(IReadOnlyCollection<Guid> ids, bool deleteFiles);   // one save and one RecordingsChanged for the batch
    Task RepairRecordingAsync(Guid id);                             // lossless remux that rebuilds the index
    Task CutSilenceAsync(Guid id);                                  // cuts the silent parts out of one finished recording with the current silence settings; ends when the job has reported
    Task<IReadOnlyList<ShortRecording>> FindShortRecordingsAsync(); // "Clean up now", step 1: the finished recordings that are shorter than the limit of their stream; changes nothing
    Task<CleanupResult> RemoveShortRecordingsAsync(IReadOnlyCollection<Guid> ids);   // step 2: re-checks each one, then removes it (Recycle Bin or for good, as set)
    void RefreshRecordingFiles();                                 // re-check FileMissing / sizes; finds files that were moved into the current recordings folder
    Task<int> FindRecordingsAsync();                                // on request: relocates entries, then adds recordings of the recordings folder that are not in the list; returns how many were found; never changes a file

    IReadOnlyList<RepeatInfo> Repeats { get; }                      // one entry per recording the check knows; a recording without an entry is NotChecked
    RepeatScanStatus RepeatScan { get; }
    event Action? RepeatsChanged;                                   // results, keep marks or the scan status changed; any thread; a few times per second at most
    void CheckRepeatsNow();                                         // checks all finished recordings; does nothing while a check runs
    void StopRepeatCheck();
    void SetRepeatKeep(Guid recordingId, bool keep);
    Task<IReadOnlyList<Guid>> FindRepeatsToRemoveAsync();           // what "Clean up now" would remove with the settings of this moment
    Task<CleanupResult> RemoveRepeatsAsync(IReadOnlyCollection<Guid> ids);   // moves them to the Recycle Bin, never deletes for good
    Task<int> CountRepeatsToCheckAgainAsync();                      // checked recordings that "Clean up now" cannot compare: the files were moved

    ListenStatus Listening { get; }                                 // one stream at a time, sound only
    event Action<ListenStatus>? ListeningChanged;
    void StartListening(Guid channelId);                            // only for a channel that records now; switches from another one
    void StopListening();

    IReadOnlyList<ActivityEntry> Activity { get; }                  // oldest first, capped at 1000
    event Action<ActivityEntry>? ActivityAdded;
    void ClearActivity();
    event Action<EngineNotification>? Notification;

    ToolStatus Tools { get; }
    event Action? ToolsChanged;
    Task RefreshToolsAsync();

    int ActiveRecordingCount { get; }
    long? FreeDiskBytes { get; }                                    // drive of the recordings folder
    string RecordingsFolderPath { get; }                            // absolute
    AppPaths Paths { get; }

    Task StartAsync();                                              // load data, detect tools, start monitoring
    Task StopAsync(TimeSpan timeout);                               // stop every recording cleanly; used on exit
}
