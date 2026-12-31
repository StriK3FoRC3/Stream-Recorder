using System.Diagnostics;
using System.Globalization;

namespace StreamRecorder.Repeats;

public sealed class FingerprintException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>Runs ffmpeg to turn the audio of a media file into a raw chromaprint fingerprint.</summary>
public sealed class Fingerprinter(string ffmpegPath, TimeSpan? timeout = null)
{
    /// <summary>No more than 24 hours of audio from one file. The longest real set is 5.6 hours.</summary>
    public const int MaxAudioSeconds = 86400;

    // A fingerprint is about 2.7 s shorter than its audio.
    private const double CapSlackSeconds = 5;

    // atrim: also stops audio that starts very late, which "-t" does not.
    // aformat: before the gaps are filled, so that silence is small (mono, 11025 Hz) and needs little memory.
    // aresample: gaps and a late start of the audio become silence, so times are those of the recording.
    // Audio with a wrong sample rate in its header (44.1 kHz in a 48 kHz stream, about 9 %) is stretched back to
    // the packet times: at most 15 % (async, samples per second). Less than 0.05 s off is left alone, so normal
    // files stay as they are; more than about 0.08 s would stop the 9 % stretch from being even. Only a jump of
    // 0.5 s or more is filled with silence.
    private static readonly string AudioFilter = string.Create(CultureInfo.InvariantCulture,
        $"atrim=end={MaxAudioSeconds},aformat=sample_fmts=s16:sample_rates=11025:channel_layouts=mono," +
        $"aresample=async=1650:min_comp=0.05:min_hard_comp=0.5:first_pts=0");

    // Counts the decoded sound by its samples, so times that start again do not matter. 100 samples per second, one byte each.
    private const int CountRate = 100;

    private static readonly string CountFilter = string.Create(CultureInfo.InvariantCulture,
        $"asetpts=N/SR/TB,aresample={CountRate},aformat=sample_fmts=u8:channel_layouts=mono,asetnsamples=n={10 * CountRate}:p=0");

    // The second count of a .ts, next to the first one.
    internal const string JoinedCountSuffix = ".joined.tmp";

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets every started ffmpeg process right away, for example to put it into a job object. The process may have
    /// ended already, and is disposed after the run. If this throws, ffmpeg is killed and the file fails.
    /// </summary>
    public Action<Process>? Started { get; init; }

    /// <summary>Run ffmpeg at BelowNormal priority, so it does not get in the way.</summary>
    public bool LowPriority { get; init; }

    /// <param name="countPath">Not null: the same run also writes there how much sound every audio track holds (<see cref="ReadCount"/>).</param>
    public Task RunAsync(string mediaPath, string outputPath, CancellationToken cancellationToken = default, string? countPath = null)
    {
        string media = Path.GetFullPath(mediaPath);
        string[] input = ["-vn", "-sn", "-dn", "-t", MaxAudioSeconds.ToString(CultureInfo.InvariantCulture), "-i", media];
        List<string> arguments = [.. input];

        // A .ts sender can come back under another track number. Counted a second time with its parts joined to one track. Joining goes by
        // the place of a track, so it misses sound that takes the place of the picture: both counts are made, and the larger one is true.
        // The fingerprint reads the file as before.
        bool joined = countPath != null && Path.GetExtension(media).Equals(".ts", StringComparison.OrdinalIgnoreCase);
        if (joined) arguments.AddRange(["-merge_pmt_versions", "1", .. input]);

        arguments.AddRange(
            ["-map", "0:a:0", "-af", AudioFilter, "-f", "chromaprint", "-fp_format", "raw", "-algorithm", "1", Path.GetFullPath(outputPath)]);
        if (countPath != null)
        {
            AddCount("0:a", countPath);
            if (joined) AddCount("1:a", countPath + JoinedCountSuffix);
        }

        return FfmpegRunner.RunAsync(ffmpegPath, arguments, _timeout, cancellationToken, Started, LowPriority);

        void AddCount(string map, string path) =>
            arguments.AddRange(["-map", map, "-af", CountFilter, "-c:a", "pcm_u8", "-f", "framecrc", Path.GetFullPath(path)]);
    }

    /// <summary>The seconds of decoded sound, all tracks together, from what RunAsync wrote. Null when it says nothing.</summary>
    internal static double? ReadCount(string countPath)
    {
        long samples = Samples(countPath);
        if (File.Exists(countPath + JoinedCountSuffix)) samples = Math.Max(samples, Samples(countPath + JoinedCountSuffix));
        return samples > 0 ? (double)samples / CountRate : null;
    }

    private static long Samples(string countPath)
    {
        long samples = 0;
        foreach (string line in File.ReadLines(countPath))
        {
            // "stream, dts, pts, duration, size, checksum"; one byte per sample
            string[] fields = line.Split(',');
            if (!line.StartsWith('#') && fields.Length > 4 && long.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size))
                samples += size;
        }
        return samples;
    }

    /// <summary>A text for a set whose fingerprint reached the cap, else null.</summary>
    public static string? Warning(Fingerprint print) =>
        print.DurationSeconds >= MaxAudioSeconds - CapSlackSeconds ? "Only the first 24 hours were checked." : null;
}
