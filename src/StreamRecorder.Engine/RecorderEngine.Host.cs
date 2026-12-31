using StreamRecorder.Core;

namespace StreamRecorder.Engine;

// What the channel workers ask of the engine (IChannelHost). Explicit, so the public surface stays IRecorderEngine.
public sealed partial class RecorderEngine
{
    IRecorderBackend IChannelHost.Backend => _backend;

    async Task<ProbeResult> IChannelHost.ProbeAsync(Channel channel, CancellationToken ct)
    {
        _urlCheck.Warm(channel.Url, channel.Recorder);   // streamlink did not answer yet: ask again (not for known links)
        var result = await (_options.Probe != null ? _options.Probe(channel, Settings, ct) : _selector.ProbeAsync(channel, Settings, ct))
            .ConfigureAwait(false);
        if (result.AtVrcdn is { } atVrcdn) NoteRedirect(channel, atVrcdn);
        return result;
    }

    /// <summary>A link on another host that redirects to VRCDN counts as a VRCDN channel. Kept in memory only.</summary>
    private void NoteRedirect(Channel channel, bool atVrcdn)
    {
        if (VrcdnSlots.IsPaced(channel.Url)) return;   // a VRCDN link counts anyway
        lock (_gate)
        {
            // not the answer for a removed channel, an edited link or a second link
            if (!_channels.Any(c => c.Id == channel.Id && c.Url == channel.Url)) return;
            if (!(atVrcdn ? _viaVrcdn.Add(channel.Id) : _viaVrcdn.Remove(channel.Id))) return;   // nothing new
        }
        RetimeChecks();
    }

    TimeSpan? IChannelHost.SlotWait(Channel channel)
    {
        lock (_gate)
        {
            var (index, count) = PacedPlace(channel.Id);
            return index < 0 ? null : VrcdnSlots.Wait(_time.GetUtcNow() - _slotBase, DirectInterval, index, count);
        }
    }

