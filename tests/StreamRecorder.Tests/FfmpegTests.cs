using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class FfmpegArgsTests
{
    [Fact]
    public void Record_http_matches_the_spec()
    {
        Assert.Equal(
        [
            "-hide_banner", "-nostats", "-loglevel", "info", "-progress", "pipe:1", "-stats_period", "1",
            "-rw_timeout", "15000000", "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "15",
            "-fflags", "+genpts", "-i", "https://h/live/a.live.ts",
            "-map", "0:v?", "-map", "0:a?", "-c", "copy", "-f", "matroska", @"C:\rec\a.mkv",
        ], FfmpegArgs.Record("https://h/live/a.live.ts", @"C:\rec\a.mkv", OutputFormat.Mkv));
    }

    [Fact]
    public void Record_rtspt_is_rtsp_over_tcp()
    {
        var args = FfmpegArgs.Record("rtspt://h/live/a", "a.mkv", OutputFormat.Mkv);
        Assert.Equal("rtsp://h/live/a", args[args.IndexOf("-i") + 1]);
        Assert.Equal(["-rtsp_transport", "tcp", "-timeout", "15000000"], args.GetRange(args.IndexOf("-rtsp_transport"), 4));
    }

    [Theory]
    [InlineData("rtmp://h/a/b")]
    [InlineData("rtmps://h/a/b")]
    [InlineData("srt://h:9000")]
    [InlineData("https://h/a.ts")]
    public void Record_uses_rw_timeout_for_other_links(string url)
    {
        var args = FfmpegArgs.Record(url, "a.mkv", OutputFormat.Mkv);
        Assert.Equal("-rw_timeout", args[args.IndexOf("-rw_timeout")]);
        Assert.Equal("15000000", args[args.IndexOf("-rw_timeout") + 1]);
        Assert.DoesNotContain("-rtsp_transport", args);
    }

    [Theory]
    [InlineData(OutputFormat.Mkv, "matroska")]
    [InlineData(OutputFormat.Mp4, "matroska")]
    [InlineData(OutputFormat.Ts, "mpegts")]
    public void Record_container_depends_on_the_format(OutputFormat format, string container)
    {
        var args = FfmpegArgs.Record("https://h/a.ts", "out", format);
        Assert.Equal(container, args[args.IndexOf("-f") + 1]);
    }

    [Fact]
    public void Record_never_re_encodes_or_uses_forbidden_flags()
    {
        var args = FfmpegArgs.Record("rtsp://h/a", "a.mkv", OutputFormat.Mkv);
        Assert.Equal("copy", args[args.IndexOf("-c") + 1]);
        Assert.DoesNotContain("-copyts", args);
        Assert.DoesNotContain("-nostdin", args);
        Assert.DoesNotContain(args, a => a.StartsWith("-reconnect"));   // rtsp has none
    }

    [Theory]
    [InlineData("http://h/live/a.live.ts")]
    [InlineData("https://h/live/a.live.ts")]
    [InlineData("HTTPS://h/live/a.live.ts")]
    public void Record_reconnects_http_links_in_the_same_file(string url)
    {
        var args = FfmpegArgs.Record(url, "a.mkv", OutputFormat.Mkv);
        Assert.Equal(["-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "15"],
            args.GetRange(args.IndexOf("-reconnect"), 6));
        // when the stream ends the recording must end: no reconnect at the end of the stream, none on an HTTP error status
        Assert.DoesNotContain("-reconnect_at_eof", args);
        Assert.DoesNotContain("-reconnect_on_http_error", args);
        Assert.DoesNotContain("-reconnect_on_network_error", args);
        Assert.True(args.IndexOf("-reconnect") < args.IndexOf("-i"));   // an input option
    }

    [Theory]
    [InlineData("rtsp://h/live/a")]
    [InlineData("rtspt://h/live/a")]
    [InlineData("rtsps://h/live/a")]
    [InlineData("rtmp://h/a/b")]
    [InlineData("rtmps://h/a/b")]
    [InlineData("srt://h:9000")]
    public void Record_has_no_reconnect_options_for_the_other_schemes(string url)
    {
        Assert.DoesNotContain(FfmpegArgs.Record(url, "a.mkv", OutputFormat.Mkv), a => a.StartsWith("-reconnect"));
    }

    [Theory]
    [InlineData("https://h/live/a.live.ts")]
    [InlineData("http://h/a.ts")]
    public void The_check_and_listen_calls_have_no_reconnect_options(string url)
    {
        // a check on a dead link must fail at once, and listening reads a file, not the network
        Assert.DoesNotContain(FfmpegArgs.Probe(url), a => a.StartsWith("-reconnect"));
        Assert.DoesNotContain(FfmpegArgs.Listen(ListenContainer.Matroska), a => a.StartsWith("-reconnect"));
        Assert.DoesNotContain(FfmpegArgs.Listen(ListenContainer.MpegTs), a => a.StartsWith("-reconnect"));
    }

    [Fact]
    public void Record_keeps_a_path_with_spaces_as_one_argument()
    {
        var args = FfmpegArgs.Record("https://h/a.ts", @"C:\My Recordings\DJ Foo - 2026-12-13 21-04-10.mkv", OutputFormat.Mkv);
        Assert.Equal(@"C:\My Recordings\DJ Foo - 2026-12-13 21-04-10.mkv", args[^1]);
    }

    [Fact]
    public void Probe_matches_the_spec_with_8_second_timeouts()
    {
        Assert.Equal(
        [
            "-hide_banner", "-loglevel", "error", "-rtsp_transport", "tcp", "-timeout", "8000000",
            "-i", "rtsp://h/a", "-t", "0.5", "-map", "0", "-c", "copy", "-f", "null", "-",
        ], FfmpegArgs.Probe("rtspt://h/a"));
    }

    [Fact]
    public void ConvertToMp4_adds_the_hevc_tag_only_for_hevc()
    {
        var plain = FfmpegArgs.ConvertToMp4("in.mkv", "out.part.mp4", hevc: false);
        var hevc = FfmpegArgs.ConvertToMp4("in.mkv", "out.part.mp4", hevc: true);

        Assert.Equal(["-hide_banner", "-loglevel", "warning", "-y", "-i", "in.mkv", "-map", "0:v?", "-map", "0:a?", "-c", "copy",
            "-movflags", "+faststart", "out.part.mp4"], plain);
        Assert.Equal(["-tag:v", "hvc1"], hevc.GetRange(hevc.Count - 3, 2));
        Assert.Equal("out.part.mp4", hevc[^1]);
    }

    [Fact]
    public void Remux_and_HevcCheck_are_plain()
    {
        Assert.Equal(["-hide_banner", "-loglevel", "warning", "-y", "-i", "a.ts", "-map", "0:v?", "-map", "0:a?", "-c", "copy", "a.part.mkv"],
            FfmpegArgs.Remux("a.ts", "a.part.mkv"));
        Assert.Equal(["-hide_banner", "-i", "a.mkv"], FfmpegArgs.HevcCheck("a.mkv"));
    }
}

public class FfmpegProgressParserTests
{
    private static List<FfmpegProgress> Feed(string text)
    {
        var parser = new FfmpegProgressParser();
        return text.Split('\n').Select(l => parser.Feed(l.TrimEnd('\r'))).OfType<FfmpegProgress>().ToList();
    }

    [Fact]
    public void Reads_a_block_and_ends_on_progress_line()
    {
        var blocks = Feed(
            "frame=150\nfps=30.00\nstream_0_0_q=-1.0\nbitrate=5823.4kbits/s\ntotal_size=3642880\n" +
            "out_time_us=5000000\nout_time_ms=5000000\nout_time=00:00:05.000000\ndup_frames=0\ndrop_frames=0\nspeed=1.0x\nprogress=continue\n");

        var block = Assert.Single(blocks);
        Assert.Equal(3642880, block.TotalSize);
        Assert.Equal(TimeSpan.FromSeconds(5), block.Duration);
        Assert.Equal(5823.4, block.BitrateKbps);
        Assert.False(block.Ended);
    }

    [Fact]
    public void Handles_na_values_and_the_end_block()
    {
        var blocks = Feed(
            "bitrate=N/A\ntotal_size=N/A\nout_time_us=N/A\nprogress=continue\n" +
            "bitrate=  800.0kbits/s\ntotal_size=1000\nout_time_us=1500000\nprogress=end\n");

        Assert.Equal(2, blocks.Count);
        Assert.Null(blocks[0].TotalSize);
        Assert.Null(blocks[0].Duration);
        Assert.Null(blocks[0].BitrateKbps);
        Assert.False(blocks[0].Ended);
        Assert.Equal(800.0, blocks[1].BitrateKbps);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), blocks[1].Duration);
        Assert.True(blocks[1].Ended);
    }

    [Fact]
    public void Values_do_not_leak_into_the_next_block()
    {
        var blocks = Feed("total_size=500\nprogress=continue\nprogress=continue\n");
        Assert.Equal(500, blocks[0].TotalSize);
        Assert.Null(blocks[1].TotalSize);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("=")]
    [InlineData("total_size=-5")]
    [InlineData("out_time_us=99999999999999999999")]
    [InlineData("bitrate=fast")]
    public void Garbage_never_throws(string line)
    {
        var parser = new FfmpegProgressParser();
        parser.Feed(line);
        Assert.Null(parser.Feed("progress=continue")!.TotalSize);
    }
}

