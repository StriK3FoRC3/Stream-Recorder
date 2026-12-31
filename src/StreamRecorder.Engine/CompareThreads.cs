namespace StreamRecorder.Engine;

/// <summary>
/// The threads the comparison of the repeat check runs on: a few of its own, below normal priority. So it never fills the thread pool, which reads the
/// output of the recorders and runs their watchdog, and never takes the whole PC. A thread starts when there is work and ends after <see cref="Close"/>.
/// </summary>
internal sealed class CompareThreads(int limit) : TaskScheduler
{
    private readonly LinkedList<Task> _tasks = [];   // under _tasks, like the two below
    private int _threads;
    private bool _closed;

    [ThreadStatic] private static CompareThreads? _mine;   // set on the threads of an instance

    public override int MaximumConcurrencyLevel => limit;

    /// <summary>The threads end once there is nothing left to do. Work that still comes after this is done all the same, on threads that end with it.</summary>
    public void Close()
    {
        lock (_tasks)
        {
            _closed = true;
            Monitor.PulseAll(_tasks);
        }
    }

    protected override void QueueTask(Task task)
    {
        lock (_tasks)
        {
            _tasks.AddLast(task);
            if (_threads < limit)
            {
                _threads++;
                new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Repeat comparison" }.Start();
            }
            Monitor.Pulse(_tasks);
        }
    }

    /// <summary>A thread of its own that waits for a part of its work may do that part itself: they never wait for each other in a circle.</summary>
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
        _mine == this && (!taskWasPreviouslyQueued || TryDequeue(task)) && TryExecuteTask(task);

    /// <summary>So a cancelled task that waits for a free thread ends at once.</summary>
    protected override bool TryDequeue(Task task)
    {
        lock (_tasks) return _tasks.Remove(task);
    }

    protected override IEnumerable<Task> GetScheduledTasks()
    {
        lock (_tasks) return [.. _tasks];
    }

    private void Work()
    {
        _mine = this;
        while (true)
        {
            Task task;
            lock (_tasks)
            {
                while (_tasks.Count == 0 && !_closed) Monitor.Wait(_tasks);
                if (_tasks.First is not { } first)
                {
                    _threads--;
                    return;
                }
                task = first.Value;
                _tasks.RemoveFirst();
            }
            TryExecuteTask(task);
        }
    }
}
