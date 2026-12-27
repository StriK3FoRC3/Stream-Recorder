using System.Globalization;
using System.Text.RegularExpressions;

namespace StreamRecorder.Engine;

/// <summary>A stretch of a file, in seconds on the timeline ffmpeg uses for both the silence detection and "-ss".</summary>
internal readonly record struct TimeRange(double Start, double End)
{
    public double Length => End - Start;
}

/// <param name="HasAudio">The file has a sound track.</param>
/// <param name="Duration">Length of the file: the end of its last packet, on the timeline of the silences. Null when there is
/// nothing to measure (no sound track, or more than one).</param>
/// <param name="Silences">Every silence ffmpeg found, in order, with the one that is still open at the end closed at the end of the file.</param>
/// <param name="AudioTracks">How many sound tracks the input has: 0, 1, or 2 for "more than one" (the analysis listens to the first one only).</param>
internal sealed record SilenceAnalysis(bool HasAudio, double? Duration, IReadOnlyList<TimeRange> Silences, int AudioTracks = 0);

/// <summary>
/// Reads what the silence analysis prints on stdout: "silencedetect" puts its events into the metadata of the sound frames and
/// "ametadata=mode=print:file=-" writes them out, while the log (with the input's own tags, which the remote side chooses) stays
/// on stderr at error level and is never read. Every line must have one of the known shapes as a whole line, or nothing is believed.
/// </summary>
internal static class SilenceEvents
{
    // "frame:7209 pts:7382016 pts_time:153.792" (the frame a key belongs to: only its shape is checked)
    private static readonly Regex FrameLine = new(@"^frame:\d+ +pts:(?:-?\d+|NOPTS) +pts_time:(?:-?\d+(?:\.\d+)?(?:e[-+]?\d+)?|NOPTS)$",
        RegexOptions.CultureInvariant);
    // "lavfi.silence_start=631.761771", "lavfi.silence_end=1056.650833", "lavfi.silence_duration=424.889062"
    private static readonly Regex KeyLine = new(@"^lavfi\.silence_(?<k>start|end|duration)=(?<v>-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)$",
        RegexOptions.CultureInvariant);

    /// <summary>A start this far before 0 or an event this far after the end of the file is no plausible answer.</summary>
    public const double SlackSeconds = 2;

    /// <summary>
    /// The silences of a file of <paramref name="total"/> seconds. Starts and ends are sorted and paired (the frames may be printed
    /// out of order); a start that no end follows is silence until the end of the file. False for any line of another shape, a number that
    /// is not finite or lies outside the file, or starts and ends that do not pair up (two starts in a row, an end before any start).
    /// </summary>
    public static bool TryParse(string stdout, double total, out List<TimeRange> silences)
    {
        silences = [];
        if (!double.IsFinite(total) || total <= 0) return false;
        var events = new List<(double Time, bool Start)>();
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || FrameLine.IsMatch(line)) continue;
            var m = KeyLine.Match(line);
            if (!m.Success) return false;
            if (!double.TryParse(m.Groups["v"].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)) return false;
            var key = m.Groups["k"].Value;
            if (key == "duration") continue;   // the difference of the two, printed for the user
            if (value < -SlackSeconds || value > total + SlackSeconds) return false;
            events.Add((value, key == "start"));
        }

        // in time order; at the same time a start comes before its end
        events.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : b.Start.CompareTo(a.Start));
        double? open = null;
        foreach (var (time, start) in events)
        {
            if (start)
            {
                if (open != null) return false;   // two starts without an end between them
                open = Math.Max(0, time);         // a start a hair below 0 is the start of the file
            }
            else
            {
                if (open is not { } begin) return false;   // an end without a start
                var end = Math.Min(total, time);
                if (end > begin) silences.Add(new TimeRange(begin, end));
                open = null;
            }
        }
        // still silent when the file ends: ffmpeg prints no end then
        if (open is { } last && total > last) silences.Add(new TimeRange(last, total));
        return true;
    }
}

