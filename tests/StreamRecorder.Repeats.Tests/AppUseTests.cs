using System.Diagnostics;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

/// <summary>What the app needs: the process hook, low priority and the cache.</summary>
public sealed class AppUseTests : IDisposable
{
    // Inside the test output folder, so nothing is written outside the project.
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "app-" + Guid.NewGuid().ToString("N"));

    private static readonly string Ffmpeg = TestFfmpeg.FullPath;

    public AppUseTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string CacheFolder => Path.Combine(_folder, "cache");

    private string[] CacheFiles() => Directory.Exists(CacheFolder) ? Directory.GetFiles(CacheFolder) : [];

    [FfmpegFact]
    public async Task The_hook_gets_each_started_process_once()
    {
        string media = await Media("a.wav", seed: 1);
        var names = new List<string>();
        var priorities = new List<ProcessPriorityClass>();
        var fingerprinter = new Fingerprinter(Ffmpeg)
        {
            Started = p =>
            {
                names.Add(Path.GetFileName(p.StartInfo.FileName));
                if (!p.HasExited) priorities.Add(p.PriorityClass);
            },
            LowPriority = true,
        };
        var cache = new FingerprintCache(CacheFolder, fingerprinter);

        await cache.GetAsync(media);
        await cache.GetAsync(media); // stored: no ffmpeg

        Assert.Equal(["ffmpeg.exe"], names);
        Assert.Equal([ProcessPriorityClass.BelowNormal], priorities);
    }

    [FfmpegFact]
    public async Task A_hook_that_throws_leaves_no_process_and_no_cache_entry()
    {
        string media = await Media("a.wav", seed: 2);
        int id = 0;
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter(Ffmpeg)
        {
            Started = p =>
            {
                id = p.Id;
                throw new InvalidOperationException("no job");
            },
        });

        FingerprintException error = await Assert.ThrowsAsync<FingerprintException>(() => cache.GetAsync(media));

        Assert.IsType<InvalidOperationException>(error.InnerException);
        AssertGone(id);
        Assert.Empty(CacheFiles());
        Assert.False(cache.Contains(media));
    }

    [FfmpegFact]
    public async Task A_cancelled_run_leaves_no_file()
    {
        string media = await Media("a.wav", seed: 3);
        using var cancel = new CancellationTokenSource();
        int id = 0;
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter(Ffmpeg)
        {
            Started = p =>
            {
                id = p.Id;
                cancel.Cancel();
            },
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync(media, cancel.Token));

        AssertGone(id);
        Assert.Empty(CacheFiles());
    }

    [FfmpegFact]
    public async Task Different_files_can_be_fingerprinted_at_the_same_time()
    {
        var media = new List<string>();
        for (int i = 0; i < 4; i++)
            media.Add(await Media($"{i}.wav", seed: 10 + i));
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter(Ffmpeg));

        (Fingerprint Fingerprint, bool Cached)[] made = await Task.WhenAll(media.Select(m => cache.GetAsync(m)));

        Assert.All(made, m => Assert.False(m.Cached));
        Assert.Equal(4, Directory.GetFiles(CacheFolder, "*.fp").Length);
        Assert.Equal(8, CacheFiles().Length);   // each with its ".sound", and nothing else
        for (int i = 0; i < media.Count; i++)
        {
            Fingerprint? stored = await cache.LoadCachedAsync(media[i]);
            Assert.Equal(made[i].Fingerprint.Items.ToArray(), stored!.Items.ToArray());
        }
    }

    [Fact]
    public async Task A_stored_file_that_is_too_big_counts_as_not_stored()
    {
        string media = Path.Combine(_folder, "big.mkv");
        await File.WriteAllTextAsync(media, "x");
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter(Path.Combine(_folder, "none.exe")));
        // 24 hours of audio are about 2.8 MB
        Assert.True(FingerprintCache.MaxEntryBytes > (long)(Fingerprinter.MaxAudioSeconds * Fingerprint.ItemsPerSecond) * sizeof(uint));

        await Entry(media, new byte[FingerprintCache.MaxEntryBytes]);
        Assert.True(cache.Contains(media));
        await Entry(media, new byte[FingerprintCache.MaxEntryBytes + 4]);

        Assert.False(cache.Contains(media));
        Assert.Null(await cache.LoadCachedAsync(media));
        await Assert.ThrowsAnyAsync<Exception>(() => cache.GetAsync(media));   // made again: there is no such ffmpeg here
    }

    [Fact]
    public async Task Asking_the_cache_never_starts_ffmpeg()
    {
        string media = Path.Combine(_folder, "a.mkv");
        await File.WriteAllTextAsync(media, "x");
        // There is no such program: a start would throw.
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter(Path.Combine(_folder, "none.exe")));

        Assert.False(cache.Contains(media));
        Assert.Null(await cache.LoadCachedAsync(media));
        Assert.False(cache.Contains(Path.Combine(_folder, "missing.mkv")));
        Assert.False(Directory.Exists(CacheFolder));

        string entry = await Entry(media, [1, 0, 0, 0]);
        Assert.True(cache.Contains(media));
        Assert.Equal(1, (await cache.LoadCachedAsync(media))!.Length);

        await File.WriteAllBytesAsync(entry, [1, 0, 0]); // broken
        Assert.False(cache.Contains(media));
        Assert.Null(await cache.LoadCachedAsync(media));
    }

    [Fact]
    public async Task Only_the_fingerprints_of_other_files_are_deleted()
    {
        string kept = Path.Combine(_folder, "kept.mkv"), dropped = Path.Combine(_folder, "dropped.mkv");
        await File.WriteAllTextAsync(kept, "x");
        await File.WriteAllTextAsync(dropped, "xx");
        string keptEntry = await Entry(kept, [1, 0, 0, 0]);
        string droppedEntry = await Entry(dropped, [2, 0, 0, 0]);
        string inner = Directory.CreateDirectory(Path.Combine(CacheFolder, "inner")).FullName;
        string hex = new('a', 32);
        string[] foreign =
        [
            Path.Combine(CacheFolder, "notes.txt"),
            Path.Combine(CacheFolder, "my set.fp"),
            Path.Combine(CacheFolder, hex + ".fp.bak"),
            Path.Combine(CacheFolder, hex.ToUpperInvariant() + ".fp"),
            Path.Combine(CacheFolder, $"{hex}.{hex}.tmp"),
            Path.Combine(inner, hex + ".fp"),
        ];
        foreach (string file in foreign)
            await File.WriteAllTextAsync(file, "x");
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter("none.exe"));

        int deleted = cache.RemoveAllExcept([kept, Path.Combine(_folder, "gone.mkv")]);

        Assert.Equal(1, deleted);
        Assert.True(File.Exists(keptEntry));
        Assert.False(File.Exists(droppedEntry));
        Assert.All(foreign, file => Assert.True(File.Exists(file), file));
    }

    [Fact]
    public async Task Nothing_is_deleted_when_a_listed_file_can_not_be_read()
    {
        string locked = Path.Combine(_folder, "locked.mkv"), other = Path.Combine(_folder, "other.mkv");
        await File.WriteAllTextAsync(locked, "x");
        await File.WriteAllTextAsync(other, "xx");
        string entry = await Entry(other, [1, 0, 0, 0]);
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter("none.exe"));

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(0, cache.RemoveAllExcept([locked]));

        Assert.True(File.Exists(entry));
    }

    // A stored fingerprint as GetAsync would name it.
    [FfmpegFact]
    public async Task The_sound_is_counted_and_a_fingerprint_without_the_count_is_made_again()
    {
        string media = Path.Combine(_folder, "two.mkv");
        var start = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in (string[])
                 ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "anoisesrc=r=11025:d=60:seed=1",
                     "-f", "lavfi", "-i", "anoisesrc=r=11025:d=40:seed=2", "-map", "0", "-map", "1", "-c:a", "flac", media])
            start.ArgumentList.Add(argument);
        using (Process process = Process.Start(start)!)
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        var cache = new FingerprintCache(CacheFolder, new Fingerprinter(Ffmpeg));

        (Fingerprint print, bool cached) = await cache.GetAsync(media);

        Assert.False(cached);
        Assert.InRange(print.DurationSeconds, 50, 61);        // the first track
        Assert.InRange(print.SoundSeconds!.Value, 99, 101);   // both of them
        Assert.Equal(print.SoundSeconds, (await cache.LoadCachedAsync(media))!.SoundSeconds);
        Assert.True((await cache.GetAsync(media)).Cached);

        File.Delete(Assert.Single(Directory.GetFiles(CacheFolder, "*.sound")));   // as an older version left it
        Assert.Null((await cache.LoadCachedAsync(media))!.SoundSeconds);
        (Fingerprint again, cached) = await cache.GetAsync(media);
        Assert.False(cached);
        Assert.NotNull(again.SoundSeconds);
        Assert.Empty(Directory.GetFiles(CacheFolder, "*.tmp"));
    }

    private async Task<string> Entry(string media, byte[] content)
    {
        (long size, DateTime written) = RecordingFile.Stamp(media);
        Directory.CreateDirectory(CacheFolder);
        string entry = Path.Combine(CacheFolder, FingerprintCache.Key(Path.GetFullPath(media), size, written) + ".fp");
        await File.WriteAllBytesAsync(entry, content);
        return entry;
    }

    private static void AssertGone(int id)
    {
        Assert.NotEqual(0, id);
        try
        {
            using Process process = Process.GetProcessById(id);
            Assert.True(process.HasExited, "ffmpeg is still running");
        }
        catch (ArgumentException)
        {
            // No process with this id.
        }
    }

    private async Task<string> Media(string name, int seed)
    {
        string media = Path.Combine(_folder, name);
        var start = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in (string[])
                 ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"anoisesrc=d=20:seed={seed}", media])
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return media;
    }
}
