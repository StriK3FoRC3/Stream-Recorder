using System.Globalization;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The silencedetect output of ffmpeg, and the rules that turn silences into the parts to keep. No ffmpeg needed.</summary>
public class SilencePlanTests
{
    // ---- the silences, from what "silencedetect,ametadata=mode=print:file=-" prints on stdout (ffmpeg 9.1, the real recordings) ----

    /// <summary>The real mixed recording, 120 s / -50 dB, in the order ffmpeg printed it.</summary>
    private const string Mixed = """
        frame:5624 pts:5758976 pts_time:119.978667
        lavfi.silence_start=0
        frame:7209 pts:7382016 pts_time:153.792
        lavfi.silence_end=153.802896
        lavfi.silence_duration=153.802896
        frame:35238 pts:36083712 pts_time:751.744
        lavfi.silence_start=631.761771
        frame:49530 pts:50718720 pts_time:1056.64
        lavfi.silence_end=1056.650833
        lavfi.silence_duration=424.889062
        """;

    private static List<TimeRange>? Events(string stdout, double total = 1140.89) =>
        SilenceEvents.TryParse(stdout, total, out var silences) ? silences : null;

    [Fact]
    public void A_normal_run_gives_every_silence()
    {
        Assert.Equal([new TimeRange(0, 153.802896), new TimeRange(631.761771, 1056.650833)], Events(Mixed));
    }

    [Fact]
    public void Starts_and_ends_printed_out_of_order_are_sorted_and_paired()
    {
        // two "ametadata" filters flush separately: all ends may come before all starts
        const string text = """
            frame:7209 pts:7382016 pts_time:153.792
            lavfi.silence_end=153.802896
            frame:49530 pts:50718720 pts_time:1056.64
            lavfi.silence_end=1056.650833
            frame:5624 pts:5758976 pts_time:119.978667
            lavfi.silence_start=0
            frame:35238 pts:36083712 pts_time:751.744
            lavfi.silence_start=631.761771
            """;
        Assert.Equal([new TimeRange(0, 153.802896), new TimeRange(631.761771, 1056.650833)], Events(text));
    }

    [Fact]
    public void A_start_without_an_end_is_silence_until_the_end_of_the_file()
    {
        // the silent recording: ffmpeg prints no end when the file ends in silence
        const string text = "frame:430  pts:440320  pts_time:9.98458\nlavfi.silence_start=0\n";
        Assert.Equal([new TimeRange(0, 300.89)], Events(text, 300.89));
        Assert.Equal([new TimeRange(0, 153.802896), new TimeRange(631.761771, 1140.89)],
            Events(Mixed.Replace("\r\n", "\n").Replace("lavfi.silence_end=1056.650833\n", "")
                .Replace("lavfi.silence_duration=424.889062", "")));
    }

    [Fact]
    public void A_run_without_silence_gives_an_empty_list()
    {
        Assert.Empty(Events("")!);
        Assert.Empty(Events("\r\n\r\n")!);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("[silencedetect @ 0] silence_start: 5")]                 // a log line: never read
    [InlineData("  Stream #0:9: Audio: aac")]
    [InlineData("  Duration: 00:00:10.00, start: 0.000000")]
    [InlineData("lavfi.silence_start=5 ")]                                // not the whole line
    [InlineData(" lavfi.silence_start=5")]
    [InlineData("lavfi.silence_start=5\u0000")]
    [InlineData("lavfi.silence_start=5x")]
    [InlineData("lavfi.silence_start=")]
    [InlineData("lavfi.silence_start=1,5")]
    [InlineData("lavfi.silence_other=5")]
    [InlineData("lavfi.title=hello")]
    [InlineData("frame:1 pts:2 pts_time:0.1 lavfi.silence_start=0")]
    public void Any_line_of_another_shape_fails_the_whole_answer(string line)
    {
        Assert.Null(Events(Mixed + "\n" + line + "\n"));
        Assert.Null(Events(line + "\n" + Mixed));
    }