/// <summary>
/// The length of a file from ffmpeg's "framecrc" listing on stdout: one line per packet with its time stamp and duration, made by
/// ffmpeg from the packets themselves (no text of the file is in it). The end of the last packet of any stream is the length, on the same
/// timeline as the silence analysis (both runs read the same input with the same time stamp offset). Strict: any line of another shape fails.
/// </summary>
internal sealed class FrameCrcLength
{
    // "#tb 0: 1/1000"
    private static readonly Regex TimeBase = new(@"^#tb (?<i>\d{1,4}): (?<n>\d{1,10})/(?<d>\d{1,10})$", RegexOptions.CultureInvariant);
    // the other header lines: "#software: Lavf63.16.100", "#codec_id 0: h264", "#extradata 0:       57, 0xfd6e133e", ...
    private static readonly Regex Header = new(@"^#[a-z_]{1,32}(?: \d{1,4})?:[\x20-\x7E]*$", RegexOptions.CultureInvariant);
    // "0,     300792,     300858,       33,     8326, 0xbc26ecae, F=0x0" and ", S=1, Skip Samples,       10, 0x00240004"
    private static readonly Regex Packet = new(
        @"^(?<i>\d{1,4}), *(?<dts>-?\d{1,19}), *(?<pts>-?\d{1,19}), *(?<dur>-?\d{1,19}), *\d{1,10}, 0x[0-9a-f]{8}" +
        @"(?:, F=0x[0-9A-Fa-f]{1,8})?(?:, S=\d{1,3}(?:, [A-Za-z0-9 ()+/._-]{1,64}, *\d{1,10}, 0x[0-9a-f]{8})+)?$",
        RegexOptions.CultureInvariant);

    private readonly Dictionary<int, (long Num, long Den)> _timeBases = [];
    private double _end = double.NegativeInfinity;

    /// <summary>A line of another shape (or a packet of a stream without a time base) was seen: the answer is not trusted.</summary>
    public bool Broken { get; private set; }

    /// <summary>The end of the last packet in seconds; null when broken, when no packet had a time, or when it is no usable number.</summary>
    public double? Seconds => !Broken && double.IsFinite(_end) && _end > 0 ? _end : null;

