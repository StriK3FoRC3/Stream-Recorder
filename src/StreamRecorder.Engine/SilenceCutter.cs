using System.Globalization;
using System.Text.RegularExpressions;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <param name="MinSeconds">A silence must last at least this long to be cut.</param>
/// <param name="ThresholdDb">Quieter than this counts as silence.</param>
/// <param name="TrashSilent">What the engine does with a recording that is silent from start to end: true = Recycle Bin, false = keep it.</param>
internal sealed record SilenceCutOptions(int MinSeconds, int ThresholdDb, bool TrashSilent = true)
{
    public static SilenceCutOptions From(AppSettings s) => new(s.SilenceMinSeconds, s.SilenceThresholdDb, s.TrashSilentRecordings);
}

internal enum SilenceCutKind { NothingToCut, Silent, Cut, Failed }

/// <param name="Reason">Why it failed, or a short remark for NothingToCut ("no sound track"). Without a leading "Silence not cut:".</param>
/// <param name="RemovedSeconds">How much time the cut took out (the real number, measured on the new file).</param>
/// <param name="NewDurationSeconds">Length of the new file.</param>
/// <param name="NewBytes">Size of the new file.</param>
/// <param name="Cuts">How many stretches were taken out.</param>
internal sealed record SilenceCutResult(SilenceCutKind Kind, string? Reason = null, double RemovedSeconds = 0,
    double NewDurationSeconds = 0, long NewBytes = 0, int Cuts = 0)
{
    /// <summary>The reason is display text only: control characters are taken out and it is cut to a short length.</summary>
    public static SilenceCutResult Failed(string reason) => new(SilenceCutKind.Failed, ProbeText.Shorten(reason, ProbeText.MaxReason));
}

/// <summary>Cuts the silent parts out of one recording.</summary>
internal interface ISilenceCutter
{
    /// <summary>
    /// Writes the recording without its silent parts to <paramref name="target"/> and leaves <paramref name="source"/> alone.
    /// The target exists only when the result is <see cref="SilenceCutKind.Cut"/>. Never throws except for cancellation.
    /// </summary>
    Task<SilenceCutResult> CutAsync(string ffmpeg, string source, string target, SilenceCutOptions options, CancellationToken ct);
}

/// <summary>
/// Cuts silence out of a recording without re-encoding: the sound parts (with a margin) are copied one by one into a temp folder
/// next to the recording, joined with the concat demuxer, and the result is checked before anyone replaces anything.
/// ffmpeg is always started with an argument list. The recording's path is only ever an "-i" value, never part of a filter or a list file.
/// </summary>
internal sealed class SilenceCutter(ChildProcessJob? job = null, FileLog? log = null, Func<string, long?>? freeBytes = null) : ISilenceCutter
{
    /// <summary>The temp folder next to a recording is named "&lt;file name&gt;.cut.tmp".</summary>
    public const string TempSuffix = ".cut.tmp";

    /// <summary>Free space needed on top of the new file.</summary>
    public const long SpareBytes = 1024L * 1024 * 1024;

    private static readonly TimeSpan StepTimeout = TimeSpan.FromHours(2);

