using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using StreamRecorder.Core;

namespace StreamRecorder.App.Services;

/// <summary>What the pages may ask the shell to do. View-models take this, so the real calls stay in one place.</summary>
public interface IShellActions
{
    void PlayFile(string path);
    void ShowInFolder(string path);
    void OpenFolder(string path);
}

/// <summary>
/// Opens things in Explorer and the default player. Only files of the recordings list and existing folders are accepted,
/// and the app never builds a command line for them. A folder is opened by the shell with the "explore" verb and a
/// separator at the end, a file is shown in its folder through the shell API with an item id. The app opens no web links.
/// </summary>
public sealed class ShellActions(IRecorderEngine engine) : IShellActions
{
    private static readonly string[] PlayableExtensions = [".mkv", ".mp4", ".ts"];

    /// <summary>Plays a video file of the recordings list with the default player. Anything else is ignored.</summary>
    public void PlayFile(string path)
    {
        var full = KnownRecording(path);
        if (full is null || !File.Exists(full) || !PlayableExtensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase)) return;
        Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
    }

    public void ShowInFolder(string path)
    {
        var full = KnownRecording(path);
        if (full is null || !File.Exists(full)) return;
        if (!SelectInExplorer(full) && Path.GetDirectoryName(full) is { } folder) OpenFolder(folder);
    }

    public void OpenFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return;
        var full = Path.GetFullPath(path);
        if (string.Equals(full, Path.GetFullPath(engine.RecordingsFolderPath), StringComparison.OrdinalIgnoreCase))
            Directory.CreateDirectory(full);   // the recordings folder may have been deleted since the start
        if (!Directory.Exists(full)) return;
        // The separator at the end and the folder verb: Windows can only open the folder, never a program of the same name beside it.
        var folder = Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, Verb = "explore" });
    }

    /// <summary>The full path when the list of recordings holds exactly this file, otherwise null.</summary>
    private string? KnownRecording(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        return engine.Recordings.Any(r => string.Equals(r.FilePath, full, StringComparison.OrdinalIgnoreCase)) ? full : null;
    }

    /// <summary>Opens the folder of the file with the file selected. False when Windows could not do it.</summary>
    private static bool SelectInExplorer(string file)
    {
        var item = ILCreateFromPath(file);
        if (item == IntPtr.Zero) return false;
        try
        {
            // no child items given: the item itself is selected in its parent folder
            return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) >= 0;
        }
        finally
        {
            ILFree(item);
        }
    }

    [DllImport("shell32.dll", EntryPoint = "ILCreateFromPathW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPath(string path);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr children, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(IntPtr item);
}