    public void Feed(string line)
    {
        if (Broken || line.Length == 0) return;
        Match m;
        if ((m = Packet.Match(line)).Success)
        {
            if (!_timeBases.TryGetValue(int.Parse(m.Groups["i"].Value, CultureInfo.InvariantCulture), out var tb)
                || !long.TryParse(m.Groups["dts"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var dts)
                || !long.TryParse(m.Groups["pts"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pts)
                || !long.TryParse(m.Groups["dur"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var duration))
            {
                Broken = true;
                return;
            }
            var at = pts != long.MinValue ? pts : dts;   // long.MinValue is "no time stamp"
            if (at == long.MinValue) return;
            var end = ((double)at + Math.Max(0, duration)) * tb.Num / tb.Den;
            if (double.IsFinite(end)) _end = Math.Max(_end, end);
            return;
        }
        if ((m = TimeBase.Match(line)).Success)
        {
            var num = long.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            var den = long.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            if (num <= 0 || den <= 0) Broken = true;
            else _timeBases[int.Parse(m.Groups["i"].Value, CultureInfo.InvariantCulture)] = (num, den);
            return;
        }
        if (!Header.IsMatch(line)) Broken = true;
    }

    /// <summary>All lines of a listing at once (tests).</summary>
    public static double? Parse(string stdout)
    {
        var reader = new FrameCrcLength();
        foreach (var raw in stdout.Split('\n')) reader.Feed(raw.TrimEnd('\r'));
        return reader.Seconds;
    }
}

internal enum SilencePlanKind { NothingToCut, Silent, Cut }

/// <param name="Keep">The stretches to keep, in order. Only filled for <see cref="SilencePlanKind.Cut"/>.</param>
/// <param name="SoundSeconds">Sound in the file, after short clicks were counted as silence.</param>
internal sealed record SilencePlan(SilencePlanKind Kind, IReadOnlyList<TimeRange> Keep, double TotalSeconds, double SoundSeconds)
{
    public double KeptSeconds => Keep.Sum(k => k.Length);
    public double RemovedSeconds => Kind == SilencePlanKind.Cut ? TotalSeconds - KeptSeconds : 0;

    /// <summary>How many stretches are taken out (a cut at the start or the end counts too).</summary>
    public int Cuts => Kind != SilencePlanKind.Cut ? 0
        : Math.Max(0, Keep.Count - 1) + (Keep[0].Start > Epsilon ? 1 : 0) + (Keep[^1].End < TotalSeconds - Epsilon ? 1 : 0);

    internal const double Epsilon = 0.001;
}

/// <summary>The rules that turn the silences of a file into the stretches to keep.</summary>
internal static class SilencePlanner
{
    /// <summary>Sound kept before and after every sound part, so nothing is clipped.</summary>
    public const double MarginSeconds = 3;

    /// <summary>A sound part shorter than this with silence on both sides is a click: it counts as silence.</summary>
    public const double ClickSeconds = 3;

    /// <summary>Less sound than this in the whole file (with silence in it) means: silent from start to end.</summary>
    public const double MinSoundSeconds = 10;

    /// <summary>A silence that starts or ends this close to an edge of the file reaches the edge (the picture is a little longer than the sound).</summary>
    public const double EdgeSnapSeconds = 1;

    /// <summary>Taking out less than this is not worth a new file.</summary>
    public const double MinRemovedSeconds = 1;

    /// <summary>How much of a short recording one single silence must fill before it can count as silent from start to end.</summary>
    public const double ShortFileSilentShare = 0.8;

    /// <summary>
    /// For a recording shorter than the shortest silence to cut: true only when one silence fills it from edge to edge. Stricter than
    /// <see cref="Build"/>: "less than 10 s of sound" would call every very short recording silent.
    /// </summary>
    public static bool IsSilentThroughout(double total, IReadOnlyList<TimeRange> silences) =>
        double.IsFinite(total) && total > 0
        && silences.Any(s => s.Length >= total * ShortFileSilentShare - SilencePlan.Epsilon
            && s.Start <= EdgeSnapSeconds && s.End >= total - EdgeSnapSeconds);

    public static SilencePlan Build(double total, IReadOnlyList<TimeRange> silences)
    {
        if (!double.IsFinite(total) || total <= 0) return new SilencePlan(SilencePlanKind.NothingToCut, [], Math.Max(0, total), 0);

        var clean = Clean(total, silences);
        if (clean.Count == 0) return new SilencePlan(SilencePlanKind.NothingToCut, [], total, total);

        // sound = what lies between the silences; clicks between two silences are not sound
        var sound = new List<TimeRange>();
        var from = 0.0;
        foreach (var silence in clean)
        {
            if (silence.Start > from) sound.Add(new TimeRange(from, silence.Start));
            from = silence.End;
        }
        if (from < total) sound.Add(new TimeRange(from, total));
        sound.RemoveAll(part => part.Length < ClickSeconds && part.Start > 0 && part.End < total);

        var soundSeconds = sound.Sum(part => part.Length);
        if (sound.Count == 0 || soundSeconds < MinSoundSeconds) return new SilencePlan(SilencePlanKind.Silent, [], total, soundSeconds);

        var keep = new List<TimeRange>();
        foreach (var part in sound)
        {
            var range = new TimeRange(Math.Max(0, part.Start - MarginSeconds), Math.Min(total, part.End + MarginSeconds));
            if (keep.Count > 0 && range.Start <= keep[^1].End + SilencePlan.Epsilon) keep[^1] = keep[^1] with { End = Math.Max(keep[^1].End, range.End) };
            else keep.Add(range);
        }

        var plan = new SilencePlan(SilencePlanKind.Cut, keep, total, soundSeconds);
        return plan.RemovedSeconds < MinRemovedSeconds ? new SilencePlan(SilencePlanKind.NothingToCut, [], total, soundSeconds) : plan;
    }

    /// <summary>Clamps to the file, puts them in order, joins those that overlap and lets the ones at the edges reach the edges.</summary>
    private static List<TimeRange> Clean(double total, IReadOnlyList<TimeRange> silences)
    {
        var sorted = silences
            .Select(s => new TimeRange(Math.Max(0, s.Start), Math.Min(total, s.End)))
            .Where(s => double.IsFinite(s.Start) && double.IsFinite(s.End) && s.End > s.Start)
            .OrderBy(s => s.Start)
            .ToList();
        var merged = new List<TimeRange>();
        foreach (var s in sorted)
        {
            if (merged.Count > 0 && s.Start <= merged[^1].End) merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, s.End) };
            else merged.Add(s);
        }
        for (var i = 0; i < merged.Count; i++)
        {
            var s = merged[i];
            if (s.Start <= EdgeSnapSeconds) s = s with { Start = 0 };
            if (s.End >= total - EdgeSnapSeconds) s = s with { End = total };
            merged[i] = s;
        }
        return merged;
    }
}