    [Fact]
    public void Two_starts_in_a_row_fail()
    {
        Assert.Null(Events("lavfi.silence_start=10\nlavfi.silence_start=10\nlavfi.silence_end=200\n"));
        Assert.Null(Events("lavfi.silence_start=10\nlavfi.silence_start=50\nlavfi.silence_end=200\n"));
    }

    [Fact]
    public void An_end_before_any_start_fails()
    {
        Assert.Null(Events("lavfi.silence_end=100\nlavfi.silence_start=200\n"));
        Assert.Null(Events("lavfi.silence_start=10\nlavfi.silence_end=100\nlavfi.silence_end=150\n"));
        Assert.Null(Events("lavfi.silence_end=100\n"));
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("NaN")]
    [InlineData("inf")]
    [InlineData("-inf")]
    [InlineData("Infinity")]
    [InlineData("1e400")]       // too big for a double
    [InlineData("1e300")]       // a number, but far behind the end of the file
    [InlineData("99999999")]
    [InlineData("-50")]         // far before the start
    public void Nonsense_numbers_fail(string value)
    {
        Assert.Null(Events($"lavfi.silence_start={value}\nlavfi.silence_end=1100\n"));
        Assert.Null(Events($"lavfi.silence_start=10\nlavfi.silence_end={value}\n"));
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("inf")]
    [InlineData("1e400")]
    public void A_duration_that_is_no_number_fails_too(string value) =>
        Assert.Null(Events($"lavfi.silence_start=10\nlavfi.silence_end=100\nlavfi.silence_duration={value}\n"));

    [Fact]
    public void Without_a_usable_length_nothing_is_believed()
    {
        Assert.Null(Events(Mixed, 0));
        Assert.Null(Events(Mixed, double.NaN));
        Assert.Null(Events(Mixed, double.PositiveInfinity));
    }

    [Fact]
    public void A_start_a_hair_below_zero_counts_as_zero_and_an_end_a_hair_behind_the_end_is_the_end()
    {
        Assert.Equal([new TimeRange(0, 3.808062)], Events("lavfi.silence_start=-0.000166667\nlavfi.silence_end=3.808062\n"));
        Assert.Equal([new TimeRange(50, 100)], Events("lavfi.silence_start=50\nlavfi.silence_end=100.5\n", 100));
    }

    [Fact]
    public void Numbers_are_read_with_the_invariant_culture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");   // decimal comma, "." groups thousands
            Assert.Equal([new TimeRange(12.5, 30.25)], Events("lavfi.silence_start=12.5\nlavfi.silence_end=30.25\nlavfi.silence_duration=17.75\n"));
            Assert.Equal([new TimeRange(1000.5, 1100)], Events("lavfi.silence_start=1000.5\nlavfi.silence_end=1100\n"));
            Assert.Null(Events("lavfi.silence_start=12,5\nlavfi.silence_end=30\n"));
            Assert.Null(Events("lavfi.silence_start=1.000.5\nlavfi.silence_end=1100\n"));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Scientific_notation_and_windows_line_ends_are_read()
    {
        var text = "frame:1 pts:1 pts_time:1.5e-05\nlavfi.silence_start=1.5e-05\nlavfi.silence_end=40\n".Replace("\n", "\r\n");
        Assert.Equal([new TimeRange(1.5e-05, 40)], Events(text));
    }

    // ---- the length, from ffmpeg's packet listing ("-c copy -f framecrc -" on stdout) ----

    private const string FrameCrc = """
        #extradata 0:       57, 0xfd6e133e
        #extradata 1:        2, 0x00d200b1
        #software: Lavf63.16.100
        #tb 0: 1/1000
        #media_type 0: video
        #codec_id 0: h264
        #dimensions 0: 1920x1080
        #sar 0: 1/1
        #tb 1: 1/48000
        #media_type 1: audio
        #codec_id 1: aac
        #sample_rate 1: 48000
        #channel_layout_name 1: stereo
        0,         -8,         25,       33,    79423, 0xcb9b5486
        1,          0,          0,     1024,      426, 0xca16cb2a, S=1, Skip Samples,       10, 0x00240004
        0,     300758,     300758,       33,     5994, 0x3b994709, F=0x0
        1,   14437440,   14437440,     1024,      392, 0xc673bc54
        0,     300792,     300858,       33,     8326, 0xbc26ecae, F=0x0
        """;

