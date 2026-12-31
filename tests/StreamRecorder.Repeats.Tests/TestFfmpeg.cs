namespace StreamRecorder.Repeats.Tests;

/// <summary>Where the tests find ffmpeg: SR_REPEATS_FFMPEG, else tools/ffmpeg above the test folder.</summary>
internal static class TestFfmpeg
{
    private static readonly string? Found = Find();

    public static bool Exists => Found is not null;

    public static string FullPath => Found ?? "";

    private static string? Find()
    {
        string? variable = Environment.GetEnvironmentVariable("SR_REPEATS_FFMPEG");
        if (!string.IsNullOrWhiteSpace(variable))
            return File.Exists(variable) ? variable : null;
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        for (var level = 0; folder is not null && level <= 6; level++, folder = folder.Parent)   // no further up than the app looks
        {
            string bundled = Path.Combine(folder.FullName, "tools", "ffmpeg", "ffmpeg.exe");
            if (File.Exists(bundled)) return bundled;
        }
        return null;
    }
}

/// <summary>A test that needs ffmpeg: skipped without it.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (!TestFfmpeg.Exists) Skip = "ffmpeg not found.";
    }
}

public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute()
    {
        if (!TestFfmpeg.Exists) Skip = "ffmpeg not found.";
    }
}
