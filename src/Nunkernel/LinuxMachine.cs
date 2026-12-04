using System.Text;
using Nunkernel.Host;

namespace Nunkernel;

/// <summary>コンソール出力を受け取るコールバック。カーネルのスレッドから呼ばれる。</summary>
public delegate void ConsoleOutputHandler(ReadOnlySpan<byte> data);

/// <summary><see cref="LinuxMachine"/> の状態。</summary>
public enum LinuxMachineState
{
    /// <summary>作成済み (未起動)。</summary>
    Created,
    /// <summary>カーネルを CIL に変換して起動している。</summary>
    Starting,
    /// <summary>カーネルが動いている。</summary>
    Running,
    /// <summary>停止を要求した。</summary>
    Stopping,
    /// <summary>電源オフ・停止・再起動、またはホストからの停止で終了した。</summary>
    Stopped,
    /// <summary>パニック、トラップ、ホストのエラー、または起動の失敗で終了した。</summary>
    Faulted,
}

public sealed record LinuxMachineOptions
{
    /// <summary>カーネル (unkernel.wasm または vmlinux32.wasm)。null なら <see cref="LinuxMachine.FindKernel"/> で探す。</summary>
    public string? KernelPath { get; init; }
    /// <summary>ゲストのメモリー (MiB)。</summary>
    public int MemoryMiB { get; init; } = 256;
    /// <summary>カーネルのコマンドライン。null ならバンドルのものを使う。</summary>
    public string? CommandLine { get; init; }
    /// <summary>initramfs。null ならバンドルのもの、空配列なら無し。</summary>
    public byte[]? Initrd { get; init; }
    /// <summary>コンソールの大きさ。</summary>
    public (int Columns, int Rows)? ConsoleSize { get; init; } = (80, 24);
    /// <summary>コンソール出力 (生のバイト列)。</summary>
    public ConsoleOutputHandler? ConsoleOutput { get; init; }
    /// <summary>
    /// <see cref="LinuxMachine.ConsoleText"/> と <see cref="LinuxMachine.WaitForConsoleOutputAsync"/> のために保持する
    /// コンソール出力の文字数の上限。0 なら保持しない。
    /// </summary>
    public int ConsoleCaptureLimit { get; init; } = 1024 * 1024;
    /// <summary>ホストのエラー (パニック、トラップ、致命的エラー)。終了の理由は <see cref="LinuxMachine.ExitResult"/> にも入る。</summary>
    public Action<string>? Log { get; init; }
    /// <summary>ホストの詳細な診断メッセージ。</summary>
    public Action<string>? Trace { get; init; }
}

/// <summary>実行中のカーネルの統計。</summary>
public sealed record LinuxMachineStatistics(long TaskSwitches, int TaskThreads, long Idles);

/// <summary>
/// unkernel の Linux カーネル (Wasm) を CIL に変換して動かす仮想マシン。
/// 1 つのインスタンスで 1 回だけ起動できる。
/// </summary>
public sealed class LinuxMachine : IAsyncDisposable
{
    private readonly LinuxMachineOptions _options;
    private readonly KernelHost _host;
    private readonly TaskCompletionSource<ExitResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private LinuxMachineState _state = LinuxMachineState.Created;
    private Task? _starting;
    private bool _completed;

    // 取り込んだコンソール出力 (位置は先頭からの通算文字数)
    private readonly StringBuilder _console = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _consoleBase;
    private long _readPosition;
    private TaskCompletionSource _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LinuxMachine(string kernelPath, LinuxMachineOptions options)
    {
        _options = options;
        KernelPath = kernelPath;
        _host = KernelHost.Load(kernelPath, new KernelOptions
        {
            MemoryMiB = options.MemoryMiB,
            CommandLine = options.CommandLine,
            Initrd = options.Initrd,
            ConsoleSize = options.ConsoleSize,
            ConsoleOutput = OnConsoleOutput,
            Log = options.Log ?? (_ => { }),
            Trace = options.Trace,
        });
    }