    [Fact]
    public void The_length_is_the_end_of_the_last_packet_of_any_stream()
    {
        // video: 300858 + 33 ms = 300.891 s; sound: (14437440 + 1024) / 48000 = 300.8013 s
        Assert.Equal(300.891, FrameCrcLength.Parse(FrameCrc)!.Value, 6);
        Assert.Equal(300.891, FrameCrcLength.Parse(FrameCrc.Replace("\r\n", "\n").Replace("\n", "\r\n"))!.Value, 6);
    }

    [Fact]
    public void A_sound_track_that_ends_later_than_the_picture_gives_the_length()
    {
        var text = FrameCrc + "\n1,   14500000,   14500000,     1024,      392, 0xc673bc54\n";
        Assert.Equal((14500000 + 1024) / 48000.0, FrameCrcLength.Parse(text)!.Value, 6);
    }

    [Theory]
    [InlineData("  Duration: 01:00:00.00, start: 0.000000")]
    [InlineData("0, 99999999, 99999999, 1, 1, 0x0000000")]               // not the shape: 7 hex digits
    [InlineData("0, 99999999, 99999999, 1, 1, 0x00000000, title")]
    [InlineData("5,   99999999,   99999999,     1,      1, 0x00000000")]  // a stream without a time base
    [InlineData("#tb 0: 1/0")]
    [InlineData("#title: x\u0001")]
    [InlineData("hello")]
    public void A_listing_with_a_line_of_another_shape_gives_no_length(string line)
    {
        Assert.Null(FrameCrcLength.Parse(FrameCrc + "\n" + line + "\n"));
    }

    [Fact]
    public void A_listing_without_packets_gives_no_length()
    {
        Assert.Null(FrameCrcLength.Parse(""));
        Assert.Null(FrameCrcLength.Parse("#tb 0: 1/1000\n"));
        Assert.Null(FrameCrcLength.Parse("#tb 0: 1/1000\n0, -9223372036854775808, -9223372036854775808, 33, 10, 0x00000000\n"));
    }

    // ---- the keep ranges ----

    private static SilencePlan Plan(double total, params (double From, double To)[] silences) =>
        SilencePlanner.Build(total, [.. silences.Select(s => new TimeRange(s.From, s.To))]);

    [Fact]
    public void The_real_mixed_recording_keeps_two_parts_with_a_margin_of_3_seconds()
    {
        var plan = Plan(1140.89, (0, 153.8), (631.8, 1056.7));

        Assert.Equal(SilencePlanKind.Cut, plan.Kind);
        Assert.Equal(2, plan.Keep.Count);
        Assert.Equal(150.8, plan.Keep[0].Start, 3);
        Assert.Equal(634.8, plan.Keep[0].End, 3);
        Assert.Equal(1053.7, plan.Keep[1].Start, 3);
        Assert.Equal(1140.89, plan.Keep[1].End, 3);
        Assert.Equal(2, plan.Cuts);
        Assert.Equal(1140.89 - (634.8 - 150.8) - (1140.89 - 1053.7), plan.RemovedSeconds, 3);
        Assert.InRange(plan.KeptSeconds / 60, 9.3, 9.6);   // "about 9.5 minutes"
    }

    [Fact]
    public void A_silence_in_the_middle_leaves_a_margin_on_both_sides()
    {
        var plan = Plan(400, (100, 300));
        Assert.Equal([new TimeRange(0, 103), new TimeRange(297, 400)], plan.Keep);
        Assert.Equal(1, plan.Cuts);
    }

    [Fact]
    public void The_margin_never_leaves_the_file()
    {
        var plan = Plan(400, (1, 200));   // the sound is 200..400, a silence from 1 s reaches the start
        Assert.Equal([new TimeRange(197, 400)], plan.Keep);
    }

    [Fact]
    public void A_silence_that_starts_or_ends_within_a_second_of_the_edge_reaches_the_edge()
    {
        var plan = Plan(300.89, (0.4, 100), (200, 300.3));
        Assert.Equal([new TimeRange(97, 203)], plan.Keep);
        Assert.Equal(2, plan.Cuts);
    }

