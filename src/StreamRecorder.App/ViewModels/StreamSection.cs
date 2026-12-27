using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>The two sections of the streams list.</summary>
public enum StreamSection { Active, Offline }

/// <summary>Plain rules of the streams list and the listen bar. No UI types, so the tests can use this file as it is.</summary>
public static class StreamRules
{
    /// <summary>Error counts as active: the stream was seen live but could not be recorded, so the user must see it.</summary>
    public static StreamSection SectionOf(ChannelState state) => state switch
    {
        ChannelState.Live or ChannelState.Starting or ChannelState.Recording or ChannelState.Stopping or ChannelState.Error => StreamSection.Active,
        _ => StreamSection.Offline,
    };

    public static string SectionName(StreamSection section) => section == StreamSection.Active ? "Active" : "Offline";

    /// <summary>The name for assistive tools, for example "Active, 2 streams".</summary>
    public static string HeaderName(StreamSection section, int count) =>
        $"{SectionName(section)}, {count} {(count == 1 ? "stream" : "streams")}";

    /// <summary>The muted second text of the listen bar.</summary>
    public static string ListenSubText(ListenState state, string? detail) => state switch
    {
        ListenState.Starting => "Starting…",
        ListenState.Playing => "A few seconds behind live",
        ListenState.Waiting => "Stream paused, waiting…",
        _ => detail ?? "",
    };

    /// <summary>True while this channel is the one being listened to.</summary>
    public static bool IsListeningTo(ListenStatus status, Guid channelId) =>
        status.ChannelId == channelId && status.State != ListenState.Off;
}
