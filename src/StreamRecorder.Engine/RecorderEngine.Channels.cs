using StreamRecorder.Core;

namespace StreamRecorder.Engine;

public sealed partial class RecorderEngine
{
    public const int MaxNameLength = 100;

    public event Action? ChannelsChanged;
    public event Action<ChannelStatus>? StatusChanged;

    public IReadOnlyList<Channel> Channels
    {
        get
        {
            lock (_gate) return [.. _channels];
        }
    }

    public ChannelStatus GetStatus(Guid channelId)
    {
        lock (_gate)
        {
            if (_workers.TryGetValue(channelId, out var worker)) return worker.Status;
        }
        return new ChannelStatus(channelId, ChannelState.Unknown, false, null, null, null, null, null);
    }

    public Channel AddChannel(string name, string url, bool autoRecord, RecorderChoice recorder)
    {
        var (cleanName, cleanUrl, normalized, identity) = CheckInput(name, url, recorder);
        Channel channel;
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        bool regrouped;
        lock (_gate)
        {
            ThrowIfDuplicate(normalized, identity, null);
            channel = new Channel
            {
                Name = cleanName, Url = cleanUrl, AutoRecord = autoRecord, Recorder = recorder, AddedUtc = _time.GetUtcNow().UtcDateTime,
            };
            var djs = RepeatKeys();
            _channels.Add(channel);
            regrouped = RegroupRepeats(djs, noFfmpeg);
            SaveChannels();
            if (_started && !_stopped) StartWorker(channel, TimeSpan.Zero);
        }
        _urlCheck.Warm(channel.Url, channel.Recorder);
        RetimeChecks();
        Fire(ChannelsChanged);
        if (regrouped) SaveAndNotifyRepeats();
        return channel;
    }

    public void UpdateChannel(Channel changed)
    {
        var (cleanName, cleanUrl, normalized, identity) = CheckInput(changed.Name, changed.Url, changed.Recorder);
        Channel stored;
        ChannelWorker? worker;
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        bool regrouped;
        lock (_gate)
        {
            var index = _channels.FindIndex(c => c.Id == changed.Id);
            if (index < 0) throw new UserInputException("This stream does not exist any more.");
            // only a changed stream is checked: a list that already holds such a pair still allows renaming and the Auto switch
            if (!SameLink(SafeIdentity(_channels[index].Url), identity)) ThrowIfDuplicate(normalized, identity, changed.Id);
            // AddedUtc and LastLiveUtc belong to the engine, NameIsOnlyLink too: the same name that only said the old link stays nobody's
            var oldName = _channels[index].Name.Trim();
            stored = _channels[index] with
            {
                NameIsOnlyLink = cleanName.Equals(oldName, StringComparison.OrdinalIgnoreCase) && NamesOnlyTheLink(oldName, _channels[index]),
                Name = cleanName, Url = cleanUrl, AutoRecord = changed.AutoRecord, Recorder = changed.Recorder,
                RemoveShortOverride = changed.RemoveShortOverride,
                ShortMinutesOverride = changed.ShortMinutesOverride is { } m ? ShortRecordingPolicy.ClampMinutes(m) : null,
            };
            if (stored.Url != _channels[index].Url) _viaVrcdn.Remove(stored.Id);   // the new link is not known yet
            var djs = RepeatKeys();
            _channels[index] = stored;
            regrouped = RegroupRepeats(djs, noFfmpeg);
            _workers.TryGetValue(stored.Id, out worker);
            SaveChannels();
        }
        _urlCheck.Warm(stored.Url, stored.Recorder);
        worker?.Update(stored);
        RetimeChecks();   // after Update: a changed link is checked at once and is not moved
        Fire(ChannelsChanged);
        if (regrouped) SaveAndNotifyRepeats();
    }

    public void RemoveChannel(Guid id)
    {
        StopListening("the stream was removed", id);
        ChannelWorker? worker;
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        bool regrouped;
        lock (_gate)
        {
            var djs = RepeatKeys();
            if (_channels.RemoveAll(c => c.Id == id) == 0) return;
            regrouped = RegroupRepeats(djs, noFfmpeg);
            _workers.Remove(id, out worker);
            _viaVrcdn.Remove(id);
            SaveChannels();
            if (worker != null) Track(worker.StopAsync(TimeSpan.FromSeconds(15)));   // finishes a running recording first
        }
        RetimeChecks();
        Fire(ChannelsChanged);
        if (regrouped) SaveAndNotifyRepeats();
    }

