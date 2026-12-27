using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>StreamUrl.Identity: which links are the same stream (duplicate check only), and which must stay different.</summary>
public class StreamIdentityTests
{
    private static string Id(string url) => StreamUrl.Identity(url);

    private static bool Same(string a, string b) => string.Equals(Id(a), Id(b), StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("rtspt://stream.vrcdn.live/live/pixel", "https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel/", "http://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("RTSP://Stream.VRCDN.live:554/live/Pixel", "HTTPS://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("http://stream.vrcdn.live/live/pixel.live.ts", "https://stream.vrcdn.live:443/live/pixel.live.ts")]
    [InlineData("https://x.example/a.ts", "http://x.example/a.ts")]
    [InlineData("https://x.example:443/a.ts/", "http://X.example:80/a.ts")]
    [InlineData("https://twitch.tv/Pixel", "http://www.twitch.tv/pixel?ref=a")]
    [InlineData("https://m.twitch.tv/pixel", "https://twitch.tv/pixel/")]
    [InlineData("https://kick.com/pixel?x=1", "https://www.kick.com/pixel")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=5", "https://m.youtube.com/live/dQw4w9WgXcQ")]
    [InlineData("https://youtube.com/watch?v=dQw4w9WgXcQ&t=30s", "https://www.youtube.com/live/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/@LofiGirl", "https://youtube.com/@lofigirl/live")]
    [InlineData("https://www.youtube.com/@LofiGirl/streams", "http://m.youtube.com/@LofiGirl")]
    public void Same_stream_in_other_forms_has_one_identity(string a, string b) => Assert.True(Same(a, b), $"{Id(a)} vs {Id(b)}");

    [Theory]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "rtsp://stream.vrcdn.live/live/pixels")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "https://stream.vrcdn.live/live/pixels.live.ts")]
    [InlineData("https://stream.vrcdn.live/live/pixel.live.ts", "https://stream.vrcdn.live/live/pixel2.live.ts")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "rtsp://other.vrcdn.live/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "https://stream.vrcdn.live.evil.example/live/pixel.live.ts")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "rtsp://stream.vrcdn.live:8554/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live:8554/live/pixel", "https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel", "rtsp://stream.vrcdn.live/live/pixel?x=1")]
    [InlineData("https://stream.vrcdn.live/live/pixel.live.ts", "https://stream.vrcdn.live/live/pixel.live.ts?token=1")]
    [InlineData("rtsp://u:p@stream.vrcdn.live/live/pixel", "https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("https://stream.vrcdn.live:8443/live/pixel.live.ts", "https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("rtsps://stream.vrcdn.live/live/pixel", "https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("https://x.example/a.ts", "https://y.example/a.ts")]
    [InlineData("https://x.example:8080/a.ts", "http://x.example:8080/a.ts")]
    [InlineData("https://x.example:8080/a.ts", "https://x.example/a.ts")]
    [InlineData("https://x.example/a.ts", "https://x.example/b.ts")]
    [InlineData("https://x.example/a.ts", "https://x.example/a.ts?k=1")]
    [InlineData("https://twitch.tv/pixel", "https://twitch.tv/pixels")]
    [InlineData("https://twitch.tv/pixel", "https://kick.com/pixel")]
    [InlineData("https://twitch.tv/pixel", "https://twitch.tv:8443/pixel")]
    [InlineData("https://notwitch.tv/pixel", "https://twitch.tv/pixel")]
    [InlineData("https://twitch.tv/pixel/about", "https://twitch.tv/pixel")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://youtu.be/dQw4w9WgXcR")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://youtu.be/dqw4w9wgxcq")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dqw4w9wgxcq")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/live/dqw4w9wgxcq")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=aaaaaaaaaaa")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&v=aaaaaaaaaaa", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/@LofiGirl", "https://www.youtube.com/@LofiBoy")]
    [InlineData("https://www.youtube.com/@LofiGirl", "https://www.youtube.com/@LofiGirl/videos")]
    [InlineData("https://www.youtube.com/@LofiGirl", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public void Different_streams_keep_different_identities(string a, string b) => Assert.False(Same(a, b), $"{Id(a)} vs {Id(b)}");

    [Fact]
    public void A_youtube_video_id_is_compared_with_case()
    {
        Assert.NotEqual(Id("https://youtu.be/dQw4w9WgXcQ"), Id("https://youtu.be/DQW4W9WGXCQ"), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Normalize_is_unchanged()
    {
        Assert.Equal("rtsp://stream.vrcdn.live/live/pixel", StreamUrl.Normalize("rtspt://Stream.vrcdn.live:554/live/pixel/"));
        Assert.Equal("http://x.example/a.ts", StreamUrl.Normalize("http://x.example/a.ts/"));
        Assert.NotEqual(StreamUrl.Normalize("http://x.example/a.ts"), StreamUrl.Normalize("https://x.example/a.ts"));
    }

    [Fact]
    public void Identity_rejects_what_normalize_rejects()
    {
        Assert.Throws<UserInputException>(() => StreamUrl.Identity("ftp://x/y"));
        Assert.Throws<UserInputException>(() => StreamUrl.Identity(""));
    }

    // ---- LinkParser ----

    [Fact]
    public void Parser_counts_other_forms_of_a_known_stream_as_duplicates()
    {
        var result = LinkParser.Parse(
            "A\thttps://stream.vrcdn.live/live/pixel.live.ts\n" +
            "B\thttps://stream.vrcdn.live/live/other.live.ts\n" +
            "C\trtspt://stream.vrcdn.live/live/other\n" +
            "D\thttps://youtu.be/dQw4w9WgXcQ\n" +
            "E\thttps://www.youtube.com/watch?v=dqw4w9wgxcq\n", ["rtsp://stream.vrcdn.live/live/pixel"]);

        Assert.Equal(["B", "D", "E"], result.Links.Select(l => l.Name));
        Assert.Equal(2, result.Duplicates);
    }

    // ---- engine ----

    private const string Rtsp = "rtsp://stream.vrcdn.live/live/pixel";
    private const string Ts = "https://stream.vrcdn.live/live/pixel.live.ts";

    [Fact]
    public async Task Add_refuses_another_form_of_a_stream_in_the_list_with_its_own_message()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        engine.AddChannel("Pixel", Rtsp, true, RecorderChoice.Auto);

        var other = Assert.Throws<UserInputException>(() => engine.AddChannel("Pixel 2", Ts, true, RecorderChoice.Auto));
        Assert.Equal("This stream is already in your list as \"Pixel\".", other.Message);
        var same = Assert.Throws<UserInputException>(() => engine.AddChannel("Pixel 2", "RTSP://stream.vrcdn.live/live/pixel/", true, RecorderChoice.Auto));
        Assert.Equal("This link is already in your list as \"Pixel\".", same.Message);
        Assert.Single(engine.Channels);
    }

    [Fact]
    public async Task The_same_name_with_a_different_stream_is_allowed()
    {
        await using var kit = new EngineKit();
        kit.Engine.AddChannel("Pixel", Rtsp, true, RecorderChoice.Auto);
        kit.Engine.AddChannel("pixel", "rtsp://stream.vrcdn.live/live/pixel2", true, RecorderChoice.Auto);
        Assert.Equal(2, kit.Engine.Channels.Count);
    }

    [Fact]
    public async Task Import_skips_another_form_of_a_stream_in_the_list_and_inside_the_text()
    {
        await using var kit = new EngineKit();
        kit.Engine.AddChannel("Pixel", Rtsp, true, RecorderChoice.Auto);

        var result = kit.Engine.ImportLinks("X\t" + Ts + "\nY\thttps://youtu.be/dQw4w9WgXcQ\nZ\thttps://www.youtube.com/live/dQw4w9WgXcQ\n");
        Assert.Equal(1, result.Added);
        Assert.Equal(2, result.Duplicates);
        Assert.Equal(["Pixel", "Y"], kit.Engine.Channels.Select(c => c.Name));
    }

    [Fact]
    public async Task Update_checks_only_when_the_identity_changes()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var a = engine.AddChannel("A", Rtsp, true, RecorderChoice.Auto);
        var b = engine.AddChannel("B", "rtsp://stream.vrcdn.live/live/other", true, RecorderChoice.Auto);

        // a list that already holds such a pair (hand-edited channels.json) must still allow renaming and the Auto switch
        await engine.DisposeAsync();
        var file = Path.Combine(kit.Paths.Data, "channels.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("rtsp://stream.vrcdn.live/live/other", Ts));
        var second = kit.Create();
        var pair = second.Channels.First(c => c.Name == "B");
        Assert.Equal(Ts, pair.Url);

        second.UpdateChannel(pair with { Name = "B renamed", AutoRecord = false });
        second.UpdateChannel(pair with { Name = "B renamed", AutoRecord = true });
        Assert.Equal("B renamed", second.Channels.First(c => c.Id == b.Id).Name);

        // but a real change to a duplicate is refused
        var c = second.AddChannel("C", "rtsp://stream.vrcdn.live/live/c", true, RecorderChoice.Auto);
        var refused = Assert.Throws<UserInputException>(() => second.UpdateChannel(c with { Url = "http://stream.vrcdn.live/live/pixel.live.ts" }));
        Assert.Contains("already in your list as \"A\"", refused.Message);
        Assert.Equal(a.Id, second.Channels.First(x => x.Name == "A").Id);
    }
}
