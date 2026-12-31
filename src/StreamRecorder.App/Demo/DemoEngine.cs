using System.IO;
using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.App.Demo;

/// <summary>
/// Engine with fixed sample data for screenshots and UI work. Recording rows tick once per second.
/// With <c>empty</c> the lists are empty (empty-state screenshots).
/// </summary>
public sealed class DemoEngine : IRecorderEngine
{
    private readonly object _gate = new();
    private readonly List<Channel> _channels = [];
    private readonly Dictionary<Guid, ChannelStatus> _status = [];
    private readonly List<RecordingEntry> _recordings = [];
    private readonly List<ActivityEntry> _activity = [];
    private readonly Dictionary<Guid, double> _bitrates = [];
    private AppSettings _settings = new();
    private ListenStatus _listening = new(null, ListenState.Off, null);
    private Timer? _timer;

    public DemoEngine(bool empty = false)
    {
        Paths = new AppPaths(AppContext.BaseDirectory);
        Tools = new ToolStatus(
            new ToolInfo("FFmpeg", true, Path.Combine(Paths.Tools, "ffmpeg", "ffmpeg.exe"), "9.1"),
            new ToolInfo("Streamlink", true, Path.Combine(Paths.Tools, "streamlink", "bin", "streamlink.exe"), "8.6.3"));
        if (!empty) Seed();
    }

    public AppPaths Paths { get; }
    public ToolStatus Tools { get; private set; }
    public AppSettings Settings { get { lock (_gate) return _settings; } }
    public IReadOnlyList<Channel> Channels { get { lock (_gate) return [.. _channels]; } }
    public IReadOnlyList<RecordingEntry> Recordings { get { lock (_gate) return [.. _recordings]; } }
    public ListenStatus Listening { get { lock (_gate) return _listening; } }
    public IReadOnlyList<ActivityEntry> Activity { get { lock (_gate) return [.. _activity]; } }
    public int ActiveRecordingCount { get { lock (_gate) return _status.Values.Count(s => s.State == ChannelState.Recording); } }
    public long? FreeDiskBytes => 412L * 1024 * 1024 * 1024;
    public string RecordingsFolderPath => Paths.Recordings;

    public event Action<AppSettings>? SettingsChanged;
    public event Action? ChannelsChanged;
    public event Action<ChannelStatus>? StatusChanged;
    public event Action? RecordingsChanged;
    public event Action<ActivityEntry>? ActivityAdded;
    public event Action<ListenStatus>? ListeningChanged;
    public event Action? ToolsChanged;
#pragma warning disable CS0067 // the demo never raises notifications
    public event Action<EngineNotification>? Notification;
#pragma warning restore CS0067

    // ---- sample data ----