    /// <summary>The only names this class creates in its temp folder.</summary>
    private static readonly Regex OwnFile = new(@"^(seg-\d{3,5}\.(mkv|mp4)|list\.txt|result\.(mkv|mp4))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string TempFolderFor(string source) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, Path.GetFileName(source) + TempSuffix);

    /// <summary>
    /// Removes a temp folder left behind by an earlier run: the files this class makes, then the folder if it is empty.
    /// Anything else in it stays (it is not ours). Never throws. Returns true when the folder is gone.
    /// </summary>
    public static bool RemoveTempFolder(string folder)
    {
        try
        {
            if (!folder.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(folder)) return !Directory.Exists(folder);
            // a junction or symlink would lead somewhere else: never follow it
            if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var file in Directory.EnumerateFiles(folder))
                if (OwnFile.IsMatch(Path.GetFileName(file))) File.Delete(file);
            Directory.Delete(folder, recursive: false);   // fails when something that is not ours is in there: then it stays
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public async Task<SilenceCutResult> CutAsync(string ffmpeg, string source, string target, SilenceCutOptions options, CancellationToken ct)
    {
        var temp = TempFolderFor(source);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(source)) return SilenceCutResult.Failed("the file is missing");
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                return SilenceCutResult.Failed("the new file must not replace the original");
            var sourceBytes = new FileInfo(source).Length;

            var run = await AnalyseAsync(ffmpeg, source, options, ct).ConfigureAwait(false);
            if (run.Error != null) return SilenceCutResult.Failed(run.Error);
            var analysis = run.Analysis!;
            if (!analysis.HasAudio) return new SilenceCutResult(SilenceCutKind.NothingToCut, "no sound track");
            // The analysis listens to the first track only. Sound on another track would be cut away (or the file called silent): do not touch it.
            if (analysis.AudioTracks > 1) return SilenceCutResult.Failed("the file has more than one sound track");
            if (analysis.Duration is not { } total || total <= 0) return SilenceCutResult.Failed("the length of the file is unknown");

            var plan = SilencePlanner.Build(total, analysis.Silences);
            if (plan.Kind == SilencePlanKind.NothingToCut)
            {
                // a recording shorter than the shortest silence to cut can be silent all the way without one being found: look again
                if (total >= options.MinSeconds + 2 * SilencePlanner.EdgeSnapSeconds) return new SilenceCutResult(SilenceCutKind.NothingToCut);
                var whole = await DetectAsync(ffmpeg, source, options.ThresholdDb, total * SilencePlanner.ShortFileSilentShare, total, ct).ConfigureAwait(false);
                if (whole.Error != null) return SilenceCutResult.Failed(whole.Error);
                return SilencePlanner.IsSilentThroughout(total, whole.Analysis!.Silences)
                    ? new SilenceCutResult(SilenceCutKind.Silent, RemovedSeconds: total, Cuts: 1)
                    : new SilenceCutResult(SilenceCutKind.NothingToCut);
            }
            if (plan.Kind == SilencePlanKind.Silent) return new SilenceCutResult(SilenceCutKind.Silent, RemovedSeconds: total, Cuts: 1);

            // The parts are copied once, then joined: up to twice the size of what is kept is on the disk for a while.
            var kept = (long)(sourceBytes * (plan.KeptSeconds / total));
            var needed = kept * (plan.Keep.Count > 1 ? 2 : 1) + SpareBytes;
            if (freeBytes?.Invoke(source) is { } free && free < needed) return SilenceCutResult.Failed("there is not enough free disk space for a copy");

            if (!PrepareTempFolder(temp)) return SilenceCutResult.Failed("the temp folder cannot be used");
            var extension = Path.GetExtension(source).ToLowerInvariant();
            var result = Path.Combine(temp, "result" + extension);

            var copied = await CopyPartsAsync(ffmpeg, source, plan, temp, result, extension, ct).ConfigureAwait(false);
            if (copied != null) return SilenceCutResult.Failed(copied);

            var check = await VerifyAsync(ffmpeg, source, result, plan, options, ct).ConfigureAwait(false);
            if (check.Error != null) return SilenceCutResult.Failed(check.Error);

            ct.ThrowIfCancellationRequested();
            // the target name may belong to somebody else by now: never overwrite it (the move then fails and the result is no cut)
            File.Move(result, target, overwrite: false);
            var newBytes = new FileInfo(target).Length;
            return new SilenceCutResult(SilenceCutKind.Cut, null, Math.Max(0, total - check.Duration), check.Duration, newBytes, plan.Cuts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return SilenceCutResult.Failed(ProbeText.Shorten(ex.Message));
        }
        finally
        {
            if (!RemoveTempFolder(temp)) log?.Warn($"The temp folder {temp} could not be removed");
        }
    }

    // ---- analysis ----

    internal readonly record struct AnalysisRun(SilenceAnalysis? Analysis, string? Error);

    /// <summary>
    /// Runs the silence detection on the first sound track. Nothing that decides anything is read from ffmpeg's log (stderr): it carries the
    /// file's own tags, and those are chosen by whoever sent the stream. Which streams exist comes from exit codes, the length from the
    /// packet listing and the silences from the filter's own output on stdout. The log is only shown to the user when something failed.
    /// </summary>
    internal async Task<AnalysisRun> AnalyseAsync(string ffmpeg, string file, SilenceCutOptions options, CancellationToken ct)
    {
        var firstAudio = await HasStreamAsync(ffmpeg, file, "0:a:0", ct).ConfigureAwait(false);
        if (firstAudio.Error != null) return new AnalysisRun(null, firstAudio.Error);
        if (!firstAudio.Exists)
        {
            // no sound track, or no media file at all
            var any = await HasStreamAsync(ffmpeg, file, "0", ct).ConfigureAwait(false);
            if (any.Error != null) return new AnalysisRun(null, any.Error);
            if (!any.Exists) return new AnalysisRun(null, "the file cannot be read: " + any.Log);
            return new AnalysisRun(new SilenceAnalysis(false, null, [], 0), null);
        }

        // the analysis listens to the first track only: a second one is reported, not analysed
        var secondAudio = await HasStreamAsync(ffmpeg, file, "0:a:1", ct).ConfigureAwait(false);
        if (secondAudio.Error != null) return new AnalysisRun(null, secondAudio.Error);
        if (secondAudio.Exists) return new AnalysisRun(new SilenceAnalysis(true, null, [], 2), null);

        var length = await LengthAsync(ffmpeg, file, ct).ConfigureAwait(false);
        if (length.Error != null) return new AnalysisRun(null, length.Error);
        if (length.Seconds is not { } total) return new AnalysisRun(null, "the length of the file is unknown");
        return await DetectAsync(ffmpeg, file, options.ThresholdDb, options.MinSeconds, total, ct).ConfigureAwait(false);
    }

    /// <summary>Finds the silences of at least <paramref name="minSeconds"/> in the only sound track of a file of <paramref name="total"/> seconds.</summary>
    private async Task<AnalysisRun> DetectAsync(string ffmpeg, string file, int thresholdDb, double minSeconds, double total, CancellationToken ct)
    {
        // "ametadata=mode=delete" first: tags that the file itself puts on its sound frames (chained Ogg does that) must never
        // reach the print filter, where a planted "lavfi.silence_start" would look like a real one
        var filter = string.Create(CultureInfo.InvariantCulture,
            $"ametadata=mode=delete,silencedetect=noise={thresholdDb}dB:d={minSeconds:0.###},ametadata=mode=print:file=-");
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "error", "-i", file, "-map", "0:a:0", "-vn", "-sn", "-dn",
            "-af", filter, "-f", "null", "-"];
        var run = await ProcessRunner.RunAsync(ffmpeg, args, StepTimeout, null, ct, job, lowPriority: true).ConfigureAwait(false);
        if (!run.Started) return new AnalysisRun(null, ProbeText.LastLine(run.StdErr, "ffmpeg could not start"));
        if (run.TimedOut) return new AnalysisRun(null, "the sound analysis took too long");
        if (!run.Success) return new AnalysisRun(null, "the sound could not be analysed: " + ProbeText.LastLine(run.StdErr, $"ffmpeg exit code {run.ExitCode}"));
        if (!SilenceEvents.TryParse(run.StdOut, total, out var silences))
            return new AnalysisRun(null, "the result of the sound analysis cannot be read");
        return new AnalysisRun(new SilenceAnalysis(true, total, silences, 1), null);
    }

