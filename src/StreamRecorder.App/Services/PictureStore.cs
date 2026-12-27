using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StreamRecorder.App.Services;

/// <summary>What the user did with the picture in the Add / Edit dialog.</summary>
public enum PictureChange { None, Chosen, Removed }

/// <summary>A picture file that cannot be used. The message is short and meant for the user.</summary>
public sealed class PictureException(string message) : Exception(message);

/// <summary>
/// The manual pictures of the streamers, one PNG per NAME (not per link), so streams with the same name share it.
/// The file name is the SHA-256 of the trimmed, upper-cased name, so no name can form an odd path. The app only ever
/// touches its own copies: the user's original file is read once and never changed, locked or deleted.
/// </summary>
public sealed class PictureStore(string folder)
{
    /// <summary>Largest file taken as a picture.</summary>
    public const long MaxFileBytes = 50L * 1024 * 1024;
    /// <summary>Largest side of the stored picture.</summary>
    public const int MaxSide = 256;
    /// <summary>Pictures are decoded at this size for display (the row shows 38, the dialog 56, with room for high DPI).</summary>
    private const int DecodeSide = 128;

    private readonly object _gate = new();
    private readonly Dictionary<string, ImageSource?> _cache = [];

    /// <summary>Raised after a picture was stored, copied or deleted (any thread); the argument is the name's key.</summary>
    public event Action<string>? Changed;

    /// <summary>A store in a fresh temporary folder (screenshots and demo: the real data folder is never touched).</summary>
    public static PictureStore CreateTemporary() =>
        new(Path.Combine(Path.GetTempPath(), "StreamRecorder-demo-pictures-" + Guid.NewGuid().ToString("N")[..8]));

    public string Folder => folder;

    /// <summary>The identity of a name: trimmed, upper-case invariant (Windows ignores the case of folder names).</summary>
    public static string Normalize(string? name) => (name ?? "").Trim().ToUpperInvariant();

    public static bool SameName(string? a, string? b) => Normalize(a) == Normalize(b);

