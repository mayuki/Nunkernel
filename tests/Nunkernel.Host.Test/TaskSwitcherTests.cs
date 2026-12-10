using System.Runtime.InteropServices;

namespace Nunkernel.Host.Test;

/// <summary>
/// Tests for <see cref="TaskSwitcher"/>, which implements Linux task switches (wasm_switch_to) with a thread per task instead of JSPI.
/// Task 1 is the test thread (like the kernel's boot thread); the others are threads that start in ret_from_fork.
/// </summary>
public class TaskSwitcherTests
{
    private const int StackSize = 256 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private sealed class Faults
    {
        public readonly List<string> Fatal = [];
        public readonly List<Exception> TaskFaults = [];
    }

    /// <summary>Like the host, stops every task on a fatal error or a task exception.</summary>
    private static TaskSwitcher Create(Action<TaskSwitcher, long, long> retFromFork, Faults faults, bool placeTasks = true, bool portableWaits = false,
        KernelThreads? threads = null)
    {
        TaskSwitcher? switcher = null;
        switcher = new TaskSwitcher(
            (prev, next) => retFromFork(switcher!, prev, next),
            ex => { lock (faults) faults.TaskFaults.Add(ex); switcher!.Stop(); },
            msg => { lock (faults) faults.Fatal.Add(msg); switcher!.Stop(); },
            StackSize, placeTasks, portableWaits, threads);
        return switcher;
    }

    [DllImport("libc")] private static extern int sched_getcpu();
    [DllImport("libc")] private static extern unsafe int sched_getaffinity(int pid, nuint size, ulong* mask);

    /// <summary>The processors the calling thread may run on (Linux), as a string of the mask's words.</summary>
    private static unsafe string AllowedProcessors()
    {
        ulong* mask = stackalloc ulong[16];
        new Span<ulong>(mask, 16).Clear();
        Assert.True(sched_getaffinity(0, 128, mask) >= 0);
        return string.Join(',', new Span<ulong>(mask, 16).ToArray().Select(w => w.ToString("x")));
    }

