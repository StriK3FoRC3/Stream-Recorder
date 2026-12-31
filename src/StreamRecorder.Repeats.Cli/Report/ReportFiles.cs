using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Cli.Report;

internal static class ReportFiles
{
    /// <summary>Writes report.html and report.md into the folder.</summary>
    public static async Task WriteAsync(ScanReport report, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        foreach ((string name, string text) in new[]
                 {
                     ("report.html", HtmlReport.Render(report)),
                     ("report.md", MarkdownReport.Render(report)),
                 })
        {
            // Temp file first, like report.json.
            string path = Path.Combine(folder, name);
            await File.WriteAllTextAsync(path + ".tmp", text, cancellationToken);
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }
}
