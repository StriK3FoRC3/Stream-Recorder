using StreamRecorder.Core;

namespace StreamRecorder.Tests;

public sealed class AppPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sr-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void PathInsideRoot_IsStoredRelativeAndRoundTrips()
    {
        var paths = new AppPaths(_root);
        var inside = Path.Combine(_root, "Recordings", "DJ", "a.mkv");

        var stored = paths.ToStored(inside);

        Assert.Equal(Path.Combine("Recordings", "DJ", "a.mkv"), stored);
        Assert.Equal(inside, paths.ToAbsolute(stored));
    }

    [Fact]
    public void PathOutsideRoot_StaysAbsolute()
    {
        var paths = new AppPaths(_root);
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere-" + Guid.NewGuid().ToString("N"), "a.mkv");

        var stored = paths.ToStored(outside);

        Assert.Equal(outside, stored);
        Assert.Equal(outside, paths.ToAbsolute(stored));
    }

    [Fact]
    public void Root_RoundTrips()
    {
        var paths = new AppPaths(_root);

        Assert.Equal(paths.Root, paths.ToAbsolute(paths.ToStored(paths.Root)));
    }

    [Fact]
    public void SiblingWithSamePrefix_IsNotInsideRoot()
    {
        var paths = new AppPaths(_root);
        var sibling = _root + "-other" + Path.DirectorySeparatorChar + "a.mkv";

        Assert.Equal(sibling, paths.ToStored(sibling));
    }

    [Fact]
    public void AppInADriveRoot_StoresPathsInsideItRelative()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;   // e.g. a USB stick: the drive letter can change
        var paths = new AppPaths(root);
        var inside = Path.Combine(root, "Recordings", "DJ", "a.mkv");

        var stored = paths.ToStored(inside);

        Assert.Equal(Path.Combine("Recordings", "DJ", "a.mkv"), stored);
        Assert.Equal(inside, paths.ToAbsolute(stored));
    }

    [Fact]
    public void EnsureCreated_MakesFoldersAndIsWritable()
    {
        var paths = new AppPaths(_root);

        paths.EnsureCreated();

        Assert.True(paths.IsWritable());
        Assert.True(Directory.Exists(paths.RecLogs));
        Assert.True(Directory.Exists(paths.Recordings));
        Assert.Empty(Directory.GetFiles(paths.Root));
    }
}
