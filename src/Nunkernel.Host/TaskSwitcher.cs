namespace Nunkernel.Host;

/// <summary>
/// Switches Linux kernel tasks. Upstream suspends and resumes a Wasm stack per task with JSPI;
/// here every task gets its own CLR thread, which waits with its CIL call stack intact.
///
/// Exactly one thread runs kernel code at any time (the UP kernel model). The right to run is handed over
/// in <see cref="SwitchTo"/>, which wakes the next task and then waits.
/// </summary>
internal sealed class TaskSwitcher
{
    private sealed class Parked
    {
        public readonly SemaphoreSlim Signal = new(0, 1);
        public long ResumeValue;
        public bool Drop;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<long, Parked> _parked = [];
    private readonly Action<long, long> _retFromFork;
    private readonly Action<Exception> _onTaskFault;
    private readonly Action<string> _onFatal;
    private readonly int _stackSize;
    private bool _stopped;
    private long _switches;
    private int _threadsStarted;

    public TaskSwitcher(Action<long, long> retFromFork, Action<Exception> onTaskFault, Action<string> onFatal, int stackSize)
    {
        _retFromFork = retFromFork;
        _onTaskFault = onTaskFault;
        _onFatal = onFatal;
        _stackSize = stackSize;
    }

    public long Switches => Interlocked.Read(ref _switches);
    public int ThreadsStarted => Volatile.Read(ref _threadsStarted);

    public int ParkedCount
    {
        get { lock (_lock) return _parked.Count; }
    }

    /// <summary>
    /// unkernel.wasm_switch_to(prev, next, isNew, prevDead): parks prev and runs next.
    /// When prev is resumed later, returns the task that switched back to it.
    /// </summary>
    public long SwitchTo(long prev, long next, int isNew, int prevDead)
    {
        Parked? self = null;
        lock (_lock)
        {
            if (_stopped) throw new StackDroppedException();
            Interlocked.Increment(ref _switches);

            // Register ourselves before waking the next task, so that an immediate switch back is not lost
            if (prevDead == 0)
            {
                self = new Parked();
                _parked[prev] = self;
            }

            if (isNew != 0)
            {
                // A parked task may restart on a fresh stack: drop the old one
                if (_parked.Remove(next, out var old)) DropLocked(old);
                StartTaskThread(prev, next);
            }
            else if (_parked.Remove(next, out var target))
            {
                target.ResumeValue = prev;
                target.Signal.Release();
            }
            else
            {
                _parked.Remove(prev);
                _onFatal($"switch to unknown task 0x{next:x}");
                throw new StackDroppedException();
            }
        }

        if (self is null) throw new StackDroppedException(); // prev is dead: this stack never runs again

        self.Signal.Wait();
        if (self.Drop) throw new StackDroppedException();
        return self.ResumeValue;
    }

    private static void DropLocked(Parked p)
    {
        p.Drop = true;
        p.Signal.Release();
    }

    private void StartTaskThread(long prev, long next)
    {
        Interlocked.Increment(ref _threadsStarted);
        var thread = new Thread(() => RunTask(prev, next), _stackSize)
        {
            IsBackground = true,
            Name = $"kernel task 0x{next:x}",
        };
        thread.Start();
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

    /// <summary>Unwinds every parked task and refuses further switches.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            foreach (var p in _parked.Values) DropLocked(p);
            _parked.Clear();
        }
    }

    public bool IsStopped
    {
        get { lock (_lock) return _stopped; }
    }
}