    /// <summary>SHA-256 hex of the normalized name.</summary>
    public static string KeyOf(string? name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(name))));

    public string PathOf(string? name) => Path.Combine(folder, KeyOf(name) + ".png");

    /// <summary>True when a picture file exists for the name (it may still be damaged).</summary>
    public bool Has(string? name) => Normalize(name).Length > 0 && File.Exists(PathOf(name));

    // ---- load ----

    /// <summary>The picture of the name as a frozen bitmap without a file lock, or null when there is none or the file is damaged.</summary>
    public ImageSource? Load(string? name)
    {
        if (Normalize(name).Length == 0) return null;
        var key = KeyOf(name);
        lock (_gate)
            if (_cache.TryGetValue(key, out var hit)) return hit;
        ImageSource? image = null;
        try { image = Decode(File.ReadAllBytes(PathOf(name))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        lock (_gate) _cache[key] = image;
        return image;
    }

    /// <summary>Decodes PNG bytes small, frozen, and fully loaded. Null for anything unreadable.</summary>
    public static ImageSource? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = DecodeSide;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    // ---- import ----

    /// <summary>
    /// Reads a picture file and returns the PNG the app will keep: EXIF orientation applied, centre-cropped to a square,
    /// at most <see cref="MaxSide"/> pixels. Nothing is written. Throws <see cref="PictureException"/>.
    /// </summary>
    public static byte[] Prepare(string path)
    {
        byte[] raw;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new PictureException("This file was not found.");
            if (info.Length > MaxFileBytes) throw new PictureException("This picture is too large (the limit is 50 MB).");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            raw = new byte[file.Length];
            file.ReadExactly(raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PictureException("This file cannot be opened.");
        }

        try
        {
            using var stream = new MemoryStream(raw);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            BitmapSource source = frame;
            source = Orient(source, ReadOrientation(frame));

            var side = Math.Min(source.PixelWidth, source.PixelHeight);
            if (side <= 0) throw new PictureException("This file is not a readable picture.");
            var crop = new Int32Rect((source.PixelWidth - side) / 2, (source.PixelHeight - side) / 2, side, side);
            var square = new CroppedBitmap(source, crop);

            var size = Math.Min(side, MaxSide);
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var dc = visual.RenderOpen())
                dc.DrawImage(square, new Rect(0, 0, size, size));
            var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch (PictureException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new PictureException("This file is not a picture the app can read. Use a PNG, JPG, BMP, GIF or WebP file.");
        }
    }

    private static int ReadOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta && meta.GetQuery("System.Photo.Orientation") is { } value)
                return Convert.ToInt32(value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return 1;
    }

    /// <summary>Applies an EXIF orientation (1-8). TransformedBitmap takes one rotation or one flip at a time.</summary>
    private static BitmapSource Orient(BitmapSource source, int orientation)
    {
        static BitmapSource Rotate(BitmapSource s, double angle) => new TransformedBitmap(s, new RotateTransform(angle));
        static BitmapSource FlipX(BitmapSource s) => new TransformedBitmap(s, new ScaleTransform(-1, 1));
        static BitmapSource FlipY(BitmapSource s) => new TransformedBitmap(s, new ScaleTransform(1, -1));
        return orientation switch
        {
            2 => FlipX(source),
            3 => Rotate(source, 180),
            4 => FlipY(source),
            5 => FlipX(Rotate(source, 90)),
            6 => Rotate(source, 90),
            7 => FlipX(Rotate(source, 270)),
            8 => Rotate(source, 270),
            _ => source,
        };
    }

    // ---- store ----

    /// <summary>Stores the PNG under the name, replacing an older one atomically (temp file, then move).</summary>
    public void Set(string name, byte[] png)
    {
        if (Normalize(name).Length == 0) throw new ArgumentException("A picture needs a name.", nameof(name));
        WriteAtomic(PathOf(name), png);
        Forget(name);
    }

    /// <summary>Prepares and stores a picture file under the name.</summary>
    public void Import(string name, string sourcePath) => Set(name, Prepare(sourcePath));

    /// <summary>Deletes the app's copy only. A missing file is fine.</summary>
    public void Remove(string name)
    {
        if (Normalize(name).Length == 0) return;
        File.Delete(PathOf(name));
        Forget(name);
    }

    /// <summary>Gives <paramref name="to"/> the picture of <paramref name="from"/> unless it has one already. Returns true when copied.</summary>
    public bool CopyIfMissing(string from, string to)
    {
        if (Normalize(from).Length == 0 || Normalize(to).Length == 0 || SameName(from, to)) return false;
        if (Has(to) || !Has(from)) return false;
        WriteAtomic(PathOf(to), File.ReadAllBytes(PathOf(from)));
        Forget(to);
        return true;
    }

    /// <summary>Deletes the picture of <paramref name="name"/> when none of <paramref name="usedBy"/> has the same name.</summary>
    public void RemoveIfUnused(string name, IEnumerable<string> usedBy)
    {
        if (usedBy.Any(n => SameName(n, name))) return;
        Remove(name);
    }

    /// <summary>
    /// Applies the picture part of a saved stream. <paramref name="oldName"/> is the name before the edit (null for a new stream),
    /// <paramref name="newName"/> the final name, <paramref name="otherNames"/> the names of all the other streams.
    /// A chosen picture replaces the new name's one; a plain rename copies the old picture only when the new name has none;
    /// the old name's picture goes away only when no other stream uses that name.
    /// </summary>
    public void ApplyChange(string? oldName, string newName, PictureChange change, byte[]? png, IEnumerable<string> otherNames)
    {
        var others = otherNames.ToList();
        switch (change)
        {
            case PictureChange.Chosen when png is not null:
                Set(newName, png);
                break;
            case PictureChange.Removed:
                Remove(newName);
                break;
            default:
                if (oldName is not null) CopyIfMissing(oldName, newName);
                break;
        }
        if (oldName is not null && !SameName(oldName, newName)) RemoveIfUnused(oldName, others);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Forget(string name)
    {
        var key = KeyOf(name);
        lock (_gate) _cache.Remove(key);
        Changed?.Invoke(key);
    }
}
