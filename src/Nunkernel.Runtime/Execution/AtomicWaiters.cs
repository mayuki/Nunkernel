using System.Runtime.InteropServices;

namespace Nunkernel.Runtime.Execution;

/// <summary>
/// memory.atomic.wait32, wait64 and notify (the threads proposal): threads that sleep until another thread wakes
/// those waiting on an address, which is how the instances of a module on one shared memory wait for each other
/// (an SMP kernel's CPUs: a lock's holder, an interrupt for an idle CPU).
/// </summary>
/// <remarks>
/// A wait compares the value at the address with the expected one and sleeps as one step with respect to notify:
/// a thread that changes the value and then notifies never leaves a waiter behind that saw the old value.
/// <list type="bullet">
/// <item>On Linux a wait32 is a futex on the memory itself: the kernel does that compare-and-sleep, the timeout
/// has the resolution of the system's timers, and a notify with nobody waiting is one system call.</item>
/// <item>Elsewhere, and for wait64 (a futex word has 32 bits), waiters queue in a table by address under a lock
/// per bucket; a notify looks there only while somebody waits that way. A timeout is rounded up to milliseconds,
/// the resolution of the platform's waits; one below a millisecond is spent yielding.</item>
/// </list>
/// </remarks>
public static unsafe partial class AtomicWaiters
{
    /// <summary>A wait's result as the instruction returns it.</summary>
    public const int Ok = 0, NotEqual = 1, TimedOut = 2;

    private const int FutexWait = 0, FutexWake = 1, EINTR = 4, EAGAIN = 11, ETIMEDOUT = 110;

