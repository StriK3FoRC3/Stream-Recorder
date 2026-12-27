using System.Collections.Concurrent;
using StreamRecorder.Core;

namespace StreamRecorder.Engine;

/// <summary>
/// Asks "streamlink --can-handle-url" once per link and remembers the answer (spec 4.2). <see cref="CanHandle"/> only
/// reads the cache, so classifying a link never waits for a process; <see cref="Warm"/> starts the question.
/// </summary>
internal sealed class StreamlinkUrlCheck(AppPaths paths, Func<string?> streamlinkPath, ChildProcessJob job) : IStreamlinkUrlCheck
{
    private readonly ConcurrentDictionary<string, bool> _answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _asking = new(StringComparer.OrdinalIgnoreCase);

    public bool? CanHandle(string url) => _answers.TryGetValue(url, out var answer) ? answer : null;

    /// <summary>Starts the check in the background when the link can only be classified by streamlink.</summary>
    public void Warm(string url, RecorderChoice recorder)
    {
        try { StreamUrl.Classify(url, recorder, new Starter(this)); }
        catch (UserInputException) { }   // not a valid link: nothing to ask
    }

    private void Ask(string url)
    {
        if (_answers.ContainsKey(url) || streamlinkPath() is not { } streamlink || !_asking.TryAdd(url, true)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var run = await ProcessRunner.RunAsync(streamlink, ["--can-handle-url", url], TimeSpan.FromSeconds(20),
                    StreamlinkEnvironment.Variables(paths), job: job).ConfigureAwait(false);
                if (run.Started && !run.TimedOut && run.ExitCode is 0 or 1) _answers[url] = run.ExitCode == 0;
            }
            finally
            {
                _asking.TryRemove(url, out _);
            }
        });
    }

    /// <summary>Classify calls it only for links it cannot decide itself.</summary>
    private sealed class Starter(StreamlinkUrlCheck owner) : IStreamlinkUrlCheck
    {
        public bool? CanHandle(string url)
        {
            owner.Ask(url);
            return null;
        }
    }
}
