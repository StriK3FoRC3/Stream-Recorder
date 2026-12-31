namespace StreamRecorder.Repeats.Tests;

/// <summary>F26 of the full check (docs\review\2026-12-31-full-check.md): the left-over count file of a .ts fingerprint.</summary>
public sealed class FullCheckCacheFixesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sr-cache-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string name, int hoursOld)
    {
        string file = Path.Combine(_folder, name);
        File.WriteAllText(file, "x");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-hoursOld));
        return file;
    }

    [Fact]
    public void Old_temp_files_of_a_stopped_run_go_and_nothing_else_does()
    {
        string key = new('a', 32), run = new('b', 32), now = new('c', 32);
        string temp = Make($"{key}.{run}.tmp", 48);
        string joined = Make($"{key}.{run}.tmp.joined.tmp", 48);
        string fresh = Make($"{key}.{now}.tmp.joined.tmp", 1);
        string other = Make("notes.tmp.joined.tmp", 48);
        string longer = Make($"{key}.{run}.tmp.other.tmp", 48);

        new FingerprintCache(_folder, new Fingerprinter("none.exe")).RemoveOldTempFiles();

        Assert.False(File.Exists(temp));
        Assert.False(File.Exists(joined));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(longer));
    }
}
