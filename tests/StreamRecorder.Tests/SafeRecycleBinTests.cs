using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

/// <summary>Skipped unless SR_TRASH_TEST=1: the test puts one tiny file into the real Recycle Bin.</summary>
internal sealed class RealBinFactAttribute : FactAttribute
{
    public RealBinFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SR_TRASH_TEST") != "1") Skip = "Set SR_TRASH_TEST=1 to move one tiny test file into the real Recycle Bin.";
    }
}

/// <summary>The Recycle Bin helper: a file may go to the bin, but it is never lost. The shell call is replaced by a fake here (the real one is tested once at the end).</summary>
public class SafeRecycleBinTests
{
    private static string Make(TempDir dir, string name = "show.mkv", string text = "recording")
    {
        var path = dir.Combine(name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string KeepFile(string path) => path + SafeRecycleBin.KeepSuffix;

    [Fact]
    public void When_the_shell_moves_the_file_into_the_bin_it_is_gone_and_no_safety_link_is_left()
    {
        using var dir = new TempDir();
        var bin = Directory.CreateDirectory(dir.Combine("bin")).FullName;
        var path = Make(dir);
        // the bin renames the file on the same drive: the data stays, under a new name
        var recycle = new SafeRecycleBin(p => { File.Move(p, Path.Combine(bin, "$R123.mkv")); return true; });

        var outcome = recycle.MoveToBin(path);

        Assert.True(outcome.Moved);
        Assert.Null(outcome.Reason);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(KeepFile(path)));
        Assert.Equal("recording", File.ReadAllText(Path.Combine(bin, "$R123.mkv")));
    }

    [Fact]
    public void When_the_shell_deletes_the_file_for_good_it_is_given_back()
    {
        using var dir = new TempDir();
        var path = Make(dir);
        var recycle = new SafeRecycleBin(p => { File.Delete(p); return true; });   // the trap: reported as success, but not in the bin

        var outcome = recycle.MoveToBin(path);

        Assert.False(outcome.Moved);
        Assert.NotNull(outcome.Reason);
        Assert.Equal("recording", File.ReadAllText(path));   // back under its own name
        Assert.False(File.Exists(KeepFile(path)));
    }

    [Fact]
    public void When_the_shell_deletes_the_file_for_good_and_reports_a_failure_it_is_given_back_too()
    {
        using var dir = new TempDir();
        var path = Make(dir);
        var recycle = new SafeRecycleBin(p => { File.Delete(p); return false; });

        var outcome = recycle.MoveToBin(path);

        Assert.False(outcome.Moved);
        Assert.Equal("recording", File.ReadAllText(path));
        Assert.False(File.Exists(KeepFile(path)));
    }

    [Fact]
    public void When_the_shell_does_nothing_the_file_stays_and_the_link_is_removed()
    {
        using var dir = new TempDir();
        var path = Make(dir);

        var outcome = new SafeRecycleBin(_ => false).MoveToBin(path);

        Assert.False(outcome.Moved);
        Assert.Equal("recording", File.ReadAllText(path));
        Assert.False(File.Exists(KeepFile(path)));
    }

    [Fact]
    public void A_shell_that_throws_leaves_the_file_alone()
    {
        using var dir = new TempDir();
        var path = Make(dir);

        var outcome = new SafeRecycleBin(_ => throw new InvalidOperationException("no")).MoveToBin(path);

        Assert.False(outcome.Moved);
        Assert.Equal("recording", File.ReadAllText(path));
        Assert.False(File.Exists(KeepFile(path)));
    }

    [Fact]
    public void A_file_that_already_has_a_second_name_does_not_fool_the_check()
    {
        using var dir = new TempDir();
        var path = Make(dir);
        // somebody else already holds a second name of the file: deleting ours for good must still be seen
        var other = Make(dir, "other-name.mkv");
        File.Delete(other);
        Assert.True(Link(other, path));
        var recycle = new SafeRecycleBin(p => { File.Delete(p); return true; });

        var outcome = recycle.MoveToBin(path);

        Assert.False(outcome.Moved);
        Assert.Equal("recording", File.ReadAllText(path));
    }

    [Fact]
    public void A_file_that_is_missing_is_refused()
    {
        using var dir = new TempDir();
        var called = false;
        var outcome = new SafeRecycleBin(_ => { called = true; return true; }).MoveToBin(dir.Combine("gone.mkv"));
        Assert.False(outcome.Moved);
        Assert.False(called);
    }

    [Fact]
    public void A_network_path_is_refused_before_the_shell_is_called()
    {
        var called = false;
        var outcome = new SafeRecycleBin(_ => { called = true; return true; }).MoveToBin(@"\\server\share\show.mkv");
        Assert.False(outcome.Moved);
        Assert.False(called);
    }

    [Fact]
    public void A_path_that_is_not_valid_is_refused()
    {
        var outcome = new SafeRecycleBin(_ => true).MoveToBin("bad\0name.mkv");
        Assert.False(outcome.Moved);
    }

    [Fact]
    public void An_earlier_safety_link_stops_the_move()
    {
        using var dir = new TempDir();
        var path = Make(dir);
        File.WriteAllText(KeepFile(path), "old");
        var called = false;

        var outcome = new SafeRecycleBin(_ => { called = true; return true; }).MoveToBin(path);

        Assert.False(outcome.Moved);
        Assert.False(called);
        Assert.True(File.Exists(path));
        Assert.Equal("old", File.ReadAllText(KeepFile(path)));   // not ours to delete
    }

    [Fact]
    public void A_relative_path_is_made_absolute_before_the_shell_sees_it()
    {
        using var dir = new TempDir();
        var path = Make(dir);
        string? seen = null;
        new SafeRecycleBin(p => { seen = p; return false; }).MoveToBin(path);
        Assert.True(Path.IsPathRooted(seen));
    }

    /// <summary>
    /// The real Recycle Bin with a tiny file. The file stays in the user's bin (nothing here ever empties the bin), so this runs only
    /// when the environment variable SR_TRASH_TEST is 1: a normal test run does not fill the bin.
    /// </summary>
    [RealBinFact]
    [Trait("Category", "Integration")]
    public void The_real_Recycle_Bin_takes_a_tiny_file_and_the_file_is_not_lost_or_left_behind()
    {
        var path = Path.Combine(Path.GetTempPath(), $"streamrecorder-trash-test-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(path, "tiny test file made by the StreamRecorder tests; it is safe to delete");
        try
        {
            var outcome = new SafeRecycleBin().MoveToBin(path);

            if (outcome.Moved)
            {
                Assert.False(File.Exists(path));
                Assert.False(File.Exists(KeepFile(path)));
            }
            else
            {
                // this machine's bin cannot take it (bin off, or the drive has no bin): the file must then still be there
                Assert.True(File.Exists(path));
                Assert.False(File.Exists(KeepFile(path)));
                Assert.False(string.IsNullOrWhiteSpace(outcome.Reason));
            }
        }
        finally
        {
            // a file that is still there (bin refused) is a test file of ours: remove it. A file in the bin is left there.
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(KeepFile(path))) File.Delete(KeepFile(path));
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    private static bool Link(string newName, string existing) => CreateHardLink(newName, existing, IntPtr.Zero);
}
