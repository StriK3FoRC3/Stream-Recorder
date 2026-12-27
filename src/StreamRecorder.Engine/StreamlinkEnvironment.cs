using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>
/// Keeps streamlink's config and cache inside the app folder (spec 6.3). Streamlink on Windows reads
/// %APPDATA%\streamlink\config, so pointing APPDATA at data\streamlink-home moves all of it.
/// </summary>
internal static class StreamlinkEnvironment
{
    public static string Home(AppPaths paths) => Path.Combine(paths.Data, "streamlink-home");

    /// <summary>Extra environment variables for EVERY streamlink start. Creates the folder.</summary>
    public static IReadOnlyDictionary<string, string> Variables(AppPaths paths)
    {
        var home = Home(paths);
        Directory.CreateDirectory(home);
        return new Dictionary<string, string> { ["APPDATA"] = home };
    }
}
