namespace Nunkernel.Host;

/// <summary>
/// Switches Linux kernel tasks. Upstream suspends and resumes a Wasm stack per task with JSPI;
/// here every task runs on a CLR thread of its own, which waits with its CIL call stack intact.
///
/// Exactly one thread runs kernel code at any time (the UP kernel model). The right to run is handed over
/// in <see cref="SwitchTo"/>, which wakes the next task and then waits.
/// </summary>
/// <remarks>
/// Two things keep a hand-over cheap, and a loop of fork and exec depends on both. The thread of a task that has
/// died takes the next new task instead of ending (a thread costs a stack to map and unmap and the runtime's own
/// set-up, a new one per process otherwise). And a task's thread is woken on the processor of the task that hands
/// over to it (<see cref="TaskBaton"/>): the kernel's data is in that processor's caches, and a thread on another,
/// idle processor takes ten times as long to start running.
/// </remarks>
internal sealed class TaskSwitcher
{
    /// <summary>How many threads without a task are kept for the next new tasks; more end.</summary>
    public const int MaxIdleThreads = 16;

    /// <summary>Tasks can be woken on the processor of the task that hands over (Linux).</summary>
    public static bool CanPlaceTasks => TaskBaton.CanPlace;

    /// <summary>A thread that runs tasks, one after another, and what it waits on while its task is parked or it has none.</summary>
    private sealed class TaskThread(TaskSwitcher owner)
    {
        public readonly TaskSwitcher Owner = owner;
        // Made on the thread itself, before another thread can find this object in _parked or _idle
        public TaskBaton Baton = null!;
        // Parked: the task that resumed this one, or that its stack is dropped (the task restarted, or the kernel stopped)
        public long ResumeValue;
        public bool Drop;
        // Idle: the new task to run (ret_from_fork(Prev, Next)), or that the thread should end
        public long Prev, Next;
        public bool End;
    }

    [ThreadStatic]
    private static TaskThread? t_current;

    private readonly Lock _lock = new();
    private readonly Dictionary<long, TaskThread> _parked = [];
    private readonly Stack<TaskThread> _idle = new();
    private readonly Action<long, long> _retFromFork;
    private readonly Action<Exception> _onTaskFault;
    private readonly Action<string> _onFatal;
    private readonly int _stackSize;
    private readonly bool _placeTasks, _portableWaits;
    private readonly KernelThreads? _threads;
    private bool _stopped;
    private long _switches;
    private int _threadsStarted;
    private int _tasksStarted;

    /// <param name="placeTasks">Wake a task on the processor of the task that hands over to it, where the platform can (<see cref="CanPlaceTasks"/>).</param>
    /// <param name="portableWaits">Wait as on a platform without a better wait (for tests of that path).</param>
    /// <param name="threads">Counts the task threads this starts, from their start until they end.</param>
    public TaskSwitcher(Action<long, long> retFromFork, Action<Exception> onTaskFault, Action<string> onFatal, int stackSize,
        bool placeTasks = true, bool portableWaits = false, KernelThreads? threads = null)
    {
        _threads = threads;
        _portableWaits = portableWaits;
        _retFromFork = retFromFork;
        _onTaskFault = onTaskFault;
        _onFatal = onFatal;
        _stackSize = stackSize;
        _placeTasks = placeTasks;
    }

    public long Switches => Interlocked.Read(ref _switches);

    /// <summary>The threads started for tasks: fewer than the tasks, as a dead task's thread runs the next new one.</summary>
    public int ThreadsStarted => Volatile.Read(ref _threadsStarted);

    /// <summary>The tasks started (switches to a new task).</summary>
    public int TasksStarted => Volatile.Read(ref _tasksStarted);

    public int ParkedCount
    {
        get { lock (_lock) return _parked.Count; }
    }

    /// <summary>The threads that wait for a new task.</summary>
    public int IdleThreads
    {
        get { lock (_lock) return _idle.Count; }
    }

