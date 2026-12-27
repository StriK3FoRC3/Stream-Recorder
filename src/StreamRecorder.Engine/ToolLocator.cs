using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>Finds ffmpeg and streamlink (spec 2) and reads their versions.</summary>
internal sealed class ToolLocator
{
#if DEBUG
    public const bool DebugBuild = true;
#else
    public const bool DebugBuild = false;
#endif

    private const string FfmpegRelative = @"tools\ffmpeg\ffmpeg.exe";
    private const string StreamlinkRelative = @"tools\streamlink\bin\streamlink.exe";

    private readonly AppPaths _paths;
    private readonly string? _pathVariable;
    private readonly bool _walkUp;

    /// <param name="pathVariable">The PATH to search last; null = the real one.</param>
    /// <param name="walkUp">Also look in up to 6 parent folders of the root. Only for DEBUG builds.</param>
    public ToolLocator(AppPaths paths, string? pathVariable = null, bool walkUp = DebugBuild)
    {
        _paths = paths;
        _pathVariable = pathVariable ?? Environment.GetEnvironmentVariable("PATH");
        _walkUp = walkUp;
    }

    public string? FindFfmpeg() => Find(FfmpegRelative, "ffmpeg.exe");
    public string? FindStreamlink() => Find(StreamlinkRelative, "streamlink.exe");

    private string? Find(string relative, string exeName)
    {
        var folder = new DirectoryInfo(_paths.Root);
        for (var level = 0; folder != null && level <= (_walkUp ? 6 : 0); level++, folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, relative);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        foreach (var dir in (_pathVariable ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), exeName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (ArgumentException) { }   // bad characters in a PATH entry
        }
        return null;
    }

    /// <summary>Finds both tools and asks them for their version.</summary>
    public async Task<ToolStatus> DetectAsync(CancellationToken ct = default, ChildProcessJob? job = null)
    {
        var ffmpeg = FindFfmpeg();
        var streamlink = FindStreamlink();
        var ffmpegInfo = Detect("FFmpeg", ffmpeg, ["-version"], null, FfmpegVersion, ct, job);
        var streamlinkInfo = Detect("Streamlink", streamlink, ["--version"], StreamlinkEnvironment.Variables(_paths), FirstLine, ct, job);
        return new ToolStatus(await ffmpegInfo, await streamlinkInfo);
    }

    private static async Task<ToolInfo> Detect(string name, string? path, string[] args,
        IReadOnlyDictionary<string, string>? env, Func<string, string?> parse, CancellationToken ct, ChildProcessJob? job)
    {
        if (path == null) return new ToolInfo(name, false, null, null);
        var result = await ProcessRunner.RunAsync(path, args, TimeSpan.FromSeconds(10), env, ct, job).ConfigureAwait(false);
        return new ToolInfo(name, true, path, result.Success ? parse(result.StdOut) : null);
    }

    private static string? FirstLine(string output) =>
        output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

    /// <summary>"ffmpeg version 9.1-essentials Copyright ..." gives "9.1-essentials".</summary>
    internal static string? FfmpegVersion(string output)
    {
        var line = FirstLine(output);
        const string prefix = "ffmpeg version ";
        if (line != null && line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return line[prefix.Length..].Split(' ')[0];
        return line;
    }
}
