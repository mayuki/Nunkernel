namespace Nunkernel.Host;

/// <summary>
/// Linux カーネルタスクの切り替え。上流は JSPI でタスクごとの Wasm スタックを中断・再開するが、
/// ここではタスクごとに専用の CLR スレッドを割り当て、CIL の呼び出しスタックを保持したまま待機させる。
///
/// 常に 1 つのスレッドだけがカーネルのコードを実行する (UP カーネルのモデル)。実行権は
/// <see cref="SwitchTo"/> の中で、次のタスクを起こしてから自分が待機する形で受け渡す。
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
    /// unkernel.wasm_switch_to(prev, next, isNew, prevDead): prev を待機させて next を実行する。
    /// prev が後で再開されたとき、prev に切り替えてきたタスクを返す。
    /// </summary>
    public long SwitchTo(long prev, long next, int isNew, int prevDead)
    {
        Parked? self = null;
        lock (_lock)
        {
            if (_stopped) throw new StackDroppedException();
            Interlocked.Increment(ref _switches);

            // 次のタスクを起こす前に自分を登録する (次のタスクがすぐに戻ってきても取りこぼさない)
            if (prevDead == 0)
            {
                self = new Parked();
                _parked[prev] = self;
            }

            if (isNew != 0)
            {
                // 待機中のタスクが新しいスタックで再開する場合もある: 古いスタックは捨てる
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

        if (self is null) throw new StackDroppedException(); // prev は終了したタスク: このスタックは二度と実行しない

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
            // 終了したタスク、または停止したカーネル
        }
        catch (Exception ex)
        {
            _onTaskFault(ex);
        }
    }

    /// <summary>すべての待機中タスクを巻き戻し、以後の切り替えを拒否する。</summary>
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