    /// <summary>
    /// unkernel.wasm_switch_to(prev, next, isNew, prevDead): parks prev and runs next.
    /// When prev is resumed later, returns the task that switched back to it.
    /// </summary>
    public long SwitchTo(long prev, long next, int isNew, int prevDead)
    {
        TaskThread? self = null, wake = null, dropped = null;
        lock (_lock)
        {
            if (_stopped) throw new StackDroppedException();
            _switches++;

            // Register ourselves before waking the next task, so that an immediate switch back is not lost
            if (prevDead == 0)
            {
                self = Current();
                self.Drop = false;
                _parked[prev] = self;
            }

            if (isNew != 0)
            {
                _tasksStarted++;
                // A parked task may restart on a fresh stack: drop the old one
                if (_parked.Remove(next, out dropped)) dropped.Drop = true;
                if (_idle.TryPop(out wake))
                {
                    wake.Prev = prev;
                    wake.Next = next;
                }
                else StartThread(prev, next);
            }
            else if (_parked.Remove(next, out wake))
            {
                wake.ResumeValue = prev;
            }
            else
            {
                _parked.Remove(prev);
                _onFatal($"switch to unknown task 0x{next:x}");
                throw new StackDroppedException();
            }
        }

        // Outside the lock (these are system calls). Nobody else wakes the two: they are in no list any more.
        dropped?.Baton.Release(here: false);
        wake?.Baton.Release(here: true);

        if (self is null) throw new StackDroppedException(); // prev is dead: its stack unwinds, and the thread is free

        self.Baton.Wait();
        if (self.Drop) throw new StackDroppedException();
        return self.ResumeValue;
    }

    /// <summary>
    /// unkernel.wasm_stack_drop(task): the task was started afresh on another CPU, so its stack here never runs again.
    /// Its thread unwinds and takes the next new task.
    /// </summary>
    public void DropStack(long task)
    {
        TaskThread? dropped;
        lock (_lock)
        {
            if (!_parked.Remove(task, out dropped)) return;
            dropped.Drop = true;
        }
        dropped.Baton.Release(here: false);
    }

    /// <summary>The calling thread's state: a task thread's own, or one made now (the kernel's first thread).</summary>
    private TaskThread Current()
    {
        var current = t_current;
        if (current is null || current.Owner != this)
            t_current = current = new TaskThread(this) { Baton = TaskBaton.Create(_placeTasks, _portableWaits) };
        return current;
    }

    private void StartThread(long prev, long next)
    {
        // (under _lock, before Stop: the kernel has not exited, so the count takes the thread)
        if (_threads is not null && !_threads.TryEnter()) throw new StackDroppedException();
        int number = Interlocked.Increment(ref _threadsStarted);
        var state = new TaskThread(this) { Prev = prev, Next = next };
        var thread = new Thread(() => RunTasks(state), _stackSize)
        {
            IsBackground = true,
            Name = $"kernel task {number}",
        };
        try
        {
            thread.Start();
        }
        catch
        {
            _threads?.Leave();
            throw;
        }
    }

    /// <summary>A task thread: runs its task until the task's stack is dropped, then waits for the next new task.</summary>
    private void RunTasks(TaskThread self)
    {
        self.Baton = TaskBaton.Create(_placeTasks, _portableWaits);
        t_current = self;
        try
        {
            while (true)
            {
                RunTask(self.Prev, self.Next);
                lock (_lock)
                {
                    if (_stopped || _idle.Count >= MaxIdleThreads) return;
                    _idle.Push(self);
                }
                self.Baton.Wait();
                if (self.End) return;
            }
        }
        finally
        {
            t_current = null;
            self.Baton.Dispose();
            _threads?.Leave();
        }
    }

    private void RunTask(long prev, long next)
    {
        try
        {
            _retFromFork(prev, next);
            _onFatal("task returned from ret_from_fork");
        }
        catch (StackDroppedException)
        {
            // A dead task or a stopped kernel
        }
        catch (Exception ex)
        {
            _onTaskFault(ex);
        }
    }

    /// <summary>Unwinds every parked task, ends the idle threads and refuses further switches.</summary>
    public void Stop()
    {
        TaskThread[] parked, idle;
        lock (_lock)
        {
            _stopped = true;
            parked = [.. _parked.Values];
            idle = [.. _idle];
            _parked.Clear();
            _idle.Clear();
            foreach (var thread in parked) thread.Drop = true;
            foreach (var thread in idle) thread.End = true;
        }
        foreach (var thread in parked) thread.Baton.Release(here: false);
        foreach (var thread in idle) thread.Baton.Release(here: false);
    }

    public bool IsStopped
    {
        get { lock (_lock) return _stopped; }
    }
}
