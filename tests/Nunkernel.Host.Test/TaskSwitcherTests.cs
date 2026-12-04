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
    private static TaskSwitcher Create(Action<TaskSwitcher, long, long> retFromFork, Faults faults)
    {
        TaskSwitcher? switcher = null;
        switcher = new TaskSwitcher(
            (prev, next) => retFromFork(switcher!, prev, next),
            ex => { lock (faults) faults.TaskFaults.Add(ex); switcher!.Stop(); },
            msg => { lock (faults) faults.Fatal.Add(msg); switcher!.Stop(); },
            StackSize);
        return switcher;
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

    [Fact]
    public async Task OnlyOneTaskRunsAtATime()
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

        var switcher = Create((s, prev, next) => Body(s, next), faults);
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
