using System.Diagnostics;
using StreamRecorder.Repeats;
using static StreamRecorder.Repeats.Tests.Synthetic;

namespace StreamRecorder.Repeats.Tests;

/// <summary>Proofs for the findings of the second code review. Each test fails until its defect is fixed.</summary>
public sealed class ReviewFindings2Tests : IDisposable
{
    // Inside the test output folder, so nothing is written outside the project.
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "review2-" + Guid.NewGuid().ToString("N"));

    private static readonly string Ffmpeg = TestFfmpeg.FullPath;

    public ReviewFindings2Tests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- Waiting loops: with many possible lags the chains break and most of the loop is missed ----

    // A block of "period" seconds, round and round for "length" seconds, with a little decoding noise.
    private static uint[] Waiting(double period, double length)
    {
        uint[] block = Noise(1, Items(period));
        int rounds = Items(length) / block.Length + 1;
        return Join(Enumerable.Range(0, rounds).Select(i => Flip(block, 0.005, 10 + i)).ToArray())[..Items(length)];
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(20)]
    public void A_long_waiting_loop_is_found_to_its_end(double period)
    {
        uint[] x = Join(Waiting(period, 900), Noise(2, Items(1200)));

        IReadOnlyList<Loop> loops = SetMatcher.FindLoops(new Fingerprint(x));

        double found = loops.Sum(l => l.End - l.Start);
        Assert.True(found >= 880,
            $"900 s loop, found {found:0} s: {string.Join(" ", loops.Select(l => $"[{l.Start:0}-{l.End:0}]"))}");
    }

    [Fact]
    public void A_long_waiting_screen_and_new_audio_is_a_new_set()
    {
        uint[] x = Join(Waiting(7, 3600), Noise(2, Items(1800)));
        var print = new Fingerprint(x);
        var set = new SetInfo(1, "DJ", "x", "x", new DateTime(2026, 12, 1), print.DurationSeconds, SetStatus.Ok, null);

        SetRepeat r = RepeatAnalyzer.Analyze(
            [set], [],
            new Dictionary<int, IReadOnlyList<Segment>> { [1] = SetMatcher.FindSelfRepeats(print) },
            loops: new Dictionary<int, IReadOnlyList<Loop>> { [1] = SetMatcher.FindLoops(print) })[1];

        Assert.True(r.Level == RepeatLevel.New,
            $"got {r.Level}: {r.RepeatedSeconds:0} s repeated, {r.LoopSeconds:0} s of 3600 s found as loop");
    }

    // ---- AAC frames at 44.1 kHz inside a 48 kHz stream (seen in a real recording) ----

    // The packets are 1024/44100 s apart, but decode as 1024/48000 s. "aresample=async=1" then puts 0.1 s of
    // silence in every 1.2 s, and the audio stays about 9 % too fast. The set is still reported as fine.
    [FfmpegFact]
    public async Task Audio_with_another_sample_rate_than_its_header_is_still_recognised()
    {
        string original = Path.Combine(_folder, "original.wav");
        await File.WriteAllBytesAsync(original, Music(seconds: 120, rate: 44100));

        string good = Path.Combine(_folder, "good.mkv");
        await Make("-i", original, "-c:a", "aac", "-b:a", "128k", good);
        // The same samples, encoded as if they were 48 kHz, with the packet times they really had.
        string encoded = Path.Combine(_folder, "as48.mkv");
        await Make("-i", original, "-af", "asetrate=48000", "-c:a", "aac", "-b:a", "128k", encoded);
        string mixed = Path.Combine(_folder, "mixed.mkv");
        await Make("-i", encoded, "-c", "copy", "-bsf:a", "setts=pts=PTS*480/441:dts=DTS*480/441", mixed);

        Fingerprint reference = await Print(original);
        double control = SetMatcher.Compare(reference, await Print(good)).FractionA;
        Assert.True(control >= 0.9, $"control: a normal file is found, got {control:0.00}");

        double found = SetMatcher.Compare(reference, await Print(mixed)).FractionA;
        Assert.True(found >= 0.9, $"the same audio in the file with the wrong rate: found {found:0.00}");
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
