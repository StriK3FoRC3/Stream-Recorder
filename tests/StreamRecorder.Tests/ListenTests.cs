using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>A test that needs a sound device. It is skipped on a machine without one.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AudioDeviceFactAttribute : FactAttribute
{
    public AudioDeviceFactAttribute()
    {
        if (!WaveOutAudio.HasDevice) Skip = "this machine has no sound device";
    }
}

/// <summary>Listening without ffmpeg: the Matroska scanner, the formats, the volume, the settings, the real sound output.</summary>
public class ListenTests
{
    private static readonly byte[] ClusterId = [0x1F, 0x43, 0xB6, 0x75];
    private static readonly byte[] Ebml = [0x1A, 0x45, 0xDF, 0xA3];

    /// <summary>EBML magic, then padding (a stand-in for the header).</summary>
    private static byte[] Header(int length = 40)
    {
        var header = new byte[length];
        Ebml.CopyTo(header, 0);
        return header;
    }

    /// <summary>A Cluster: id, a size field of <paramref name="sizeLength"/> bytes, then the element id that must follow, then filler.</summary>
    private static byte[] Cluster(int sizeLength = 3, byte next = 0xE7, int filler = 20, bool unknownSize = false)
    {
        var size = new byte[sizeLength];
        size[0] = (byte)(0x80 >> (sizeLength - 1));   // the length marker bit
        if (unknownSize)
        {
            size[0] = (byte)(0xFF >> (sizeLength - 1));
            for (var i = 1; i < sizeLength; i++) size[i] = 0xFF;
        }
        else
        {
            size[^1] |= 0x10;
        }
        return [.. ClusterId, .. size, next, .. new byte[filler]];
    }

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    // ---- Matroska scanner ----

    [Fact]
    public void The_header_ends_at_the_first_cluster()
    {
        var header = Header(300);
        var data = Join(header, Cluster(), Cluster());
        Assert.Equal(300, MatroskaScanner.FindFirstCluster(data));
        Assert.True(MatroskaScanner.IsEbml(data));
    }

    [Fact]
    public void Every_valid_cluster_start_is_found_and_the_second_to_last_is_the_start_point()
    {
        var first = Cluster();
        var second = Cluster(filler: 50);
        var third = Cluster(filler: 7);
        var data = Join(Header(), first, second, third);
        var secondAt = 40 + first.Length;
        Assert.Equal(secondAt, MatroskaScanner.FindStartCluster(data));
        Assert.True(MatroskaScanner.IsClusterStart(data, 40));
        Assert.True(MatroskaScanner.IsClusterStart(data, secondAt));
        Assert.True(MatroskaScanner.IsClusterStart(data, secondAt + second.Length));
    }