    public ImportResult ImportLinks(string text)
    {
        LinkParseResult parsed;
        lock (_gate)
        {
            try
            {
                parsed = LinkParser.Parse(text ?? "", _channels.Select(c => SafeIdentity(c.Url)).OfType<string>());
            }
            catch (UserInputException ex)
            {
                return new ImportResult(0, 0, [ex.Message]);
            }
        }

        var rejected = parsed.Rejected.ToList();
        var duplicates = parsed.Duplicates;
        var added = new List<Channel>();
        var autoRecord = Settings.AutoRecordNewChannels;
        var noFfmpeg = _tools.Ffmpeg.Path == null;
        bool regrouped;
        lock (_gate)
        {
            var djs = RepeatKeys();
            foreach (var link in parsed.Links)
            {
                var identity = SafeIdentity(link.Url);
                if (identity == null || _channels.Any(c => SameLink(SafeIdentity(c.Url), identity)))
                {
                    duplicates++;
                    continue;
                }
                var name = string.Concat(link.Name.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
                var channel = new Channel
                {
                    Name = name.Length > MaxNameLength ? name[..MaxNameLength] : name,
                    Url = link.Url, AutoRecord = autoRecord, AddedUtc = _time.GetUtcNow().UtcDateTime,
                };
                _channels.Add(channel);
                added.Add(channel);
                if (_started && !_stopped) StartWorker(channel, _options.FirstCheckSpread * Random.Shared.NextDouble());
            }
            regrouped = RegroupRepeats(djs, noFfmpeg);
            if (added.Count > 0) SaveChannels();
        }

        foreach (var channel in added) _urlCheck.Warm(channel.Url, channel.Recorder);
        if (added.Count > 0)
        {
            RetimeChecks();
            AddActivity(ActivityLevel.Info, null, $"Imported {added.Count} streams");
            Fire(ChannelsChanged);
        }
        if (regrouped) SaveAndNotifyRepeats();
        return new ImportResult(added.Count, duplicates, rejected);
    }

    public string ExportLinks()
    {
        lock (_gate) return string.Concat(_channels.Select(c => $"{c.Name}\t{c.Url}{Environment.NewLine}"));
    }

    public LinkInfo DescribeLink(string url, RecorderChoice recorder) => StreamUrl.Describe(url, recorder, _urlCheck);

    public string PreviewFileName(string pattern)
    {
        var name = FileNameBuilder.ApplyPattern(pattern, "Sample DJ", "Sample title", _time.GetLocalNow().DateTime);
        return FileNameBuilder.NotTempName(FileNameBuilder.SanitizeSegment(name)) + RecordingFormats.Extension(Settings.Format);
    }

    public void StartRecording(Guid id) => WorkerOf(id)?.StartRecording();
    public void StopRecording(Guid id) => WorkerOf(id)?.StopRecording();
    public void CheckNow(Guid id) => WorkerOf(id)?.CheckNow();

    public void CheckAllNow()
    {
        foreach (var worker in Workers()) worker.CheckAll();   // not the channels with auto-record off
    }

    private ChannelWorker? WorkerOf(Guid id)
    {
        lock (_gate) return _workers.GetValueOrDefault(id);
    }

    /// <summary>Caller holds the lock. The worker starts checking after <paramref name="firstCheckIn"/>.</summary>
    private void StartWorker(Channel channel, TimeSpan firstCheckIn, bool onSlot = false)
    {
        var jitter = _options.Jitter;
        var worker = new ChannelWorker(channel, this, _time, firstCheckIn, () => (Random.Shared.NextDouble() * 2 - 1) * jitter, onSlot);
        _workers[channel.Id] = worker;
        worker.Start();
    }

    private void SaveChannels(bool debounced = false)
    {
        var file = new ChannelsFile { Channels = [.. _channels] };
        TrySave(() =>
        {
            if (debounced) _channelsStore.SaveDebounced(file);
            else _channelsStore.Save(file);
        });
    }

    /// <summary>Checks name and link of the add/edit dialog. The message is shown to the user as is.</summary>
    private static (string Name, string Url, string Normalized, string Identity) CheckInput(string? name, string? url, RecorderChoice recorder)
    {
        url = (url ?? "").Trim();
        var uri = StreamUrl.Validate(url);
        if (recorder == RecorderChoice.Streamlink && uri.Scheme is not ("http" or "https"))
            throw new UserInputException("Streamlink only works with http and https links.");

        name = (name ?? "").Trim();
        if (name.Any(char.IsControl))
            throw new UserInputException("The name contains invalid characters.");
        if (name.Length > MaxNameLength)
            throw new UserInputException($"The name is too long ({MaxNameLength} characters at most).");
        if (name.Length == 0)
            name = StreamUrl.DeriveName(url);
        return (name.Length > MaxNameLength ? name[..MaxNameLength] : name, url, StreamUrl.Normalize(url), StreamUrl.Identity(url));
    }

    /// <summary>Caller holds the lock.</summary>
    private void ThrowIfDuplicate(string normalized, string identity, Guid? self)
    {
        var same = _channels.FirstOrDefault(c => c.Id != self && SameLink(SafeIdentity(c.Url), identity));
        if (same == null) return;
        // the same link as written, or the same stream under another form of the link
        throw new UserInputException(SameLink(SafeNormalize(same.Url), normalized)
            ? $"This link is already in your list as \"{same.Name}\"."
            : $"This stream is already in your list as \"{same.Name}\".");
    }

    // LinkParser compares without case, so the engine does too
    private static bool SameLink(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? SafeIdentity(string url)
    {
        try { return StreamUrl.Identity(url); }
        catch (UserInputException) { return null; }
    }

    private static string? SafeNormalize(string url)
    {
        try { return StreamUrl.Normalize(url); }
        catch (UserInputException) { return null; }   // a hand-edited channels.json can hold anything
    }
}
