using System.Globalization;

namespace StreamRecorder.Repeats.Cli.Eval;

/// <summary>A cut of the source recording, or of the filler (another DJ).</summary>
internal sealed record Piece(bool Filler, double Start, double Length);

/// <summary>Source audio that is in a variant. VariantStart is null when the speed was changed.</summary>
internal sealed record Placement(double SourceStart, double SourceEnd, double? VariantStart);

/// <summary>A test file made from a source. Its pieces are played one after the other.</summary>
internal sealed record Variant(string Name, IReadOnlyList<Piece> Pieces)
{
    /// <summary>The base excerpt of every source.</summary>
    public const double ExcerptStart = 600, ExcerptLength = 900;

    public string? Filter { get; init; }
    public bool Stretched { get; init; }
    /// <summary>When set, the filler is mixed over the excerpt at this level.</summary>
    public double? TalkoverDb { get; init; }
    public bool Mp3 { get; init; }
    public string Bitrate { get; init; } = "128k";

    public string Extension => Mp3 ? ".mp3" : ".m4a";

    public IReadOnlyList<Placement> Truth()
    {
        var truth = new List<Placement>();
        double at = 0;
        foreach (Piece piece in Pieces)
        {
            if (!piece.Filler)
                truth.Add(new Placement(piece.Start, piece.Start + piece.Length, Stretched ? null : at));
            at += piece.Length;
        }
        return truth;
    }

    public List<string> FfmpegArguments(string source, string filler, string output)
    {
        List<string> arguments = [];
        List<Piece> inputs = [.. Pieces];
        if (TalkoverDb is not null) inputs.Add(new Piece(true, ExcerptStart, ExcerptLength));
        foreach (Piece piece in inputs)
            arguments.AddRange(["-ss", Number(piece.Start), "-t", Number(piece.Length), "-i", piece.Filler ? filler : source]);

        if (TalkoverDb is double level)
        {
            arguments.AddRange(["-filter_complex",
                $"[1:a:0]volume={Number(level)}dB[f];[0:a:0][f]amix=inputs=2:duration=first[out]", "-map", "[out]"]);
        }
        else if (inputs.Count > 1)
        {
            string labels = string.Concat(Enumerable.Range(0, inputs.Count).Select(i => $"[{i}:a:0]"));
            arguments.AddRange(["-filter_complex", $"{labels}concat=n={inputs.Count}:v=0:a=1[out]", "-map", "[out]"]);
        }
        else
        {
            arguments.AddRange(["-map", "0:a:0"]);
            if (Filter is not null) arguments.AddRange(["-af", Filter]);
        }

        arguments.AddRange(["-vn", "-sn", "-dn", "-c:a", Mp3 ? "libmp3lame" : "aac", "-b:a", Bitrate, output]);
        return arguments;
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    public static IReadOnlyList<Variant> All()
    {
        const double start = ExcerptStart, length = ExcerptLength;
        Piece[] excerpt = [new(false, start, length)];
        Piece At(double from, double to) => new(false, start + from, to - from);
        Variant Filtered(string name, string filter) => new(name, excerpt) { Filter = filter };
        Variant Tempo(string name, string factor) => Filtered(name, "atempo=" + factor) with { Stretched = true };
        Variant Pitch(string name, int rate) =>
            Filtered(name, $"aresample=48000,asetrate={rate},aresample=48000") with { Stretched = true };

        return
        [
            new("reencode64", [new(false, start + 0.037, length)]) { Bitrate = "64k" },
            new("mp3_128", excerpt) { Mp3 = true },
            Filtered("quiet", "volume=-12dB"),
            Filtered("eq", "highpass=f=150,lowpass=f=8000"),
            Tempo("tempo_p0.5", "1.005"),
            Tempo("tempo_p1", "1.01"),
            Tempo("tempo_p2", "1.02"),
            Tempo("tempo_p4", "1.04"),
            Tempo("tempo_p6", "1.06"),
            Tempo("tempo_m2", "0.98"),
            Tempo("tempo_m4", "0.96"),
            Pitch("pitch_p1", 48480),
            Pitch("pitch_p2", 48960),
            Pitch("pitch_p4", 49920),
            // 5 s, 20 s and 60 s are cut out.
            new("gaps", [At(0, 180), At(185, 420), At(440, 660), At(720, 900)]),
            new("shuffled", [At(360, 540), At(0, 180), At(720, 900), At(180, 360), At(540, 720)]),
            new("talkover_12", excerpt) { TalkoverDb = -12 },
            new("talkover_6", excerpt) { TalkoverDb = -6 },
            new("half", [At(0, 450), new(true, start, 450)]),
        ];
    }
}
