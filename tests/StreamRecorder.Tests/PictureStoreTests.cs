using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StreamRecorder.App.Services;

namespace StreamRecorder.Tests;

/// <summary>The streamer pictures: one file per NAME, import rules, rename and removal rules, damaged files.</summary>
public class PictureStoreTests
{
    private static byte[] Png(int w, int h, Color left, Color? right = null)
    {
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var c = x < w / 2 || right is null ? left : right.Value;
                var i = (y * w + x) * 4;
                pixels[i] = c.B; pixels[i + 1] = c.G; pixels[i + 2] = c.R; pixels[i + 3] = 255;
            }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4)));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static (int W, int H) SizeOf(byte[] png)
    {
        var frame = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return (frame.PixelWidth, frame.PixelHeight);
    }

    private static Color PixelAt(byte[] png, int x, int y)
    {
        var frame = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var one = new byte[4];
        new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x, y, 1, 1), one, 4, 0);
        return Color.FromRgb(one[2], one[1], one[0]);
    }

    private static readonly byte[] Red = Png(40, 40, Colors.Red);

    [Fact]
    public void The_file_name_is_the_hash_of_the_trimmed_upper_name_so_case_and_spaces_share_it()
    {
        using var dir = new TempDir();
        var store = new PictureStore(dir.Path);
        Assert.Equal(store.PathOf("Pixel"), store.PathOf("  PIXEL "));
        Assert.Equal(store.PathOf("Pixel"), store.PathOf("pixel"));
        Assert.NotEqual(store.PathOf("Pixel"), store.PathOf("Pixels"));
        // odd names cannot form a path
        var odd = store.PathOf(@"..\..\evil:*?");
        Assert.Equal(dir.Path, Path.GetDirectoryName(odd));
        Assert.Matches("^[0-9A-F]{64}\\.png$", Path.GetFileName(odd));
    }

    [Fact]
    public void Streams_with_the_same_name_share_one_picture()
    {
        using var dir = new TempDir();
        var store = new PictureStore(dir.Path);
        store.Set("Pixel", Red);
        Assert.True(store.Has("PIXEL"));
        Assert.NotNull(store.Load(" pixel "));
        Assert.False(store.Has("Other"));
        Assert.Null(store.Load("Other"));
        Assert.Null(store.Load(""));
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Load_is_frozen_cached_and_leaves_no_file_lock()
    {
        using var dir = new TempDir();
        var store = new PictureStore(dir.Path);
        store.Set("Pixel", Red);
        var image = store.Load("Pixel")!;
        Assert.True(image.IsFrozen);
        Assert.Same(image, store.Load("pixel"));
        File.Delete(store.PathOf("Pixel"));   // would throw while locked
        Assert.Same(image, store.Load("Pixel"));   // still cached
    }

    [Fact]
    public void A_damaged_or_empty_file_loads_as_null()
    {
        using var dir = new TempDir();
        var store = new PictureStore(dir.Path);
        File.WriteAllText(store.PathOf("Pixel"), "this is not a png");
        Assert.True(store.Has("Pixel"));
        Assert.Null(store.Load("Pixel"));
        File.WriteAllBytes(store.PathOf("Empty"), []);
        Assert.Null(store.Load("Empty"));
        Assert.Null(PictureStore.Decode([1, 2, 3]));
    }

    [Fact]
    public void Prepare_crops_to_a_centre_square_and_scales_down_to_256()
    {
        using var dir = new TempDir();
        var src = Path.Combine(dir.Path, "wide.png");
        File.WriteAllBytes(src, Png(100, 50, Colors.Red));
        Assert.Equal((50, 50), SizeOf(PictureStore.Prepare(src)));   // no upscaling

        var big = Path.Combine(dir.Path, "big.png");
        File.WriteAllBytes(big, Png(1200, 600, Colors.Lime, Colors.Blue));
        var prepared = PictureStore.Prepare(big);
        Assert.Equal((256, 256), SizeOf(prepared));
        // the centre crop of a half-green half-blue picture: both halves are there
        Assert.True(PixelAt(prepared, 20, 128).G > 200);
        Assert.True(PixelAt(prepared, 235, 128).B > 200);
    }

    [Fact]
    public void Prepare_honours_the_exif_orientation_and_never_changes_the_original()
    {
        using var dir = new TempDir();
        var src = Path.Combine(dir.Path, "photo.jpg");
        // top half red, bottom half blue, stored with orientation 6 (rotate 90 clockwise): red ends up on the right
        var pixels = new byte[64 * 64 * 4];
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                var i = (y * 64 + x) * 4;
                var top = y < 32;
                pixels[i] = (byte)(top ? 0 : 255); pixels[i + 1] = 0; pixels[i + 2] = (byte)(top ? 255 : 0); pixels[i + 3] = 255;
            }
        var meta = new BitmapMetadata("jpg");
        meta.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        var encoder = new JpegBitmapEncoder { QualityLevel = 100 };
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4), null, meta, null));
        using (var f = File.Create(src)) encoder.Save(f);
        var before = File.ReadAllBytes(src);
        var stamp = File.GetLastWriteTimeUtc(src);

        var prepared = PictureStore.Prepare(src);

        Assert.True(PixelAt(prepared, 55, 32).R > 150, "red should be on the right");
        Assert.True(PixelAt(prepared, 8, 32).B > 150, "blue should be on the left");
        Assert.Equal(before, File.ReadAllBytes(src));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(src));
        File.Delete(src);   // not locked
    }

    [Fact]
    public void Prepare_refuses_unreadable_missing_and_oversized_files_with_a_message()
    {
        using var dir = new TempDir();
        var junk = Path.Combine(dir.Path, "junk.png");
        File.WriteAllText(junk, "not a picture");
        Assert.False(string.IsNullOrWhiteSpace(Assert.Throws<PictureException>(() => PictureStore.Prepare(junk)).Message));
        Assert.Throws<PictureException>(() => PictureStore.Prepare(Path.Combine(dir.Path, "missing.png")));

        var huge = Path.Combine(dir.Path, "huge.png");
        using (var f = File.Create(huge)) f.SetLength(PictureStore.MaxFileBytes + 1);
        Assert.Contains("50 MB", Assert.Throws<PictureException>(() => PictureStore.Prepare(huge)).Message);
    }

    [Fact]
    public void Import_stores_the_app_copy_and_replaces_an_older_one()
    {
        using var dir = new TempDir();
        var store = new PictureStore(Path.Combine(dir.Path, "pictures"));
        var src = Path.Combine(dir.Path, "a.png");
        File.WriteAllBytes(src, Png(30, 30, Colors.Red));
        var changed = new List<string>();
        store.Changed += changed.Add;

        store.Import("Pixel", src);
        var first = store.Load("Pixel");
        File.WriteAllBytes(src, Png(30, 30, Colors.Blue));
        store.Import("pixel", src);

        Assert.NotSame(first, store.Load("Pixel"));
        Assert.Equal(2, changed.Count);
        Assert.Equal([PictureStore.KeyOf("Pixel") + ".png"], Directory.GetFiles(store.Folder).Select(Path.GetFileName));   // no temp left
        Assert.True(File.Exists(src));
    }

    [Fact]
    public void Remove_deletes_only_the_app_copy()
    {
        using var dir = new TempDir();
        var store = new PictureStore(Path.Combine(dir.Path, "pictures"));
        var src = Path.Combine(dir.Path, "a.png");
        File.WriteAllBytes(src, Red);
        store.Import("Pixel", src);

        store.Remove("PIXEL");
        store.Remove("never had one");   // fine

        Assert.False(store.Has("Pixel"));
        Assert.Null(store.Load("Pixel"));
        Assert.True(File.Exists(src));
    }

    // ---- save rules (ApplyChange) ----

    private static PictureStore WithPicture(TempDir dir, params string[] names)
    {
        var store = new PictureStore(Path.Combine(dir.Path, "pictures"));
        foreach (var n in names) store.Set(n, Red);
        return store;
    }

    [Fact]
    public void Rename_without_a_picture_change_copies_the_old_picture_to_a_new_name()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Old");
        store.ApplyChange("Old", "New", PictureChange.None, null, []);
        Assert.True(store.Has("New"));
        Assert.False(store.Has("Old"));   // nobody else uses the old name
    }

    [Fact]
    public void Rename_keeps_the_old_picture_while_another_stream_still_uses_the_old_name()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Old");
        store.ApplyChange("Old", "New", PictureChange.None, null, ["old"]);
        Assert.True(store.Has("New"));
        Assert.True(store.Has("Old"));
    }

    [Fact]
    public void Rename_never_overwrites_an_existing_picture_of_the_new_name()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Old");
        var blue = Png(40, 40, Colors.Blue);
        store.Set("New", blue);
        store.ApplyChange("Old", "New", PictureChange.None, null, []);
        Assert.Equal(blue, File.ReadAllBytes(store.PathOf("New")));
        Assert.False(store.Has("Old"));
    }

    [Fact]
    public void A_rename_that_only_changes_the_case_touches_nothing()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Pixel");
        store.ApplyChange("Pixel", "PIXEL", PictureChange.None, null, []);
        Assert.True(store.Has("pixel"));
    }

    [Fact]
    public void A_chosen_picture_goes_to_the_final_name_and_the_old_name_is_cleaned_up_when_unused()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Old");
        var blue = Png(40, 40, Colors.Blue);
        store.ApplyChange("Old", "New", PictureChange.Chosen, blue, []);
        Assert.Equal(blue, File.ReadAllBytes(store.PathOf("New")));
        Assert.False(store.Has("Old"));

        store.ApplyChange(null, "Fresh", PictureChange.Chosen, blue, []);   // a new stream
        Assert.True(store.Has("Fresh"));
    }

    [Fact]
    public void A_removed_picture_is_deleted_for_the_name_and_a_new_stream_without_change_stores_nothing()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Pixel");
        store.ApplyChange("Pixel", "Pixel", PictureChange.Removed, null, []);
        Assert.False(store.Has("Pixel"));

        store.ApplyChange(null, "Nobody", PictureChange.None, null, []);
        Assert.False(store.Has("Nobody"));
    }

    [Fact]
    public void Removing_a_stream_deletes_the_picture_only_when_no_other_stream_has_the_name()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Pixel");
        store.RemoveIfUnused("Pixel", ["pixel", "Other"]);
        Assert.True(store.Has("Pixel"));
        store.RemoveIfUnused("Pixel", ["Other"]);
        Assert.False(store.Has("Pixel"));
    }

    [Fact]
    public void A_failing_write_leaves_the_old_picture_and_no_temp_file()
    {
        using var dir = new TempDir();
        var store = WithPicture(dir, "Pixel");
        // a folder where the picture file should be makes the replace fail
        var blocked = Path.Combine(dir.Path, "pictures", PictureStore.KeyOf("Blocked") + ".png");
        Directory.CreateDirectory(blocked);
        Assert.ThrowsAny<Exception>(() => store.Set("Blocked", Red));   // IO or access denied, both handled by the dialog
        var names = Directory.GetFileSystemEntries(store.Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { PictureStore.KeyOf("Pixel") + ".png", PictureStore.KeyOf("Blocked") + ".png" }.Order(StringComparer.Ordinal), names);   // no temp file left
        Assert.True(store.Has("Pixel"));
    }
}
