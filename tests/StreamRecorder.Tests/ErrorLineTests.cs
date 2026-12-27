using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class ErrorLineTests
{
    private static readonly string[] Harmless =
    [
        "ffmpeg stats and -progress period set to 1.",
        "[h264 @ 0000021eaa242d40] Increasing reorder buffer to 1",
        "frame=138696 fps= 58 q=-1.0 Lsize= 1035287KiB time=00:38:33.28 bitrate=3666.2kbits/s speed=0.968x elapsed=0:39:49.51",
        "Press [q] to stop, [?] for help",
        "[q] command received. Exiting.",
        "    Last message repeated 1 times",
        "",
    ];

    [Fact]
    public void Harmless_output_gives_no_error_line_so_the_fallback_text_is_used()
    {
        Assert.Null(ProcessSession.ErrorLine(Harmless));   // RunAsync then shows "No data received" (0 bytes) or "The stream stopped sending data"
        Assert.Null(ProcessSession.ErrorLine([]));
    }

    [Theory]
    [InlineData("Error opening input files: Server returned 401 Unauthorized (authorization failed)")]
    [InlineData("[in#0 @ 000001414ce5f5c0] method DESCRIBE failed: 401 (Unauthorized)")]
    [InlineData("[out#0/matroska @ 00000210bc81b040] Terminating thread with error: Invalid data found when processing input")]
    [InlineData("[https @ 0000016d56217b40] Will reconnect at 2424845056 in 15 second(s), error=I/O error.")]
    [InlineData("error: No playable streams found on this URL: https://h/x")]
    public void A_real_error_line_among_harmless_ones_is_picked(string error)
    {
        var lines = new List<string>(Harmless);
        lines.Insert(2, "  " + error + "  ");
        Assert.Equal(error, ProcessSession.ErrorLine(lines));
    }

    [Fact]
    public void The_last_of_two_error_lines_wins()
    {
        string[] lines = ["first error here", "frame=1 fps=1", "Connection refused", "Press [q] to stop, [?] for help"];
        Assert.Equal("Connection refused", ProcessSession.ErrorLine(lines));
    }
}