    [Fact]
    public void One_cluster_is_the_start_point_and_none_gives_minus_one()
    {
        Assert.Equal(40, MatroskaScanner.FindStartCluster(Join(Header(), Cluster())));
        Assert.Equal(-1, MatroskaScanner.FindStartCluster(Header()));
        Assert.Equal(-1, MatroskaScanner.FindFirstCluster(Header()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Size_fields_of_one_to_eight_bytes_are_accepted(int length)
    {
        Assert.Equal(length, MatroskaScanner.SizeLength((byte)(0x80 >> (length - 1))));
        var data = Join(Header(), Cluster(length));
        Assert.Equal(40, MatroskaScanner.FindFirstCluster(data));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public void The_unknown_size_value_is_accepted(int length)
    {
        var data = Join(Header(), Cluster(length, unknownSize: true));
        Assert.True(MatroskaScanner.IsClusterStart(data, 40));
    }

    [Fact]
    public void A_size_field_that_starts_with_a_zero_byte_is_not_valid()
    {
        Assert.Equal(0, MatroskaScanner.SizeLength(0x00));
        var data = Join(Header(), ClusterId, [0x00, 0xE7, 0, 0, 0]);
        Assert.False(MatroskaScanner.IsClusterStart(data, 40));
        Assert.Equal(-1, MatroskaScanner.FindFirstCluster(data));
    }

    [Fact]
    public void The_Cluster_id_needs_a_timestamp_or_a_crc_after_the_size_field()
    {
        Assert.True(MatroskaScanner.IsClusterStart(Join(Header(), Cluster(next: 0xBF)), 40));   // CRC-32
        Assert.True(MatroskaScanner.IsClusterStart(Join(Header(), Cluster(next: 0xE7)), 40));   // Timestamp
        Assert.False(MatroskaScanner.IsClusterStart(Join(Header(), Cluster(next: 0xA3)), 40));  // SimpleBlock: not a cluster
        Assert.False(MatroskaScanner.IsClusterStart(Join(Header(), Cluster(next: 0x00)), 40));
    }

    [Fact]
    public void A_fake_cluster_id_inside_other_data_is_skipped()
    {
        // the id bytes sit in a SeekHead-like entry, followed by something that is no size + timestamp
        var fake = Join(ClusterId, [0x53, 0xAC, 0x81, 0x02, 0x03]);
        var real = Cluster();
        var data = Join(Header(), fake, real);
        Assert.Equal(40 + fake.Length, MatroskaScanner.FindFirstCluster(data));
        Assert.Equal(40 + fake.Length, MatroskaScanner.FindStartCluster(data));
    }

    [Fact]
    public void A_candidate_that_the_end_of_the_buffer_cuts_off_is_not_accepted()
    {
        var whole = Cluster(filler: 0);   // id (4) + size (3) + E7 (1) = 8 bytes
        for (var cut = 0; cut < whole.Length; cut++)
        {
            var data = Join(Header(), whole[..cut]);
            Assert.False(MatroskaScanner.IsClusterStart(data, 40), $"cut after {cut} bytes");
            Assert.Equal(-1, MatroskaScanner.FindFirstCluster(data));
        }
        Assert.True(MatroskaScanner.IsClusterStart(Join(Header(), whole), 40));
        // a cut-off last cluster does not count: the one before it is the only one
        var cutOff = Join(Header(), Cluster(), whole[..5]);
        Assert.Equal(40, MatroskaScanner.FindStartCluster(cutOff));
    }

    [Fact]
    public void Empty_tiny_and_clusterless_data_is_handled()
    {
        Assert.Equal(-1, MatroskaScanner.FindFirstCluster([]));
        Assert.Equal(-1, MatroskaScanner.FindStartCluster([]));
        Assert.Equal(-1, MatroskaScanner.FindStartCluster([0x1F]));
        Assert.Equal(-1, MatroskaScanner.FindStartCluster(ClusterId));
        Assert.False(MatroskaScanner.IsClusterStart([], 0));
        Assert.False(MatroskaScanner.IsClusterStart(Cluster(), -1));
        Assert.False(MatroskaScanner.IsClusterStart(Cluster(), 999));
        Assert.False(MatroskaScanner.IsClusterStart(Cluster(), int.MaxValue));
        Assert.False(MatroskaScanner.IsEbml([0x1A, 0x45]));
        Assert.Equal(-1, MatroskaScanner.FindStartCluster(new byte[100_000]));   // no cluster in the window
    }

    [Fact]
    public void A_pattern_of_back_to_back_cluster_ids_does_not_loop_forever()
    {
        var data = new byte[4000];
        for (var i = 0; i + 3 < data.Length; i += 4) ClusterId.CopyTo(data, i);
        Assert.Equal(-1, MatroskaScanner.FindFirstCluster(data));
        Assert.Equal(-1, MatroskaScanner.FindStartCluster(data));
    }

    [Fact]
    public void Random_bytes_never_break_the_scanner_and_every_hit_is_a_valid_cluster_start()
    {
        var random = new Random(1234);
        for (var round = 0; round < 2000; round++)
        {
            var data = new byte[random.Next(0, 600)];
            random.NextBytes(data);
            // plant id bytes, some followed by junk, some cut off at the end
            for (var plant = random.Next(0, 6); plant > 0 && data.Length >= 4; plant--)
                ClusterId.CopyTo(data, random.Next(0, data.Length - 3));
            var first = MatroskaScanner.FindFirstCluster(data);
            var start = MatroskaScanner.FindStartCluster(data);
            Assert.InRange(first, -1, data.Length - 1);
            Assert.InRange(start, -1, data.Length - 1);
            if (first >= 0) Assert.True(MatroskaScanner.IsClusterStart(data, first));
            if (start >= 0) Assert.True(MatroskaScanner.IsClusterStart(data, start));
            Assert.Equal(first < 0, start < 0);
            for (var i = -2; i < data.Length + 2; i++) MatroskaScanner.IsClusterStart(data, i);   // no index throws
        }
    }

    [Fact]
    public async Task A_matroska_file_without_a_cluster_in_the_first_4_MB_fails_at_once()
    {
        using var dir = new TempDir();
        var file = dir.Combine("big.mkv");
        File.WriteAllBytes(file, Join(Header(), new byte[5 * 1024 * 1024]));
        var reader = new TailReader(file, DateTime.UtcNow);
        var ex = await Assert.ThrowsAsync<ListenException>(() => reader.OpenAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Listening does not work with this kind of recording", ex.Message);
        Assert.True(reader.Released.IsCompleted);
    }

    [Fact]
    public async Task A_recording_that_ended_before_the_reader_opened_it_is_never_opened()
    {
        using var dir = new TempDir();
        var file = dir.Combine("ended.mkv");
        File.WriteAllBytes(file, Join(Header(), Cluster(), Cluster()));
        var reader = new TailReader(file, DateTime.UtcNow);
        reader.Finish();
        await Assert.ThrowsAsync<ListenException>(() => reader.OpenAsync(CancellationToken.None));
        Assert.True(reader.Released.IsCompleted);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }   // nobody holds it
    }

    // ---- formats ----

    private static byte[] TsBytes(int packets, bool secondSync = true)
    {
        var data = new byte[packets * 188];
        for (var i = 0; i < packets; i++) data[i * 188] = 0x47;
        if (!secondSync && packets > 1) data[188] = 0;
        return data;
    }

    [Fact]
    public void The_container_is_found_by_its_first_bytes()
    {
        Assert.Equal(ListenContainer.Matroska, ListenFormats.Sniff(Header()));
        Assert.Equal(ListenContainer.MpegTs, ListenFormats.Sniff(TsBytes(3)));
        Assert.Equal(ListenContainer.MpegTs, ListenFormats.Sniff(TsBytes(1).Concat(new byte[] { 0x47 }).ToArray()));
        Assert.Equal(ListenContainer.Unknown, ListenFormats.Sniff(TsBytes(3, secondSync: false)));   // 0x47 at 188 is missing
        Assert.Equal(ListenContainer.Unknown, ListenFormats.Sniff(TsBytes(1)));                       // too short for the second check
        Assert.Equal(ListenContainer.Unknown, ListenFormats.Sniff([]));
        Assert.Equal(ListenContainer.Unknown, ListenFormats.Sniff("\0\0\0\u0018ftypmp42"u8.ToArray()));   // an mp4 file
        Assert.Equal(ListenContainer.Unknown, ListenFormats.Sniff(new byte[1000]));
    }

    [Fact]
    public void The_ts_start_is_a_multiple_of_188_about_six_seconds_before_the_end()
    {
        // 1 MB per second, 20 s old: 6 s = 6 MB before the end
        var size = 20L * 1024 * 1024;
        var start = ListenFormats.TsStart(size, TimeSpan.FromSeconds(20));
        Assert.Equal(0, start % 188);
        Assert.InRange(size - start, 6L * 1024 * 1024 - 188, 6L * 1024 * 1024 + 188);

        // a slow stream: at least 256 KB before the end
        var slow = ListenFormats.TsStart(2_000_000, TimeSpan.FromSeconds(600));
        Assert.Equal(0, slow % 188);
        Assert.InRange(2_000_000 - slow, 256 * 1024, 256 * 1024 + 188);
    }

    [Fact]
    public void The_ts_start_is_zero_for_a_small_or_young_file()
    {
        Assert.Equal(0, ListenFormats.TsStart(100_000, TimeSpan.FromSeconds(30)));        // under 256 KB
        Assert.Equal(0, ListenFormats.TsStart(10_000_000, TimeSpan.FromSeconds(3)));      // younger than 6 s
        Assert.Equal(0, ListenFormats.TsStart(10_000_000, TimeSpan.Zero));
        Assert.Equal(0, ListenFormats.TsStart(10_000_000, TimeSpan.FromSeconds(-5)));
        Assert.Equal(0, ListenFormats.TsStart(0, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task The_tail_reader_says_plainly_when_a_recording_cannot_be_listened_to()
    {
        using var dir = new TempDir();
        var junk = dir.Combine("other.bin");
        File.WriteAllBytes(junk, new byte[5000]);
        var reader = new TailReader(junk, DateTime.UtcNow);
        var ex = await Assert.ThrowsAsync<ListenException>(() => reader.OpenAsync(CancellationToken.None));
        Assert.Equal("Listening does not work with this kind of recording", ex.Message);
        Assert.True(reader.Released.IsCompleted);   // the file is not kept open

        var mp4 = dir.Combine("x.mp4");
        File.WriteAllBytes(mp4, [.. "\0\0\0\u0018ftypmp42"u8.ToArray(), .. new byte[500]]);
        await Assert.ThrowsAsync<ListenException>(() => new TailReader(mp4, DateTime.UtcNow).OpenAsync(CancellationToken.None));
    }

    // ---- volume ----

    private static byte[] Samples(params short[] samples) => [.. samples.SelectMany(s => BitConverter.GetBytes(s))];

    private static short[] ToSamples(byte[] bytes) =>
        [.. Enumerable.Range(0, bytes.Length / 2).Select(i => BitConverter.ToInt16(bytes, i * 2))];

    private static readonly short[] Sample = [1000, -1000, 32767, -32768, 1, -1, 0, 20000];

    [Fact]
    public void Volume_zero_gives_exact_silence_and_100_changes_nothing()
    {
        var pcm = Samples(Sample);
        var silent = (byte[])pcm.Clone();
        PcmVolume.Scale(silent, 0);
        Assert.All(silent, b => Assert.Equal(0, b));

        var same = (byte[])pcm.Clone();
        PcmVolume.Scale(same, 100);
        Assert.Equal(pcm, same);
    }

    [Fact]
    public void Volume_50_halves_the_samples_and_other_values_scale_linearly()
    {
        var half = Samples(Sample);
        PcmVolume.Scale(half, 50);
        Assert.Equal(new short[] { 500, -500, 16383, -16384, 0, 0, 0, 10000 }, ToSamples(half));

        var seventy = Samples(1000, -1000, 32767, -32768);
        PcmVolume.Scale(seventy, 70);
        Assert.Equal(new short[] { 700, -700, 22936, -22937 }, ToSamples(seventy));
    }

    [Fact]
    public void Odd_byte_counts_across_chunks_keep_every_sample_and_channel_whole()
    {
        var pcm = Samples(Sample);   // 8 samples = 16 bytes = 4 stereo frames
        foreach (var split in new[] { 1, 2, 3, 5, 7, 9, 15 })
        {
            var volume = new PcmVolume();
            var output = new byte[pcm.Length + 8];
            var all = new List<byte>();
            foreach (var chunk in new[] { pcm[..split], pcm[split..] })
            {
                var count = volume.Process(chunk, output, 50);
                Assert.Equal(0, count % PcmVolume.FrameBytes);   // only whole frames go out
                all.AddRange(output[..count]);
            }
            var expected = Samples(Sample);
            PcmVolume.Scale(expected, 50);
            Assert.Equal(expected, all.ToArray());
        }
    }

    [Fact]
    public void Single_bytes_one_by_one_give_the_same_result()
    {
        var pcm = Samples(Sample);
        var volume = new PcmVolume();
        var output = new byte[8];
        var all = new List<byte>();
        foreach (var b in pcm) all.AddRange(output[..volume.Process([b], output, 0)]);
        Assert.Equal(pcm.Length, all.Count);
        Assert.All(all, b => Assert.Equal(0, b));
    }

    // ---- settings ----

    [Fact]
    public async Task The_listen_volume_is_clamped_and_defaults_to_70()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        Assert.Equal(70, engine.Settings.ListenVolume);

        engine.UpdateSettings(s => s with { ListenVolume = 250 });
        Assert.Equal(100, engine.Settings.ListenVolume);
        engine.UpdateSettings(s => s with { ListenVolume = -4 });
        Assert.Equal(0, engine.Settings.ListenVolume);
        engine.UpdateSettings(s => s with { ListenVolume = 35 });
        Assert.Equal(35, engine.Settings.ListenVolume);
    }

    [Fact]
    public async Task Old_settings_without_a_listen_volume_load_as_70_and_a_wild_one_is_clamped()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"), """{ "DirectCheckSeconds": 20, "Format": "Mkv" }""");
        Assert.Equal(70, kit.Create().Settings.ListenVolume);
        Assert.Equal(70, new AppSettings().ListenVolume);

        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"), """{ "ListenVolume": 900 }""");
        Assert.Equal(100, kit.Create().Settings.ListenVolume);
    }

    [Fact]
    public void The_wait_for_a_recording_to_come_back_is_60_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), new EngineOptions().ListenWait);
    }

    // ---- the engine without a recording ----

    [Fact]
    public async Task Listening_to_a_channel_that_is_not_recording_gives_a_reason_and_starts_nothing()
    {
        await using var kit = new EngineKit();
        var engine = kit.Engine;
        var channel = engine.AddChannel("DJ One", "https://stream.vrcdn.live/live/dj.live.ts", false, RecorderChoice.Auto);
        var seen = new List<ListenStatus>();
        engine.ListeningChanged += seen.Add;
        Assert.Equal(new ListenStatus(null, ListenState.Off, null), engine.Listening);

        engine.StartListening(channel.Id);

        Assert.Equal(new ListenStatus(channel.Id, ListenState.Off, "The stream is not being recorded"), engine.Listening);
        Assert.Equal([engine.Listening], seen);
        Assert.Contains(engine.Activity, a => a.Level == ActivityLevel.Warning && a.ChannelName == "DJ One"
            && a.Message == "could not listen: The stream is not being recorded");
        Assert.Empty(engine.ListenSessions);
        Assert.Empty(kit.Audio.Outputs);

        engine.StartListening(Guid.NewGuid());   // not in the list: ignored
        Assert.Single(seen);

        engine.StopListening();
        Assert.Equal(new ListenStatus(null, ListenState.Off, null), engine.Listening);
    }

    // ---- the real sound output ----

    [AudioDeviceFact]
    public void The_real_sound_output_plays_half_a_second_of_silence()
    {
        using var output = WaveOutAudio.Open();
        var silence = new byte[WaveOutAudio.BytesPerSecond / 2];   // zeros only: nothing is audible
        output.Write(silence);
        output.Write(silence.AsSpan(0, 1001));   // an odd count and a partial buffer are fine
        output.Drain();
        output.Stop();
        output.Write(silence);    // after Stop: ignored, no error
        output.Dispose();
        output.Dispose();         // twice is fine
    }

    [AudioDeviceFact]
    public async Task The_real_sound_output_survives_quick_open_and_stop_from_other_threads()
    {
        var silence = new byte[WaveOutAudio.BytesPerSecond];   // zeros only: nothing is audible
        for (var round = 0; round < 10; round++)
        {
            var output = WaveOutAudio.Open();
            var writer = Task.Run(() => output.Write(silence));   // blocks once about 400 ms is queued
            await Task.Delay(round * 10);
            await Task.Run(output.Stop);                          // another thread: the blocked write returns
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
            output.Dispose();
        }
    }
}
