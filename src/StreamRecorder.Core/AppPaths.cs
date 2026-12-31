namespace StreamRecorder.Core;

/// <summary>All folders of the portable app, rooted at the exe folder.</summary>
public sealed class AppPaths
{
    public AppPaths(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public string Root { get; }
    public string Data => Path.Combine(Root, "data");
    /// <summary>Streamer pictures (one PNG per name, made by the app from the user's file). Created when the first one is saved.</summary>
    public string Pictures => Path.Combine(Data, "pictures");
    public string Logs => Path.Combine(Root, "logs");
    public string RecLogs => Path.Combine(Logs, "rec");
    public string Tools => Path.Combine(Root, "tools");
    public string Recordings => Path.Combine(Root, "Recordings");

    /// <summary>Path relative to the root when it lies inside the root, otherwise absolute.</summary>
    public string ToStored(string path)
    {
        var full = Path.GetFullPath(path, Root);
        if (string.Equals(full, Root, StringComparison.OrdinalIgnoreCase))
            return ".";
        var prefix = Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar;   // a drive root ("E:\") keeps its separator
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? full[prefix.Length..]
            : full;
    }

    /// <summary>Absolute path of a stored path (relative ones are resolved against the root).</summary>
    public string ToAbsolute(string stored) => Path.GetFullPath(stored, Root);

    public void EnsureCreated()
    {
        foreach (var dir in new[] { Root, Data, Logs, RecLogs, Recordings })
            Directory.CreateDirectory(dir);
    }

    /// <summary>True when a small file can be created and deleted in the root.</summary>
    public bool IsWritable()
    {
        try
        {
            Directory.CreateDirectory(Root);
            var probe = Path.Combine(Root, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
