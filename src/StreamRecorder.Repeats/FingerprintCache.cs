using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace StreamRecorder.Repeats;

/// <summary>
/// Keeps one fingerprint file per recording, and next to it (".sound") how much sound was decoded for it. A changed
/// size or write time gives a new key. Different files can be asked for at the same time.
/// </summary>
public sealed partial class FingerprintCache(string directory, Fingerprinter fingerprinter)
{
    // The temp names GetAsync makes: key, dot, random, ".tmp", and for a .ts the count file with ".joined.tmp"
    // behind it. The cache can be any folder, so nothing else is ever deleted.
    [GeneratedRegex(@"^[0-9a-f]{32}\.[0-9a-f]{32}\.tmp(\.joined\.tmp)?\z")]
    private static partial Regex TempName();

    // The names of the fingerprint files: key, ".fp".
    [GeneratedRegex(@"^[0-9a-f]{32}\.fp\z")]
    private static partial Regex EntryName();

    /// <summary>Twice the fingerprint of the longest audio that is read. A bigger file is not one of ours.</summary>
    internal const long MaxEntryBytes = (long)(Fingerprinter.MaxAudioSeconds * Fingerprint.ItemsPerSecond) * sizeof(uint) * 2;

    public static string Key(string fullPath, long size, DateTime lastWriteUtc)
    {
        string text = $"v3|{fullPath.ToLowerInvariant()}|{size}|{lastWriteUtc.Ticks}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>Deletes temp files that a stopped run left behind.</summary>
    public void RemoveOldTempFiles()
    {
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists) return;
        DateTime limit = DateTime.UtcNow.AddHours(-24);
        foreach (FileInfo temp in folder.EnumerateFiles("*.tmp"))
        {
            if (!TempName().IsMatch(temp.Name) || temp.LastWriteTimeUtc >= limit) continue;
            try
            {
                temp.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Only tidying up: the next scan tries again.
            }
        }
    }

    /// <summary>True when the fingerprint of this file is stored. False also when the file can not be read.</summary>
    public bool Contains(string mediaPath)
    {
        try
        {
            string file = EntryPath(mediaPath);
            return File.Exists(file) && IsComplete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The stored fingerprint, or null. Never starts ffmpeg.</summary>
    public async Task<Fingerprint?> LoadCachedAsync(string mediaPath, CancellationToken cancellationToken = default) =>
        Contains(mediaPath)
            ? await LoadAsync(EntryPath(mediaPath), cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>
    /// Deletes the stored fingerprints that belong to none of these files, and no other file. A file that does not
    /// exist keeps nothing. If one of them can not be read, nothing is deleted: its entry is unknown. Do not call
    /// this while a fingerprint of a file outside the list is being made.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    public int RemoveAllExcept(IEnumerable<string> mediaPaths)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string mediaPath in mediaPaths)
        {
            try
            {
                keep.Add(Path.GetFileName(EntryPath(mediaPath)));
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Gone: its fingerprint can go too.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }

        var folder = new DirectoryInfo(directory);
        if (!folder.Exists) return 0;
        int deleted = 0;
        foreach (FileInfo entry in folder.EnumerateFiles("*.fp"))
        {
            if (!EntryName().IsMatch(entry.Name) || keep.Contains(entry.Name)) continue;
            try
            {
                entry.Delete();
                deleted++;
                File.Delete(SoundPath(entry.FullName));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Only tidying up: the next call tries again.
            }
        }
        return deleted;
    }

    /// <summary>Returns the stored fingerprint, or makes it with ffmpeg first.</summary>
    public async Task<(Fingerprint Fingerprint, bool Cached)> GetAsync(string mediaPath, CancellationToken cancellationToken = default)
    {
        string media = Path.GetFullPath(mediaPath);
        (long size, DateTime written) = RecordingFile.Stamp(media);
        string key = Key(media, size, written);
        string file = Path.Combine(directory, key + ".fp");

        // a fingerprint from before the sound was counted is made again
        if (File.Exists(file) && IsComplete(file) && ReadSound(file) != null)
            return (await LoadAsync(file, cancellationToken).ConfigureAwait(false), true);

        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $"{key}.{Guid.NewGuid():N}.tmp");
        string count = Path.Combine(directory, $"{key}.{Guid.NewGuid():N}.tmp");
        try
        {
            await fingerprinter.RunAsync(media, temp, cancellationToken, count).ConfigureAwait(false);
            if (!File.Exists(temp) || !IsComplete(temp))
                throw new FingerprintException("ffmpeg made no usable fingerprint (audio too short?).");
            if (File.Exists(count) && Fingerprinter.ReadCount(count) is { } seconds)
            {
                await File.WriteAllTextAsync(count, seconds.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
                File.Move(count, SoundPath(file), overwrite: true);
            }
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
            File.Delete(count);
            File.Delete(count + Fingerprinter.JoinedCountSuffix);
        }
        return (await LoadAsync(file, cancellationToken).ConfigureAwait(false), false);
    }

    private static Task<Fingerprint> LoadAsync(string file, CancellationToken cancellationToken) =>
        Fingerprint.LoadAsync(file, cancellationToken, ReadSound(file));

    private static string SoundPath(string file) => Path.ChangeExtension(file, ".sound");

    /// <summary>The counted sound of a stored fingerprint, or null when there is none that can be used.</summary>
    private static double? ReadSound(string file)
    {
        try
        {
            return double.TryParse(File.ReadAllText(SoundPath(file)), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
                && seconds > 0 && double.IsFinite(seconds) ? seconds : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string EntryPath(string mediaPath)
    {
        string media = Path.GetFullPath(mediaPath);
        (long size, DateTime written) = RecordingFile.Stamp(media);
        return Path.Combine(directory, Key(media, size, written) + ".fp");
    }

    private static bool IsComplete(string file)
    {
        long length = new FileInfo(file).Length;
        return length > 0 && length <= MaxEntryBytes && length % sizeof(uint) == 0;
    }
}