    // The system call number differs between architectures, and libc has no function for futex
    private static readonly long s_futex = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 202,
        Architecture.Arm64 => 98,
        _ => 0,
    };

    /// <summary>The waits and notifies of this process are futexes (Linux) where they can be.</summary>
    public static bool UsesFutex { get; } = Probe();

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds, Nanoseconds;
    }

    private sealed class Waiter
    {
        public nint Address;
        public bool Woken;
        public Waiter? Next, Previous;
        public readonly ManualResetEventSlim Signal = new(false, spinCount: 0);
    }

    private sealed class Bucket
    {
        public readonly Lock Lock = new();
        public Waiter? First, Last;
    }

    private static readonly Bucket[] s_buckets = MakeBuckets();
    // Waiters in the table: a notify takes a bucket's lock only while there are any
    private static int s_queued;

    [ThreadStatic]
    private static Waiter? t_waiter;

    private static Bucket[] MakeBuckets()
    {
        var buckets = new Bucket[256];
        for (int i = 0; i < buckets.Length; i++) buckets[i] = new Bucket();
        return buckets;
    }

    private static Bucket BucketOf(void* address) => s_buckets[(int)(((nuint)address >> 3) * 0x9E3779B1u >> 24) & 0xFF];

    /// <summary>
    /// Waits while the 32-bit value at <paramref name="address"/> is <paramref name="expected"/>, until a notify
    /// there or for <paramref name="timeout"/> nanoseconds (negative: without limit).
    /// </summary>
    /// <returns><see cref="Ok"/> when notified, <see cref="NotEqual"/> when the value was another one, <see cref="TimedOut"/>.</returns>
    public static int Wait32(int* address, int expected, long timeout)
    {
        if (!UsesFutex) return WaitQueued(address, expected, timeout, wide: false);
        if (timeout == 0) return Volatile.Read(ref *address) != expected ? NotEqual : TimedOut;
        long started = timeout > 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        long left = timeout;
        while (true)
        {
            Timespec time;
            Timespec* limit = null;
            if (timeout > 0)
            {
                time = new Timespec { Seconds = left / 1_000_000_000, Nanoseconds = left % 1_000_000_000 };
                limit = &time;
            }
            if (Futex(s_futex, address, FutexWait, expected, limit, 0, 0) == 0) return Ok;
            switch (Marshal.GetLastPInvokeError())
            {
                case EAGAIN: return NotEqual;
                case ETIMEDOUT: return TimedOut;
                case EINTR:
                    // A signal (the runtime suspends threads with one): wait for what is left of the time
                    if (timeout > 0)
                    {
                        left = timeout - (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalNanoseconds;
                        if (left <= 0) return TimedOut;
                    }
                    break;
                default:
                    // The system call is refused after all (a sandbox): the table's wait, never a loop of failing calls
                    return WaitQueued(address, expected, timeout, wide: false);
            }
        }
    }

    /// <summary>As <see cref="Wait32"/>, for the 64-bit value at <paramref name="address"/>.</summary>
    public static int Wait64(long* address, long expected, long timeout) => WaitQueued(address, expected, timeout, wide: true);

    /// <summary>Wakes up to <paramref name="count"/> (unsigned) threads that wait at <paramref name="address"/>; returns how many.</summary>
    public static int Notify(void* address, int count)
    {
        int woken = 0;
        if (count == 0) return 0;
        if (UsesFutex)
        {
            // The count is unsigned in Wasm and signed here: more than there are threads either way
            long result = Futex(s_futex, (int*)address, FutexWake, count < 0 ? int.MaxValue : count, null, 0, 0);
            if (result > 0) woken = (int)result;
        }
        if (Volatile.Read(ref s_queued) == 0) return woken;

        uint left = (uint)count - (uint)woken;
        var bucket = BucketOf(address);
        lock (bucket.Lock)
        {
            for (var w = bucket.First; w is not null && left > 0;)
            {
                var next = w.Next;
                if (w.Address == (nint)address)
                {
                    Remove(bucket, w);
                    w.Woken = true;
                    w.Signal.Set();
                    woken++;
                    left--;
                }
                w = next;
            }
        }
        return woken;
    }

    private static int WaitQueued(void* address, long expected, long timeout, bool wide)
    {
        var bucket = BucketOf(address);
        var waiter = t_waiter ??= new Waiter();
        lock (bucket.Lock)
        {
            // Counted before the value is read: a notifier that finds the count 0 after its store then stored before
            // this read, which sees the new value
            Interlocked.Increment(ref s_queued);
            long value = wide ? Volatile.Read(ref *(long*)address) : Volatile.Read(ref *(int*)address);
            if (value != (wide ? expected : (int)expected) || timeout == 0)
            {
                Interlocked.Decrement(ref s_queued);
                return value != (wide ? expected : (int)expected) ? NotEqual : TimedOut;
            }
            waiter.Address = (nint)address;
            waiter.Woken = false;
            waiter.Signal.Reset();
            waiter.Previous = bucket.Last;
            waiter.Next = null;
            if (bucket.Last is { } last) last.Next = waiter;
            else bucket.First = waiter;
            bucket.Last = waiter;
        }

        if (timeout < 0)
        {
            waiter.Signal.Wait();
            return Ok;
        }
        // The platform's waits count in milliseconds. A wait of a millisecond or more sleeps for its time rounded up
        // (a CPU's idle until its next timer: late by less than the platform's timer resolution, and no processor
        // time spent); a shorter one (the kernel waits 100 µs at a time for a lock's holder) yields until its time is up
        if (timeout >= 1_000_000)
        {
            waiter.Signal.Wait((int)Math.Min((timeout + 999_999) / 1_000_000, int.MaxValue));
        }
        else
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!waiter.Woken && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalNanoseconds < timeout)
            {
                if (!Thread.Yield()) Thread.SpinWait(20);
            }
        }
        lock (bucket.Lock)
        {
            if (waiter.Woken) return Ok;
            Remove(bucket, waiter);
            return TimedOut;
        }
    }

    /// <summary>Takes a waiter out of its bucket's queue (under the bucket's lock).</summary>
    private static void Remove(Bucket bucket, Waiter waiter)
    {
        if (waiter.Previous is { } previous) previous.Next = waiter.Next;
        else bucket.First = waiter.Next;
        if (waiter.Next is { } next) next.Previous = waiter.Previous;
        else bucket.Last = waiter.Previous;
        waiter.Next = waiter.Previous = null;
        Interlocked.Decrement(ref s_queued);
    }

    private static bool Probe()
    {
        if (!OperatingSystem.IsLinux() || s_futex == 0) return false;
        // NUNKERNEL_PORTABLE_WAITS=1: the table of waiters also where there are futexes (to test that path on Linux)
        if (Environment.GetEnvironmentVariable("NUNKERNEL_PORTABLE_WAITS") == "1") return false;
        try
        {
            // The call works (a sandbox may refuse it): a wake-up of nobody
            int word = 0;
            return Futex(s_futex, &word, FutexWake, 1, null, 0, 0) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // syscall(SYS_futex, uaddr, op, val, timeout, uaddr2, val3). Not the private kind: the memory may be shared with another process one day
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Futex(long number, int* address, int operation, int value, Timespec* timeout, nint address2, int value3);
}
