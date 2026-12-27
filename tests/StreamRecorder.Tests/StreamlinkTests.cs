using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class StreamlinkJsonTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Live_has_streams_and_a_title() =>
        Assert.Equal(new ProbeResult(true, "Live", "Friday night set"), StreamlinkJson.Parse(Fixture("streamlink-live.json")));

    [Fact]
    public void Offline_is_not_live_and_the_error_is_the_detail_without_the_link()
    {
        var result = StreamlinkJson.Parse(Fixture("streamlink-offline.json"));
        Assert.False(result.IsLive);
        Assert.StartsWith("No playable streams found", result.Detail);

        // the real answer carries the link
        var real = StreamlinkJson.Parse("""{"error":"No playable streams found on this URL: https://www.twitch.tv/someone"}""");
        Assert.Equal("No playable streams found on this URL", real.Detail);
    }

    [Fact]
    public void Unsupported_site_is_not_live() =>
        Assert.StartsWith("No plugin can handle URL", StreamlinkJson.Parse(Fixture("streamlink-unsupported.json")).Detail);

    [Fact]
    public void Live_without_a_title_has_no_title() =>
        Assert.Equal(new ProbeResult(true, "Live", null), StreamlinkJson.Parse("""{"streams":{"best":{"type":"hls"}}}"""));

    [Theory]
    [InlineData("""{"streams":{}}""")]
    [InlineData("""{"streams":null}""")]
    [InlineData("""{"streams":[1]}""")]
    [InlineData("""{"plugin":"twitch"}""")]
    public void Without_streams_it_is_not_live(string json) => Assert.False(StreamlinkJson.Parse(json).IsLive);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    [InlineData("\"text\"")]
    [InlineData("{\"streams\":")]
    [InlineData("\0\0\0")]
    public void Garbage_is_not_live_and_never_throws(string? json) => Assert.False(StreamlinkJson.Parse(json).IsLive);

    [Fact]
    public void A_long_error_is_shortened()
    {
        var result = StreamlinkJson.Parse("{\"error\":\"" + new string('x', 500) + "\"}");
        Assert.True(result.Detail.Length <= 120);
    }
}
