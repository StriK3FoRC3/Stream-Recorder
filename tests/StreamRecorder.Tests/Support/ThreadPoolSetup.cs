using System.Runtime.CompilerServices;

namespace StreamRecorder.Tests;

/// <summary>
/// On Windows every process with redirected output keeps thread pool threads busy in blocking pipe reads
/// (two per ffmpeg for its whole life). Many tests run at once with real ffmpegs, so the pool needs more
/// threads than the default minimum (the number of cores) and only adds one every half second: timers and
/// continuations of other tests came seconds late (a 6 s timeout fired after 10 s, a watchdog saw a stall).
/// A higher minimum makes the pool create the threads at once.
/// </summary>
internal static class ThreadPoolSetup
{
    [ModuleInitializer]
    internal static void RaiseMinimum()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        if (workers < 256) ThreadPool.SetMinThreads(256, io);
    }
}