    /// <summary>カーネルを読み込む (変換と起動は <see cref="StartAsync"/> で行う)。</summary>
    public static LinuxMachine Create(LinuxMachineOptions? options = null)
    {
        options ??= new LinuxMachineOptions();
        string path = options.KernelPath ?? FindKernel()
            ?? throw new FileNotFoundException("unkernel.wasm was not found: set LinuxMachineOptions.KernelPath, NUNKERNEL_KERNEL or run eng/fetch-unkernel");
        return new LinuxMachine(path, options);
    }

    /// <summary>
    /// 既定のカーネルを探す: 環境変数 NUNKERNEL_KERNEL、カレントディレクトリーまたはアプリケーションのディレクトリーから
    /// 上にたどった artifacts/unkernel.wasm の順。
    /// </summary>
    public static string? FindKernel()
    {
        if (Environment.GetEnvironmentVariable("NUNKERNEL_KERNEL") is { Length: > 0 } env && File.Exists(env)) return env;
        foreach (var baseDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "artifacts", "unkernel.wasm");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    public string KernelPath { get; }

    public LinuxMachineState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>状態が変わったときに呼ばれる (任意のスレッドから)。</summary>
    public event EventHandler<LinuxMachineState>? StateChanged;

    /// <summary>カーネルが終了したときに完了する。</summary>
    public Task<ExitResult> Completion => _completion.Task;

    public ExitResult? ExitResult => _completion.Task.IsCompleted ? _completion.Task.Result : null;

    /// <summary>カーネルのバナー (linux_banner)。起動後に得られる。</summary>
    public string? Banner => _host.Banner;

    /// <summary>起動にかかった時間の内訳。起動後に得られる。</summary>
    public BootTimings? Timings => _host.Timings;

    public LinuxMachineStatistics Statistics => new(_host.TaskSwitches, _host.TaskThreads, _host.Idles);

    /// <summary>
    /// カーネルを CIL に変換して起動する。カーネルが動き始めた時点で完了する (シェルの起動は待たない)。
    /// 変換の途中でキャンセルはできない。
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_state != LinuxMachineState.Created) throw new InvalidOperationException($"the machine is {_state}");
            _starting = StartCoreAsync(cancellationToken);
            return _starting;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        SetState(LinuxMachineState.Starting);
        Task<ExitResult> exited;
        try
        {
            // Task.Run は内側のタスク (カーネルの終了) まで待ってしまうので StartNew で変換と起動だけを待つ
            exited = await Task.Factory.StartNew(_host.StartAsync, cancellationToken,
                TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.Stop("start failed");
            Complete(new ExitResult(ExitResult.CodeFatal, ex.Message, ExitKind.Fatal, ex));
            throw;
        }

        lock (_lock)
        {
            if (_state == LinuxMachineState.Starting) _state = LinuxMachineState.Running;
        }
        StateChanged?.Invoke(this, LinuxMachineState.Running);
        _ = exited.ContinueWith(t => Complete(t.Result), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>カーネルを止めて終了を待つ (ゲストのシャットダウン処理は行わない)。</summary>
    public async Task<ExitResult> StopAsync()
    {
        Task? starting;
        lock (_lock)
        {
            switch (_state)
            {
                case LinuxMachineState.Created:
                    _state = LinuxMachineState.Stopped;
                    starting = null;
                    break;
                case LinuxMachineState.Stopped or LinuxMachineState.Faulted:
                    return _completion.Task.Result;
                default:
                    starting = _starting;
                    break;
            }
        }

        if (starting is null)
        {
            Complete(new ExitResult(ExitResult.CodePowerOff, "stopped before start", ExitKind.Stopped));
            return await _completion.Task.ConfigureAwait(false);
        }

        SetState(LinuxMachineState.Stopping);
        try
        {
            await starting.ConfigureAwait(false);
        }
        catch
        {
            // 起動の失敗は Completion に反映済み
        }
        _host.Stop("stopped by the host");
        return await _completion.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_completion.Task.IsCompleted) await StopAsync().ConfigureAwait(false);
        _host.Dispose();
    }

    // ---- コンソール ----

    /// <summary>コンソールに入力する。Enter は "\r"。</summary>
    public void SendConsoleInput(string text) => _host.SendInput(text);

    /// <summary>コンソールに入力する (生のバイト列)。</summary>
    public void SendConsoleInput(ReadOnlySpan<byte> data) => _host.SendInput(data);

    /// <summary>コンソールの大きさが変わったことをゲストに知らせる。</summary>
    public void ResizeConsole(int columns, int rows) => _host.SetConsoleSize(columns, rows);

    /// <summary>取り込んだコンソール出力 (最大 <see cref="LinuxMachineOptions.ConsoleCaptureLimit"/> 文字)。</summary>
    public string ConsoleText
    {
        get { lock (_lock) return _console.ToString(); }
    }

    /// <summary>
    /// 読み取り位置以降のコンソール出力に <paramref name="text"/> が現れるまで待つ。
    /// 読み取り位置からマッチの終わりまでの出力を返し、読み取り位置をマッチの後ろに進める。
    /// </summary>
    /// <exception cref="TimeoutException">時間内に現れなかった。</exception>
    /// <exception cref="InvalidOperationException">現れる前にマシンが終了した。</exception>
    public async Task<string> WaitForConsoleOutputAsync(string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (_options.ConsoleCaptureLimit <= 0) throw new InvalidOperationException("console capture is disabled (ConsoleCaptureLimit = 0)");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan) cts.CancelAfter(timeout);

        long scanFrom = -1;
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                long end = _consoleBase + _console.Length;
                long from = Math.Max(Math.Max(_readPosition, scanFrom), _consoleBase);
                int start = (int)(from - _consoleBase);
                int index = _console.ToString(start, _console.Length - start).IndexOf(text, StringComparison.Ordinal);
                if (index >= 0)
                {
                    int readStart = (int)(Math.Max(_readPosition, _consoleBase) - _consoleBase);
                    int matchEnd = start + index + text.Length;
                    _readPosition = _consoleBase + matchEnd;
                    return _console.ToString(readStart, matchEnd - readStart);
                }
                if (_completion.Task.IsCompleted)
                    throw new InvalidOperationException($"the machine exited ({_completion.Task.Result.Reason}) before \"{text}\" appeared on the console");
                scanFrom = Math.Max(_readPosition, end - text.Length + 1);
                changed = _consoleChanged.Task;
            }

