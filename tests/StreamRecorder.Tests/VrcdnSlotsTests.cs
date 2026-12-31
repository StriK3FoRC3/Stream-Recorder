using System.Collections.Concurrent;
using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The fixed check times of VRCDN channels: the function alone, and in the engine with a fake clock.</summary>
public class VrcdnSlotsTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Theory]
    [InlineData(0, 0, 1, 30, 30)]      // just checked on its slot
    [InlineData(-0.5, 0, 1, 30, 30.5)] // a timer that woke early: not twice
    [InlineData(29.5, 0, 1, 30, 30.5)] // a slot less than 1 s away is skipped
    [InlineData(28, 0, 1, 30, 2)]
    [InlineData(0, 1, 3, 30, 10)]
    [InlineData(12, 1, 3, 30, 28)]
    [InlineData(1000, 2, 4, 600, 500)]
    [InlineData(4.9, 0, 1, 5, 5.1)]
    public void The_wait_ends_at_the_next_slot(double since, int index, int count, int interval, double wait) =>
        Assert.Equal(S(wait), VrcdnSlots.Wait(S(since), S(interval), index, count));

    [Theory]
    [InlineData("https://stream.vrcdn.live/live/a.live.ts", true)]
    [InlineData("http://STREAM.vrcdn.live/live/a.live.ts", true)]
    [InlineData("rtsp://stream.vrcdn.live/live/a", true)]
    [InlineData("rtspt://stream.vrcdn.live/live/a", true)]
    [InlineData("rtsps://stream.vrcdn.live/live/a", true)]
    [InlineData("rtmp://stream.vrcdn.live/live/a", false)]
    [InlineData("https://vrcdn.live/live/a.live.ts", false)]
    [InlineData("https://stream.vrcdn.live.example.com/a.ts", false)]
    [InlineData("https://www.twitch.tv/a", false)]
    [InlineData("nonsense", false)]
    public void Only_links_on_the_vrcdn_stream_host_are_paced(string url, bool paced) => Assert.Equal(paced, VrcdnSlots.IsPaced(url));

    // ---- in the engine: a fake clock that jumps from one timer to the next ----

    private const string Elsewhere = "https://example.com/a.ts";
    private static string Vrcdn(int n) => $"https://stream.vrcdn.live/live/dj{n}.live.ts";

    private sealed class Kit : IAsyncDisposable
    {
        public FakeClock Clock { get; } = new();
        public EngineKit Engine { get; }
        public ConcurrentQueue<(string Url, double At)> Checks { get; } = new();
        public ProbeResult Answer { get; set; } = new(false, "HTTP 401");

        /// <summary>Where the link <see cref="Redirecting"/> ended (null: no response).</summary>
        public bool? AtVrcdn { get; set; } = true;
        private DateTimeOffset _start, _removedUntil;

        public void Remove(int channel)
        {
            _removedUntil = Clock.GetUtcNow() + S(15);
            Engine.Engine.RemoveChannel(Engine.Engine.Channels[channel].Id);
        }

        public Kit(int seconds, params string[] urls)
        {
            Engine = new EngineKit(time: Clock);
            Engine.Answer = c =>
            {
                Checks.Enqueue((c.Url, Seconds));
                return c.Url == Redirecting ? Answer with { AtVrcdn = AtVrcdn } : Answer;
            };
            Engine.Engine.UpdateSettings(s => s with { DirectCheckSeconds = seconds, MinFreeDiskGb = 0 });
            for (var i = 0; i < urls.Length; i++) Engine.Engine.AddChannel($"DJ {i}", urls[i], true, RecorderChoice.Auto);
        }

        public double Seconds => (Clock.GetUtcNow() - _start).TotalSeconds;

        public double[] Times(string url) => [.. Checks.Where(c => c.Url == url).Select(c => c.At)];

        /// <summary>Every worker is parked on a timed wait that ends later than now.</summary>
        public Task Settle() => WorkerKit.Until(() =>
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var channels = Engine.Engine.Channels;
            var all = channels.Select(c => Engine.Engine.GetStatus(c.Id)).ToArray();
            // no next check: auto-record is off. A timer only while an answer is still shown.
            return all.All(s => !s.IsChecking && (s.NextCheckUtc == null || s.NextCheckUtc > now))
                // and the disk check, and for 15 s the timeout timer of a removed worker
                && Clock.PendingTimers == all.Count(s => s.Detail != ChannelStatus.NotCheckedDetail) + 1 + (Clock.GetUtcNow() < _removedUntil ? 1 : 0);
        }, "the workers are parked");

        public async Task Start()
        {
            _start = Clock.GetUtcNow();
            await Engine.Engine.StartAsync();
            Clock.Advance(TimeSpan.Zero);   // the first disk check
            await Settle();
        }

        public async Task RunTo(double seconds)
        {
            var end = _start + S(seconds);
            while (Clock.NextDue is { } due && due <= end)
            {
                Clock.Advance(due - Clock.GetUtcNow());
                await Settle();
            }
            Clock.Advance(end - Clock.GetUtcNow());
            await Settle();
        }

        public double NextIn(int channel) =>
            (Engine.Engine.GetStatus(Engine.Engine.Channels[channel].Id).NextCheckUtc!.Value - Clock.GetUtcNow().UtcDateTime).TotalSeconds;

        /// <summary>Waits until the workers have taken over a change (they do it on their own threads).</summary>
        public async Task Moved(int channel, double min, double max)
        {
            await WorkerKit.Until(() => Engine.Engine.GetStatus(Engine.Engine.Channels[channel].Id).NextCheckUtc is not null
                && NextIn(channel) >= min && NextIn(channel) <= max, $"channel {channel} waits {min} to {max} s");
            await Settle();
        }

        public ActivityEntry[] Hints => [.. Engine.Engine.Activity.Where(a => a.Message.StartsWith("VRCDN refuses"))];

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private static string[] Fourteen() => [.. Enumerable.Range(0, 14).Select(Vrcdn)];

    [Theory]
    [InlineData(60)]
    [InlineData(300)]
    public async Task Fourteen_channels_are_each_checked_once_per_interval_spread_evenly(int seconds)
    {
        await using var kit = new Kit(seconds, Fourteen());
        await kit.Start();
        await kit.RunTo(seconds * 3 - 0.5);

        var times = kit.Checks.Select(c => c.At).Order().ToArray();
        Assert.Equal(42, times.Length);
        for (var i = 0; i < times.Length; i++) Assert.InRange(times[i] - i * seconds / 14.0, -0.002, 0.01);
        for (var n = 0; n < 14; n++)
        {
            var own = kit.Times(Vrcdn(n));
            Assert.Equal(3, own.Length);
            for (var k = 0; k < 3; k++) Assert.InRange(own[k] - (n * seconds / 14.0 + k * seconds), -0.002, 0.01);
        }
    }

    [Fact]
    public async Task A_refusal_changes_no_timing()
    {
        await using var kit = new Kit(30, Vrcdn(0), Vrcdn(1), Vrcdn(2));
        kit.Answer = ProbeText.Unauthorized("[bad http status code]:429", "HTTP");
        await kit.Start();
        await kit.RunTo(89);
        Assert.Equal([0, 30, 60], kit.Times(Vrcdn(0)));
        Assert.Equal([10, 40, 70], kit.Times(Vrcdn(1)));
        Assert.Equal([20, 50, 80], kit.Times(Vrcdn(2)));
    }

    [Fact]
    public async Task A_shorter_interval_applies_to_waits_that_run()
    {
        await using var kit = new Kit(600, Vrcdn(0), Vrcdn(1));
        await kit.Start();
        await kit.RunTo(5);
        Assert.Single(kit.Checks);
        Assert.InRange(kit.NextIn(1), 294, 296);

        kit.Engine.Engine.UpdateSettings(s => s with { DirectCheckSeconds = 30 });
        await kit.Moved(0, 24.9, 25.1);   // at 30
        await kit.Moved(1, 9.9, 10.1);    // at 15
        await kit.RunTo(61);
        Assert.Equal([0, 30, 60], kit.Times(Vrcdn(0)));
        Assert.Equal([15, 45], kit.Times(Vrcdn(1)));
    }

    [Fact]
    public async Task Adding_and_removing_a_channel_moves_the_waiting_ones()
    {
        await using var kit = new Kit(60, Vrcdn(0), Vrcdn(1));
        await kit.Start();
        await kit.RunTo(5);

        kit.Engine.Engine.AddChannel("New", Vrcdn(2), true, RecorderChoice.Auto);
        await kit.Moved(1, 14.9, 15.1);   // second of three: at 20
        await kit.Moved(2, 34.9, 35.1);
        Assert.Equal([5], kit.Times(Vrcdn(2)));   // a new link is checked at once
        await kit.RunTo(45);
        Assert.Equal([20], kit.Times(Vrcdn(1)));
        Assert.Equal([5, 40], kit.Times(Vrcdn(2)));

        kit.Remove(0);
        await kit.Moved(0, 14.9, 15.1);   // dj1 is first of two now: at 60
        await kit.Moved(1, 44.9, 45.1);   // dj2: at 90
        await kit.RunTo(125);
        Assert.Equal([20, 60, 120], kit.Times(Vrcdn(1)));   // first of two: 0, 60, 120
        Assert.Equal([5, 40, 90], kit.Times(Vrcdn(2)));     // second of two: 30, 90
    }

    [Fact]
    public async Task Check_now_and_check_all_go_at_once()
    {
        await using var kit = new Kit(600, Fourteen());
        await kit.Start();
        await kit.RunTo(1);
        kit.Engine.Engine.CheckAllNow();
        await WorkerKit.Until(() => kit.Checks.Count == 15, "all are checked at once");
        await kit.Settle();
        Assert.All(kit.Checks.Skip(1), c => Assert.Equal(1, c.At));

        kit.Engine.Engine.CheckNow(kit.Engine.Engine.Channels[5].Id);
        await WorkerKit.Until(() => kit.Checks.Count == 16, "one more");
    }

    // ---- auto-record off: not checked, no place ----

    private static void SetAuto(Kit kit, int channel, bool on) =>
        kit.Engine.Engine.UpdateChannel(kit.Engine.Engine.Channels[channel] with { AutoRecord = on });

    [Fact]
    public async Task A_channel_with_auto_record_off_is_not_checked_after_add_import_or_start_and_takes_no_place()
    {
        await using var kit = new Kit(60, Vrcdn(0), Vrcdn(1));
        var engine = kit.Engine.Engine;
        engine.AddChannel("Off", Vrcdn(2), false, RecorderChoice.Auto);
        engine.AddChannel("Other", Elsewhere, false, RecorderChoice.Auto);
        await kit.Start();
        engine.AddChannel("Added", Vrcdn(3), false, RecorderChoice.Auto);
        engine.UpdateSettings(s => s with { AutoRecordNewChannels = false });
        Assert.Equal(1, engine.ImportLinks($"Imported\t{Vrcdn(4)}").Added);
        await kit.Settle();
        await kit.RunTo(119);

        Assert.Equal([0, 60], kit.Times(Vrcdn(0)));
        Assert.Equal([30, 90], kit.Times(Vrcdn(1)));   // second of two, not of five
        Assert.Equal(4, kit.Checks.Count);
        foreach (var channel in engine.Channels.Skip(2))
        {
            var status = engine.GetStatus(channel.Id);
            Assert.Equal(ChannelState.Unknown, status.State);
            Assert.Equal(ChannelStatus.NotCheckedDetail, status.Detail);
            Assert.Null(status.NextCheckUtc);
        }
        Assert.Contains(engine.Activity, a => a.Message == "Watching 2 streams");
    }

    [Fact]
    public async Task Switching_auto_record_moves_the_waiting_checks()
    {
        await using var kit = new Kit(60, Vrcdn(0), Vrcdn(1), Vrcdn(2));
        await kit.Start();
        await kit.RunTo(5);

        SetAuto(kit, 1, false);
        await kit.Moved(2, 24.9, 25.1);   // second of two now: at 30
        await kit.RunTo(35);
        Assert.Empty(kit.Times(Vrcdn(1)));
        Assert.Equal([30], kit.Times(Vrcdn(2)));

        SetAuto(kit, 1, true);
        await kit.Moved(2, 4.9, 5.1);     // third of three again: at 40
        Assert.Equal([35], kit.Times(Vrcdn(1)));   // checked at once
    }

    [Fact]
    public async Task Check_all_and_the_master_switch_skip_channels_with_auto_record_off()
    {
        await using var kit = new Kit(600, Vrcdn(0), Elsewhere);
        kit.Engine.Engine.AddChannel("Off", Vrcdn(1), false, RecorderChoice.Auto);
        await kit.Start();
        await kit.RunTo(1);

        var before = kit.Checks.Count;
        kit.Engine.Engine.CheckAllNow();
        await WorkerKit.Until(() => kit.Checks.Count == before + 2, "the two others");
        await kit.Settle();

        kit.Engine.Engine.UpdateSettings(s => s with { AutoRecordEnabled = false });
        kit.Engine.Engine.UpdateSettings(s => s with { AutoRecordEnabled = true });
        await WorkerKit.Until(() => kit.Checks.Count == before + 4, "the two others again");
        await kit.Settle();
        Assert.Empty(kit.Times(Vrcdn(1)));
    }

    [Fact]
    public async Task The_master_switch_off_does_not_end_the_checks()
    {
        await using var kit = new Kit(60, Vrcdn(0), Elsewhere);
        kit.Engine.Engine.UpdateSettings(s => s with { AutoRecordEnabled = false });
        await kit.Start();
        await kit.RunTo(119);
        Assert.Equal([0, 60], kit.Times(Vrcdn(0)));
        Assert.Equal([0, 60], kit.Times(Elsewhere));
    }

    [Fact]
    public async Task Other_channels_keep_their_interval()
    {
        await using var kit = new Kit(30, Vrcdn(0), Elsewhere, Vrcdn(1));
        await kit.Start();
        await kit.RunTo(95);
        Assert.Equal([0, 30, 60, 90], kit.Times(Elsewhere));
        Assert.Equal([15, 45, 75], kit.Times(Vrcdn(1)));   // second of two paced channels

        kit.Engine.Engine.UpdateSettings(s => s with { DirectCheckSeconds = 600 });
        await kit.Moved(2, 204.9, 205.1);
        Assert.InRange(kit.NextIn(1), 24.9, 25.1);   // the running wait of the other channel stays
    }

    private const string Hint = "VRCDN refuses the checks: too many requests. ";

    [Fact]
    public async Task A_refusal_is_explained_once_per_hour_and_again_after_a_change()
    {
        await using var kit = new Kit(60, Vrcdn(0), Vrcdn(1), Elsewhere);
        var toasts = 0;
        kit.Engine.Engine.Notification += _ => Interlocked.Increment(ref toasts);
        kit.Answer = ProbeText.Unauthorized("[bad http status code]:429", "HTTP");
        await kit.Start();
        await kit.RunTo(3599);
        var hint = Assert.Single(kit.Hints);
        Assert.Equal(Hint + "Check less often: raise \"Check direct links every\" in Settings (now 60 s), or turn off auto-record for some VRCDN streams.", hint.Message);
        Assert.Equal(ActivityLevel.Warning, hint.Level);
        Assert.Null(hint.ChannelName);
        Assert.Equal(0, toasts);
        await kit.RunTo(3601);
        Assert.Equal(2, kit.Hints.Length);

        kit.Engine.Engine.UpdateSettings(s => s with { DirectCheckSeconds = 90 });
        await kit.RunTo(3700);
        Assert.Equal(3, kit.Hints.Length);
        Assert.Contains("(now 90 s)", kit.Hints[^1].Message);

        kit.Engine.Engine.AddChannel("New", Vrcdn(2), true, RecorderChoice.Auto);
        await kit.Settle();
        await kit.RunTo(3800);
        Assert.Equal(4, kit.Hints.Length);

        kit.Engine.Engine.UpdateSettings(s => s with { DirectCheckSeconds = 600 });
        await kit.RunTo(4500);
        Assert.Equal(5, kit.Hints.Length);
        Assert.Equal(Hint + "Turn off auto-record for some VRCDN streams.", kit.Hints[^1].Message);
    }

    [Theory]
    [InlineData(60, 14, "Check less often: set \"Check direct links every\" in Settings to 450 s (now 60 s), or keep auto-record on for at most 12 VRCDN streams (now 14).")]
    [InlineData(60, 15, "Check less often: set \"Check direct links every\" in Settings to 480 s (now 60 s), or keep auto-record on for at most 12 VRCDN streams (now 15).")]
    [InlineData(590, 18, "Check less often: raise \"Check direct links every\" in Settings (now 590 s), or turn off auto-record for some VRCDN streams.")]
    [InlineData(450, 14, "Check less often: raise \"Check direct links every\" in Settings (now 450 s), or turn off auto-record for some VRCDN streams.")]
    [InlineData(60, 12, "Check less often: raise \"Check direct links every\" in Settings (now 60 s), or turn off auto-record for some VRCDN streams.")]
    [InlineData(60, 19, "Check less often: raise \"Check direct links every\" in Settings (now 60 s), or turn off auto-record for some VRCDN streams.")]
    [InlineData(600, 14, "Turn off auto-record for some VRCDN streams.")]
    public void The_advice_names_the_check_time_that_works(int seconds, int count, string expected) =>
        Assert.Equal(expected, VrcdnSlots.Advice(seconds, count));

    // ---- links that redirect to VRCDN ----

    private const string Redirecting = "https://example.com/vrchat/play/5.ts";

    /// <summary>14 VRCDN links and, last in the list, one that redirects there; every 60 s.</summary>
    private static async Task<Kit> Redirected()
    {
        var kit = new Kit(60, [.. Fourteen(), Redirecting]);
        await kit.Start();
        await kit.Moved(1, 3.9, 4.1);      // second of 15, not of 14
        await kit.Moved(14, 55.9, 56.1);
        return kit;
    }

    [Fact]
    public async Task A_link_that_redirects_to_vrcdn_takes_a_slot_and_counts_for_the_hint()
    {
        await using var kit = await Redirected();
        await kit.RunTo(0.5);
        kit.Answer = ProbeText.Unauthorized("[bad http status code]:429", "HTTP");
        await kit.RunTo(180.5);

        var later = kit.Checks.Where(c => c.At > 0.5).OrderBy(c => c.At).ToArray();
        Assert.Equal(45, later.Length);   // each once per 60 s: retiming does not feed itself
        for (var i = 0; i < later.Length; i++) Assert.InRange(later[i].At - (i + 1) * 4.0, -0.002, 0.01);
        Assert.Equal([0, 56, 116, 176], kit.Times(Redirecting));
        Assert.Equal(Hint + "Check less often: set \"Check direct links every\" in Settings to 480 s (now 60 s), or keep auto-record on for at most 12 VRCDN streams (now 15).",
            Assert.Single(kit.Hints).Message);
    }

    [Fact]
    public async Task The_link_stays_known_without_a_response_and_is_forgotten_when_it_ends_elsewhere()
    {
        await using var kit = await Redirected();
        kit.AtVrcdn = null;
        await kit.RunTo(57);
        await kit.Moved(14, 58.9, 59.1);   // still on its slot at 116

        kit.AtVrcdn = false;
        await kit.RunTo(117);
        await kit.Moved(14, 58.9, 59.1);   // 60 s after its own check at 116
        await kit.Moved(1, 7.2, 7.4);      // second of 14 again: 120 + 60 / 14
    }

    [Fact]
    public async Task Editing_the_link_forgets_the_redirect()
    {
        await using var kit = await Redirected();
        await kit.RunTo(1);
        var channel = kit.Engine.Engine.Channels[14];
        kit.Engine.Engine.UpdateChannel(channel with { Url = "https://example.com/other.ts" });
        await kit.Moved(1, 3.2, 3.4);      // second of 14: 60 / 14
    }

    [Theory]
    [InlineData("https://stream.vrcdn.live/live/x.live.ts", 200, true)]
    [InlineData("https://stream.vrcdn.live/live/x.live.ts", 401, true)]
    [InlineData("https://stream.vrcdn.live/live/x.live.ts", 404, true)]
    [InlineData("https://example.org/x.ts", 200, false)]
    [InlineData("https://example.org/x.ts", 401, false)]
    [InlineData(null, 0, null)]   // no response
    public async Task HttpProber_says_whether_the_answer_came_from_vrcdn(string? final, int status, bool? atVrcdn)
    {
        using var client = new HttpClient(new Redirect(final, status));

        var result = await new HttpProber(client).ProbeAsync("https://example.com/vrchat/play/5/pc", default);

        Assert.Equal(atVrcdn, result.AtVrcdn);
        Assert.DoesNotContain("vrcdn", result.Detail);
    }

    /// <summary>Answers as the real handler does after redirects: the request then holds the final address. No network.</summary>
    private sealed class Redirect(string? final, int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (final == null) throw new HttpRequestException("no answer");
            request.RequestUri = new Uri(final);
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status)
            {
                RequestMessage = request, Content = new ByteArrayContent(new byte[188]),
            });
        }
    }

    [Fact]
    public async Task A_refusal_of_another_server_says_nothing()
    {
        await using var kit = new Kit(30, Elsewhere);
        kit.Answer = new ProbeResult(false, "Refused", Answer: ProbeAnswer.Refused);
        await kit.Start();
        await kit.RunTo(60);
        Assert.Empty(kit.Hints);
    }
}
