using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Finished or unfinished Matroska file, judged from the first bytes (byte fixtures copied from real ffmpeg files).</summary>
public class MatroskaCheckTests
{
    private static MatroskaState Check(byte[] bytes, string name = "a.mkv")
    {
        using var dir = new TempDir();
        var file = dir.Combine(name);
        File.WriteAllBytes(file, bytes);
        return MatroskaCheck.Inspect(file);
    }

    [Fact]
    public void A_segment_with_the_unknown_size_is_unfinished() =>
        Assert.Equal(MatroskaState.Unfinished, Check(MkvFixtures.Unfinished()));

    [Fact]
    public void A_segment_with_a_real_size_is_finished() =>
        Assert.Equal(MatroskaState.Finished, Check(MkvFixtures.Finished()));

    [Fact]
    public void Only_the_first_bytes_count_not_the_size_of_the_file()
    {
        Assert.Equal(MatroskaState.Unfinished, Check(MkvFixtures.Unfinished(5_000_000)));
        Assert.Equal(MatroskaState.Finished, Check(MkvFixtures.Finished(5_000_000)));
    }

    [Fact]
    public void The_extension_may_be_in_capitals() =>
        Assert.Equal(MatroskaState.Unfinished, Check(MkvFixtures.Unfinished(), "SHOW.MKV"));

    [Theory]
    [InlineData("a.ts")]
    [InlineData("a.mp4")]
    [InlineData("a")]
    public void Only_mkv_files_are_looked_at(string name) =>
        Assert.Equal(MatroskaState.Unknown, Check(MkvFixtures.Unfinished(), name));

    [Fact]
    public void An_empty_file_is_unknown() => Assert.Equal(MatroskaState.Unknown, Check([]));

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(20)]
    [InlineData(39)]
    [InlineData(40)]    // the Segment id has not started
    [InlineData(43)]    // the Segment id is cut off
    [InlineData(44)]    // the size field has not started
    [InlineData(47)]    // the size field is cut off
    [InlineData(51)]    // one byte of the size field is missing
    public void A_short_file_is_unknown(int length) =>
        Assert.Equal(MatroskaState.Unknown, Check(MkvFixtures.Unfinished()[..length]));

    [Fact]
    public void A_file_that_is_just_long_enough_to_show_the_size_is_judged()
    {
        Assert.Equal(MatroskaState.Unfinished, Check(MkvFixtures.Unfinished()[..52]));
        Assert.Equal(MatroskaState.Finished, Check(MkvFixtures.Finished()[..52]));
    }

    [Fact]
    public void Garbage_is_unknown()
    {
        Assert.Equal(MatroskaState.Unknown, Check(new byte[10_000]));                                   // zeros
        Assert.Equal(MatroskaState.Unknown, Check(Enumerable.Repeat((byte)0xFF, 10_000).ToArray()));    // all ones
        Assert.Equal(MatroskaState.Unknown, Check("this is not a video, not even close, but it is long enough"u8.ToArray()));
        var random = new byte[10_000];
        new Random(7).NextBytes(random);
        Assert.Equal(MatroskaState.Unknown, Check(random));
    }

    [Fact]
    public void A_file_that_is_matroska_but_has_no_segment_where_it_belongs_is_unknown()
    {
        var bytes = MkvFixtures.Unfinished();
        bytes[40] = 0x1F;   // a Cluster id instead of the Segment id
        Assert.Equal(MatroskaState.Unknown, Check(bytes));
    }

    [Fact]
    public void A_size_field_that_cannot_be_valid_is_unknown()
    {
        var bytes = MkvFixtures.Unfinished();
        bytes[44] = 0x00;   // no length marker at all
        Assert.Equal(MatroskaState.Unknown, Check(bytes));
    }

    [Fact]
    public void An_ebml_header_with_the_unknown_size_is_unknown()
    {
        var bytes = MkvFixtures.Unfinished();
        bytes[4] = 0xFF;   // the header claims an unknown size: nothing says where the Segment is
        Assert.Equal(MatroskaState.Unknown, Check(bytes));
    }

    [Fact]
    public void A_missing_file_is_unknown()
    {
        using var dir = new TempDir();
        Assert.Equal(MatroskaState.Unknown, MatroskaCheck.Inspect(dir.Combine("nothing.mkv")));
        Assert.Equal(MatroskaState.Unknown, MatroskaCheck.Inspect(dir.Combine("no-folder", "nothing.mkv")));
    }

    [Fact]
    public void A_folder_named_like_a_file_is_unknown()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Combine("dir.mkv"));
        Assert.Equal(MatroskaState.Unknown, MatroskaCheck.Inspect(dir.Combine("dir.mkv")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\0name.mkv")]
    public void A_bad_path_is_unknown_and_never_throws(string path) =>
        Assert.Equal(MatroskaState.Unknown, MatroskaCheck.Inspect(path));

    [Fact]
    public void A_file_that_is_open_for_writing_can_still_be_read()
    {
        using var dir = new TempDir();
        var file = dir.Combine("running.mkv");
        using var writer = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);   // like ffmpeg while it records
        writer.Write(MkvFixtures.Unfinished(100_000));
        writer.Flush();

        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
    }

    [Fact]
    public void A_file_that_nobody_may_read_is_unknown()
    {
        using var dir = new TempDir();
        var file = dir.Combine("locked.mkv");
        using var writer = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
        writer.Write(MkvFixtures.Unfinished(100_000));
        writer.Flush();

        Assert.Equal(MatroskaState.Unknown, MatroskaCheck.Inspect(file));
    }

    [Fact]
    public void The_check_does_not_change_the_file()
    {
        using var dir = new TempDir();
        var file = dir.Combine("a.mkv");
        var bytes = MkvFixtures.Unfinished();
        File.WriteAllBytes(file, bytes);
        var written = File.GetLastWriteTimeUtc(file);

        MatroskaCheck.Inspect(file);

        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));
    }
}
