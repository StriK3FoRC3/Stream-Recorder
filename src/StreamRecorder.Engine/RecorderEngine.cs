using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>
/// The recording engine behind <see cref="IRecorderEngine"/>: settings, stream list, history, one
/// <see cref="ChannelWorker"/> per stream, post-processing, disk guard and keep-awake.
/// Events fire on any thread and never while an internal lock is held.
/// </summary>
public sealed partial class RecorderEngine : IRecorderEngine, IChannelHost
{
    public const int ActivityLimit = 1000;
    private const long MinKeepBytes = 64 * 1024;
    private static readonly TimeSpan MinKeepDuration = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();           // channels, history, workers, activity
    private readonly object _nameGate = new();       // one recording picks its file name at a time; disk work happens here, not under _gate
    private readonly object _settingsGate = new();   // one settings change at a time
    private readonly AppPaths _paths;
    private readonly EngineOptions _options;
    private readonly TimeProvider _time;
    private readonly FileLog _log;
    private readonly JsonStore<AppSettings> _settingsStore;
    private readonly JsonStore<ChannelsFile> _channelsStore;
    private readonly JsonStore<HistoryFile> _historyStore;
    private readonly ChildProcessJob _job = new();
    private readonly ToolLocator _locator;
    private readonly HttpClient _http = HttpProber.CreateClient();
    private readonly ProberSelector _selector;
    private static readonly TimeSpan RefusedHintEvery = TimeSpan.FromHours(1);
    private readonly HashSet<Guid> _viaVrcdn = [];                   // under _gate: links that redirect to VRCDN
    private DateTimeOffset _slotBase;                                  // the fixed check times of VRCDN channels count from here
    private (DateTimeOffset At, int Seconds, int Count)? _refusedHint;   // under _gate: when "VRCDN refuses" was said last
    private readonly StreamlinkUrlCheck _urlCheck;
    private readonly IRecorderBackend _backend;
    private readonly PostProcessQueue _post;
    private readonly KeepAwake _keepAwake = new();
    private readonly DiskGuard _disk;
    private readonly List<ActivityEntry> _activity = [];
    private readonly List<Channel> _channels;
    private readonly List<RecordingEntry> _history;
    private readonly Dictionary<Guid, ChannelWorker> _workers = [];
    private readonly Dictionary<Guid, RepairState> _repairs = [];
    private readonly Dictionary<Guid, CutState> _cuts = [];
    private readonly IRecycleBin _recycle;
    private readonly List<Task> _background = [];
    private volatile AppSettings _settings;
    private volatile ToolStatus _tools;
    private ITimer? _diskTimer;
    private bool _started;
    private bool _stopped;
    private readonly TaskCompletionSource _stopDone = new(TaskCreationOptions.RunContinuationsAsynchronously);   // the first StopAsync is through
    private bool _disposed;

    /// <summary>Loads settings, stream list and history from the app folder and recovers interrupted recordings (spec 6.4).</summary>
    public static RecorderEngine Create(AppPaths paths) => new(paths, new EngineOptions());