    private void Seed()
    {
        var now = DateTime.UtcNow;
        var c0 = Add("Moonwave", "https://stream.vrcdn.live/live/moonwave.live.ts", true, now.AddDays(-30), now);
        var c1 = Add("VelvetPaws", "rtsp://stream.vrcdn.live/live/velvetpaws", true, now.AddDays(-30), now);
        var c2 = Add("Pixel`", "rtsp://stream.vrcdn.live/live/pixel", false, now.AddDays(-20), now);
        var c3 = Add("Kiki ^ᆺ^", "https://stream.vrcdn.live/live/kiki.live.ts", true, now.AddDays(-20), now);
        var c4 = Add("TurboTheRaccoon", "rtspt://stream.vrcdn.live/live/turbotheraccoon", true, now.AddDays(-15), now);
        var c5 = Add("captain bass", "https://stream.vrcdn.live/live/captainbass.live.ts", true, now.AddDays(-15), now.AddDays(-2));
        var c6 = Add("DJ Nebula", "https://stream.vrcdn.live/live/nebula.live.ts", true, now.AddDays(-9), now.AddHours(-30));
        var c7 = Add("Static Fox", "rtsp://stream.vrcdn.live/live/staticfox", true, now.AddMinutes(-2), null);
        var c8 = Add("sunset_sets", "https://www.twitch.tv/sunset_sets", true, now.AddDays(-6), null);
        var c9 = Add("Lofi Girl", "https://www.youtube.com/@LofiGirl", true, now.AddDays(-6), now.AddMinutes(-40));

        var moonwaveRec = Entry(c0, now.AddMinutes(-83).AddSeconds(-45), null, 0, 0, OutputFormat.Mkv, RecordingStatus.Recording, null);
        var velvetRec = Entry(c1, now.AddMinutes(-12).AddSeconds(-8), null, 0, 0, OutputFormat.Mkv, RecordingStatus.Recording, null);
        Rec(c0, ChannelState.Recording, moonwaveRec.StartedUtc, 5800, "1080p60 · H.264 · AAC", moonwaveRec.Id);
        Rec(c1, ChannelState.Recording, velvetRec.StartedUtc, 4200, "720p30 · H.264 · AAC", velvetRec.Id);
        _listening = new ListenStatus(c0.Id, ListenState.Playing, null);   // so the listen bar shows in the screenshots
        _status[c2.Id] = NotChecked(c2.Id);
        Set(c3, ChannelState.Starting, "Connecting…", now.AddSeconds(-5));
        Set(c4, ChannelState.Stopping, null, now.AddMinutes(-95));
        Set(c5, ChannelState.Offline, "HTTP 401");
        Set(c6, ChannelState.Error, "FFmpeg exited with code 1: Connection refused");
        _status[c7.Id] = new ChannelStatus(c7.Id, ChannelState.Unknown, true, null, null, null, null, null);
        Set(c8, ChannelState.Offline, "Offline");
        Set(c9, ChannelState.Live, "Stopped by you", now.AddMinutes(-40));

        _recordings.Add(moonwaveRec);
        _recordings.Add(velvetRec);
        _recordings.Add(Entry(c2, now.AddHours(-5), now.AddHours(-3), 7260, 2_900_000_000, OutputFormat.Mp4, RecordingStatus.Converting, "Converting to MP4"));
        _recordings.Add(Entry(c4, now.AddHours(-8), now.AddHours(-5), 10_800, 4_700_000_000, OutputFormat.Mkv, RecordingStatus.Converting, "Stream ended") with { BusyText = "Cutting silence" });
        _recordings.Add(Entry(c4, now.AddHours(-9), now.AddHours(-7), 7_000, 2_900_000_000, OutputFormat.Mkv, RecordingStatus.Completed, "Stream ended. Silence cut: 42 min removed"));
        _recordings.Add(Entry(c3, now.AddDays(-1).AddHours(-2), now.AddDays(-1), 7_500, 3_100_000_000, OutputFormat.Mkv, RecordingStatus.Completed, "Stopped by you"));
        _recordings.Add(Entry(c6, now.AddDays(-1).AddHours(-6), now.AddDays(-1).AddHours(-5), 2_700, 1_050_000_000, OutputFormat.Mkv, RecordingStatus.Interrupted, "App was closed"));
        _recordings.Add(Entry(c5, now.AddDays(-2).AddHours(-4), now.AddDays(-2), 14_000, 6_300_000_000, OutputFormat.Mkv, RecordingStatus.Completed, "Stream ended", missing: true));
        _recordings.Add(Entry(c9, now.AddDays(-3), now.AddDays(-3).AddHours(2), 7_200, 2_200_000_000, OutputFormat.Ts, RecordingStatus.Completed, "Stream ended"));
        _recordings.Add(Entry(c8, now.AddDays(-4), now.AddDays(-4).AddMinutes(1), 40, 11_000_000, OutputFormat.Mkv, RecordingStatus.Failed, "Connection refused"));
        _recordings.Add(Entry(c0, now.AddDays(-6), now.AddDays(-6).AddHours(3), 11_000, 4_800_000_000, OutputFormat.Mp4, RecordingStatus.Completed, "Stream ended"));
        _recordings.Add(Entry(c1, now.AddDays(-9), now.AddDays(-9).AddHours(1), 3_900, 1_400_000_000, OutputFormat.Mkv, RecordingStatus.Completed, "Not converted: disk was full"));

        Log(now.AddHours(-2), ActivityLevel.Info, null, "Stream Recorder started");
        Log(now.AddHours(-2), ActivityLevel.Info, null, "Watching 9 streams");
        Log(now.AddMinutes(-95), ActivityLevel.Success, "TurboTheRaccoon", "Recording started");
        Log(now.AddMinutes(-84), ActivityLevel.Success, "Moonwave", "Moonwave is live");
        Log(now.AddMinutes(-84), ActivityLevel.Success, "Moonwave", "Recording started");
        Log(now.AddMinutes(-40), ActivityLevel.Info, "Lofi Girl", "Lofi Girl is live");
        Log(now.AddMinutes(-30), ActivityLevel.Warning, "DJ Nebula", "Connection lost, retrying in 10 s");
        Log(now.AddMinutes(-25), ActivityLevel.Error, "DJ Nebula", "Could not start recording: Connection refused");
        Log(now.AddMinutes(-12), ActivityLevel.Success, "VelvetPaws", "Recording started");
        Log(now.AddMinutes(-5), ActivityLevel.Info, "TurboTheRaccoon", "Stopping recording");
        Log(now.AddMinutes(-5), ActivityLevel.Success, "Kiki ^ᆺ^", "Recording ended (2:05:00, 3.1 GB)");
        Log(now.AddMinutes(-3), ActivityLevel.Warning, null, "Free disk space is getting low");
        // long on purpose: the screenshot shows how a message wraps
        Log(now.AddMinutes(-2), ActivityLevel.Error, "DJ Nebula",
            "Recording does not start: [out#0/matroska @ 000001c2a5f3b040] Terminating thread with error: Invalid data found when processing input");
        Log(now.AddMinutes(-1), ActivityLevel.Error, "DJ Nebula", "FFmpeg exited with code 1");

        SeedRepeats();
    }

