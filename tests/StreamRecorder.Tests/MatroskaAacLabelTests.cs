using System.Buffers.Binary;
using System.Diagnostics;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>
/// The AAC label of a repaired .mkv. An unfinished file has no AAC config in its header, ffmpeg guesses AAC-LTP (object type 4)
/// while it remuxes it, Windows then refuses the sound. The helper sets the guess to AAC-LC (2) in the NEW file.
/// The fixtures are the first bytes of real files that ffmpeg wrote (see <see cref="AacFixtures"/>).
/// </summary>
public class MatroskaAacLabelTests
{
    // ---- test-side tools (written separately from the code under test) ----

    /// <summary>zlib / IEEE 802.3 CRC-32, bit by bit.</summary>
    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>The Tracks element: first byte of the payload and the end of it. The same id also sits in the SeekHead, behind 53 AB 84.</summary>
    private static (int Start, int End) TracksSpan(byte[] file)
    {
        for (var i = 0; i + 6 < file.Length; i++)
        {
            if (file[i] != 0x16 || file[i + 1] != 0x54 || file[i + 2] != 0xAE || file[i + 3] != 0x6B) continue;
            if (i >= 3 && file[i - 3] == 0x53 && file[i - 2] == 0xAB && file[i - 1] == 0x84) continue;
            var length = System.Numerics.BitOperations.LeadingZeroCount((uint)file[i + 4]) - 23;
            long size = file[i + 4] & (0xFF >> length);
            for (var k = 1; k < length; k++) size = (size << 8) | file[i + 4 + k];
            var start = i + 4 + length;
            return (start, start + (int)size);
        }
        throw new InvalidOperationException("no Tracks element");
    }

    private static bool HasCrc(byte[] file) => TracksSpan(file) is var (start, _) && file[start] == 0xBF && file[start + 1] == 0x84;

    /// <summary>Offsets of the first byte of every 2-byte CodecPrivate (63 A2 82) inside the Tracks element.</summary>
    private static List<int> ConfigOffsets(byte[] file)
    {
        var (start, end) = TracksSpan(file);
        var found = new List<int>();
        for (var i = start; i + 4 < end; i++)
            if (file[i] == 0x63 && file[i + 1] == 0xA2 && file[i + 2] == 0x82) found.Add(i + 3);
        return found;
    }