    internal RecorderEngine(AppPaths paths, EngineOptions options)
    {
        _paths = paths;
        _options = options;
        _time = options.Time;
        _slotBase = _time.GetUtcNow();
        paths.EnsureCreated();
        _log = new FileLog(paths, _time);

        _settingsStore = new JsonStore<AppSettings>(Path.Combine(paths.Data, "settings.json"), () => new AppSettings(), _log.Warn);
        _channelsStore = new JsonStore<ChannelsFile>(Path.Combine(paths.Data, "channels.json"), () => new ChannelsFile(), _log.Warn);
        _historyStore = new JsonStore<HistoryFile>(Path.Combine(paths.Data, "history.json"), () => new HistoryFile(), _log.Warn);
        _repeatStore = new JsonStore<RepeatsFile>(Path.Combine(paths.Data, "repeats.json"), () => new RepeatsFile(), _log.Warn);

        _settings = Sanitize(_settingsStore.Load().MigrateAccentDefaults(), "Recordings");   // an old default accent becomes the new default
        _channels = [.. (_channelsStore.Load().Channels ?? []).Where(c => c != null).DistinctBy(c => c.Id)];
        _history = LoadHistory();

        _locator = options.Locator ?? new ToolLocator(paths);
        var ffmpeg = _locator.FindFfmpeg();
        var streamlink = _locator.FindStreamlink();
        _tools = new ToolStatus(new ToolInfo("FFmpeg", ffmpeg != null, ffmpeg, null),
            new ToolInfo("Streamlink", streamlink != null, streamlink, null));

        _urlCheck = new StreamlinkUrlCheck(paths, () => _tools.Streamlink.Path, _job, _time);
        _selector = new ProberSelector(new HttpProber(_http), new RtspProber(), new FfmpegProber(() => _tools.Ffmpeg.Path, _job),
            new StreamlinkProber(paths, () => _tools.Streamlink.Path, _job), _urlCheck);
        _backend = options.Backend ?? new RecorderBackend(paths, () => _tools.Ffmpeg.Path, () => _tools.Streamlink.Path,
            _job, options.RecorderTimeouts);
        _recycle = options.RecycleBin ?? new SafeRecycleBin();
        _repeatPrints = options.RepeatPrints
            ?? new CachedRepeatPrints(Path.Combine(paths.Data, "repeat-cache"), () => _tools.Ffmpeg.Path, OnRepeatProcessStarted);
        _post = new PostProcessQueue(() => _tools.Ffmpeg.Path, _job, _log, FreeBytesForCopy, options.PostProcessRunner, options.SilenceCutter);
        _post.Finished += OnPostProcessFinished;
        _disk = new DiskGuard(() => FreeDiskBytes, () => Settings.MinFreeDiskGb);

        PostProcessQueue.DeleteLeftovers([.. _history.Where(e => e.Status == RecordingStatus.Converting)
            .Select(e => (e.FilePath, e.Format))], [.. _history.Select(e => e.FilePath)]);
        RemoveLeftoverCutFolders();
        RecoverInterrupted();
        RefreshRecordingFiles();
        // repeat results of recordings that are not listed are dropped: with a list that could not be read that would be all of them
        if (_historyStore.Held) _repeatStore.StopWriting();
        LoadRepeats();   // after the list is what it will be
        WarnHeld(_settingsStore, "settings.json");
        WarnHeld(_channelsStore, "channels.json");
        WarnHeld(_historyStore, "history.json");
        WarnHeld(_repeatStore, "repeats.json", " Keep marks are not known until then, so repeats are not removed.");
    }

    private void WarnHeld<T>(JsonStore<T> store, string file, string also = "") where T : class
    {
        if (!store.Held) return;
        var why = store.AccessDenied ? "Access is denied." : "Another program is using it.";
        AddActivity(ActivityLevel.Warning, null, $"Could not read {file}. {why} Changes are not saved until you restart the app.{also}");
    }

    // ---- lifecycle ----

    public async Task StartAsync()
    {
        lock (_gate)
        {
            if (_started || _stopped) return;
            _started = true;
        }
        await RefreshToolsAsync().ConfigureAwait(false);
        TrySave(() => _settingsStore.Save(Settings));

        Channel[] channels;
        lock (_gate)
        {
            if (_stopped) return;   // StopAsync ran while the tools were checked
            channels = [.. _channels];
            _slotBase = _time.GetUtcNow();
            // a channel added during the tool check already has its worker
            foreach (var channel in channels.Where(c => !_workers.ContainsKey(c.Id)))
            {
                var (index, count) = PacedPlace(channel.Id);
                if (index < 0) StartWorker(channel, _options.FirstCheckSpread * Random.Shared.NextDouble());
                else StartWorker(channel, VrcdnSlots.Offset(DirectInterval, index, count), onSlot: true);
            }
        }
        foreach (var channel in channels) _urlCheck.Warm(channel.Url, channel.Recorder);
        Track(Task.Run(RepairUnfinishedRecordings));   // recordings that ffmpeg could not finish (a kill, a crash) get their seek index back

        if (!_tools.Ffmpeg.Found)
            AddActivity(ActivityLevel.Warning, null, "FFmpeg was not found. Recording does not work without it.");
        AddActivity(ActivityLevel.Info, null, $"Watching {channels.Count(c => c.AutoRecord)} streams");
        _diskTimer = _time.CreateTimer(_ => CheckDisk(), null, TimeSpan.Zero, _options.DiskCheckInterval);
    }

