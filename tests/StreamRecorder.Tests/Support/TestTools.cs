using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>The real tools of the repo (tools\ffmpeg, tools\streamlink), found by walking up from the test folder.</summary>
public static class TestTools
{
    private static readonly ToolLocator Locator = new(new AppPaths(AppContext.BaseDirectory), pathVariable: "", walkUp: true);

    public static string? Ffmpeg { get; } = Locator.FindFfmpeg();
    public static string? Streamlink { get; } = Locator.FindStreamlink();
}

/// <summary>A test that needs tools\ffmpeg\ffmpeg.exe. It is skipped when the file is missing.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (TestTools.Ffmpeg == null) Skip = "tools\\ffmpeg\\ffmpeg.exe is missing";
    }
}

/// <summary>A theory that needs tools\ffmpeg\ffmpeg.exe. It is skipped when the file is missing.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute()
    {
        if (TestTools.Ffmpeg == null) Skip = "tools\\ffmpeg\\ffmpeg.exe is missing";
    }
}

/// <summary>A test that needs tools\streamlink\bin\streamlink.exe. It is skipped when the file is missing.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StreamlinkFactAttribute : FactAttribute
{
    public StreamlinkFactAttribute()
    {
        if (TestTools.Streamlink == null) Skip = "tools\\streamlink\\bin\\streamlink.exe is missing";
    }
}