    private static bool CrcIsRight(byte[] file)
    {
        var (start, end) = TracksSpan(file);
        return BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(start + 2, 4)) == Crc32(file.AsSpan(start + 6, end - start - 6));
    }

    private static List<int> Diff(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        return Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToList();
    }

    private static string Save(TempDir dir, byte[] bytes, string name = "a.mkv")
    {
        var path = dir.Combine(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Fixes <paramref name="bytes"/> as a file and returns the bytes after it. Asserts the result of the fix is what the file holds.</summary>
    private static (AacLabelFix? Fix, byte[] After) FixBytes(byte[] bytes, bool[] guessed)
    {
        using var dir = new TempDir();
        var path = Save(dir, bytes);
        var fix = MatroskaAacLabel.Fix(path, guessed);
        var after = File.ReadAllBytes(path);
        Assert.Equal(bytes.Length, after.Length);
        return (fix, after);
    }

    /// <summary>Asserts: exactly the config bytes at <paramref name="expectedConfigs"/> (to <paramref name="newConfigByte"/> each) and the 4 CRC bytes (when there is a CRC) changed.</summary>
    private static void AssertOnlyTheLabelChanged(byte[] before, byte[] after, int[] expectedConfigs, byte[] newConfigBytes)
    {
        var allowed = new HashSet<int>(expectedConfigs);
        if (HasCrc(before)) { var s = TracksSpan(before).Start; for (var i = 2; i < 6; i++) allowed.Add(s + i); }
        var diff = Diff(before, after);
        Assert.All(diff, i => Assert.Contains(i, allowed));
        for (var k = 0; k < expectedConfigs.Length; k++)
        {
            Assert.Equal(newConfigBytes[k], after[expectedConfigs[k]]);
            Assert.Contains(expectedConfigs[k], diff);
        }
        if (HasCrc(after)) Assert.True(CrcIsRight(after), "the CRC-32 of the Tracks element is not right");
        Assert.Equal(TracksSpan(before), TracksSpan(after));
    }

    // ---- a header made of parts, for the cases no real file shows ----

    private sealed record Tr(int Type, string Codec, byte[]? Private = null, int Channels = 2);

    private static byte[] Elem(byte[] id, byte[] payload) => [.. id, .. Size(payload.Length), .. payload];

    private static byte[] Size(long n) => n < 127 ? [(byte)(0x80 | n)] : n < 16383 ? [(byte)(0x40 | (n >> 8)), (byte)n] : [(byte)(0x20 | (n >> 16)), (byte)(n >> 8), (byte)n];

    private static byte[] Entry(Tr t, int number)
    {
        List<byte> p = [];
        p.AddRange(Elem([0xD7], [(byte)number]));
        p.AddRange(Elem([0x73, 0xC5], [1, 2, 3, 4, 5, 6, 7, (byte)number]));
        p.AddRange(Elem([0x83], [(byte)t.Type]));
        p.AddRange(Elem([0x86], System.Text.Encoding.ASCII.GetBytes(t.Codec)));
        if (t.Private != null) p.AddRange(Elem([0x63, 0xA2], t.Private));
        if (t.Type == 2) p.AddRange(Elem([0xE1], [.. Elem([0xB5], [0x40, 0xE7, 0x70, 0, 0, 0, 0, 0]), .. Elem([0x9F], [(byte)t.Channels])]));
        return Elem([0xAE], [.. p]);
    }

    private static byte[] Header(IEnumerable<Tr> tracks, bool crc = true, bool unfinished = true)
    {
        List<byte> payload = [];
        var number = 1;
        foreach (var t in tracks) payload.AddRange(Entry(t, number++));
        if (crc)
        {
            var sum = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(sum, Crc32(payload.ToArray()));
            payload.InsertRange(0, [0xBF, 0x84, .. sum]);
        }
        var segmentSize = unfinished ? MkvFixtures.UnknownSize : MkvFixtures.KnownSize;
        return [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. segmentSize, 0xEC, 0x82, 0, 0, .. Elem([0x16, 0x54, 0xAE, 0x6B], [.. payload]), 0xEC, 0x82, 0, 0];
    }

    private static readonly Tr Video = new(1, "V_MPEG4/ISO/AVC", [1, 2, 3]);
    private static Tr Aac(byte[]? config, string codec = "A_AAC") => new(2, codec, config);

    // ---- FindGuessed: which sound tracks of a file that is about to be repaired only get a guessed label ----

    [Fact]
    public void An_unfinished_file_from_ffmpeg_with_AAC_has_a_guessed_label()
    {
        using var dir = new TempDir();
        Assert.Equal([true], MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.Unfinished48))!);
    }

    [Fact]
    public void A_44k_mono_file_is_guessed_too()
    {
        using var dir = new TempDir();
        Assert.Equal([true], MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.UnfinishedMono44))!);
    }

    [Fact]
    public void Two_sound_tracks_are_both_guessed_whatever_their_order()
    {
        using var dir = new TempDir();
        Assert.Equal([true, true], MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.UnfinishedVideoAudio2, "va.mkv"))!);
        Assert.Equal([true, true], MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.UnfinishedAudio2Video, "av.mkv"))!);
    }

    [Fact]
    public void Nothing_is_guessed_for_a_file_that_is_finished_or_has_no_AAC_without_a_config()
    {
        using var dir = new TempDir();
        Assert.Null(MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.Finished48, "f.mkv")));        // finished by ffmpeg: config 11 90 in the file
        Assert.Null(MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.Repaired48, "r.mkv")));        // already repaired: the label is whatever it is
        Assert.Null(MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.UnfinishedVideoOnly, "v.mkv")));
        Assert.Null(MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.UnfinishedOpus, "o.mkv")));    // unfinished, but not AAC
    }

    [Fact]
    public void An_unfinished_AAC_track_that_has_its_config_is_not_guessed()
    {
        using var dir = new TempDir();
        var file = Save(dir, Header([Video, Aac([0x12, 0x08])]));
        Assert.Equal(MatroskaState.Unfinished, MatroskaCheck.Inspect(file));
        Assert.Null(MatroskaAacLabel.FindGuessed(file));
    }

    [Fact]
    public void Only_the_plain_CodecID_is_guessed_and_only_for_the_track_without_a_config()
    {
        using var dir = new TempDir();
        // one track with a config, one without: the second is the guess
        Assert.Equal([false, true], MatroskaAacLabel.FindGuessed(Save(dir, Header([Video, Aac([0x12, 0x08]), Aac(null)]), "a.mkv"))!);
        // a CodecID that names the profile gives the right label by itself
        Assert.Null(MatroskaAacLabel.FindGuessed(Save(dir, Header([Video, Aac(null, "A_AAC/MPEG4/LC")]), "b.mkv")));
    }

    [Fact]
    public void The_file_is_only_read()
    {
        using var dir = new TempDir();
        var path = Save(dir, AacFixtures.Unfinished48);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        MatroskaAacLabel.FindGuessed(path);
        Assert.Equal(AacFixtures.Unfinished48, File.ReadAllBytes(path));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), File.GetLastWriteTimeUtc(path));
    }

    // ---- Fix: real repaired headers ----

    [Fact]
    public void The_real_fixtures_have_the_layout_the_helper_relies_on()
    {
        // the wrong guess ffmpeg makes (63 A2 82 21 90), the right label in a file ffmpeg finished itself, and a CRC element that the test-side CRC-32 agrees with
        var cfg = ConfigOffsets(AacFixtures.Repaired48).Single();
        Assert.Equal(0x21, AacFixtures.Repaired48[cfg]);
        Assert.Equal(0x90, AacFixtures.Repaired48[cfg + 1]);
        Assert.Equal(0x11, AacFixtures.Finished48[ConfigOffsets(AacFixtures.Finished48).Single()]);
        foreach (var f in new[] { AacFixtures.Repaired48, AacFixtures.Finished48, AacFixtures.RepairedMono44, AacFixtures.RepairedVideoAudio2 })
        {
            Assert.True(HasCrc(f));
            Assert.True(CrcIsRight(f));
        }
        Assert.False(HasCrc(AacFixtures.Unfinished48));   // the unfinished header has a Void where the CRC will be
    }

    [Fact]
    public void A_repaired_48k_stereo_file_gets_AAC_LC_and_a_new_CRC()
    {
        var before = AacFixtures.Repaired48;
        var (fix, after) = FixBytes(before, [true]);

        Assert.NotNull(fix);
        var cfg = ConfigOffsets(before).Single();
        Assert.Equal(0x21, before[cfg]);
        Assert.Equal(0x90, before[cfg + 1]);
        AssertOnlyTheLabelChanged(before, after, [cfg], [0x11]);
        Assert.Equal(0x90, after[cfg + 1]);   // sample rate and channels stay
    }

    [Fact]
    public void A_repaired_44k_mono_file_keeps_its_rate_and_channels()
    {
        var before = AacFixtures.RepairedMono44;
        var (fix, after) = FixBytes(before, [true]);

        Assert.NotNull(fix);
        var cfg = ConfigOffsets(before).Single();
        Assert.Equal(0x22, before[cfg]);   // object type 4, 44.1 kHz
        Assert.Equal(0x08, before[cfg + 1]);   // mono
        AssertOnlyTheLabelChanged(before, after, [cfg], [0x12]);
        Assert.Equal(0x08, after[cfg + 1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_sound_tracks_are_both_fixed_with_one_CRC(bool videoFirst)
    {
        var before = videoFirst ? AacFixtures.RepairedVideoAudio2 : AacFixtures.RepairedAudio2Video;
        var configs = ConfigOffsets(before);
        Assert.Equal(2, configs.Count);
        var (fix, after) = FixBytes(before, [true, true]);

        Assert.NotNull(fix);
        AssertOnlyTheLabelChanged(before, after, [.. configs], [(byte)(before[configs[0]] & 0x07 | 0x10), (byte)(before[configs[1]] & 0x07 | 0x10)]);
        Assert.Equal(before[configs[0] + 1], after[configs[0] + 1]);
        Assert.Equal(before[configs[1] + 1], after[configs[1] + 1]);
    }

    [Fact]
    public void Only_the_track_that_was_guessed_is_fixed()
    {
        // the first sound track had its config in the source (it may be a real LTP), the second did not
        var before = AacFixtures.RepairedVideoAudio2;
        var configs = ConfigOffsets(before);
        var (fix, after) = FixBytes(before, [false, true]);

        Assert.NotNull(fix);
        Assert.Equal(before[configs[0]], after[configs[0]]);
        AssertOnlyTheLabelChanged(before, after, [configs[1]], [(byte)(before[configs[1]] & 0x07 | 0x10)]);
    }

    [Fact]
    public void A_config_that_was_in_the_source_is_not_touched()
    {
        var (fix, after) = FixBytes(AacFixtures.Repaired48, [false]);
        Assert.Null(fix);
        Assert.Equal(AacFixtures.Repaired48, after);
    }

    [Fact]
    public void A_config_that_is_already_AAC_LC_stays()
    {
        var (fix, after) = FixBytes(AacFixtures.Finished48, [true]);
        Assert.Null(fix);
        Assert.Equal(AacFixtures.Finished48, after);
    }

    [Theory]
    [InlineData(1)]   // AAC Main
    [InlineData(3)]   // AAC SSR
    [InlineData(5)]   // SBR
    [InlineData(29)]  // PS
    public void A_config_with_another_object_type_stays(int objectType)
    {
        var before = Header([Video, Aac([(byte)((objectType << 3) | 1), 0x90])], crc: true, unfinished: false);
        var (fix, after) = FixBytes(before, [true]);
        Assert.Null(fix);
        Assert.Equal(before, after);
    }

    [Fact]
    public void A_config_of_5_bytes_stays()
    {
        var real = AacFixtures.Finished5ByteConfig;   // a real file: 63 A2 85 11 90 56 E5 00
        var (realFix, realAfter) = FixBytes(real, [true]);
        Assert.Null(realFix);
        Assert.Equal(real, realAfter);

        var before = Header([Video, Aac([0x21, 0x90, 0x56, 0xE5, 0x00])], crc: true, unfinished: false);
        var (fix, after) = FixBytes(before, [true]);
        Assert.Null(fix);
        Assert.Equal(before, after);
    }

    [Fact]
    public void Without_a_CRC_element_only_the_config_byte_changes()
    {
        var before = Header([Video, Aac([0x21, 0x90])], crc: false, unfinished: false);
        var (fix, after) = FixBytes(before, [true]);

        Assert.NotNull(fix);
        var cfg = ConfigOffsets(before).Single();
        Assert.Equal([cfg], Diff(before, after));
        Assert.Equal(0x11, after[cfg]);
        Assert.Single(fix!.Before);
    }

    [Fact]
    public void A_real_repaired_header_with_its_CRC_turned_into_a_Void_changes_one_byte()
    {
        var before = (byte[])AacFixtures.Repaired48.Clone();
        var s = TracksSpan(before).Start;
        before.AsSpan(s, 6).Clear();
        before[s] = 0xEC;
        before[s + 1] = 0x84;   // the same 6 bytes as ffmpeg's Void in the header of an unfinished file
        var (fix, after) = FixBytes(before, [true]);

        Assert.NotNull(fix);
        Assert.Single(Diff(before, after));
    }

    [Fact]
    public void A_wrong_CRC_in_the_file_means_nothing_is_changed()
    {
        var before = (byte[])AacFixtures.Repaired48.Clone();
        before[TracksSpan(before).Start + 3] ^= 0x55;
        var (fix, after) = FixBytes(before, [true]);

        Assert.Null(fix);
        Assert.Equal(before, after);
    }

    [Fact]
    public void The_fix_is_one_span_and_can_be_put_back()
    {
        using var dir = new TempDir();
        var path = Save(dir, AacFixtures.Repaired48);
        var fix = MatroskaAacLabel.Fix(path, [true]);

        Assert.NotNull(fix);
        var cfg = ConfigOffsets(AacFixtures.Repaired48).Single();
        var (start, _) = TracksSpan(AacFixtures.Repaired48);
        Assert.Equal(start + 2, fix!.Offset);                         // from the CRC value ...
        Assert.Equal(cfg + 1 - (start + 2), fix.Before.Length);       // ... to the config byte
        Assert.Equal(fix.Before.Length, fix.After.Length);
        Assert.NotEqual(AacFixtures.Repaired48, File.ReadAllBytes(path));

        Assert.True(fix.Undo());
        Assert.Equal(AacFixtures.Repaired48, File.ReadAllBytes(path));
    }

    [Fact]
    public void The_length_of_the_file_stays_and_no_other_file_appears()
    {
        using var dir = new TempDir();
        var path = Save(dir, AacFixtures.Repaired48);
        var length = new FileInfo(path).Length;
        MatroskaAacLabel.Fix(path, [true]);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Single(Directory.EnumerateFiles(dir.Path));
    }

    [Fact]
    public void A_file_longer_than_the_header_part_keeps_all_its_other_bytes()
    {
        var head = AacFixtures.Repaired48;
        byte[] big = [.. head, .. new byte[MatroskaAacLabel.HeadBytes * 3]];
        new Random(5).NextBytes(big.AsSpan(head.Length));
        var (fix, after) = FixBytes(big, [true]);

        Assert.NotNull(fix);
        Assert.All(Diff(big, after), i => Assert.True(i < head.Length));
    }

    // ---- hostile input: nothing throws, nothing hangs, nothing is changed ----

    private static void AssertNothing(string path, params bool[][] guesses)
    {
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var watch = Stopwatch.StartNew();
        Assert.Null(MatroskaAacLabel.FindGuessed(path));
        foreach (var guessed in guesses) Assert.Null(MatroskaAacLabel.Fix(path, guessed));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "took too long");
        if (before != null) Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_missing_file_does_nothing()
    {
        using var dir = new TempDir();
        AssertNothing(dir.Combine("nope.mkv"), new[] { true });
        AssertNothing(dir.Path, new[] { true });   // a folder
    }

    [Fact]
    public void An_empty_or_short_file_does_nothing()
    {
        using var dir = new TempDir();
        foreach (var length in new[] { 0, 1, 3, 4, 10, 44, 60 })
            AssertNothing(Save(dir, AacFixtures.Unfinished48[..length], $"s{length}.mkv"), new[] { true });
    }

    [Fact]
    public void Random_bytes_do_nothing()
    {
        using var dir = new TempDir();
        var random = new Random(20261215);
        for (var round = 0; round < 40; round++)
        {
            var bytes = new byte[round % 4 == 0 ? 70_000 : 3000];
            random.NextBytes(bytes);
            if (round % 2 == 1) { MkvFixtures.EbmlHeader.CopyTo(bytes, 0); MkvFixtures.SegmentId.CopyTo(bytes, 40); MkvFixtures.UnknownSize.CopyTo(bytes, 44); }
            AssertNothing(Save(dir, bytes, $"r{round}.mkv"), new[] { true }, new[] { true, false });
        }
    }

    [Fact]
    public void A_file_that_is_not_an_mkv_does_nothing()
    {
        using var dir = new TempDir();
        AssertNothing(Save(dir, AacFixtures.Unfinished48, "a.mp4"), new[] { true });
        Assert.Null(MatroskaAacLabel.FindGuessed(Save(dir, AacFixtures.Unfinished48, "a.txt")));
    }

    [Fact]
    public void Every_cut_of_a_real_header_is_safe()
    {
        using var dir = new TempDir();
        var path = dir.Combine("cut.mkv");
        foreach (var (source, guessed) in new[] { (AacFixtures.Unfinished48, new[] { true }), (AacFixtures.Repaired48, [true]), (AacFixtures.RepairedVideoAudio2, [true, true]) })
        {
            var tracksEnd = TracksSpan(source).End;
            for (var length = 0; length < source.Length; length += 7)
            {
                File.WriteAllBytes(path, source[..length]);
                var watch = Stopwatch.StartNew();
                var fix = MatroskaAacLabel.Fix(path, guessed);
                MatroskaAacLabel.FindGuessed(path);
                if (length < tracksEnd) Assert.Null(fix);   // a TrackEntry or the Tracks element cut in the middle: nothing is touched
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
                Assert.Equal(length, new FileInfo(path).Length);
                if (fix == null) Assert.Equal(source[..length], File.ReadAllBytes(path));
            }
        }
    }

    [Fact]
    public void A_size_that_points_past_the_data_does_nothing()
    {
        using var dir = new TempDir();
        // Tracks claims 1 MB (4-byte size), the file holds a few hundred bytes
        byte[] tracks = [0x16, 0x54, 0xAE, 0x6B, 0x10, 0x10, 0x00, 0x00, .. Entry(Aac([0x21, 0x90]), 1)];
        byte[] hostile = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize, .. tracks];
        AssertNothing(Save(dir, hostile, "tracks.mkv"), new[] { true });
        // an element in front of Tracks that claims more than the file has
        byte[] voidPast = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize, 0xEC, 0x4F, 0xFF, .. new byte[40], .. tracks];
        AssertNothing(Save(dir, voidPast, "void.mkv"), new[] { true });
        // an EBML header that claims more than the file has
        byte[] ebmlPast = [0x1A, 0x45, 0xDF, 0xA3, 0x4F, 0xFF, .. new byte[80]];
        AssertNothing(Save(dir, ebmlPast, "ebml.mkv"), new[] { true });
    }

    [Fact]
    public void An_8_byte_size_of_all_ones_does_nothing()
    {
        using var dir = new TempDir();
        // as the size of the Tracks element
        byte[] tracksUnknown = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize,
                                 0x16, 0x54, 0xAE, 0x6B, .. MkvFixtures.UnknownSize, 0xAE, 0x80];
        AssertNothing(Save(dir, tracksUnknown, "t.mkv"), new[] { true });
        // as the size of the first element in the Segment
        byte[] firstUnknown = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize,
                                0xEC, .. MkvFixtures.UnknownSize, .. new byte[50]];
        AssertNothing(Save(dir, firstUnknown, "f.mkv"), new[] { true });
        // as the size of a TrackEntry
        var good = Header([Video, Aac([0x21, 0x90])], crc: false, unfinished: false);
        var entry = Array.IndexOf(good, (byte)0xAE, TracksSpan(good).Start);
        var hostile = (byte[])good.Clone();
        MkvFixtures.UnknownSize.CopyTo(hostile, entry + 1);   // overwrites the size and some of the content: nothing makes sense any more
        AssertNothing(Save(dir, hostile, "e.mkv"), new[] { true });
        // as the EBML header
        byte[] ebmlUnknown = [0x1A, 0x45, 0xDF, 0xA3, .. MkvFixtures.UnknownSize, .. new byte[100]];
        AssertNothing(Save(dir, ebmlUnknown, "h.mkv"), new[] { true });
    }

    [Fact]
    public void A_size_that_would_overflow_does_nothing()
    {
        using var dir = new TempDir();
        byte[] big = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize,
                      0x16, 0x54, 0xAE, 0x6B, 0x01, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFE, 0xBF, 0x84, 0, 0, 0, 0];
        AssertNothing(Save(dir, big), new[] { true });
    }

    [Fact]
    public void Thousands_of_tiny_elements_do_nothing_and_end()
    {
        using var dir = new TempDir();
        // in the Segment: 30000 empty Void elements (EC 80) and no Tracks
        byte[] segment = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize];
        byte[] tiny = [0xEC, 0x80];
        byte[] many = [.. segment, .. Enumerable.Range(0, 30_000).SelectMany(_ => tiny)];
        AssertNothing(Save(dir, many, "seg.mkv"), new[] { true });

        // in the Tracks element: 20000 of them, then an AAC entry that would be fixed
        var entry = Entry(Aac([0x21, 0x90]), 1);
        var payload = Enumerable.Range(0, 20_000).SelectMany(_ => tiny).Concat(entry).ToArray();
        byte[] inTracks = [.. segment, 0x16, 0x54, 0xAE, 0x6B, 0x10, (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length, .. payload];
        // a 4-byte size has its marker in 0x10: the payload must fit in 28 bits and in the part that is read
        AssertNothing(Save(dir, inTracks, "tracks.mkv"), new[] { true });
    }

    [Fact]
    public void Many_TrackEntry_elements_do_nothing()
    {
        using var dir = new TempDir();
        var entries = Enumerable.Range(0, 400).SelectMany(i => Entry(Aac([0x21, 0x90]), i % 200)).ToArray();
        byte[] bytes = [.. MkvFixtures.EbmlHeader, .. MkvFixtures.SegmentId, .. MkvFixtures.UnknownSize,
                        0x16, 0x54, 0xAE, 0x6B, 0x10, (byte)(entries.Length >> 16), (byte)(entries.Length >> 8), (byte)entries.Length, .. entries];
        AssertNothing(Save(dir, bytes), Enumerable.Repeat(true, 400).ToArray());
    }

    [Fact]
    public void Random_changes_to_a_real_header_never_throw_and_never_change_the_length()
    {
        using var dir = new TempDir();
        var random = new Random(1215);
        var path = dir.Combine("fuzz.mkv");
        foreach (var (source, guessed) in new[] { (AacFixtures.Repaired48, new[] { true }), (AacFixtures.RepairedVideoAudio2, [true, true]), (AacFixtures.Unfinished48, [true]) })
        {
            for (var round = 0; round < 120; round++)
            {
                var bytes = (byte[])source.Clone();
                for (var k = random.Next(1, 6); k > 0; k--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                File.WriteAllBytes(path, bytes);
                MatroskaAacLabel.FindGuessed(path);
                var fix = MatroskaAacLabel.Fix(path, guessed);
                var after = File.ReadAllBytes(path);
                Assert.Equal(bytes.Length, after.Length);
                if (fix == null) Assert.Equal(bytes, after);
                else Assert.All(Diff(bytes, after), i => Assert.InRange((long)i, fix.Offset, fix.Offset + fix.After.Length - 1));
            }
        }
    }

    [Fact]
    public void A_locked_file_does_nothing()
    {
        using var dir = new TempDir();
        var path = Save(dir, AacFixtures.Repaired48);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(MatroskaAacLabel.FindGuessed(path));
            Assert.Null(MatroskaAacLabel.Fix(path, [true]));
        }
        Assert.Equal(AacFixtures.Repaired48, File.ReadAllBytes(path));   // and it works again once the lock is gone
        Assert.NotNull(MatroskaAacLabel.Fix(path, [true]));
    }

    [Fact]
    public void A_file_that_cannot_be_written_does_nothing()
    {
        using var dir = new TempDir();
        var path = Save(dir, AacFixtures.Repaired48);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.Null(MatroskaAacLabel.Fix(path, [true]));
            Assert.Equal(AacFixtures.Repaired48, File.ReadAllBytes(path));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void A_file_that_is_read_by_another_program_can_still_be_fixed_and_looked_at()
    {
        using var dir = new TempDir();
        var path = Save(dir, AacFixtures.Unfinished48);
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal([true], MatroskaAacLabel.FindGuessed(path)!);
    }

    [Fact]
    public void The_guess_list_must_fit_the_sound_tracks_of_the_new_file()
    {
        var (fix, after) = FixBytes(AacFixtures.Repaired48, [true, true]);
        Assert.Null(fix);
        Assert.Equal(AacFixtures.Repaired48, after);
        var (fix2, after2) = FixBytes(AacFixtures.RepairedVideoAudio2, [true]);
        Assert.Null(fix2);
        Assert.Equal(AacFixtures.RepairedVideoAudio2, after2);
        var (fix3, after3) = FixBytes(AacFixtures.RepairedVideoOnly, [true]);
        Assert.Null(fix3);
        Assert.Equal(AacFixtures.RepairedVideoOnly, after3);
    }

    [Fact]
    public void A_sound_track_that_is_not_AAC_is_never_changed()
    {
        var (fix, after) = FixBytes(AacFixtures.RepairedOpus, [true]);
        Assert.Null(fix);
        Assert.Equal(AacFixtures.RepairedOpus, after);
    }

    [Fact]
    public void The_CRC_matches_known_values()
    {
        Assert.Equal(0xCBF43926u, MatroskaAacLabel.Crc("123456789"u8));   // the standard check value of CRC-32
        Assert.Equal(0u, MatroskaAacLabel.Crc([]));
    }
}