public class MediaSummaryParserTests
{
    private static string? Summarize(params string[] lines)
    {
        var parser = new MediaSummaryParser();
        foreach (var line in lines) parser.Feed(line);
        return parser.Summary;
    }

    [Fact]
    public void Reads_the_spec_example() =>
        Assert.Equal("1080p60 · H.264 · AAC", Summarize(
            "Input #0, mpegts, from 'https://h/a.ts':",
            "  Stream #0:0: Video: h264 (High), yuv420p, 1920x1080, 60 fps",
            "  Stream #0:1: Audio: aac (LC), 48000 Hz, stereo, fltp"));

    [Fact]
    public void Reads_a_real_ffmpeg_mpegts_input()
    {
        Assert.Equal("360p30 · H.264 · AAC", Summarize(
            "Input #0, mpegts, from 'http://127.0.0.1:1/live':",
            "  Duration: N/A, start: 1.400000, bitrate: N/A",
            "  Program 1",
            "  Stream #0:0[0x100]: Video: h264 (High) ([27][0][0][0] / 0x001B), yuv420p(progressive), 640x360 [SAR 1:1 DAR 16:9], 30 fps, 30 tbr, 90k tbn",
            "  Stream #0:1[0x101](und): Audio: aac (LC) ([15][0][0][0] / 0x000F), 44100 Hz, mono, fltp, 69 kb/s"));
    }

