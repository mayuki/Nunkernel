using System.Runtime.InteropServices;

namespace Nunkernel.Host;

/// <summary>
/// What a task's thread waits on while another task runs: one per thread, made on that thread. The thread that
/// hands over calls <see cref="Release"/>, and the owner returns from <see cref="Wait"/>.
/// </summary>
/// <remarks>
/// A waiting task is not resumed soon (the other task runs first, for microseconds or for seconds), so a wait must
/// not spin before it sleeps, and where the woken thread runs matters more than how fast it is woken: the kernel's
/// data is in the caches of the processor that the last task ran on. On Linux the wait is a futex, and the waker
/// first allows the sleeper only the processor it is on itself; the sleeper, once it runs, allows itself its own
/// processors again, so the scheduler can still move whichever task is running. Elsewhere it is a semaphore.
/// </remarks>
internal abstract partial class TaskBaton : IDisposable
{
    /// <summary>The waits of this platform can wake a thread on the waker's processor.</summary>
    public static bool CanPlace => FutexBaton.IsSupported;

    /// <summary>A baton for the calling thread.</summary>
    /// <param name="place">Wake the thread on the processor of the thread that releases it, where the platform can.</param>
    /// <param name="portable">Use the semaphore of every platform, also where there is a better wait.</param>
    public static TaskBaton Create(bool place, bool portable = false)
        => FutexBaton.IsSupported && !portable ? new FutexBaton(place) : new SemaphoreBaton();

    /// <summary>Lets the owner's <see cref="Wait"/> return (once per wait).</summary>
    /// <param name="here">The owner continues the caller's work: it should run where the caller runs.</param>
    public abstract void Release(bool here);

    /// <summary>Blocks the owner until <see cref="Release"/>.</summary>
    public abstract void Wait();

    public virtual void Dispose()
    {
    }

    private sealed class SemaphoreBaton : TaskBaton
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        public override void Release(bool here) => _signal.Release();

        public override void Wait() => _signal.Wait();

        public override void Dispose() => _signal.Dispose();
    }

    /// <summary>Linux: a futex word, and the owner's thread ID for sched_setaffinity.</summary>
    private sealed unsafe partial class FutexBaton : TaskBaton
    {
        private const int FutexWaitPrivate = 128, FutexWakePrivate = 129;
        // 1,024 processors, the size of glibc's cpu_set_t
        private const int MaskWords = 16;
        private const nuint MaskBytes = MaskWords * sizeof(ulong);

        // The system call numbers differ between architectures, and libc has no function for futex
        private static readonly (long Futex, long GetTid) s_calls = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => (202, 186),
            Architecture.Arm64 => (98, 178),
            _ => (0, 0),
        };

        public static readonly bool IsSupported = Probe();

        // Cleared when the system refuses to move a thread (a sandbox, a processor set that changed): not tried again
        private static volatile bool s_canPlace = true;

        // 0: nothing, 1: released. Alone on its cache line: two threads write it.
        private int* _word = (int*)NativeMemory.AlignedAlloc(64, 64);
        private readonly int _owner;
        // The processors the owner may run on, to go back to after a placed wake-up; null: wake-ups are not placed
        private readonly ulong[]? _allowed;
        private bool _placed;

        public FutexBaton(bool place)
        {
            *_word = 0;
            _owner = (int)Syscall(s_calls.GetTid);
            if (!place) return;
            var allowed = new ulong[MaskWords];
            int processors = 0;
            fixed (ulong* mask = allowed)
            {
                if (sched_getaffinity(0, MaskBytes, mask) < 0) return;
            }
            foreach (ulong word in allowed) processors += System.Numerics.BitOperations.PopCount(word);
            if (processors > 1) _allowed = allowed;
        }

        ~FutexBaton() => Free();

        public override void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            NativeMemory.AlignedFree(_word);
            _word = null;
        }

        public override void Release(bool here)
        {
            if (here && _allowed is not null && s_canPlace)
            {
                // The owner sleeps: it wakes up on this processor, behind the caller, which is about to wait itself
                int processor = sched_getcpu();
                if ((uint)processor < MaskWords * 64)
                {
                    ulong* mask = stackalloc ulong[MaskWords];
                    new Span<ulong>(mask, MaskWords).Clear();
                    mask[processor / 64] = 1UL << (processor % 64);
                    _placed = sched_setaffinity(_owner, MaskBytes, mask) == 0;
                    if (!_placed) s_canPlace = false;
                }
            }
            Volatile.Write(ref *_word, 1);
            Syscall(s_calls.Futex, _word, FutexWakePrivate, 1, 0, 0, 0);
        }

        public override void Wait()
        {
            // The wait returns early for a signal, or at once when the word is no longer 0
            while (Interlocked.CompareExchange(ref *_word, 0, 1) != 1)
                Syscall(s_calls.Futex, _word, FutexWaitPrivate, 0, 0, 0, 0);
            if (_placed)
            {
                _placed = false;
                fixed (ulong* mask = _allowed) sched_setaffinity(0, MaskBytes, mask);
            }
        }

        private static bool Probe()
        {
            if (!OperatingSystem.IsLinux() || s_calls.Futex == 0) return false;
            try
            {
                // Both calls work (a sandbox may refuse them): a wake-up of nobody, and this thread's ID
                int word = 0;
                return Syscall(s_calls.Futex, &word, FutexWakePrivate, 1, 0, 0, 0) == 0 && Syscall(s_calls.GetTid) > 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        // syscall(number, ...): the arguments of futex(uaddr, op, val, timeout, uaddr2, val3)
        [LibraryImport("libc", EntryPoint = "syscall")]
        private static partial long Syscall(long number, int* address, int operation, int value, nint timeout, nint address2, int value3);

        [LibraryImport("libc", EntryPoint = "syscall")]
        private static partial long Syscall(long number);

        [LibraryImport("libc")]
        private static partial int sched_getcpu();

        [LibraryImport("libc")]
        private static partial int sched_getaffinity(int thread, nuint size, ulong* mask);

        [LibraryImport("libc")]
        private static partial int sched_setaffinity(int thread, nuint size, ulong* mask);
    }
}