    /// <summary>
    /// Stops every recording cleanly (all at once), cancels conversions and saves everything. A second call waits for the
    /// first one: when Windows ends the session during an exit, the process must not end in the middle of the stop.
    /// </summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        ChannelWorker[] workers = [];
        Task[] background = [];
        bool again;
        lock (_gate)
        {
            again = _stopped;
            if (!again)
            {
                _stopped = true;
                workers = [.. _workers.Values];
                background = [.. _background];
            }
        }
        if (again)
        {
            await _stopDone.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            _diskTimer?.Dispose();
            _findStop.Cancel();   // a "Find recordings" that runs ends at once
            _repeatStop.Cancel();   // and so does a repeat check; its worker is waited for with the other background tasks
            var listeners = CloseListening();   // the sound stops first, then the recordings
            await Task.WhenAll(workers.Select(w => w.StopAsync(timeout))).ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(listeners), Task.Delay(timeout, _time)).ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(background), Task.Delay(timeout, _time)).ConfigureAwait(false);
            _compareThreads.Close();   // the threads of the repeat check end
            await _post.DisposeAsync().ConfigureAwait(false);   // reports every cancelled conversion
            SaveRepeats();
            TrySave(() =>
            {
                lock (_gate) SaveHistory();
                _channelsStore.Flush();
                _settingsStore.Flush();
                _repeatStore.Flush();
            });
        }
        finally
        {
            _stopDone.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        _keepAwake.Dispose();
        _findStop.Dispose();
        _repeatStop.Dispose();
        _job.Dispose();   // anything still running dies with it
        _http.Dispose();
        _settingsStore.Dispose();
        _channelsStore.Dispose();
        _historyStore.Dispose();
        lock (_repeatSaveGate) _repeatStoreClosed = true;
        _repeatStore.Dispose();
    }

    // ---- settings ----

    public AppSettings Settings => _settings;
    public AppPaths Paths => _paths;
    public string RecordingsFolderPath => _paths.ToAbsolute(Settings.RecordingsFolder);

    public event Action<AppSettings>? SettingsChanged;

    public void UpdateSettings(Func<AppSettings, AppSettings> change)
    {
        AppSettings before, after;
        string? folderProblem = null;
        lock (_settingsGate)
        {
            before = _settings;
            after = Sanitize(change(before), before.RecordingsFolder);
            if (after.RecordingsFolder != before.RecordingsFolder)
            {
                try
                {
                    Directory.CreateDirectory(_paths.ToAbsolute(after.RecordingsFolder));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    folderProblem = ex.Message;
                    after = after with { RecordingsFolder = before.RecordingsFolder };
                }
            }
            _settings = after;
            if (after != before)
                TrySave(() => _settingsStore.SaveDebounced(after));   // the UI thread must not wait for the disk
        }

        if (folderProblem != null)
            AddActivity(ActivityLevel.Warning, null, $"This recordings folder cannot be used: {folderProblem}");
        if (after == before) return;
        Fire(SettingsChanged, after);
        if (after.RepeatCountSameTracks != before.RepeatCountSameTracks) NotifyRepeats();   // the other numbers are stored already

        _keepAwake.Set(after.KeepAwakeWhileRecording && ActiveRecordingCount > 0);
        if (after.DirectCheckSeconds != before.DirectCheckSeconds) RetimeChecks();
        if (after.MinFreeDiskGb != before.MinFreeDiskGb || after.RecordingsFolder != before.RecordingsFolder)
            CheckDisk();
        if (after.AutoRecordEnabled && !before.AutoRecordEnabled)
            foreach (var worker in Workers()) worker.Resume();   // a stream that is live now starts at once
    }

    /// <summary>Clamps every value to its range (spec 3). A folder that cannot be a path falls back to <paramref name="fallbackFolder"/>.</summary>
    private AppSettings Sanitize(AppSettings s, string fallbackFolder)
    {
        string folder;
        try
        {
            folder = _paths.ToStored(string.IsNullOrWhiteSpace(s.RecordingsFolder) ? "Recordings" : s.RecordingsFolder.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            folder = fallbackFolder;
        }

        var pattern = (s.FileNamePattern ?? "").Trim();
        if (pattern.Length == 0) pattern = FileNameBuilder.DefaultPattern;
        var defaults = new AppSettings();
        var accent = AppSettings.NormalizeHex(s.AccentColor) ?? defaults.AccentColor;
        return s with
        {
            SchemaVersion = 1,
            RecordingsFolder = folder,
            Format = Enum.IsDefined(s.Format) ? s.Format : defaults.Format,
            FileNamePattern = pattern[..Math.Min(pattern.Length, 150)],
            DirectCheckSeconds = Math.Clamp(s.DirectCheckSeconds, 5, 600),
            PageCheckSeconds = Math.Clamp(s.PageCheckSeconds, 30, 900),
            LiveCheck = Enum.IsDefined(s.LiveCheck) ? s.LiveCheck : defaults.LiveCheck,
            MinFreeDiskGb = Math.Clamp(s.MinFreeDiskGb, 0, 500),
            SilenceMinSeconds = Math.Clamp(s.SilenceMinSeconds, AppSettings.SilenceMinSecondsLow, AppSettings.SilenceMinSecondsHigh),
            SilenceThresholdDb = Math.Clamp(s.SilenceThresholdDb, AppSettings.SilenceThresholdDbLow, AppSettings.SilenceThresholdDbHigh),
            ShortRecordingMinutes = ShortRecordingPolicy.ClampMinutes(s.ShortRecordingMinutes),
            ListenVolume = Math.Clamp(s.ListenVolume, 0, 100),
            RepeatRemovePercent = Math.Clamp(s.RepeatRemovePercent, AppSettings.RepeatPercentLow, AppSettings.RepeatPercentHigh),
            AccentColor = accent,
            Accent2Color = AppSettings.NormalizeHex(s.Accent2Color) ?? AccentMath.AutoColor2Hex(accent),   // a missing or invalid Color 2 becomes Color 1 turned by 20 degrees
            WindowWidth = double.IsFinite(s.WindowWidth) && s.WindowWidth >= 300 ? s.WindowWidth : defaults.WindowWidth,
            WindowHeight = double.IsFinite(s.WindowHeight) && s.WindowHeight >= 300 ? s.WindowHeight : defaults.WindowHeight,
            WindowLeft = s.WindowLeft is { } left && double.IsFinite(left) ? left : null,
            WindowTop = s.WindowTop is { } top && double.IsFinite(top) ? top : null,
        };
    }

    // ---- tools, disk, activity ----

    public ToolStatus Tools => _tools;

    public event Action? ToolsChanged;

    public async Task RefreshToolsAsync()
    {
        _tools = await _locator.DetectAsync(job: _job).ConfigureAwait(false);
        foreach (var tool in new[] { _tools.Ffmpeg, _tools.Streamlink })
            _log.Info(tool.Found
                ? $"{tool.Name}: found at {tool.Path}, version {tool.Version ?? "unknown"}"
                : $"{tool.Name}: not found");
        Fire(ToolsChanged);
    }

    public long? FreeDiskBytes => FreeBytesIn(RecordingsFolderPath);

    /// <summary>Free space of the drive that holds the given file (a repair writes its copy next to it).</summary>
    private long? FreeBytesNextTo(string file) => FreeBytesIn(Path.GetDirectoryName(file) ?? "");

    /// <summary>
    /// Free space a repair, a cut or a conversion may count on: what is free next to the file, minus the "keep free" limit of the disk guard
    /// when the file is on the recordings drive. A copy must not push the drive under that limit: the guard would stop the live recordings.
    /// </summary>
    private long? FreeBytesForCopy(string file)
    {
        var free = FreeBytesNextTo(file);
        if (free is not { } value) return null;
        var limitGb = Settings.MinFreeDiskGb;
        if (limitGb <= 0) return value;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(file));
            var recordingsRoot = Path.GetPathRoot(Path.GetFullPath(RecordingsFolderPath));
            return string.Equals(root, recordingsRoot, StringComparison.OrdinalIgnoreCase) ? value - limitGb * 1024L * 1024 * 1024 : value;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return value;
        }
    }

    private long? FreeBytesIn(string folder) => _options.FreeDiskBytes is { } custom ? custom(folder) : DriveFree(folder);

    private static long? DriveFree(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(folder);
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;   // e.g. a network path
        }
    }

    /// <summary>Every 15 s and after a settings change (spec 6.1).</summary>
    private void CheckDisk()
    {
        switch (_disk.Check())
        {
            case DiskChange.BecameLow:
                AddActivity(ActivityLevel.Error, null, $"Disk almost full ({Display.Size(FreeDiskBytes ?? 0)} free). Recordings were stopped.");
                Fire(Notification, new EngineNotification(NotificationKind.Problem, "Disk almost full",
                    "Recordings were stopped. Free some space to continue."));
                foreach (var worker in Workers()) worker.DiskLow();
                break;
            case DiskChange.Recovered:
                AddActivity(ActivityLevel.Info, null, "There is enough disk space again.");
                foreach (var worker in Workers()) worker.Resume();
                break;
        }
    }

    public IReadOnlyList<ActivityEntry> Activity
    {
        get
        {
            lock (_gate) return [.. _activity];
        }
    }

    public event Action<ActivityEntry>? ActivityAdded;
    public event Action<EngineNotification>? Notification;

    public void ClearActivity()
    {
        lock (_gate) _activity.Clear();
    }

    private void AddActivity(ActivityLevel level, string? channelName, string message)
    {
        message = StreamUrl.Mask(message);
        var entry = new ActivityEntry(_time.GetUtcNow().UtcDateTime, level, channelName, message);
        lock (_gate)
        {
            _activity.Add(entry);
            if (_activity.Count > ActivityLimit) _activity.RemoveAt(0);
        }
        var line = channelName == null ? message : $"{channelName}: {message}";
        switch (level)
        {
            case ActivityLevel.Error: _log.Error(line); break;
            case ActivityLevel.Warning: _log.Warn(line); break;
            default: _log.Info(line); break;
        }
        Fire(ActivityAdded, entry);
    }

    public int ActiveRecordingCount
    {
        get
        {
            lock (_gate) return _workers.Values.Count(w => w.IsRecording);
        }
    }

    // ---- helpers ----

    private ChannelWorker[] Workers()
    {
        lock (_gate) return [.. _workers.Values];
    }

    /// <summary>Keeps a task so StopAsync can wait for it. Finished ones are dropped.</summary>
    private void Track(Task task)
    {
        lock (_gate)
        {
            _background.RemoveAll(t => t.IsCompleted);
            _background.Add(task);
        }
    }

    private void TrySave(Action save)
    {
        try { save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or System.Text.Json.JsonException)
        {
            _log.Error($"Could not save data: {ex.Message}");
        }
    }

    // A failing subscriber must not break the engine or the other subscribers.
    private void Fire(Action? handler)
    {
        if (handler == null) return;
        foreach (var each in handler.GetInvocationList().Cast<Action>())
        {
            try { each(); }
            catch (Exception ex) { _log.Error($"An event handler failed: {ex.Message}"); }
        }
    }

    private void Fire<T>(Action<T>? handler, T argument)
    {
        if (handler == null) return;
        foreach (var each in handler.GetInvocationList().Cast<Action<T>>())
        {
            try { each(argument); }
            catch (Exception ex) { _log.Error($"An event handler failed: {ex.Message}"); }
        }
    }
}
