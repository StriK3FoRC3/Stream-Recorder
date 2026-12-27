using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace StreamRecorder.Engine;

/// <param name="Started">False when the program could not be started; the reason is in StdErr.</param>
internal sealed record ProcessResult(bool Started, int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => Started && !TimedOut && ExitCode == 0;
}

/// <summary>Runs a SHORT helper program and collects its output. No shell, no window.</summary>
internal static class ProcessRunner
{
    /// <summary>On timeout the whole process tree is killed. Cancelling kills it too and throws.</summary>
    /// <param name="stdOutLine">Not null: every line of stdout goes to it (one at a time, in order) instead of into
    /// <see cref="ProcessResult.StdOut"/>, which then stays empty. For long outputs that need not be kept.</param>
    public static async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken ct = default,
        ChildProcessJob? job = null, bool lowPriority = false, Action<string>? stdOutLine = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (environment != null)
            foreach (var (key, value) in environment) psi.Environment[key] = value;

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdout)
            {
                if (stdOutLine != null) stdOutLine(e.Data);
                else stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new ProcessResult(false, -1, "", ex.Message, false);
        }
        try
        {
            job?.Assign(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Kill(process);   // never leave a process behind that the job does not own
            return new ProcessResult(false, -1, "", ex.Message, false);
        }
        if (lowPriority) TrySetLowPriority(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();   // nothing waits for console input

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
            Kill(process);
            await WaitAfterKillAsync(process).ConfigureAwait(false);
            if (!timedOut) throw;
        }

        string Text(StringBuilder sb) { lock (sb) return sb.ToString(); }
        return new ProcessResult(true, timedOut ? -1 : process.ExitCode, Text(stdout), Text(stderr), timedOut);
    }

    private static void TrySetLowPriority(Process process)
    {
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }   // it is only a courtesy
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }   // already gone
    }

    // WaitForExitAsync also waits for the pipes to close; do not hang if a grandchild keeps them open.
    private static async Task WaitAfterKillAsync(Process process)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