    [Fact]
    public void A_click_between_two_silences_does_not_split_them()
    {
        // 2.5 s of sound between two silences is a click: both silences are one
        var plan = Plan(300, (0, 100), (102.5, 200));
        Assert.Equal([new TimeRange(197, 300)], plan.Keep);
        Assert.Equal(1, plan.Cuts);
    }

    [Fact]
    public void A_sound_part_of_3_seconds_is_no_click()
    {
        var plan = Plan(300, (0, 100), (103, 200));   // 3.0 s of sound between two silences: it stays a sound part
        Assert.Equal([new TimeRange(97, 106), new TimeRange(197, 300)], plan.Keep);
        Assert.Equal(2, plan.Cuts);
    }

    [Fact]
    public void A_short_sound_at_the_end_of_the_file_is_no_click()
    {
        // the last 2 s touch the end of the file: silence is on one side only
        var plan = Plan(102, (0, 50), (70, 100));
        Assert.Equal([new TimeRange(47, 73), new TimeRange(97, 102)], plan.Keep);
    }

    [Fact]
    public void Less_than_10_seconds_of_sound_with_silence_in_it_is_silent_from_start_to_end()
    {
        Assert.Equal(SilencePlanKind.Silent, Plan(109.9, (0, 100)).Kind);   // 9.9 s of sound
        Assert.Equal(SilencePlanKind.Cut, Plan(110, (0, 100)).Kind);        // exactly 10 s
    }

    [Fact]
    public void A_file_that_is_one_long_silence_is_silent()
    {
        var plan = Plan(300.89, (0, 300.82));   // the real silent recording
        Assert.Equal(SilencePlanKind.Silent, plan.Kind);
        Assert.Empty(plan.Keep);
    }

    [Fact]
    public void A_file_of_only_clicks_in_silence_is_silent()
    {
        Assert.Equal(SilencePlanKind.Silent, Plan(400, (0, 100), (101, 200), (201.5, 400)).Kind);
    }

    [Fact]
    public void Without_a_silence_there_is_nothing_to_cut_even_for_a_short_file()
    {
        Assert.Equal(SilencePlanKind.NothingToCut, Plan(331.29).Kind);
        Assert.Equal(SilencePlanKind.NothingToCut, Plan(4).Kind);   // 4 s of sound is not "silent": there is no silence in it
    }

    [Fact]
    public void Silences_that_overlap_are_one()
    {
        var plan = Plan(500, (100, 200), (150, 300));
        Assert.Equal([new TimeRange(0, 103), new TimeRange(297, 500)], plan.Keep);
    }

    [Fact]
    public void Silences_outside_the_file_are_cut_to_the_file()
    {
        var plan = Plan(100, (-5, 40), (60, 400));
        Assert.Equal([new TimeRange(37, 63)], plan.Keep);
    }

    [Fact]
    public void When_the_margins_cover_the_silence_nothing_is_cut()
    {
        Assert.Equal(SilencePlanKind.NothingToCut, Plan(50, (20, 25)).Kind);   // 3 s + 3 s of margin on a 5 s silence
    }

    [Fact]
    public void Taking_out_less_than_a_second_is_not_worth_it()
    {
        Assert.Equal(SilencePlanKind.NothingToCut, Plan(100, (20, 26.5)).Kind);   // 0.5 s would go
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(double.PositiveInfinity)]
    public void A_file_without_a_usable_length_has_nothing_to_cut(double total) =>
        Assert.Equal(SilencePlanKind.NothingToCut, SilencePlanner.Build(total, [new TimeRange(0, 5)]).Kind);

    [Fact]
    public void Texts_of_a_removed_stretch_are_short_and_plain()
    {
        Assert.Equal("40 s", Display.Span(40));
        Assert.Equal("1 min", Display.Span(59.6));
        Assert.Equal("42 min", Display.Span(42 * 60 + 10));
        Assert.Equal("2 h", Display.Span(7200));
        Assert.Equal("2 h 10 min", Display.Span(2 * 3600 + 600));
        Assert.Equal("0 s", Display.Span(-4));
    }
}
