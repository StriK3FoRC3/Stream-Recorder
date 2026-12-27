using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Streams with the same name share one folder; the files are told apart by number.</summary>
public class SameNameFolderTests
{
    [Fact]
    public async Task Two_streams_with_the_same_name_and_different_links_record_into_one_folder_with_two_file_names()
    {
        await using var kit = new EngineKit(time: new FakeClock());
        var engine = kit.Engine;
        var a = engine.AddChannel("Pixel", "rtsp://stream.vrcdn.live/live/pixel", true, RecorderChoice.Auto);
        var b = engine.AddChannel("pixel", "https://www.twitch.tv/pixel", true, RecorderChoice.Auto);
        Assert.NotEqual(a.Id, b.Id);

        var host = (IChannelHost)engine;   // the same second: the clock does not move
        var first = host.BeginRecording(a, SourceKind.Direct, null);
        var second = host.BeginRecording(b, SourceKind.Page, null);

        Assert.Equal(Path.GetDirectoryName(first.FilePath), Path.GetDirectoryName(second.FilePath), ignoreCase: true);
        Assert.NotEqual(Path.GetFileName(first.FilePath), Path.GetFileName(second.FilePath), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(kit.Paths.Recordings, "Pixel"), Path.GetDirectoryName(first.FilePath), ignoreCase: true);
    }
}