    private static ChannelStatus NotChecked(Guid id) =>
        new(id, ChannelState.Unknown, false, ChannelStatus.NotCheckedDetail, null, null, null, null);

    private Channel Add(string name, string url, bool auto, DateTime added, DateTime? lastLive, RecorderChoice recorder = RecorderChoice.Auto)
    {
        var ch = new Channel { Name = name, Url = url, AutoRecord = auto, AddedUtc = added, LastLiveUtc = lastLive, Recorder = recorder };
        _channels.Add(ch);
        _status[ch.Id] = new ChannelStatus(ch.Id, ChannelState.Offline, false, null, DateTime.UtcNow, null, DateTime.UtcNow.AddSeconds(8), null);
        return ch;
    }

    private void Set(Channel ch, ChannelState state, string? detail, DateTime? liveSince = null) =>
        _status[ch.Id] = new ChannelStatus(ch.Id, state, false, detail, DateTime.UtcNow.AddSeconds(-7), liveSince,
            state == ChannelState.Offline || state == ChannelState.Live ? DateTime.UtcNow.AddSeconds(8) : null, null);

    private void Rec(Channel ch, ChannelState state, DateTime started, double kbps, string media, Guid recordingId = default)
    {
        _bitrates[ch.Id] = kbps;
        _status[ch.Id] = new ChannelStatus(ch.Id, state, false, null, DateTime.UtcNow, started, null, Progress(ch, started, kbps, media, recordingId));
    }

    private RecordingProgress Progress(Channel ch, DateTime started, double kbps, string? media, Guid recordingId)
    {
        var dur = DateTime.UtcNow - started;
        return new RecordingProgress(recordingId, FilePathFor(ch, started, OutputFormat.Mkv), started, dur, (long)(kbps * 125 * dur.TotalSeconds), kbps, media);
    }

    private string FilePathFor(Channel ch, DateTime started, OutputFormat format) =>
        Path.Combine(Paths.Recordings, ch.Name, $"{ch.Name} - {started.ToLocalTime():yyyy-MM-dd HH-mm-ss}.{format.ToString().ToLowerInvariant()}");

