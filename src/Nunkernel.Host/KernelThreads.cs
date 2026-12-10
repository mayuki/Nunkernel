namespace Nunkernel.Host;

/// <summary>
/// The threads that run a kernel's code: CPU 0's first thread, every CPU's task threads and the other CPUs' first
/// threads. Once the kernel has exited and the last of them has unwound, nothing runs the kernel's code or touches its
/// memory from a kernel thread any more, and the host can take the machine apart (<see cref="KernelHost.TearDownAsync"/>).
/// </summary>
internal sealed class KernelThreads
{
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _none = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;
    private bool _closed;

    /// <summary>The threads that have entered and not yet left.</summary>
    public int Count
    {
        get { lock (_lock) return _count; }
    }

    /// <summary>Completes once the kernel has exited (<see cref="Close"/>) and no thread runs its code.</summary>
    public Task None => _none.Task;

    /// <summary>Counts a thread that is about to run the kernel's code; false once the kernel has exited (start no thread then).</summary>
    public bool TryEnter()
    {
        lock (_lock)
        {
            if (_closed) return false;
            _count++;
            return true;
        }
    }

    /// <summary>A thread that entered has unwound for good.</summary>
    public void Leave()
    {
        lock (_lock)
        {
            if (--_count == 0 && _closed) _none.TrySetResult();
        }
    }

    /// <summary>The kernel has exited: no thread enters any more, and <see cref="None"/> completes when the last one leaves.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            if (_count == 0) _none.TrySetResult();
        }
    }
}
