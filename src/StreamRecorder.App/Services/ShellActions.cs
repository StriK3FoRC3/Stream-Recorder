using System.IO;
using System.Diagnostics;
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
/// and arguments are passed one by one, never as a command line. The app opens no web links.
/// </summary>
public sealed class ShellActions(IRecorderEngine engine) : IShellActions
{
    private static readonly string[] PlayableExtensions = [".mkv", ".mp4", ".ts"];

    /// <summary>Full path, so Windows never picks up an explorer.exe from the app or current folder.</summary>
    private static readonly string Explorer =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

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
        var psi = new ProcessStartInfo(Explorer) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("/select," + full);
        Process.Start(psi);
    }

    public void OpenFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return;
        var full = Path.GetFullPath(path);
        if (string.Equals(full, Path.GetFullPath(engine.RecordingsFolderPath), StringComparison.OrdinalIgnoreCase))
            Directory.CreateDirectory(full);   // the recordings folder may have been deleted since the start
        if (!Directory.Exists(full)) return;
        var psi = new ProcessStartInfo(Explorer) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add(full);
        Process.Start(psi);
    }

    /// <summary>The full path when the list of recordings holds exactly this file, otherwise null.</summary>
    private string? KnownRecording(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        return engine.Recordings.Any(r => string.Equals(r.FilePath, full, StringComparison.OrdinalIgnoreCase)) ? full : null;
    }
}