    void IChannelHost.CheckRefused(Channel channel)
    {
        if (!IsPaced(channel)) return;
        int seconds, count;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            (seconds, count) = (Settings.DirectCheckSeconds, PacedPlace(channel.Id).Count);
            // once per hour, and again after the user changed what it talks about
            if (_refusedHint is { } last && now - last.At < RefusedHintEvery && last.Seconds == seconds && last.Count == count) return;
            _refusedHint = (now, seconds, count);
        }
        AddActivity(ActivityLevel.Warning, null, $"VRCDN refuses the checks: too many requests. {VrcdnSlots.Advice(seconds, count)}");
    }

    private TimeSpan DirectInterval => TimeSpan.FromSeconds(Settings.DirectCheckSeconds);

    private bool IsPaced(Channel channel)
    {
        bool redirects;
        lock (_gate) redirects = _viaVrcdn.Contains(channel.Id);
        return (redirects || VrcdnSlots.IsPaced(channel.Url)) && ((IChannelHost)this).Classify(channel) == SourceKind.Direct;
    }

    /// <summary>VRCDN counts only channels that are checked by themselves: the ones with auto-record on.</summary>
    private bool TakesPlace(Channel channel) => channel.AutoRecord && IsPaced(channel);

    /// <summary>The place of a channel among the paced ones with auto-record on, in list order (-1: none). Caller holds the lock.</summary>
    private (int Index, int Count) PacedPlace(Guid id)
    {
        int index = -1, count = 0;
        foreach (var channel in _channels)
        {
            if (!TakesPlace(channel)) continue;
            if (channel.Id == id) index = count;
            count++;
        }
        return (index, count);
    }

    /// <summary>The check interval or the list changed: waiting VRCDN channels move to their new times.</summary>
    private void RetimeChecks()
    {
        lock (_gate)
        {
            // also forgotten here: a change that is taken back before the next refusal counts too
            if (_refusedHint is { } last && (last.Seconds != Settings.DirectCheckSeconds || last.Count != _channels.Count(TakesPlace)))
                _refusedHint = null;
        }
        foreach (var worker in Workers()) worker.Retime();
    }

    SourceKind IChannelHost.Classify(Channel channel)
    {
        try { return StreamUrl.Classify(channel.Url, channel.Recorder, _urlCheck); }
        catch (UserInputException) { return SourceKind.Direct; }   // not a valid link: the probe says why
    }

    string? IChannelHost.Alternate(Channel channel) =>
        ((IChannelHost)this).Classify(channel) == SourceKind.Direct ? _options.Alternate(channel.Url) : null;

    string? IChannelHost.PreFlight(SourceKind kind)
    {
        if (_tools.Ffmpeg.Path == null) return "FFmpeg not found";
        if (kind == SourceKind.Page && _tools.Streamlink.Path == null) return "Streamlink not found";
        if (_disk.IsLow) return "Disk almost full";
        try
        {
            var folder = Directory.CreateDirectory(RecordingsFolderPath).FullName;
            var probe = Path.Combine(folder, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "The recordings folder cannot be written to";
        }
        return null;
    }

    RecordingTicket IChannelHost.BeginRecording(Channel channel, SourceKind kind, string? title)
    {
        var settings = Settings;
        var startedUtc = _time.GetUtcNow().UtcDateTime;
        var extension = RecordingFormats.Extension(kind, settings.Format);
        var finalExtension = RecordingFormats.Extension(settings.Format);
        RecordingTicket ticket;
        try
        {
            // The slow disk checks (a NAS or USB disk can hang) run under _nameGate only, so the engine lock stays free.
            lock (_nameGate)
            {
                // also reserve the name the converted file will get, and names of recordings that have no file yet
                bool Taken(string path)
                {
                    if (File.Exists(path) || File.Exists(Path.ChangeExtension(path, finalExtension))) return true;
                    // nor the temp name a repair, conversion or silence cut of an entry writes to ("<stem>.part<ext>")
                    lock (_gate) return _history.Any(e => string.Equals(e.FilePath, path, StringComparison.OrdinalIgnoreCase)
                        || PostProcessQueue.IsTempNameOf(e.FilePath, path));
                }
                var path = FileNameBuilder.Build(RecordingsFolderPath, settings.FolderPerChannel, settings.FileNamePattern,
                    channel.Name, title, _time.GetLocalNow().DateTime, extension, Taken);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var log = _log.OpenRecording(channel.Name);

                var entry = new RecordingEntry
                {
                    ChannelId = channel.Id, ChannelName = channel.Name, FilePath = path, StartedUtc = startedUtc,
                    Format = settings.Format, Status = RecordingStatus.Recording,
                };
                lock (_gate)
                {
                    _history.Insert(0, entry);
                    SaveHistory();
                }
                ticket = new RecordingTicket(entry.Id, path, settings.Format, kind, startedUtc, log);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserInputException($"Cannot create the recording file: {ex.Message}");
        }
        Fire(RecordingsChanged);
        return ticket;
    }

    void IChannelHost.ProgressUpdated(RecordingTicket ticket, RecordingProgress progress) =>
        Modify(ticket.Id, e => e with { DurationSeconds = progress.Duration.TotalSeconds, SizeBytes = progress.Bytes }, save: false);

    /// <summary>The one rule for a file worth keeping. The file's size is read from the disk.</summary>
    private static bool IsWorthKeeping(RecordingTicket ticket, SessionResult result, out long size)
    {
        size = File.Exists(ticket.FilePath) ? new FileInfo(ticket.FilePath).Length : 0;
        return size >= MinKeepBytes && result.Duration >= MinKeepDuration;
    }

    bool IChannelHost.WorthKeeping(RecordingTicket ticket, SessionResult result) => IsWorthKeeping(ticket, result, out _);

    void IChannelHost.DiscardTry(Channel channel, RecordingTicket ticket)
    {
        ListenRecordingEnded(channel, ticket, StopReason.None);   // the file must be free before it is deleted
        TryDelete(ticket.FilePath);
    }

    bool IChannelHost.EndRecording(Channel channel, RecordingTicket ticket, SessionResult result, StopReason stop)
    {
        ListenRecordingEnded(channel, ticket, stop);   // the file must be free before anything is done with it
        var duration = result.Duration;
        if (!IsWorthKeeping(ticket, result, out var size))
        {
            TryDelete(ticket.FilePath);
            lock (_gate)
            {
                _history.RemoveAll(e => e.Id == ticket.Id);
                SaveHistory();
            }
            ForgetRepeats([ticket.Id]);   // a keep mark set while it ran
            Fire(RecordingsChanged);
            if (stop == StopReason.None && result.LastError != null)
                AddActivity(ActivityLevel.Warning, channel.Name, $"Could not record: {result.LastError}");
            else
                AddActivity(ActivityLevel.Info, channel.Name, "Nothing recorded");
            return false;
        }

        var convert = RecordingFormats.NeedsConversion(ticket.Kind, ticket.Format);
        // "Cut silence after recording": every recording that ends is cut, also one the user stopped. A .ts file cannot be cut. A closing app does not start new work.
        var cut = Settings.CutSilence && ticket.Format != OutputFormat.Ts && !IsStopping;
        var busy = convert || cut;
        duration = result.DataDuration ?? duration;   // a stall at the end is not part of the recording
        bool removed;   // RemoveChannel stops the worker like a closing app does
        lock (_gate) removed = !_stopped && !_channels.Any(c => c.Id == channel.Id);
        var ended = Modify(ticket.Id, e => e with
        {
            EndedUtc = _time.GetUtcNow().UtcDateTime, DurationSeconds = duration.TotalSeconds, SizeBytes = size,
            Note = EndNote(result, stop, ticket, removed),
            Status = busy ? RecordingStatus.Converting : RecordingStatus.Completed,
            Format = convert ? ticket.Format : RecordingFormats.FromPath(ticket.FilePath),
            BusyText = cut ? CuttingText : null,
        });

        if (ended != null) lock (_gate) _cleanupPending.Add(ticket.Id);   // the clean-up of short recordings looks at it once it is final

        // said first: the disk read below (is the file finished?) can take a while
        if (result.LastError != null) _log.Warn($"{channel.Name}: recorder reported: {result.LastError}");
        var summary = $"Recording ended ({Display.Duration(duration)}, {Display.Size(size)})";
        AddActivity(ActivityLevel.Success, channel.Name, summary);
        if (Settings.NotifyOnRecordingEnd)
            Fire(Notification, new EngineNotification(NotificationKind.RecordingEnded, channel.Name, summary));

        // A cut (after the repair it may need, before the conversion it may be followed by) is one job of the queue.
        if (ended != null && cut)
            QueueCut(ended, ticket.Format, convert, manual: false);
        else if (ended != null && convert)
            _post.Enqueue(new PostProcessJob(ticket.Id, ticket.FilePath, ticket.Format));
        // ffmpeg that was killed (it ignores "q" while it tries to connect again) leaves an .mkv without a seek index: rebuild it.
        // A file that is converted anyway gets a new index from the conversion.
        else if (ended != null && MatroskaCheck.Inspect(ticket.FilePath) == MatroskaState.Unfinished)
            StartRepair(ticket.Id, automatic: true);
        Fire(RecordingsChanged);
        if (ended != null) OnRecordingFinal(ticket.Id);   // no-op while a conversion, cut or repair still works on it
        return true;
    }

    /// <summary>The history note: how it ended, which link when it was not the one the user entered, and the interruptions.</summary>
    private static string EndNote(SessionResult result, StopReason stop, RecordingTicket ticket, bool removed)
    {
        var link = ticket.FromAlternate ? "HTTP" : ticket.TookOverFrom != null ? "RTSP" : null;
        var note = link == null ? EndNote(result, stop, removed)
            : stop == StopReason.None && result.End == SessionEnd.StreamEnded ? $"Recorded from the {link} link"
            : $"{EndNote(result, stop, removed)}, from the {link} link";
        return result.Reconnects == 0 ? note
            : $"{note}. Connection was interrupted {(result.Reconnects == 1 ? "1 time" : $"{result.Reconnects} times")}, short gaps in the file";
    }

    private static string EndNote(SessionResult result, StopReason stop, bool removed) => stop switch
    {
        StopReason.User => "Stopped by you",
        StopReason.DiskFull => "Stopped: disk almost full",
        StopReason.LinkChanged => "Stopped: the link was changed",
        StopReason.Shutdown => removed ? "Stopped: the stream was removed" : "Stopped: the app was closed",
        _ => result.End switch
        {
            SessionEnd.StreamEnded => "Stream ended",
            SessionEnd.Stalled => "The stream stopped sending data",
            _ => result.LastError ?? "Recording failed",
        },
    };

    /// <summary>"last live": set when a live period starts and again when it ends.</summary>
    private void NoteLastLive(Guid id)
    {
        lock (_gate)
        {
            var index = _channels.FindIndex(c => c.Id == id);
            if (index >= 0)
            {
                _channels[index] = _channels[index] with { LastLiveUtc = _time.GetUtcNow().UtcDateTime };
                SaveChannels(debounced: true);
            }
        }
    }

    void IChannelHost.LiveEnded(Channel channel)
    {
        NoteLastLive(channel.Id);
        Fire(ChannelsChanged);
    }

    void IChannelHost.WentLive(Channel channel)
    {
        NoteLastLive(channel.Id);
        Fire(ChannelsChanged);
        AddActivity(ActivityLevel.Info, channel.Name, "is live");
        if (Settings.NotifyOnLive)
            Fire(Notification, new EngineNotification(NotificationKind.WentLive, channel.Name, "is live now"));
    }

    void IChannelHost.RecordingStarted(Channel channel, RecordingTicket ticket, bool again)
    {
        lock (_gate) _recording[channel.Id] = ticket;
        ListenRecordingStarted(channel, ticket);
        if (again) return;   // the first try of this recording said it
        AddActivity(ActivityLevel.Success, channel.Name, "Recording started");
        if (Settings.NotifyOnLive)
            Fire(Notification, new EngineNotification(NotificationKind.RecordingStarted, channel.Name, "Recording started"));
    }

    void IChannelHost.RecordingOnOtherLink(Channel channel, RecordingTicket ticket)
    {
        var link = ticket.FromAlternate ? "HTTP" : "RTSP";
        AddActivity(ActivityLevel.Info, channel.Name, ticket.TookOverFrom is { } failed
            ? $"{failed} link failed, recording from the {link} link"
            : $"Recording from the {link} link");
    }

    void IChannelHost.Problem(Channel channel, string message)
    {
        AddActivity(ActivityLevel.Error, channel.Name, message);
        Fire(Notification, new EngineNotification(NotificationKind.Problem, channel.Name, StreamUrl.Mask(message)));
    }

    void IChannelHost.StatusChanged(ChannelStatus status)
    {
        Fire(StatusChanged, status);
        _keepAwake.Set(Settings.KeepAwakeWhileRecording && ActiveRecordingCount > 0);
    }
}
