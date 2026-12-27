using StreamRecorder.App.ViewModels;
using StreamRecorder.Core;

namespace StreamRecorder.Tests;

/// <summary>The plain rules behind the Streams tab sections and the listen bar.</summary>
public class StreamRulesTests
{
    [Theory]
    [InlineData(ChannelState.Live, StreamSection.Active)]
    [InlineData(ChannelState.Starting, StreamSection.Active)]
    [InlineData(ChannelState.Recording, StreamSection.Active)]
    [InlineData(ChannelState.Stopping, StreamSection.Active)]
    [InlineData(ChannelState.Error, StreamSection.Active)]
    [InlineData(ChannelState.Offline, StreamSection.Offline)]
    [InlineData(ChannelState.Unknown, StreamSection.Offline)]
    public void Section_of_state(ChannelState state, StreamSection expected) =>
        Assert.Equal(expected, StreamRules.SectionOf(state));

    [Fact]
    public void Every_state_has_a_section()
    {
        foreach (var state in Enum.GetValues<ChannelState>())
            Assert.True(Enum.IsDefined(StreamRules.SectionOf(state)));
    }

    [Theory]
    [InlineData(StreamSection.Active, 2, "Active, 2 streams")]
    [InlineData(StreamSection.Active, 1, "Active, 1 stream")]
    [InlineData(StreamSection.Offline, 0, "Offline, 0 streams")]
    public void Header_name(StreamSection section, int count, string expected) =>
        Assert.Equal(expected, StreamRules.HeaderName(section, count));

    [Theory]
    [InlineData(ListenState.Starting, null, "Starting…")]
    [InlineData(ListenState.Playing, null, "A few seconds behind live")]
    [InlineData(ListenState.Waiting, null, "Stream paused, waiting…")]
    [InlineData(ListenState.Off, "FFmpeg not found", "FFmpeg not found")]
    [InlineData(ListenState.Off, null, "")]
    public void Listen_sub_text(ListenState state, string? detail, string expected) =>
        Assert.Equal(expected, StreamRules.ListenSubText(state, detail));

    [Fact]
    public void Only_the_listened_channel_is_listening()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.True(StreamRules.IsListeningTo(new ListenStatus(a, ListenState.Playing, null), a));
        Assert.True(StreamRules.IsListeningTo(new ListenStatus(a, ListenState.Waiting, null), a));
        Assert.False(StreamRules.IsListeningTo(new ListenStatus(a, ListenState.Playing, null), b));
        Assert.False(StreamRules.IsListeningTo(new ListenStatus(a, ListenState.Off, "x"), a));
        Assert.False(StreamRules.IsListeningTo(new ListenStatus(null, ListenState.Off, null), a));
    }
}