    private RecordingEntry Entry(Channel ch, DateTime started, DateTime? ended, double seconds, long size, OutputFormat format,
        RecordingStatus status, string? note, bool missing = false) => new()
    {
        ChannelId = ch.Id, ChannelName = ch.Name, FilePath = FilePathFor(ch, started, format), StartedUtc = started, EndedUtc = ended,
        DurationSeconds = seconds, SizeBytes = size, Format = format, Status = status, Note = note, FileMissing = missing,
    };

    private void Log(DateTime time, ActivityLevel level, string? channel, string message) =>
        _activity.Add(new ActivityEntry(time, level, channel, message));

    private void Announce(ActivityLevel level, string channel, string message)
    {
        var entry = new ActivityEntry(DateTime.UtcNow, level, channel, message);
        lock (_gate) _activity.Add(entry);
        ActivityAdded?.Invoke(entry);
    }

    // ---- ticking ----

    public Task StartAsync()
    {
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        return Task.CompletedTask;
    }

    public Task StopAsync(TimeSpan timeout)
    {
        _timer?.Dispose();
        _timer = null;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _timer?.Dispose();
        _timer = null;
        return ValueTask.CompletedTask;
    }

    private void Tick()
    {
        List<ChannelStatus> changed = [];
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var ch in _channels)
            {
                var s = _status[ch.Id];
                if (s.State == ChannelState.Recording && s.Recording is { } r)
                {
                    var kbps = _bitrates.GetValueOrDefault(ch.Id, 5000) + (Random.Shared.NextDouble() - 0.5) * 120;
                    var dur = now - r.StartedUtc;
                    s = s with { Recording = r with { Duration = dur, Bytes = r.Bytes + (long)(kbps * 125), BitrateKbps = kbps } };
                }
                else if (s.NextCheckUtc is { } next && next <= now)
                {
                    s = s with { LastCheckedUtc = now, NextCheckUtc = now.AddSeconds(15) };
                }
                else continue;
                _status[ch.Id] = s;
                changed.Add(s);
            }
        }
        foreach (var s in changed) StatusChanged?.Invoke(s);
    }

    private void Raise(Guid id)
    {
        ChannelStatus s;
        lock (_gate) s = _status[id];
        StatusChanged?.Invoke(s);
    }

    // ---- settings ----

    public void UpdateSettings(Func<AppSettings, AppSettings> change)
    {
        AppSettings s;
        lock (_gate) s = _settings = change(_settings);
        SettingsChanged?.Invoke(s);
    }

    // ---- channels ----

    public ChannelStatus GetStatus(Guid channelId)
    {
        lock (_gate)
            return _status.TryGetValue(channelId, out var s) ? s
                : new ChannelStatus(channelId, ChannelState.Unknown, false, null, null, null, null, null);
    }

    public Channel AddChannel(string name, string url, bool autoRecord, RecorderChoice recorder)
    {
        name = name.Trim();
        url = url.Trim();
        if (name.Length == 0) throw new UserInputException("Please enter a name.");
        var info = DescribeLink(url, recorder);
        if (!info.IsValid) throw new UserInputException(info.Error ?? "This link is not valid.");
        Channel ch;
        lock (_gate)
        {
            if (_channels.Any(c => string.Equals(c.Url, url, StringComparison.OrdinalIgnoreCase)))
                throw new UserInputException("This link is already in the list.");
            ch = Add(name, url, autoRecord, DateTime.UtcNow, null, recorder);
            _status[ch.Id] = autoRecord ? new ChannelStatus(ch.Id, ChannelState.Unknown, true, null, null, null, null, null) : NotChecked(ch.Id);
        }
        ChannelsChanged?.Invoke();
        return ch;
    }

    public void UpdateChannel(Channel changed)
    {
        lock (_gate)
        {
            var i = _channels.FindIndex(c => c.Id == changed.Id);
            if (i >= 0) _channels[i] = changed;
        }
        ChannelsChanged?.Invoke();
    }

    public void RemoveChannel(Guid id)
    {
        lock (_gate)
        {
            _channels.RemoveAll(c => c.Id == id);
            _status.Remove(id);
        }
        ChannelsChanged?.Invoke();
    }

    public ImportResult ImportLinks(string text)
    {
        int added = 0, duplicates = 0;
        List<string> rejected = [];
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Regex.Match(line, @"(?<name>.*?)\s*(?<url>(https?|rtsp|rtspt|rtmp|srt)://\S+)");
            if (!m.Success) { if (!line.StartsWith('#')) rejected.Add(line); continue; }
            var name = m.Groups["name"].Value.Trim();
            try { AddChannel(name.Length > 0 ? name : new Uri(m.Groups["url"].Value).Host, m.Groups["url"].Value, true, RecorderChoice.Auto); added++; }
            catch (UserInputException) { duplicates++; }
        }
        return new ImportResult(added, duplicates, rejected);
    }

    public string ExportLinks()
    {
        lock (_gate) return string.Join(Environment.NewLine, _channels.Select(c => $"{c.Name}\t{c.Url}"));
    }

    public LinkInfo DescribeLink(string url, RecorderChoice recorder)
    {
        url = url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return new LinkInfo(false, "Enter a full link, for example https://…", "", SourceKind.Direct, "FFmpeg");
        var host = uri.Host.ToLowerInvariant();
        var page = recorder == RecorderChoice.Streamlink
            || recorder == RecorderChoice.Auto && (host.EndsWith("twitch.tv") || host.EndsWith("youtube.com") || host.EndsWith("youtu.be") || host.EndsWith("kick.com"));
        var label = host.EndsWith("vrcdn.live") ? "VRCDN · " + (uri.Scheme.StartsWith("rtsp") ? "RTSP" : "MPEG-TS")
            : host.EndsWith("twitch.tv") ? "Twitch" : host.EndsWith("youtube.com") ? "YouTube" : $"{host} · {uri.Scheme.ToUpperInvariant()}";
        return new LinkInfo(true, null, label, page ? SourceKind.Page : SourceKind.Direct, page ? "Streamlink" : "FFmpeg");
    }

    public string PreviewFileName(string pattern)
    {
        var now = DateTime.Now;
        var name = pattern.Replace("{name}", "Moonwave").Replace("{date}", now.ToString("yyyy-MM-dd"))
            .Replace("{time}", now.ToString("HH-mm-ss")).Replace("{title}", "");
        return name + ".mkv";
    }

    // ---- recording commands ----

    public void StartRecording(Guid id)
    {
        string name;
        lock (_gate)
        {
            var ch = _channels.FirstOrDefault(c => c.Id == id);
            if (ch is null || _status[id].State == ChannelState.Recording) return;
            Rec(ch, ChannelState.Recording, DateTime.UtcNow, 5000, "1080p60 · H.264 · AAC");
            name = ch.Name;
        }
        Raise(id);
        Announce(ActivityLevel.Success, name, "Recording started");
    }

    public void StartListening(Guid channelId)
    {
        ListenStatus status;
        lock (_gate) status = _listening = new ListenStatus(channelId, ListenState.Playing, null);
        ListeningChanged?.Invoke(status);
    }

    public void StopListening()
    {
        ListenStatus status;
        lock (_gate) status = _listening = new ListenStatus(null, ListenState.Off, null);
        ListeningChanged?.Invoke(status);
    }

    public void StopRecording(Guid id)
    {
        string name;
        lock (_gate)
        {
            if (!_status.TryGetValue(id, out var s) || s.State != ChannelState.Recording) return;
            _status[id] = s with { State = ChannelState.Live, Recording = null };
            name = _channels.First(c => c.Id == id).Name;
        }
        Raise(id);
        Announce(ActivityLevel.Info, name, "Recording stopped by you");
    }

    public void CheckNow(Guid id)
    {
        lock (_gate)
            if (_status.TryGetValue(id, out var s) && s.State != ChannelState.Recording)
                _status[id] = s with { LastCheckedUtc = DateTime.UtcNow, NextCheckUtc = DateTime.UtcNow.AddSeconds(15) };
        Raise(id);
    }

    public void CheckAllNow()
    {
        foreach (var ch in Channels) CheckNow(ch.Id);
    }

    // ---- recordings, activity, tools ----

    public void RemoveRecording(Guid id, bool deleteFile)
    {
        lock (_gate) _recordings.RemoveAll(r => r.Id == id);
        RecordingsChanged?.Invoke();
    }

    public void RemoveRecordings(IReadOnlyCollection<Guid> ids, bool deleteFiles)
    {
        lock (_gate) _recordings.RemoveAll(r => ids.Contains(r.Id));
        RecordingsChanged?.Invoke();
    }

    public Task RepairRecordingAsync(Guid id)
    {
        lock (_gate)
        {
            var i = _recordings.FindIndex(r => r.Id == id);
            if (i >= 0) _recordings[i] = _recordings[i] with { Status = RecordingStatus.Completed, Note = "Repaired" };
        }
        RecordingsChanged?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>Demo: the recording is cut at once; nothing is read or written.</summary>
    public Task CutSilenceAsync(Guid id)
    {
        lock (_gate)
        {
            var i = _recordings.FindIndex(r => r.Id == id);
            if (i >= 0 && _recordings[i].Status == RecordingStatus.Completed)
                _recordings[i] = _recordings[i] with { Note = "Silence cut: 12 min removed" };
        }
        RecordingsChanged?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>Demo: nothing is ever short, nothing is removed.</summary>
    public Task<IReadOnlyList<ShortRecording>> FindShortRecordingsAsync() => Task.FromResult<IReadOnlyList<ShortRecording>>([]);

    public Task<CleanupResult> RemoveShortRecordingsAsync(IReadOnlyCollection<Guid> ids) => Task.FromResult(new CleanupResult(0, ids.Count));

    public void RefreshRecordingFiles() => RecordingsChanged?.Invoke();

    /// <summary>Demo: there is no folder to look at.</summary>
    public Task<int> FindRecordingsAsync() => Task.FromResult(0);

    public void ClearActivity()
    {
        lock (_gate) _activity.Clear();
    }

    // ---- repeats (sample results, all in memory) ----

    private readonly Dictionary<Guid, RepeatInfo> _repeats = [];
    private bool _repeatRunning;

    public event Action? RepeatsChanged;
    public IReadOnlyList<RepeatInfo> Repeats { get { lock (_gate) return [.. _repeats.Values]; } }
    public RepeatScanStatus RepeatScan
    {
        get
        {
            lock (_gate)
                return new RepeatScanStatus(_repeatRunning, _repeats.Values.Count(r => r.State == RepeatState.Checked), _repeats.Count, null, null, null);
        }
    }

    public void CheckRepeatsNow() => SetRepeatRunning(true);

    public void StopRepeatCheck() => SetRepeatRunning(false);

    private void SetRepeatRunning(bool running)
    {
        lock (_gate) _repeatRunning = running;
        RepeatsChanged?.Invoke();
    }

    public void SetRepeatKeep(Guid recordingId, bool keep)
    {
        lock (_gate)
            _repeats[recordingId] = _repeats.GetValueOrDefault(recordingId, new RepeatInfo { RecordingId = recordingId }) with { Keep = keep };
        RepeatsChanged?.Invoke();
    }

    public Task<IReadOnlyList<Guid>> FindRepeatsToRemoveAsync()
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<Guid>>([.. _recordings.Select(r => r.Id)
                .Where(id => _repeats.TryGetValue(id, out var info) && RepeatRules.MayRemove(info, _settings.RepeatRemovePercent))]);
    }

    public Task<int> CountRepeatsToCheckAgainAsync() => Task.FromResult(0);

    /// <summary>Demo: the entries leave the sample list; there are no files.</summary>
    public Task<CleanupResult> RemoveRepeatsAsync(IReadOnlyCollection<Guid> ids)
    {
        int removed;
        lock (_gate) removed = _recordings.RemoveAll(r => ids.Contains(r.Id));
        RecordingsChanged?.Invoke();
        RepeatsChanged?.Invoke();
        return Task.FromResult(new CleanupResult(removed, ids.Count - removed));
    }

    /// <summary>One result for every finished sample recording: each grade, a kept one, one being checked and one that could only be read in part.</summary>
    private void SeedRepeats()
    {
        var finished = _recordings.Where(r => r.Status is not (RecordingStatus.Recording or RecordingStatus.Converting)).ToList();
        Guid Of(string channel) => finished.First(r => r.ChannelName == channel).Id;

        Sample(Of("Kiki ^ᆺ^"), 98, 7_350, within: 240, loop: 420,
            [new(0.0, 0.88, RepeatSpanKind.Earlier), new(0.88, 0.94, RepeatSpanKind.Loop), new(0.94, 0.97, RepeatSpanKind.Within), new(0.97, 1.0, RepeatSpanKind.Earlier)],
            Origin(Of("Kiki ^ᆺ^"), 1, 12_300, true), Origin(Of("Kiki ^ᆺ^"), 3, 3_600, true), Origin(Of("Kiki ^ᆺ^"), 8, 1_500, false));
        Sample(Of("TurboTheRaccoon"), 64, 4_480, within: 900, loop: 0,
            [new(0.05, 0.3, RepeatSpanKind.Earlier), new(0.42, 0.81, RepeatSpanKind.Earlier), new(0.85, 0.98, RepeatSpanKind.Within)],
            Origin(Of("TurboTheRaccoon"), 7, 4_480, false));
        Sample(Of("Moonwave"), 22, 2_420, within: 0, loop: 600,
            [new(0.0, 0.055, RepeatSpanKind.Loop), new(0.6, 0.82, RepeatSpanKind.Earlier)],
            Origin(Of("Moonwave"), 2, 2_420, true));
        Sample(Of("Lofi Girl"), 91, 6_550, within: 0, loop: 0,
            [new(0.02, 0.93, RepeatSpanKind.Earlier)],
            Origin(Of("Lofi Girl"), 1, 6_550, true), Origin(Of("Lofi Girl"), 5, 2_000, true));
        Sample(Of("captain bass"), 0, 0, within: 0, loop: 0, []);
        Sample(Of("VelvetPaws"), 0, 0, within: 900, loop: 0, [new(0.7, 0.93, RepeatSpanKind.Within)]);
        _repeats[Of("Lofi Girl")] = _repeats[Of("Lofi Girl")] with { Keep = true };
        _repeats[Of("DJ Nebula")] = new RepeatInfo { RecordingId = Of("DJ Nebula"), State = RepeatState.Checking };
        _repeats[Of("sunset_sets")] = new RepeatInfo { RecordingId = Of("sunset_sets"), State = RepeatState.Failed, Problem = "Only the first 0:00:12 of 0:00:40 could be read." };
    }

    private void Sample(Guid id, double percent, double seconds, double within, double loop, RepeatSpan[] spans, params RepeatOrigin[] origins) =>
        _repeats[id] = new RepeatInfo
        {
            RecordingId = id, State = RepeatState.Checked, Percent = percent, RepeatedSeconds = seconds, WithinSeconds = within, LoopSeconds = loop,
            Spans = spans, Origins = origins, CheckedUtc = DateTime.UtcNow,
        };

    /// <summary>An earlier recording of the same DJ, some days before the sample one. It does not have to be in the sample list.</summary>
    private RepeatOrigin Origin(Guid of, int daysBefore, double seconds, bool same)
    {
        var entry = _recordings.First(r => r.Id == of);
        var started = entry.StartedUtc.AddDays(-daysBefore);
        return new RepeatOrigin(Guid.NewGuid(), started, $"{entry.ChannelName} - {started.ToLocalTime():yyyy-MM-dd HH-mm-ss}.mkv", seconds, same);
    }

    public Task RefreshToolsAsync()
    {
        ToolsChanged?.Invoke();
        return Task.CompletedTask;
    }
}