            try
            {
                await changed.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"\"{text}\" did not appear on the console within {timeout.TotalSeconds:F0} s");
            }
        }
    }

    /// <summary>読み取り位置を現在の出力の終わりに進める。</summary>
    public void SkipConsoleOutput()
    {
        lock (_lock) _readPosition = _consoleBase + _console.Length;
    }

    private void OnConsoleOutput(ReadOnlySpan<byte> data)
    {
        _options.ConsoleOutput?.Invoke(data);
        int limit = _options.ConsoleCaptureLimit;
        if (limit <= 0) return;

        TaskCompletionSource changed;
        lock (_lock)
        {
            int n = _decoder.GetCharCount(data, flush: false);
            Span<char> chars = n <= 512 ? stackalloc char[n] : new char[n];
            _decoder.GetChars(data, chars, flush: false);
            _console.Append(chars);
            if (_console.Length > limit)
            {
                int drop = _console.Length - limit;
                _console.Remove(0, drop);
                _consoleBase += drop;
            }
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    // ---- 状態 ----

    private void Complete(ExitResult result)
    {
        var state = result.Kind is ExitKind.Halt or ExitKind.Stopped ? LinuxMachineState.Stopped : LinuxMachineState.Faulted;
        TaskCompletionSource changed;
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _state = state;
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _completion.TrySetResult(result);
        changed.TrySetResult(); // コンソールを待っている呼び出しに終了を知らせる
        StateChanged?.Invoke(this, state);
    }

    private void SetState(LinuxMachineState state)
    {
        lock (_lock)
        {
            if (_state is LinuxMachineState.Stopped or LinuxMachineState.Faulted) return;
            _state = state;
        }
        StateChanged?.Invoke(this, state);
    }
}
