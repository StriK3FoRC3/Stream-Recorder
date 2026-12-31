using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>
/// Fixed check times for VRCDN channels (spec 5). With <c>count</c> channels and the check interval T, channel
/// <c>index</c> is checked at base + index * T / count + k * T: each one once per T, the requests spread evenly.
/// Pure: nothing is stored, so nothing can drift.
/// </summary>
internal static class VrcdnSlots
{
    /// <summary>True for a link on stream.vrcdn.live (http, https, rtsp, rtspt, rtsps).</summary>
    public static bool IsPaced(string url)
    {
        try
        {
            var uri = StreamUrl.Validate(url);   // rtspt is rtsp here
            return uri.Scheme is "http" or "https" or "rtsp" or "rtsps" && IsVrcdnHost(uri);
        }
        catch (UserInputException) { return false; }
    }

    public static bool IsVrcdnHost(Uri uri) => uri.Host.Equals("stream.vrcdn.live", StringComparison.OrdinalIgnoreCase);

    /// <summary>So many different streams were answered at any speed; the next one was refused (measured 2026-12-29).</summary>
    public const int FreeStreams = 12;

    /// <summary>Seconds per stream that VRCDN accepted for a longer list: 14 streams passed at 450 s and not at 300 s.</summary>
    private const int SecondsPerStream = 32;

    private const int LongestInterval = 600;   // the largest value of the setting

    /// <summary>What the user can do when VRCDN refuses the checks.</summary>
    public static string Advice(int seconds, int count)
    {
        var enough = (count * SecondsPerStream + 9) / 10 * 10;
        if (count > FreeStreams && enough <= LongestInterval && seconds < enough)
            return $"Check less often: set \"Check direct links every\" in Settings to {enough} s (now {seconds} s), or keep auto-record on for at most {FreeStreams} VRCDN streams (now {count}).";
        return seconds < LongestInterval
            ? $"Check less often: raise \"Check direct links every\" in Settings (now {seconds} s), or turn off auto-record for some VRCDN streams."
            : "Turn off auto-record for some VRCDN streams.";
    }

    /// <summary>Where the channel's slot lies within one interval.</summary>
    public static TimeSpan Offset(TimeSpan interval, int index, int count) => Whole(interval * index / count);

    /// <summary>
    /// The wait until the channel's next slot. A slot closer than min(1 s, interval / 4) is skipped,
    /// so a timer that wakes early never causes a second check.
    /// </summary>
    public static TimeSpan Wait(TimeSpan sinceBase, TimeSpan interval, int index, int count)
    {
        var margin = interval / 4 < TimeSpan.FromSeconds(1) ? interval / 4 : TimeSpan.FromSeconds(1);
        var offset = Offset(interval, index, count);
        var k = Math.Max(0, Math.Floor((sinceBase + margin - offset) / interval) + 1);
        return Whole(offset + interval * k - sinceBase);
    }

    // timers count whole milliseconds: rounded up, so they are never early
    private static TimeSpan Whole(TimeSpan span) => TimeSpan.FromTicks(
        (span.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond);
}
