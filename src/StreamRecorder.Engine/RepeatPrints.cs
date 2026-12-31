using System.Diagnostics;
using StreamRecorder.Repeats;

namespace StreamRecorder.Engine;

/// <summary>Where the repeat check gets its fingerprints. Tests pass a fake, so they need no ffmpeg.</summary>
internal interface IRepeatPrints
{
    /// <summary>The fingerprint of the file: the stored one, or one that is made now. When a cancel ends it, no program reads the file any more.</summary>
    Task<Fingerprint> GetAsync(string path, CancellationToken ct);

    /// <summary>The stored fingerprint, or null. Never starts ffmpeg.</summary>
    Task<Fingerprint?> LoadCachedAsync(string path, CancellationToken ct);
}

/// <summary>The real ones: the cache in data\repeat-cache, and ffmpeg at low priority.</summary>
internal sealed class CachedRepeatPrints(string folder, Func<string?> ffmpegPath, Action<Process> started) : IRepeatPrints
{
    private int _tidied;

    public async Task<Fingerprint> GetAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();   // ffmpeg is not started just to be killed
        var cache = Cache(ffmpegPath() ?? throw new FingerprintException("FFmpeg was not found."));
        if (Interlocked.Exchange(ref _tidied, 1) == 0) cache.RemoveOldTempFiles();
        return (await cache.GetAsync(path, ct).ConfigureAwait(false)).Fingerprint;
    }

    public Task<Fingerprint?> LoadCachedAsync(string path, CancellationToken ct) => Cache("").LoadCachedAsync(path, ct);   // no ffmpeg needed

    /// <summary>Made for each call: the path of ffmpeg can change while the app runs.</summary>
    private FingerprintCache Cache(string ffmpeg) => new(folder, new Fingerprinter(ffmpeg) { LowPriority = true, Started = started });
}
