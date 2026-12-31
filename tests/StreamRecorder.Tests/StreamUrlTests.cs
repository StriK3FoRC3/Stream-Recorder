using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class StreamUrlTests
{
    private sealed class FakeCheck(bool? answer) : IStreamlinkUrlCheck
    {
        public List<string> Asked { get; } = [];
        public bool? CanHandle(string url) { Asked.Add(url); return answer; }
    }

    [Theory]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel")]
    [InlineData("rtspt://stream.vrcdn.live/live/pixel")]
    [InlineData("RTSP://STREAM.VRCDN.LIVE/live/pixel")]
    [InlineData("RTSPT://Stream.Vrcdn.Live/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel/")]
    [InlineData("rtsp://stream.vrcdn.live:554/live/pixel")]
    [InlineData("  rtsp://stream.vrcdn.live/live/pixel  ")]
    public void VrcdnAlternate_gives_the_http_form(string url)
    {
        var alternate = StreamUrl.VrcdnAlternate(url);
        Assert.Equal("https://stream.vrcdn.live/live/pixel.live.ts", alternate);
        Assert.NotNull(StreamUrl.Validate(alternate!));
    }

    [Fact]
    public void VrcdnAlternate_keeps_the_case_and_characters_of_the_name()
    {
        var name = "Dj_Be-an_9" + new string('x', 54);   // 64 characters
        Assert.Equal($"https://stream.vrcdn.live/live/{name}.live.ts", StreamUrl.VrcdnAlternate($"rtsp://stream.vrcdn.live/live/{name}"));
        Assert.Null(StreamUrl.VrcdnAlternate($"rtsp://stream.vrcdn.live/live/{name}x"));   // 65 characters
    }

    [Theory]
    [InlineData("rtsp://example.com/live/pixel")]
    [InlineData("rtsp://vrcdn.live/live/pixel")]
    [InlineData("rtsp://a.stream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live.example.com/live/pixel")]
    [InlineData("rtsp://example.com.stream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://notstream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://example.com/stream.vrcdn.live/live/pixel")]
    [InlineData("rtsps://stream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://user:pass@stream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://user@stream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live:8554/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel/extra")]
    [InlineData("rtsp://stream.vrcdn.live/other/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live")]
    [InlineData("rtsp://stream.vrcdn.live/live/")]
    [InlineData("rtsp://stream.vrcdn.live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel?x=1")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel?")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel#frag")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("rtsp://stream.vrcdn.live/live/pi.xel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pi%20xel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pi%xel")]
    [InlineData("rtsp://stream.vrcdn.live/live/..")]
    [InlineData("rtsp://stream.vrcdn.live./live/pixel")]
    [InlineData("rtsp://ſtream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://stream%2Evrcdn.live/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live@evil.example/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live\\@evil.example/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live\\pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel\\")]
    [InlineData("rtsp://stream.vrcdn.live/live/a%2Fb")]
    [InlineData("rtsp://stream.vrcdn.live/live/%62ean")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel%0A")]
    [InlineData("rtsp://stream.vrcdn.live/live/pixel%23")]
    [InlineData("rtsp://stream.vrcdn.live/foo/../live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/x/../pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/./pixel")]
    [InlineData("rtsp://stream.vrcdn.live/live/ｐixel")]
    [InlineData("http://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("https://stream.vrcdn.live/live/pixel.live.ts")]
    [InlineData("srt://stream.vrcdn.live/live/pixel")]
    [InlineData("")]
    [InlineData("not a link")]
    public void VrcdnAlternate_gives_null_for_everything_else(string url) => Assert.Null(StreamUrl.VrcdnAlternate(url));

    [Theory]
    [InlineData("http://example.com/a.ts")]
    [InlineData("https://example.com/a")]
    [InlineData("rtsp://example.com/live/x")]
    [InlineData("rtsps://example.com/live/x")]
    [InlineData("rtspt://stream.vrcdn.live/live/pixel")]
    [InlineData("rtmp://example.com/app/key")]
    [InlineData("rtmps://example.com/app/key")]
    [InlineData("srt://example.com:9000")]
    [InlineData("  HTTPS://Example.com/a  ")]
    public void Validate_accepts_allowed_links(string url) => Assert.NotNull(StreamUrl.Validate(url));

    [Theory]
    [InlineData("file:///c:/secret.txt")]
    [InlineData("concat:a.ts|b.ts")]
    [InlineData("pipe:0")]
    [InlineData("example.com/stream")]
    [InlineData("ftp://example.com/a")]
    [InlineData("C:\\video\\a.ts")]
    public void Validate_rejects_other_link_types(string url)
    {
        var ex = Assert.Throws<UserInputException>(() => StreamUrl.Validate(url));
        Assert.Equal("This link type is not supported.", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://")]
    [InlineData("http:///path")]
    [InlineData("https://exa mple.com/a")]
    [InlineData("http://example.com/a\nb")]
    [InlineData("http://example.com/a\u0007b")]
    public void Validate_rejects_broken_links(string url) =>
        Assert.Throws<UserInputException>(() => StreamUrl.Validate(url));

    [Theory]
    [InlineData("srt://0.0.0.0:9000?mode=listener")]
    [InlineData("srt://127.0.0.1:9000?latency=200&mode=rendezvous")]
    [InlineData("srt://example.com:9000?mode=")]
    [InlineData("srt://example.com:9000?mode")]
    [InlineData("srt://example.com:9000?x#&mode=listener")]
    [InlineData("srt://example.com:9000?mode=caller&MODE=listener")]
    public void Validate_rejects_srt_links_that_would_listen(string url)
    {
        var ex = Assert.Throws<UserInputException>(() => StreamUrl.Validate(url));
        Assert.Equal("Only SRT links in caller mode are supported.", ex.Message);
    }

    [Theory]
    [InlineData("srt://example.com:9000?mode=caller&latency=200")]
    [InlineData("srt://example.com:9000?streamid=abc")]
    [InlineData("https://example.com/a?mode=listener")]
    public void Validate_accepts_srt_caller_links_and_mode_elsewhere(string url) => Assert.NotNull(StreamUrl.Validate(url));

    [Theory]
    [InlineData("rtsp://user:my pass@cam/x")]
    [InlineData("rtsp://my user:pw@cam")]
    [InlineData("rtsp://user:my pass@cam?x=1")]
    public void Validate_rejects_a_space_in_credentials_that_Mask_could_not_hide(string url)
    {
        var ex = Assert.Throws<UserInputException>(() => StreamUrl.Validate(url));
        Assert.Contains("%20", ex.Message);
    }

    [Fact]
    public void Credentials_with_an_escaped_space_are_accepted_and_masked()
    {
        Assert.NotNull(StreamUrl.Validate("rtsp://user:my%20pass@cam/x"));
        Assert.Equal("rtsp://***@cam/x: 401", StreamUrl.Mask("rtsp://user:my%20pass@cam/x: 401"));
    }

    [Fact]
    public void Validate_rejects_links_over_2000_characters()
    {
        Assert.NotNull(StreamUrl.Validate("http://example.com/" + new string('a', 1970)));
        Assert.Throws<UserInputException>(() => StreamUrl.Validate("http://example.com/" + new string('a', 1990)));
    }

    [Theory]
    [InlineData("HTTPS://Stream.VRCDN.live/live/Moonwave.live.ts/", "https://stream.vrcdn.live/live/Moonwave.live.ts")]
    [InlineData("rtspt://stream.vrcdn.live/live/pixel", "rtsp://stream.vrcdn.live/live/pixel")]
    [InlineData("rtsp://stream.vrcdn.live:554/live/pixel", "rtsp://stream.vrcdn.live/live/pixel")]
    [InlineData("https://example.com/", "https://example.com")]
    [InlineData("https://example.com", "https://example.com")]
    [InlineData("srt://Example.com:9000", "srt://example.com:9000")]
    [InlineData("https://example.com/a?x=1#frag", "https://example.com/a?x=1")]
    public void Normalize_gives_one_form(string input, string expected) =>
        Assert.Equal(expected, StreamUrl.Normalize(input));

    [Fact]
    public void Normalize_makes_rtspt_and_rtsp_equal() =>
        Assert.Equal(StreamUrl.Normalize("rtsp://x.vrcdn.live/live/a"), StreamUrl.Normalize("RTSPT://X.vrcdn.live/live/a/"));

    [Fact]
    public void ToFfmpegUrl_rewrites_rtspt()
    {
        Assert.Equal("rtsp://h/live/a", StreamUrl.ToFfmpegUrl("rtspt://h/live/a"));
        Assert.Equal("https://h/a", StreamUrl.ToFfmpegUrl(" https://h/a "));
    }

    [Theory]
    [InlineData("https://twitch.tv/foo", RecorderChoice.Auto, SourceKind.Page)]
    [InlineData("https://www.twitch.tv/foo", RecorderChoice.Auto, SourceKind.Page)]
    [InlineData("https://www.youtube.com/@name/live", RecorderChoice.Auto, SourceKind.Page)]
    [InlineData("https://youtu.be/abc", RecorderChoice.Auto, SourceKind.Page)]
    [InlineData("https://kick.com/foo", RecorderChoice.Auto, SourceKind.Page)]
    [InlineData("https://nottwitch.tv/foo.ts", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("https://stream.vrcdn.live/live/a.live.ts", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("https://vrcdn.live/anything", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("https://example.com/live/index.m3u8", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("https://example.com/a.MP4", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("rtsp://example.com/a", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("srt://example.com:1", RecorderChoice.Auto, SourceKind.Direct)]
    [InlineData("https://twitch.tv/foo", RecorderChoice.Ffmpeg, SourceKind.Direct)]
    [InlineData("https://example.com/a.ts", RecorderChoice.Streamlink, SourceKind.Page)]
    public void Classify_follows_the_spec(string url, RecorderChoice recorder, SourceKind expected) =>
        Assert.Equal(expected, StreamUrl.Classify(url, recorder));

    [Fact]
    public void Classify_asks_streamlink_for_other_pages_and_uses_the_answer()
    {
        var yes = new FakeCheck(true);
        Assert.Equal(SourceKind.Page, StreamUrl.Classify("https://example.com/watch/me", RecorderChoice.Auto, yes));
        Assert.Equal(["https://example.com/watch/me"], yes.Asked);

        Assert.Equal(SourceKind.Direct, StreamUrl.Classify("https://example.com/watch/me", RecorderChoice.Auto, new FakeCheck(false)));
        Assert.Equal(SourceKind.Direct, StreamUrl.Classify("https://example.com/watch/me", RecorderChoice.Auto, new FakeCheck(null)));
        Assert.Equal(SourceKind.Direct, StreamUrl.Classify("https://example.com/watch/me", RecorderChoice.Auto, null));
    }

    [Fact]
    public void Classify_does_not_ask_streamlink_for_known_links()
    {
        var check = new FakeCheck(true);
        StreamUrl.Classify("https://twitch.tv/a", RecorderChoice.Auto, check);
        StreamUrl.Classify("https://x.vrcdn.live/a", RecorderChoice.Auto, check);
        StreamUrl.Classify("rtsp://x/a", RecorderChoice.Auto, check);
        Assert.Empty(check.Asked);
    }

    [Theory]
    [InlineData("rtsp://stream.vrcdn.live/live/a", "VRCDN · RTSP")]
    [InlineData("rtspt://stream.vrcdn.live/live/a", "VRCDN · RTSP")]
    [InlineData("https://stream.vrcdn.live/live/a.live.ts", "VRCDN · MPEG-TS")]
    [InlineData("https://www.twitch.tv/foo", "Twitch")]
    [InlineData("https://youtube.com/@foo", "YouTube")]
    [InlineData("https://youtu.be/x", "YouTube")]
    [InlineData("https://kick.com/foo", "Kick")]
    [InlineData("https://Example.com/a.ts", "example.com · HTTPS")]
    [InlineData("srt://host.example:9000", "host.example · SRT")]
    public void Label_names_the_source(string url, string expected) =>
        Assert.Equal(expected, StreamUrl.Label(url));

    [Fact]
    public void Describe_reports_kind_and_recorder_without_throwing()
    {
        var ok = StreamUrl.Describe("rtspt://stream.vrcdn.live/live/a", RecorderChoice.Auto);
        Assert.Equal(new LinkInfo(true, null, "VRCDN · RTSP", SourceKind.Direct, "FFmpeg"), ok);

        var page = StreamUrl.Describe("https://twitch.tv/foo", RecorderChoice.Auto);
        Assert.Equal(("Twitch", SourceKind.Page, "Streamlink"), (page.Label, page.Kind, page.RecorderName));

        var bad = StreamUrl.Describe("file:///x", RecorderChoice.Auto);
        Assert.False(bad.IsValid);
        Assert.Equal("This link type is not supported.", bad.Error);

        Assert.False(StreamUrl.Describe("rtsp://host/a", RecorderChoice.Streamlink).IsValid);
        Assert.False(StreamUrl.Describe(null!, RecorderChoice.Auto).IsValid);
    }

    [Theory]
    [InlineData("https://www.twitch.tv/alice", "alice", false)]
    [InlineData("https://www.twitch.tv/alice/videos", "alice", false)]
    [InlineData("https://kick.com/alice/clips", "alice", false)]
    [InlineData("https://www.twitch.tv/alice/ABOUT", "alice", false)]
    [InlineData("https://www.twitch.tv/popout/alice/chat", "popout", true)]
    [InlineData("https://www.twitch.tv/alice/v/123", "alice", true)]
    [InlineData("https://www.twitch.tv/videos/123", "videos", true)]
    [InlineData("https://www.youtube.com/alice/videos", "alice", true)]
    public void A_channel_sub_page_is_no_kind_of_page(string link, string name, bool expected) =>
        Assert.Equal(expected, StreamUrl.IsKindOfPage(new Uri(link), name));

    [Theory]
    [InlineData("rtsp://user:secret@host/live/a", "rtsp://***@host/live/a")]
    [InlineData("failed https://me:pw@host.example/a.ts after 3 s", "failed https://***@host.example/a.ts after 3 s")]
    [InlineData("rtsp://host/live/a", "rtsp://host/live/a")]
    [InlineData("mail me@example.com", "mail me@example.com")]
    [InlineData("http://user:p@ss@host/live/a", "http://***@host/live/a")]
    [InlineData("http://user:p/w@host/live/a", "http://***@host/live/a")]
    [InlineData("https://www.youtube.com/@SomeOne/live", "https://www.youtube.com/@SomeOne/live")]
    public void Mask_hides_credentials(string text, string expected) =>
        Assert.Equal(expected, StreamUrl.Mask(text));

    [Theory]
    [InlineData("https://stream.vrcdn.live/live/moonwave.live.ts", "moonwave")]
    [InlineData("rtsp://stream.vrcdn.live/live/velvetpaws", "velvetpaws")]
    [InlineData("https://www.twitch.tv/SomeOne", "SomeOne")]
    [InlineData("https://www.youtube.com/@SomeOne/live", "SomeOne")]
    [InlineData("https://www.youtube.com/channel/UC123", "UC123")]
    [InlineData("https://kick.com/foo", "foo")]
    [InlineData("https://example.com/a/b.ts", "example.com")]
    [InlineData("https://twitch.tv/", "twitch.tv")]
    public void DeriveName_follows_the_spec(string url, string expected) =>
        Assert.Equal(expected, StreamUrl.DeriveName(url));
}
