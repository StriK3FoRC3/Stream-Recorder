namespace StreamRecorder.Repeats.Cli;

internal static class Locations
{
    /// <summary>The folder with StreamRecorder.slnx above the program, else the current folder.</summary>
    public static string ProjectRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "StreamRecorder.slnx")))
                return folder.FullName;
        }
        return Environment.CurrentDirectory;
    }

    /// <summary>A folder for the files of this tool. obj is never published.</summary>
    public static string WorkDirectory(string name) => Path.Combine(ProjectRoot(), "obj", "repeats", name);

    public static string CacheDirectory(Arguments arguments) =>
        Path.GetFullPath(arguments.Value("--cache") ?? WorkDirectory("cache"));

    /// <summary>--ffmpeg, else SR_REPEATS_FFMPEG, else tools/ffmpeg above the program, else "ffmpeg" on PATH.</summary>
    public static string Ffmpeg(Arguments arguments) =>
        Ffmpeg(arguments, Environment.GetEnvironmentVariable("SR_REPEATS_FFMPEG"));

    internal static string Ffmpeg(Arguments arguments, string? variable)
    {
        string? given = arguments.Value("--ffmpeg");
        if (given is null && !string.IsNullOrWhiteSpace(variable))
        {
            // A relative path would depend on the current folder.
            given = Path.IsPathFullyQualified(variable)
                ? variable
                : throw new UsageException("SR_REPEATS_FFMPEG must be a full path.");
        }
        if (given is not null)
        {
            string full = Path.GetFullPath(given);
            // Windows runs .bat and .cmd files through the shell.
            if (OperatingSystem.IsWindows() && !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new UsageException("ffmpeg must be an .exe file.");
            return File.Exists(full) ? full : throw new UsageException($"ffmpeg not found: {given}");
        }

        // The copy the app uses, also when run from a build folder. Not further up than the app looks (6 parents):
        // a program planted far up the drive must not be run.
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        for (var level = 0; folder is not null && level <= 6; level++, folder = folder.Parent)
        {
            string bundled = Path.Combine(folder.FullName, "tools", "ffmpeg", "ffmpeg.exe");
            if (File.Exists(bundled)) return bundled;
        }

        string name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified) // never pick up a program from the current folder
            .Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists)
            ?? throw new UsageException("ffmpeg not found. Use --ffmpeg <path>, set SR_REPEATS_FFMPEG, or add ffmpeg to PATH.");
    }
}