    private static Task RunOnThread(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }, StackSize) { IsBackground = true };
        thread.Start();
        return tcs.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SwitchReturnsTheTaskThatResumedUs()
    {
        var faults = new Faults();
        var log = new List<string>();
        var switcher = Create((s, prev, next) =>
        {
            lock (log) log.Add($"fork {prev}->{next}");
            long from = s.SwitchTo(next, prev, 0, 0);
            lock (log) log.Add($"task {next} resumed by {from}");
            s.SwitchTo(next, prev, 0, prevDead: 1); // a dead task's switch never returns
            lock (log) log.Add("unreachable");
        }, faults);

        await RunOnThread(() =>
        {
            Assert.Equal(2, switcher.SwitchTo(1, 2, isNew: 1, 0));
            Assert.Equal(2, switcher.SwitchTo(1, 2, 0, 0));
        });

        Assert.Equal(["fork 1->2", "task 2 resumed by 1"], log);
        Assert.Equal(4, switcher.Switches);
        Assert.Equal(1, switcher.ThreadsStarted);
        Assert.Equal(0, switcher.ParkedCount);
        Assert.Empty(faults.Fatal);
        Assert.Empty(faults.TaskFaults);
    }

    // With the platform's wait (a futex on Linux) and with the semaphore of the other platforms
    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task OnlyOneTaskRunsAtATime(bool portableWaits)
    {
        const int Tasks = 6, Rounds = 300;
        var faults = new Faults();
        int running = 0, maxRunning = 0;
        long work = 0;
        var started = new bool[Tasks + 1];
        started[1] = true;

        // Round robin: task i switches to i+1 (the last task to 1)
        void Body(TaskSwitcher s, long self)
        {
            for (int r = 0; r < Rounds; r++)
            {
                int now = Interlocked.Increment(ref running);
                InterlockedMax(ref maxRunning, now);
                work++; // deliberately non-atomic: the count is off if tasks ever run at the same time
                Thread.SpinWait(20);
                Interlocked.Decrement(ref running);

                long next = self % Tasks + 1;
                bool isNew = !started[next];
                started[next] = true;
                s.SwitchTo(self, next, isNew ? 1 : 0, 0);
            }
        }

        var switcher = Create((s, prev, next) => Body(s, next), faults, portableWaits: portableWaits);
        await RunOnThread(() => Body(switcher, 1));

        // When task 1 resumes for the last time, the other tasks have finished all rounds and are parked
        Assert.Equal(1, maxRunning);
        Assert.Equal((long)Tasks * Rounds, work);
        Assert.Equal((long)Tasks * Rounds, switcher.Switches);
        Assert.Equal(Tasks - 1, switcher.ThreadsStarted);
        Assert.Equal(Tasks - 1, switcher.ParkedCount);
        Assert.Empty(faults.Fatal);
        Assert.Empty(faults.TaskFaults);

        switcher.Stop();
        Assert.Equal(0, switcher.ParkedCount);
    }

    [Fact]
    public async Task StopUnwindsParkedTasks()
    {
        var faults = new Faults();
        using var unwound = new ManualResetEventSlim();
        Exception? seen = null;
        var switcher = Create((s, prev, next) =>
        {
            try
            {
                s.SwitchTo(next, prev, 0, 0);
            }
            catch (Exception ex)
            {
                seen = ex;
                throw;
            }
            finally
            {
                unwound.Set();
            }
        }, faults);

        await RunOnThread(() =>
        {
            switcher.SwitchTo(1, 2, 1, 0);
            Assert.Equal(1, switcher.ParkedCount);
            switcher.Stop();
        });

        Assert.True(unwound.Wait(Timeout, TestContext.Current.CancellationToken));
        Assert.IsType<StackDroppedException>(seen);
        Assert.True(switcher.IsStopped);
        Assert.Throws<StackDroppedException>(() => switcher.SwitchTo(1, 2, 0, 0));
        Assert.Empty(faults.TaskFaults); // dropping a stack is not a task failure
    }

    [Fact]
    public async Task ReforkingAParkedTaskDropsItsOldStack()
    {
        var faults = new Faults();
        int forks = 0, unwinds = 0;
        var switcher = Create((s, prev, next) =>
        {
            int generation = Interlocked.Increment(ref forks);
            try
            {
                s.SwitchTo(next, prev, 0, prevDead: generation == 1 ? 0 : 1);
            }
            catch (StackDroppedException)
            {
                Interlocked.Increment(ref unwinds);
                throw;
            }
        }, faults);

        await RunOnThread(() =>
        {
            switcher.SwitchTo(1, 2, 1, 0); // generation 1: switches back to 1 and stays parked
            switcher.SwitchTo(1, 2, 1, 0); // the same task on a fresh stack: the old stack is dropped
        });

        Assert.Equal(2, switcher.ThreadsStarted);
        Assert.Equal(2, forks);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref unwinds) == 2, Timeout));
        Assert.Empty(faults.TaskFaults);
    }

    [Fact]
    public async Task ATaskMovedToAnotherCpuHasItsStackDroppedHere()
    {
        // An SMP kernel's tasks stay on the CPU that holds their stack. One that moves starts afresh on the other
        // CPU, and this CPU is told to drop the stack it has parked (wasm_stack_drop)
        var faults = new Faults();
        int unwinds = 0;
        var switcher = Create((s, prev, next) =>
        {
            try
            {
                s.SwitchTo(next, prev, 0, 0);
            }
            catch (StackDroppedException)
            {
                Interlocked.Increment(ref unwinds);
                throw;
            }
        }, faults);

        await RunOnThread(() =>
        {
            switcher.SwitchTo(1, 2, 1, 0); // task 2 runs, switches back and stays parked
            Assert.Equal(1, switcher.ParkedCount);
            switcher.DropStack(2);
            Assert.Equal(0, switcher.ParkedCount);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref unwinds) == 1, Timeout));
            // Its thread takes the next new task; a task that is not parked here is nobody's to drop
            Assert.True(SpinWait.SpinUntil(() => switcher.IdleThreads == 1, Timeout));
            switcher.DropStack(2);
            switcher.DropStack(77);
            switcher.SwitchTo(1, 3, 1, 0);
        });

        Assert.Equal(1, switcher.ThreadsStarted);
        Assert.Equal(2, switcher.TasksStarted);
        Assert.Empty(faults.TaskFaults);
        Assert.Empty(faults.Fatal);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task ADeadTasksThreadRunsTheNextNewTask(bool portableWaits)
    {
        const int Tasks = 40;
        var faults = new Faults();
        var threads = new HashSet<int>();
        long sum = 0;
        // Each task works a little, on a stack of some depth, and dies: as a process that a shell starts and waits for
        var switcher = Create((s, prev, next) =>
        {
            lock (threads) threads.Add(Environment.CurrentManagedThreadId);
            Deep(20, () =>
            {
                sum += next;
                s.SwitchTo(next, prev, 0, prevDead: 1);
            });
        }, faults, portableWaits: portableWaits);

        await RunOnThread(() =>
        {
            for (long task = 2; task < 2 + Tasks; task++)
            {
                Assert.Equal(task, switcher.SwitchTo(1, task, isNew: 1, 0));
                // The dead task's stack unwinds on its thread after it has woken us
                Assert.True(SpinWait.SpinUntil(() => switcher.IdleThreads == 1, Timeout));
            }
        });

        Assert.Equal(Enumerable.Range(2, Tasks).Sum(), sum);
        Assert.Equal(Tasks, switcher.TasksStarted);
        Assert.Equal(1, switcher.ThreadsStarted);
        Assert.Single(threads);
        Assert.Equal(0, switcher.ParkedCount);
        Assert.Empty(faults.Fatal);
        Assert.Empty(faults.TaskFaults);
        switcher.Stop();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Deep(int depth, Action action)
        {
            if (depth == 0) action();
            else Deep(depth - 1, action);
            GC.KeepAlive(action); // not a tail call
        }
    }

    [Fact]
    public async Task ADroppedStacksThreadIsReusedToo()
    {
        var faults = new Faults();
        int forks = 0;
        var switcher = Create((s, prev, next) =>
        {
            Interlocked.Increment(ref forks);
            s.SwitchTo(next, prev, 0, 0); // stays parked until its stack is dropped
        }, faults);

        await RunOnThread(() =>
        {
            switcher.SwitchTo(1, 2, 1, 0);
            switcher.SwitchTo(1, 2, 1, 0); // task 2 again on a fresh stack: a second thread, and the first is free
            Assert.True(SpinWait.SpinUntil(() => switcher.IdleThreads == 1, Timeout));
            switcher.SwitchTo(1, 3, 1, 0); // runs on the freed thread
        });

        Assert.Equal(3, forks);
        Assert.Equal(3, switcher.TasksStarted);
        Assert.Equal(2, switcher.ThreadsStarted);
        Assert.Equal(0, switcher.IdleThreads);
        Assert.Empty(faults.TaskFaults);
        switcher.Stop();
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task IdleThreadsEndWhenTheKernelStops(bool portableWaits)
    {
        var faults = new Faults();
        var threads = new List<Thread>();
        var switcher = Create((s, prev, next) =>
        {
            lock (threads) threads.Add(Thread.CurrentThread);
            if (next < 5) s.SwitchTo(next, next + 1, isNew: 1, 0); // a chain of tasks, all alive at once
            else s.SwitchTo(next, 1, 0, prevDead: 1);
            s.SwitchTo(next, 1, 0, prevDead: 1);
        }, faults, portableWaits: portableWaits);

        await RunOnThread(() =>
        {
            Assert.Equal(5, switcher.SwitchTo(1, 2, isNew: 1, 0));
            for (long task = 4; task >= 2; task--) Assert.Equal(task, switcher.SwitchTo(1, task, 0, 0)); // let them die
            Assert.True(SpinWait.SpinUntil(() => switcher.IdleThreads == 4, Timeout));
        });

        Assert.Equal(4, switcher.ThreadsStarted);
        Assert.All(threads, t => Assert.True(t.IsAlive));
        switcher.Stop();
        Assert.Equal(0, switcher.IdleThreads);
        Assert.All(threads, t => Assert.True(t.Join(Timeout)));
        Assert.Empty(faults.Fatal);
        Assert.Empty(faults.TaskFaults);
    }

    /// <summary>
    /// The host takes a machine apart only once no thread runs the kernel's code (<see cref="KernelThreads"/>): task
    /// threads count from their start until they end, parked and idle ones included, and none starts once the kernel
    /// has exited.
    /// </summary>
    [Fact]
    public async Task TheKernelsThreadsAreCountedUntilTheyEnd()
    {
        var faults = new Faults();
        var threads = new KernelThreads();
        var switcher = Create((s, prev, next) =>
        {
            if (next < 4) s.SwitchTo(next, next + 1, isNew: 1, 0); // tasks 2 and 3 park on the way
            else s.SwitchTo(next, 1, 0, prevDead: 1); // task 4 dies: its thread waits for a new task
            s.SwitchTo(next, 1, 0, prevDead: 1);
        }, faults, threads: threads);

        Assert.True(threads.TryEnter()); // the test thread, as the host counts the kernel's first thread
        await RunOnThread(() =>
        {
            Assert.Equal(4, switcher.SwitchTo(1, 2, isNew: 1, 0));
            Assert.True(SpinWait.SpinUntil(() => switcher.IdleThreads == 1, Timeout));
        });
        Assert.Equal(4, threads.Count); // this thread, two parked tasks and an idle thread
        Assert.False(threads.None.IsCompleted);

        switcher.Stop();
        threads.Close();
        Assert.False(threads.TryEnter()); // the kernel has exited: no thread starts
        Assert.False(threads.None.IsCompleted); // this thread still counts
        threads.Leave();
        await threads.None.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, threads.Count);
        Assert.Empty(faults.Fatal);
        Assert.Empty(faults.TaskFaults);
    }

    [Fact]
    public async Task OnlySoManyIdleThreadsAreKept()
    {
        int tasks = TaskSwitcher.MaxIdleThreads + 6;
        var faults = new Faults();
        var threads = new List<Thread>();
        var switcher = Create((s, prev, next) =>
        {
            lock (threads) threads.Add(Thread.CurrentThread);
            if (next <= tasks) s.SwitchTo(next, next + 1, isNew: 1, 0);
            else s.SwitchTo(next, 1, 0, prevDead: 1);
            s.SwitchTo(next, 1, 0, prevDead: 1);
        }, faults);

        await RunOnThread(() =>
        {
            switcher.SwitchTo(1, 2, isNew: 1, 0);
            for (long task = tasks; task >= 2; task--) switcher.SwitchTo(1, task, 0, 0);
        });

        // The others have ended
        Assert.True(SpinWait.SpinUntil(() => threads.Count(t => t.IsAlive) == TaskSwitcher.MaxIdleThreads, Timeout));
        Assert.Equal(TaskSwitcher.MaxIdleThreads, switcher.IdleThreads);
        Assert.Equal(tasks, switcher.ThreadsStarted);
        switcher.Stop();
        Assert.All(threads, t => Assert.True(t.Join(Timeout)));
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task AResumedTaskStartsOnTheProcessorOfTheTaskThatWokeIt(bool placeTasks)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.ProcessorCount > 1, "needs Linux and more than one processor");
        const int Rounds = 400;
        var faults = new Faults();
        int same = 0, resumes = 0, waker = -1;
        string? allowedAtStart = null, allowedAfterwards = null;

        // Two tasks hand over to each other; each notes where it was when it handed over and where the other woke up
        void Body(TaskSwitcher s, long self, long other)
        {
            allowedAtStart ??= AllowedProcessors();
            for (int r = 0; r < Rounds; r++)
            {
                Thread.SpinWait(2000); // long enough for the other thread to have gone to sleep
                waker = sched_getcpu();
                s.SwitchTo(self, other, self == 1 && r == 0 ? 1 : 0, 0);
                resumes++;
                if (sched_getcpu() == waker) same++;
            }
            allowedAfterwards = AllowedProcessors();
        }

        var switcher = Create((s, prev, next) => Body(s, next, prev), faults, placeTasks);
        await RunOnThread(() => Body(switcher, 1, 2));
        switcher.Stop();
        Assert.Empty(faults.Fatal);
        Assert.Empty(faults.TaskFaults);

        // A running task may use every processor it could before: only its wake-up is placed
        Assert.Equal(allowedAtStart, allowedAfterwards);
        if (placeTasks && TaskSwitcher.CanPlaceTasks)
            Assert.True(same >= resumes * 9 / 10, $"{same} of {resumes} resumes on the waker's processor");
    }

    [Fact]
    public async Task SwitchingToAnUnknownTaskIsFatal()
    {
        var faults = new Faults();
        var switcher = Create((_, _, _) => { }, faults);
        await RunOnThread(() => Assert.Throws<StackDroppedException>(() => switcher.SwitchTo(1, 42, 0, 0)));
        Assert.Contains("0x2a", Assert.Single(faults.Fatal));
        Assert.Equal(0, switcher.ParkedCount);
        Assert.True(switcher.IsStopped);
    }

    [Fact]
    public async Task ExceptionsInTasksAreReported()
    {
        var faults = new Faults();
        var switcher = Create((_, _, _) => throw new InvalidOperationException("boom"), faults);
        await RunOnThread(() => Assert.Throws<StackDroppedException>(() => switcher.SwitchTo(1, 2, 1, 0)));
        Assert.IsType<InvalidOperationException>(Assert.Single(faults.TaskFaults));
    }

    [Fact]
    public async Task ReturningFromRetFromForkIsFatal()
    {
        var faults = new Faults();
        var switcher = Create((_, _, _) => { }, faults);
        await RunOnThread(() => Assert.Throws<StackDroppedException>(() => switcher.SwitchTo(1, 2, 1, 0)));
        Assert.Contains("ret_from_fork", Assert.Single(faults.Fatal));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value
            && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
