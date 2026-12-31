using System.IO;
using StreamRecorder.Engine;

namespace StreamRecorder.App.Services;

/// <summary>Writes unhandled exceptions to logs\crash.log next to the exe. Never throws.</summary>
public static class CrashLog
{
    private static readonly object Gate = new();

    public static void Write(string source, Exception ex)
    {
        try
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "logs");
            var text = LinkMask.Credentials(ex.ToString());   // user:pass@ in a link must never reach a file
            lock (Gate)
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, "crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{source}]{Environment.NewLine}{text}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // nothing left to report to
        }
    }
}
