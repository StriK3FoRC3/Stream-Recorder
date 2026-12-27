using System.Collections.Concurrent;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Stands in for the silence cutter: answers what the test says and writes the "new file" of a cut.</summary>
internal sealed class FakeCutter : ISilenceCutter
{
    public ConcurrentQueue<(string Source, string Target, SilenceCutOptions Options)> Calls { get; } = new();

    /// <summary>Called for every cut; the default finds nothing to cut.</summary>
    public Func<string, SilenceCutResult> Answer { get; set; } = _ => new SilenceCutResult(SilenceCutKind.NothingToCut);

    /// <summary>While set, a cut does not end (it ends with a cancel when the token is cancelled).</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Names of the steps, shared with the fake runner, to check the order.</summary>
    public ConcurrentQueue<string>? Log { get; set; }

    public async Task<SilenceCutResult> CutAsync(string ffmpeg, string source, string target, SilenceCutOptions options, CancellationToken ct)
    {
        Calls.Enqueue((source, target, options));
        Log?.Enqueue("cut");
        if (Gate != null) await Gate.Task.WaitAsync(ct);
        var result = Answer(source);
        if (result.Kind == SilenceCutKind.Cut) File.WriteAllBytes(target, MkvFixtures.Finished((int)Math.Max(result.NewBytes, 100)));
        return result;
    }
}

/// <summary>The Recycle Bin of the tests: it never touches a real bin. A move deletes the file, as if the bin had taken it.</summary>
internal sealed class FakeRecycleBin : IRecycleBin
{
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>True: the file "goes into the bin" (it is deleted from its place). False: the bin refuses.</summary>
    public bool Moves { get; set; } = true;

    public string Reason { get; set; } = "the Recycle Bin cannot take it";

    public bool Throws { get; set; }

    public RecycleOutcome MoveToBin(string path)
    {
        Calls.Enqueue(path);
        if (Throws) throw new InvalidOperationException("boom");
        if (!Moves) return new RecycleOutcome(false, Reason);
        File.Delete(path);
        return new RecycleOutcome(true);
    }
}
