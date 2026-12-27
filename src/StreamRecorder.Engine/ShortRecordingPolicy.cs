using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>What the clean-up of short recordings does with one recording.</summary>
public enum ShortDecision
{
    Remove,
    KeepSwitchedOff,      // the clean-up is off for this stream
    KeepNotFinished,      // still recording, converting or not completed: never touched
    KeepUnknownDuration,  // the length is not known: never removed on a guess
    KeepLongEnough,
}

/// <summary>The rules of "remove recordings shorter than X minutes". Pure functions, no file access.</summary>
internal static class ShortRecordingPolicy
{
    public static int ClampMinutes(int minutes) => Math.Clamp(minutes, AppSettings.ShortMinutesLow, AppSettings.ShortMinutesHigh);

    /// <summary>The switch and the limit for one stream: its own override when it has one, else the global value. Used for new recordings.</summary>
    public static (bool Enabled, int Minutes) Resolve(AppSettings settings, Channel? channel) =>
        (channel?.RemoveShortOverride ?? settings.RemoveShortRecordings,
         ClampMinutes(channel?.ShortMinutesOverride ?? settings.ShortRecordingMinutes));

    /// <summary>
    /// For "Clean up now": the user asked for it, so the global switch does not matter. Only a stream that was switched off on purpose
    /// (its own override is "off") is left alone.
    /// </summary>
    public static (bool Enabled, int Minutes) ResolveForSweep(AppSettings settings, Channel? channel) =>
        (channel?.RemoveShortOverride != false, Resolve(settings, channel).Minutes);

    /// <summary>The decision for one recording. <paramref name="durationSeconds"/> is null, zero, negative or not a number when the length is unknown.</summary>
    public static ShortDecision Decide(bool enabled, int minutes, RecordingStatus status, bool busy, double? durationSeconds)
    {
        if (!enabled) return ShortDecision.KeepSwitchedOff;
        if (busy || status != RecordingStatus.Completed) return ShortDecision.KeepNotFinished;
        if (durationSeconds is not { } seconds || double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
            return ShortDecision.KeepUnknownDuration;
        return seconds < ClampMinutes(minutes) * 60.0 ? ShortDecision.Remove : ShortDecision.KeepLongEnough;
    }
}
