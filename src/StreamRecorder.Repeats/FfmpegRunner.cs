using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace StreamRecorder.Repeats;

/// <summary>Runs ffmpeg. Every input is read as a local file in a known media container, nothing else.</summary>
public static partial class FfmpegRunner
{
    // ffmpeg guesses the format from the content. Without these limits a playlist or manifest with a media
    // file name makes it open other files.
    private static readonly string[] InputLimits =
        ["-protocol_whitelist", "file", "-format_whitelist", "matroska,mov,mpegts,mp3,aac,flac,wav,ogg"];

    private const int KeptLines = 20;
    private const int MaxLineLength = 500;

    /// <summary>Runs ffmpeg with the arguments. The input limits are added before every "-i".</summary>
    /// <param name="started">Gets the process right after the start. If it throws, the process is killed.</param>
    public static async Task RunAsync(
        string ffmpegPath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default,
        Action<Process>? started = null, bool lowPriority = false)
    {
        var start = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            // ffmpeg writes UTF-8. Without a console (inside a GUI app) the default would garble the paths.
            StandardErrorEncoding = Encoding.UTF8,
        };
        // max_alloc: a huge gap in the timestamps must not take gigabytes of memory to fill.
        foreach (string argument in
                 (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-max_alloc", "200000000"])
            start.ArgumentList.Add(argument);
        foreach (string argument in arguments)
        {
            if (argument == "-i")
            {
                foreach (string limit in InputLimits)
                    start.ArgumentList.Add(limit);
            }
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        var errors = new Queue<string>();
        bool gapNotFilled = false, readFailed = false;
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            gapNotFilled |= e.Data.Contains("Failed to compensate for timestamp delta", StringComparison.Ordinal);
            readFailed |= e.Data.Contains("Error during demuxing", StringComparison.Ordinal);
            errors.Enqueue(Clean(e.Data, arguments));
            if (errors.Count > KeptLines) errors.Dequeue();
        };
        process.Start();
        if (lowPriority)
            LowerPriority(process);
        try
        {
            started?.Invoke(process);
        }
        catch (Exception e)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw new FingerprintException("ffmpeg was stopped right after its start.", e);
        }
        process.BeginErrorReadLine();

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limited.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new FingerprintException(string.Create(CultureInfo.InvariantCulture,
                $"ffmpeg took longer than {timeout.TotalMinutes:0} minutes."));
        }

        // ffmpeg can end with 0 here, but the times after the gap would be wrong.
        if (gapNotFilled)
            throw new FingerprintException("The recording has a gap that is too long.");
        // And here: a read error in the middle ends the file early, so only its start would be in the result.
        if (readFailed)
            throw new FingerprintException("The recording could not be read to the end.");
        if (process.ExitCode != 0)
            throw new FingerprintException(Reason(errors, process.ExitCode));
    }

    private static void LowerPriority(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            // It ended already, or Windows refuses. Both are no reason to fail the file.
        }
    }

    // An error line can end up in the report, so full paths are cut down to file names. That happens before the
    // line is shortened: half a path would not be recognised.
    internal static string Clean(string line, IReadOnlyList<string> arguments)
    {
        line = line.Trim();
        foreach (string path in arguments.Where(Path.IsPathFullyQualified))
            line = line.Replace(path, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
        // Network paths that are not an argument as they stand (the share alone, another file next to it).
        line = NetworkPath().Replace(line, match =>
        {
            string[] parts = match.Value.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 2 ? parts[^1] : "network path";
        });
        return line.Length > MaxLineLength ? line[..MaxLineLength] : line;
    }

    // Two backslashes or slashes (not as in "https://"), server, share, and what follows. A name can hold an
    // apostrophe; a quote right before the next path is not part of it.
    [GeneratedRegex(@"(?:\\\\|(?<![\w:/])//)[^\\/\s'""]+(?:[\\/](?:(?!['\s](?:\\\\|//))[^\\/:*?""<>|])+)+[\\/]?")]
    private static partial Regex NetworkPath();

    private static string Reason(Queue<string> errors, int exitCode)
    {
        if (errors.Any(line => line.Contains("matches no streams", StringComparison.Ordinal)))
            return "The file has no audio track.";
        if (errors.Any(line => line.Contains("Format not on whitelist", StringComparison.Ordinal)))
            return "Not a supported media file.";
        if (errors.Count == 0)
            return string.Create(CultureInfo.InvariantCulture, $"ffmpeg exit code {exitCode}.");

        return errors.Last();
    }
}