    /// <param name="Error">Set when ffmpeg did not start or took too long: then nothing is known.</param>
    /// <param name="Log">ffmpeg's last log line, for the user only.</param>
    private readonly record struct StreamCheck(bool Exists, string? Error, string Log);

    /// <summary>
    /// Whether a stream exists, by the exit code alone: copying zero seconds of it to nowhere works only when it is there
    /// (measured with ffmpeg 9.1: exit 0, or -22 when the map matches nothing).
    /// </summary>
    private async Task<StreamCheck> HasStreamAsync(string ffmpeg, string file, string map, CancellationToken ct)
    {
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "error", "-i", file, "-map", map, "-c", "copy", "-t", "0", "-f", "null", "-"];
        var run = await ProcessRunner.RunAsync(ffmpeg, args, ProbeTimeout, null, ct, job, lowPriority: true).ConfigureAwait(false);
        if (!run.Started) return new StreamCheck(false, ProbeText.LastLine(run.StdErr, "ffmpeg could not start"), "");
        if (run.TimedOut) return new StreamCheck(false, "the file took too long to open", "");
        return new StreamCheck(run.ExitCode == 0, null, ProbeText.LastLine(run.StdErr, $"ffmpeg exit code {run.ExitCode}"));
    }

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(2);

    private readonly record struct Length(double? Seconds, string? Error);

    /// <summary>The end of the last picture or sound packet, from ffmpeg's packet listing (framecrc) on stdout.</summary>
    private async Task<Length> LengthAsync(string ffmpeg, string file, CancellationToken ct)
    {
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "error", "-i", file, "-map", "0:v?", "-map", "0:a?",
            "-c", "copy", "-f", "framecrc", "-"];
        var reader = new FrameCrcLength();
        var run = await ProcessRunner.RunAsync(ffmpeg, args, StepTimeout, null, ct, job, lowPriority: true, stdOutLine: reader.Feed)
            .ConfigureAwait(false);
        if (!run.Started) return new Length(null, ProbeText.LastLine(run.StdErr, "ffmpeg could not start"));
        if (run.TimedOut) return new Length(null, "measuring the length took too long");
        if (!run.Success) return new Length(null, "the length of the file cannot be measured: " + ProbeText.LastLine(run.StdErr, $"ffmpeg exit code {run.ExitCode}"));
        // to 10 ms, the precision ffmpeg shows a length with (the numbers the user sees stay the ones of earlier versions)
        var rounded = reader.Seconds is { } s ? Math.Round(s, 2, MidpointRounding.AwayFromZero) : 0;
        return new Length(rounded > 0 ? rounded : null, null);
    }

    // ---- cutting ----

    private bool PrepareTempFolder(string temp)
    {
        if (!RemoveTempFolder(temp)) return false;   // a leftover of an earlier run
        Directory.CreateDirectory(temp);
        return true;
    }

    /// <summary>Copies the parts to keep and joins them into <paramref name="result"/>. Returns the reason when it failed.</summary>
    private async Task<string?> CopyPartsAsync(string ffmpeg, string source, SilencePlan plan, string temp, string result,
        string extension, CancellationToken ct)
    {
        var faststart = extension == ".mp4";
        if (plan.Keep.Count == 1)
        {
            return await RunCopyAsync(ffmpeg, source, plan.Keep[0], plan.TotalSeconds, result, faststart, ct).ConfigureAwait(false);
        }

        var names = new List<string>();
        for (var i = 0; i < plan.Keep.Count; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"seg-{i:000}{extension}");
            var error = await RunCopyAsync(ffmpeg, source, plan.Keep[i], plan.TotalSeconds, Path.Combine(temp, name), false, ct).ConfigureAwait(false);
            if (error != null) return error;
            names.Add(name);
        }

        // only generated relative names go into the list
        var list = Path.Combine(temp, "list.txt");
        File.WriteAllLines(list, names.Select(n => $"file '{n}'"), new System.Text.UTF8Encoding(false));
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "warning", "-y", "-f", "concat", "-i", list,
            "-map", "0:v?", "-map", "0:a?", "-c", "copy"];
        if (faststart) args.AddRange(["-movflags", "+faststart"]);
        args.Add(result);
        var join = await ProcessRunner.RunAsync(ffmpeg, args, StepTimeout, null, ct, job, lowPriority: true).ConfigureAwait(false);
        return StepError(join, "the parts could not be joined");
    }

    /// <summary>One "ffmpeg -ss a -to b -i source -c copy out". The first part starts at 0 and the last one ends with the file, so those options are left out.</summary>
    private async Task<string?> RunCopyAsync(string ffmpeg, string source, TimeRange range, double total, string output, bool faststart, CancellationToken ct)
    {
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "warning", "-y"];
        if (range.Start > SilencePlan.Epsilon) args.AddRange(["-ss", Seconds(range.Start)]);
        if (range.End < total - 0.05) args.AddRange(["-to", Seconds(range.End)]);
        args.AddRange(["-i", source, "-map", "0:v?", "-map", "0:a?", "-c", "copy", "-avoid_negative_ts", "make_zero"]);
        if (faststart) args.AddRange(["-movflags", "+faststart"]);
        args.Add(output);
        var run = await ProcessRunner.RunAsync(ffmpeg, args, StepTimeout, null, ct, job, lowPriority: true).ConfigureAwait(false);
        return StepError(run, "a part could not be copied");
    }

    private static string? StepError(ProcessResult run, string what)
    {
        if (!run.Started) return ProbeText.LastLine(run.StdErr, "ffmpeg could not start");
        if (run.TimedOut) return what + ": it took too long";
        if (!run.Success) return $"{what}: " + ProbeText.LastLine(run.StdErr, $"ffmpeg exit code {run.ExitCode}");
        return null;
    }

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // ---- checking the new file ----

    /// <summary>Longest run of silence that may remain at a join: a margin on both sides plus the stretch back to the key frame.</summary>
    internal const double JoinSlackSeconds = 5;

    /// <summary>Picture and sound of the new file must end this close together.</summary>
    internal const double EndGapSeconds = 1;

    private readonly record struct Check(string? Error, double Duration);

    /// <summary>Everything that must be true before the original may be replaced.</summary>
    private async Task<Check> VerifyAsync(string ffmpeg, string source, string result, SilencePlan plan, SilenceCutOptions options, CancellationToken ct)
    {
        if (!File.Exists(result) || new FileInfo(result).Length == 0) return new Check("the new file was not written", 0);
        if (Path.GetExtension(result).Equals(".mkv", StringComparison.OrdinalIgnoreCase) && MatroskaCheck.Inspect(result) != MatroskaState.Finished)
            return new Check("the new file is not finished", 0);

        var run = await AnalyseAsync(ffmpeg, result, options, ct).ConfigureAwait(false);
        if (run.Error != null) return new Check("the new file could not be checked: " + run.Error, 0);
        var now = run.Analysis!;
        if (!now.HasAudio) return new Check("the new file has no sound", 0);
        if (now.AudioTracks != 1) return new Check("the new file has more than one sound track", 0);
        if (now.Duration is not { } duration) return new Check("the length of the new file is unknown", 0);

        // never clearly shorter than the parts to keep (a bit longer is fine: a part starts on the key frame before it)
        var kept = plan.KeptSeconds;
        if (duration < kept - (1 + 0.3 * plan.Keep.Count)) return new Check($"the new file is shorter than expected ({Math.Round(duration)} s instead of {Math.Round(kept)} s)", duration);
        // and it must really be shorter than the original
        if (duration > plan.TotalSeconds - plan.RemovedSeconds / 2) return new Check("the silence was not taken out", duration);

        // no silence may be left that should have been cut: only the margins at the joins are allowed
        var allowed = 2 * (SilencePlanner.MarginSeconds + JoinSlackSeconds);
        var left = now.Silences.FirstOrDefault(s => s.Length > allowed && s.Length >= options.MinSeconds);
        if (left.Length > 0) return new Check("there is still silence in the new file (the video may have too few key frames)", duration);

        // a picture that was there must still be there
        var pictureNow = await HasStreamAsync(ffmpeg, result, "0:v:0", ct).ConfigureAwait(false);
        if (pictureNow.Error != null) return new Check("the new file could not be checked: " + pictureNow.Error, duration);
        if (!pictureNow.Exists)
        {
            var pictureBefore = await HasStreamAsync(ffmpeg, source, "0:v:0", ct).ConfigureAwait(false);
            if (pictureBefore.Error != null || pictureBefore.Exists) return new Check("the new file has lost the picture", duration);
        }

        var gap = await EndGapAsync(ffmpeg, result, ct).ConfigureAwait(false);
        if (gap > EndGapSeconds)
        {
            // the original may be that way already: only a worse picture/sound gap than before counts
            var before = await EndGapAsync(ffmpeg, source, ct).ConfigureAwait(false);
            if (gap > before + 0.5) return new Check("picture and sound of the new file do not end together", duration);
        }
        return new Check(null, duration);
    }

    /// <summary>How far apart the last picture and the last sound of a file end. Zero when it cannot be measured or there is only one kind.</summary>
    internal async Task<double> EndGapAsync(string ffmpeg, string file, CancellationToken ct)
    {
        var video = await StreamEndAsync(ffmpeg, file, "0:v:0", ct).ConfigureAwait(false);
        var audio = await StreamEndAsync(ffmpeg, file, "0:a:0", ct).ConfigureAwait(false);
        return video is { } v && audio is { } a ? Math.Abs(v - a) : 0;
    }

    // a whole line of the "-progress" output on stdout (made by ffmpeg, no text of the file in it)
    private static readonly Regex OutTime = new(@"^out_time=(?<h>\d{1,9}):(?<m>\d{2}):(?<s>\d{2}(?:\.\d{1,9})?)\r?$",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>The time of the last packet of one stream, by copying only that stream to nowhere. Null when the stream does not exist.</summary>
    internal async Task<double?> StreamEndAsync(string ffmpeg, string file, string map, CancellationToken ct)
    {
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "error", "-progress", "pipe:1", "-i", file, "-map", map, "-c", "copy", "-f", "null", "-"];
        var run = await ProcessRunner.RunAsync(ffmpeg, args, StepTimeout, null, ct, job, lowPriority: true).ConfigureAwait(false);
        if (!run.Success) return null;
        var matches = OutTime.Matches(run.StdOut);
        if (matches.Count == 0) return null;
        var m = matches[^1];
        return double.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture) * 3600
             + double.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) * 60
             + double.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
    }
}
