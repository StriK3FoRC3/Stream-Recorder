using System.Globalization;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Makes small recordings with the real ffmpeg: a test picture with a key frame every second and a 440 Hz tone that is muted in known blocks.</summary>
internal static class SilenceMedia
{
    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <param name="seconds">Length of picture and sound.</param>
    /// <param name="silent">The blocks in which the tone is muted (digital silence), in seconds.</param>
    /// <param name="videoOffset">The picture starts this much later than the sound (like the real recordings, whose video starts at 0.473 s).</param>
    /// <param name="fileOffset">Every time stamp in the file is shifted by this much (the file does not start at 0).</param>
    public static async Task<string> MakeAsync(string file, double seconds, (double From, double To)[] silent,
        double videoOffset = 0, double fileOffset = 0, bool audio = true, bool video = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        List<string> args = ["-hide_banner", "-loglevel", "error", "-y"];
        if (video)
        {
            if (videoOffset > 0) args.AddRange(["-itsoffset", N(videoOffset)]);
            args.AddRange(["-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=25:duration={N(seconds)}"]);
        }
        if (audio) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={N(seconds)}"]);
        if (audio && silent.Length > 0)
            args.AddRange(["-af", "volume=enable='" + string.Join("+", silent.Select(s => $"between(t,{N(s.From)},{N(s.To)})")) + "':volume=0"]);
        if (video) args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-keyint_min", "25", "-sc_threshold", "0", "-pix_fmt", "yuv420p"]);
        if (audio) args.AddRange(["-c:a", "aac", "-b:a", "64k"]);
        if (fileOffset > 0) args.AddRange(["-output_ts_offset", N(fileOffset)]);
        if (file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) args.AddRange(["-movflags", "+faststart"]);
        args.Add(file);

        var run = await ProcessRunner.RunAsync(TestTools.Ffmpeg!, args, TimeSpan.FromMinutes(2));
        Assert.True(run.Success, "ffmpeg could not make the test file: " + run.StdErr);
        return file;
    }

    /// <summary>The silences ffmpeg finds in a file, with the length of the file.</summary>
    public static async Task<SilenceAnalysis> AnalyseAsync(string file, int minSeconds = 1, int db = -50)
    {
        var run = await new SilenceCutter().AnalyseAsync(TestTools.Ffmpeg!, file, new SilenceCutOptions(minSeconds, db), CancellationToken.None);
        Assert.Null(run.Error);
        return run.Analysis!;
    }

    /// <summary>Seconds of sound in a file: its length minus the silences of at least one second.</summary>
    public static async Task<double> SoundSecondsAsync(string file)
    {
        var a = await AnalyseAsync(file);
        return a.Duration!.Value - a.Silences.Sum(s => s.Length);
    }
}
