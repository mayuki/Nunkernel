namespace Nunkernel.Host.Test;

/// <summary>
/// JSPI の代わりにタスクごとのスレッドで Linux のタスク切り替え (wasm_switch_to) を実現する <see cref="TaskSwitcher"/> のテスト。
/// タスク 1 はテストのスレッド (カーネルの起動スレッドに相当)、それ以外は ret_from_fork で始まるスレッド。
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

    /// <summary>ホストと同じく、致命的エラーやタスクの例外ではすべてのタスクを止める。</summary>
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
            s.SwitchTo(next, prev, 0, prevDead: 1); // 終了したタスクの切り替えからは戻らない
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

        // ラウンドロビン: タスク i は i+1 に切り替える (最後のタスクは 1 へ)
        void Body(TaskSwitcher s, long self)
        {
            for (int r = 0; r < Rounds; r++)
            {
                int now = Interlocked.Increment(ref running);
                InterlockedMax(ref maxRunning, now);
                work++; // わざと非アトミック: 同時に動くタスクがあれば数が合わなくなる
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

        // タスク 1 が最後に再開された時点で、他のタスクは全ラウンドを終えて待機している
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
        Assert.Empty(faults.TaskFaults); // スタックの破棄はタスクの失敗として扱わない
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
            switcher.SwitchTo(1, 2, 1, 0); // 1 世代目: 待機したまま 1 に戻る
            switcher.SwitchTo(1, 2, 1, 0); // 同じタスクを新しいスタックで開始: 古いスタックは破棄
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