    [Fact]
    public void Uses_tbr_when_there_is_no_fps_and_rounds_ntsc_rates() =>
        Assert.Equal("720p60 · HEVC", Summarize("  Stream #0:0: Video: hevc (Main), yuv420p, 1280x720, 59.94 fps, 60 tbr"));

    [Fact]
    public void Works_without_audio_or_video_and_ignores_output_streams()
    {
        Assert.Equal("MP3", Summarize("Input #0, mp3, from 'x':", "  Stream #0:0: Audio: mp3, 44100 Hz, stereo, fltp, 128 kb/s"));
        Assert.Equal("AV1", Summarize("  Stream #0:0: Video: av1 (Main), yuv420p"));
        Assert.Equal("1080p30 · H.264", Summarize(
            "Input #0, flv, from 'x':", "  Stream #0:0: Video: h264, 1920x1080, 30 fps",
            "Output #0, matroska, to 'a.mkv':", "  Stream #0:0: Video: vp9, 640x480, 25 fps",
            "  Stream #0:1: Audio: opus, 48000 Hz"));
    }

    [Fact]
    public void Takes_only_the_first_video_and_audio_stream() =>
        Assert.Equal("1080p60 · H.264 · AAC", Summarize(
            "  Stream #0:0: Video: h264, 1920x1080, 60 fps",
            "  Stream #0:1: Audio: aac, 48000 Hz",
            "  Stream #0:2: Video: mjpeg, 100x100, 1 fps",
            "  Stream #0:3: Audio: mp3, 44100 Hz"));

    [Theory]
    [InlineData("")]
    [InlineData("frame=  100 fps=30")]
    [InlineData("Stream #0:0: Video:")]
    [InlineData("Stream #0:0: Subtitle: dvb_subtitle")]
    public void Garbage_never_throws_and_gives_nothing(string line) => Assert.Null(Summarize(line));

    [Theory]
    [InlineData("[cli][info] Opening stream: 1080p60 (hls)", "1080p60 · HLS")]
    [InlineData("[cli][info] Opening stream: audio_only (hls)", "audio_only · HLS")]
    [InlineData("[cli][info] Opening stream: best (http)", "best · HTTP")]
    [InlineData("[cli][info] Stream ended", null)]
    public void Reads_the_streamlink_opening_line(string line, string? expected) =>
        Assert.Equal(expected, MediaSummaryParser.FromStreamlinkLine(line));

    [Fact]
    public void Detects_hevc_in_the_stream_info()
    {
        Assert.True(MediaSummaryParser.IsHevc("  Stream #0:0: Video: hevc (Main), yuv420p, 1920x1080"));
        Assert.False(MediaSummaryParser.IsHevc("  Stream #0:0: Video: h264 (High), yuv420p, 1920x1080"));
    }
}
