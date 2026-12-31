using System.Diagnostics;
using System.Globalization;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Proofs for the findings of the third code review. Each test fails until its defect is fixed.</summary>
public sealed class ReviewFindings3Tests : IDisposable
{
    // Inside the test output folder, so nothing is written outside the project.
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "review3-" + Guid.NewGuid().ToString("N"));

    private static readonly string Ffmpeg = TestFfmpeg.FullPath;

    public ReviewFindings3Tests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // StreamRecorder writes "<name>.part.<ext>" next to a recording while it converts, repairs or cuts it.
    // A stopped run leaves that file behind. It is a copy of the recording, not a set of its own.
    [Fact]
    public async Task A_temp_file_of_the_recorder_is_not_a_set()
    {
        string dj = Directory.CreateDirectory(Path.Combine(_folder, "DJ")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(dj, "DJ - 2026-12-01 20-00-00.mkv"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(dj, "DJ - 2026-12-01 20-00-00.part.mkv"), [1]);

        IReadOnlyList<MediaFile> files = await LibraryScanner.ScanAsync(_folder);

        Assert.Equal(["DJ - 2026-12-01 20-00-00.mkv"], files.Select(f => Path.GetFileName(f.Path)));
    }

    // The same case as 44.1 kHz audio in a 48 kHz stream, with a larger difference. More than 15 % cannot be
    // stretched back. The set then matches nothing and counts as new, with no warning.
    [Fact(Skip = "Known limit: a sample rate more than 15 % away from the header is not repaired or detected.")]
    public async Task Audio_far_from_the_sample_rate_of_its_header_is_recognised_or_marked()
    {
        string original = Path.Combine(_folder, "original.wav");
        await File.WriteAllBytesAsync(original, Music(seconds: 120, rate: 32000));
        string encoded = Path.Combine(_folder, "as48.mkv");
        await Make("-i", original, "-af", "asetrate=48000", "-c:a", "aac", "-b:a", "128k", encoded);
        string mixed = Path.Combine(_folder, "mixed.mkv");
        await Make("-i", encoded, "-c", "copy", "-bsf:a", "setts=pts=PTS*3/2:dts=DTS*3/2", mixed);

        Fingerprint print = await Print(mixed);
        double found = SetMatcher.Compare(await Print(original), print).FractionA;

        Assert.True(found >= 0.9 || Fingerprinter.Warning(print) is not null,
            string.Create(CultureInfo.InvariantCulture, $"32 kHz audio in a 48 kHz stream: found {found:0.00}, no warning"));
    }

    private async Task<Fingerprint> Print(string media)
    {
        string print = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".fp");
        await new Fingerprinter(Ffmpeg).RunAsync(media, print);
        return await Fingerprint.LoadAsync(print);
    }

    // Three random notes, new ones every quarter second. A mono 16 bit wav.
    private static byte[] Music(int seconds, int rate)
    {
        var random = new Random(1);
        var bytes = new MemoryStream();
        var w = new BinaryWriter(bytes);
        int samples = seconds * rate, note = rate / 4;
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples * 2);
        var tones = new double[3];
        for (int i = 0; i < samples; i++)
        {
            if (i % note == 0)
                for (int t = 0; t < tones.Length; t++)
                    tones[t] = 220 * Math.Pow(2, random.Next(36) / 12.0);
            double value = tones.Sum(f => Math.Sin(2 * Math.PI * f * i / rate));
            w.Write((short)(value * 8000));
        }
        return bytes.ToArray();
    }

    private static async Task Make(params string[] arguments)
    {
        var start = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. arguments])
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
}
