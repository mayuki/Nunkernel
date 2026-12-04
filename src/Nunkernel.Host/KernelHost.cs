using System.Diagnostics;
using System.Text;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Host;

/// <summary>カーネルの起動設定。</summary>
public sealed record KernelOptions
{
    /// <summary>ゲストのメモリー (MiB)。Wasm のメモリー全体のサイズで、カーネルは起動時にここから RAM を決める。</summary>
    public int MemoryMiB { get; init; } = 256;
    /// <summary>カーネルコマンドライン。null ならバンドルされたもの。</summary>
    public string? CommandLine { get; init; }
    /// <summary>initramfs (cpio)。null ならバンドルされたもの、空配列なら無し。</summary>
    public byte[]? Initrd { get; init; }
    /// <summary>コンソールの大きさ (列, 行)。不明なら null。</summary>
    public (int Columns, int Rows)? ConsoleSize { get; init; }
    /// <summary>コンソール出力。カーネルのスレッドから同期的に呼ばれる。</summary>
    public Action<ReadOnlySpan<byte>>? ConsoleOutput { get; init; }
    /// <summary>ホストのエラー (パニック、トラップ、致命的エラー)。null なら標準エラー出力。</summary>
    public Action<string>? Log { get; init; }
    /// <summary>ホストの詳細な診断メッセージ。</summary>
    public Action<string>? Trace { get; init; }
    /// <summary>カーネルタスク用 CLR スレッドのスタックサイズ (予約量)。</summary>
    public int TaskStackSize { get; init; } = 16 * 1024 * 1024;
    /// <summary>CIL 変換の設定。</summary>
    public WasmCompilerOptions? CompilerOptions { get; init; }
}

/// <summary>起動の各段階の所要時間。</summary>
public sealed record BootTimings(TimeSpan Parse, TimeSpan Compile, TimeSpan Instantiate);

/// <summary>
/// 1 つの Linux カーネルインスタンス (上流 js/core/kernel.ts の Kernel に相当)。
/// カーネル Wasm を CIL に変換し、WASI と unkernel のインポートを提供して起動する。
/// </summary>
public sealed class KernelHost : IDisposable
{
    // wasm_host_irqs のビット (asm/irq.h)
    public const int IrqConsole = 1;
    public const int IrqNet = 2;
    public const int IrqBlock = 3;
    public const int IrqSync = 4;

    private const int ENODEV = 19;

    private readonly KernelOptions _options;
    private readonly WasmModule _module;
    private readonly TaskCompletionSource<ExitResult> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _inputLock = new();
    private readonly Queue<byte[]> _input = new();
    private int _inputOffset;
    private int _inputQueued;
    private int _pendingIrqs;
    private readonly AutoResetEvent _wake = new(false);
    private WasiHost? _wasi;
    private TaskSwitcher? _tasks;
    private WasmInstance? _instance;
    private LinearMemory? _memory;
    private ulong _irqAddr;
    private ExitResult? _result;
    private int _consoleSize;
    private long _idles;

    public KernelHost(WasmModule module, KernelOptions options)
    {
        _module = module;
        _options = options;
        if (options.ConsoleSize is { } cs) _consoleSize = (cs.Rows << 16) | (cs.Columns & 0xFFFF);
    }

    /// <summary>カーネル Wasm (unkernel.wasm または vmlinux32.wasm) を読み込む。</summary>
    public static KernelHost Load(string path, KernelOptions options)
        => new(WasmModule.Parse(File.ReadAllBytes(path)), options);

    public LinearMemory Memory => _memory ?? throw new InvalidOperationException("the kernel has not been instantiated");
    public Task<ExitResult> Exited => _exited.Task;
    public ExitResult? Result => Volatile.Read(ref _result);
    public BootTimings? Timings { get; private set; }
    public string? Banner { get; private set; }
    public long TaskSwitches => _tasks?.Switches ?? 0;
    public int TaskThreads => _tasks?.ThreadsStarted ?? 0;
    public long Idles => Interlocked.Read(ref _idles);

    public void Log(string message) => (_options.Log ?? (m => Console.Error.WriteLine(m)))(message);

    internal void Trace(string message) => _options.Trace?.Invoke(message);

    /// <summary>バンドルされた initramfs とコマンドライン (bundle.mjs のカスタムセクション)。</summary>
    public static (byte[]? Initrd, string? CommandLine) GetBundledBoot(WasmModule module)
    {
        var initrd = module.GetCustomSection("unkernel.initrd")?.Data.ToArray();
        var cmdline = module.GetCustomSectionString("unkernel.cmdline");
        return (initrd, cmdline);
    }

    /// <summary>CIL 変換、インスタンス生成を行い、カーネルを起動する。終了すると完了する。</summary>
    public Task<ExitResult> StartAsync()
    {
        var sw = Stopwatch.StartNew();
        var bundled = GetBundledBoot(_module);
        byte[]? initrd = _options.Initrd ?? bundled.Initrd;
        if (initrd is { Length: 0 }) initrd = null;
        string cmdline = _options.CommandLine ?? bundled.CommandLine ?? "";

        if (_module.Imports.Any(i => i.Module == "unkernel" && i.Name == "wasm_cpu_start"))
            throw new NotSupportedException("SMP kernels are not supported yet; use the UP kernel");
        var memImport = _module.Imports.FirstOrDefault(i => i.Kind == ExternalKind.Memory)
            ?? throw new InvalidOperationException("vmlinux must import its memory");
        if (memImport.Memory!.Limits.Is64)
            throw new NotSupportedException("the memory64 kernel is not supported; use the lowered vmlinux32.wasm or the bundle");
        if (memImport.Memory.Limits.Shared)
            throw new NotSupportedException("kernels on a shared memory are not supported yet");

        var parse = sw.Elapsed;
        var compiled = WasmCompiler.Compile(_module, _options.CompilerOptions);
        var compile = sw.Elapsed - parse;

        ulong pages = (ulong)_options.MemoryMiB * 1024 * 1024 / LinearMemory.PageSize;
        _memory = LinearMemory.Allocate(pages);

        var args = string.IsNullOrEmpty(cmdline) ? new[] { "vmlinux" } : ["vmlinux", cmdline];
        var files = new Dictionary<string, byte[]>();
        if (initrd is not null) files["initrd"] = initrd;
        _wasi = new WasiHost(this, args, files);

        var imports = new WasmImports { Memory = _memory };
        _wasi.Register(imports);
        RegisterUnkernelImports(imports);
        StubMissingImports(imports);

        _instance = WasmInstance.Instantiate(compiled, imports);
        _irqAddr = (ulong)Convert.ToInt64(_instance.GetGlobal("wasm_host_irqs"));
        if (_instance.HasExport("linux_banner"))
            Banner = _memory.ReadCString((ulong)Convert.ToInt64(_instance.GetGlobal("linux_banner")), 512).Trim();

        if (initrd is not null)
        {
            // カーネルは initrd を上端から確保したメモリーにコピーする。32 MiB 残せなければ起動しない。
            ulong start = (_memory.Size - (ulong)initrd.Length) / 4096 * 4096;
            ulong kernelEnd = (ulong)Convert.ToInt64(_instance.GetGlobal("_end"));
            if (start < kernelEnd + 32 * 1024 * 1024)
                throw new InvalidOperationException($"not enough memory for the {initrd.Length / 1048576.0:F1} MiB initrd");
        }

        var retFromFork = _instance.GetFunction<Action<long, long>>("ret_from_fork");
        _tasks = new TaskSwitcher(retFromFork, OnTrap, Fatal, _options.TaskStackSize);
        var start0 = _instance.GetFunction<Action>("_start");
        Timings = new BootTimings(parse, compile, sw.Elapsed - parse - compile);

        var thread = new Thread(() =>
        {
            try
            {
                start0();
                Fatal("_start returned");
            }
            catch (StackDroppedException)
            {
            }
            catch (Exception ex)
            {
                OnTrap(ex);
            }
        }, Math.Max(_options.TaskStackSize, 64 * 1024 * 1024))
        {
            IsBackground = true,
            Name = "kernel _start",
        };
        thread.Start();
        return _exited.Task;
    }

    // ---- 終了 ----

    public void Exit(ExitResult result)
    {
        if (Interlocked.CompareExchange(ref _result, result, null) != null) return;
        _tasks?.Stop();
        _wake.Set();
        _exited.TrySetResult(result);
    }

    /// <summary>カーネルを停止する (クリーンなシャットダウンではない)。</summary>
    public void Stop(string reason = "stopped") => Exit(new ExitResult(ExitResult.CodePowerOff, reason, ExitKind.Stopped));

    internal void Fatal(string message)
    {
        Log($"[host] fatal: {message}");
        Exit(new ExitResult(ExitResult.CodeFatal, message, ExitKind.Fatal));
    }

    private void OnTrap(Exception ex)
    {
        if (ex is StackDroppedException) return;
        if (Result is not null) return; // 停止後に起きた例外は無視する
        WasmTrapException.TryTranslate(ex, out var trap);
        Log($"[host] wasm trap: {(trap ?? ex).Message}");
        Log(ex.ToString());
        Exit(new ExitResult(ExitResult.CodeTrap, (trap ?? ex).Message, ExitKind.Trap, ex));
    }

    internal void ThrowIfExited()
    {
        if (Volatile.Read(ref _result) is not null) throw new StackDroppedException();
    }

    // ---- コンソール ----

    internal void ConsoleWrite(ReadOnlySpan<byte> data) => _options.ConsoleOutput?.Invoke(data);

    /// <summary>コンソール入力を送る。任意のスレッドから呼べる。</summary>
    public void SendInput(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_inputLock)
        {
            _input.Enqueue(data.ToArray());
            _inputQueued += data.Length;
        }
        RaiseIrq(IrqConsole);
    }

    public void SendInput(string text) => SendInput(Encoding.UTF8.GetBytes(text));

    /// <summary>コンソールの大きさが変わったことを通知する。</summary>
    public void SetConsoleSize(int columns, int rows)
    {
        Volatile.Write(ref _consoleSize, (rows << 16) | (columns & 0xFFFF));
        RaiseIrq(IrqConsole);
    }

    internal int ConsoleInputQueued
    {
        get { lock (_inputLock) return _inputQueued; }
    }

    internal int ReadConsoleInput(Span<byte> dest)
    {
        lock (_inputLock)
        {
            int n = 0;
            while (n < dest.Length && _input.Count > 0)
            {
                var head = _input.Peek();
                int take = Math.Min(dest.Length - n, head.Length - _inputOffset);
                head.AsSpan(_inputOffset, take).CopyTo(dest[n..]);
                n += take;
                _inputOffset += take;
                if (_inputOffset >= head.Length)
                {
                    _input.Dequeue();
                    _inputOffset = 0;
                }
            }
            _inputQueued -= n;
            return n;
        }
    }

    // ---- IRQ とアイドル ----

    /// <summary>
    /// ホストの IRQ ビットを立ててカーネルを起こす。任意のスレッドから呼べる。
    /// UP カーネルは wasm_host_irqs を非原子的に読み書きするので、実際のメモリーへの書き込みは
    /// カーネルのスレッドがインポートを呼んだとき (<see cref="DeliverPendingIrqs"/>) に行う。
    /// </summary>
    public void RaiseIrq(int bit)
    {
        Interlocked.Or(ref _pendingIrqs, 1 << bit);
        _wake.Set();
    }

    /// <summary>保留中の IRQ ビットを wasm_host_irqs に反映する。カーネルのスレッドからのみ呼ぶ。</summary>
    internal bool DeliverPendingIrqs()
    {
        int bits = Interlocked.Exchange(ref _pendingIrqs, 0);
        if (bits == 0 || _memory is null) return false;
        _memory.WriteU32(_irqAddr, _memory.ReadU32(_irqAddr) | (uint)bits);
        return true;
    }

    /// <summary>カーネルが定期的に通過する地点 (時計の読み取り、yield)。</summary>
    internal void OnKernelCheckpoint()
    {
        ThrowIfExited();
        if (Volatile.Read(ref _pendingIrqs) != 0) DeliverPendingIrqs();
    }

    /// <summary>poll_oneoff の待機。ホストのイベント、停止、タイムアウトのいずれかで戻る。</summary>
    internal void Idle(long timeoutNs)
    {
        Interlocked.Increment(ref _idles);
        if (timeoutNs <= 0) return;
        int ms = timeoutNs >= (long)int.MaxValue * 1_000_000 ? Timeout.Infinite : (int)((timeoutNs + 999_999) / 1_000_000);
        _wake.WaitOne(ms);
    }

    // ---- unkernel インポート ----

    private void RegisterUnkernelImports(WasmImports imports)
    {
        const string M = "unkernel";
        imports.AddFunction(M, "wasm_switch_to", new Func<long, long, int, int, long>((prev, next, isNew, prevDead) =>
        {
            ThrowIfExited();
            return _tasks!.SwitchTo(prev, next, isNew, prevDead);
        }));
        imports.AddFunction(M, "wasm_snapshot_point", new Func<int, long, long, long, int>((result, blocker, freeMap, freeBits) =>
        {
            Trace("[host] wasm_snapshot_point called without a snapshot in progress");
            return 0;
        }));
        imports.AddFunction(M, "wasm_dump_stacktrace", new Action<long, long>((buf, max) =>
        {
            var s = Encoding.UTF8.GetBytes(Environment.StackTrace);
            int n = (int)Math.Min(s.Length, Math.Max(0, max - 1));
            Memory.Write((ulong)buf, s.AsSpan(0, n));
            Memory.WriteU8((ulong)buf + (ulong)n, 0);
        }));
        imports.AddFunction(M, "wasm_driver_console_size", new Func<int>(() => Volatile.Read(ref _consoleSize)));

        // kwemu の JIT (kw_host_jit_*): 初期実装では無効。caps = 0 ならインタープリターのみを使う。
        imports.AddFunction(M, "kw_host_jit_caps", new Func<int>(() => 0));
        imports.AddFunction(M, "kw_host_jit_compile", new Func<long, long, int, int, int>((ptr, len, slot, flags) => -1));
        imports.AddFunction(M, "kw_host_jit_free", new Action<int>(slot => { }));

        // デバイス: 初期実装では何も接続しない (上流でデバイスを無効にしたときと同じ応答)
        imports.AddFunction(M, "wasm_driver_block_info", new Func<int, long, int>((dev, info) => -ENODEV));
        imports.AddFunction(M, "wasm_driver_block_reap", new Func<long>(() => 0));
        imports.AddFunction(M, "wasm_driver_net_init", new Func<long, long>(mac => -1));
        imports.AddFunction(M, "wasm_driver_net_rx_len", new Func<long>(() => 0));
        imports.AddFunction(M, "wasm_driver_virtio_init", new Func<int, int>(index => 0));
    }

    /// <summary>
    /// ホストが実装していないインポートを補う。デバイスの probe (wasm_driver_*_init) は -ENODEV を返し、
    /// カーネルはそのデバイスを登録しない。その他は呼ばれた時点でトラップにする (0 を返すだけのスタブは作らない)。
    /// </summary>
    private void StubMissingImports(WasmImports imports)
    {
        var stubbed = new List<string>();
        foreach (var imp in _module.FunctionImports)
        {
            if (imports.TryGetFunction(imp.Module, imp.Name, out _)) continue;
            var ft = _module.Types[imp.TypeIndex];
            bool isProbe = imp.Module == "unkernel" && imp.Name.StartsWith("wasm_driver_", StringComparison.Ordinal) && imp.Name.EndsWith("_init", StringComparison.Ordinal);
            imports.AddFunction(imp.Module, imp.Name, isProbe
                ? ImportStubs.Constant(ft, -ENODEV)
                : ImportStubs.Throwing(ft, $"{imp.Module}.{imp.Name}"));
            if (!isProbe) stubbed.Add($"{imp.Module}.{imp.Name}");
        }
        if (stubbed.Count > 0)
            Trace($"[host] imports without a device (trap if called): {stubbed.Count}");
    }

    public void Dispose()
    {
        if (Result is null) Stop("disposed");
        // 実行中のスレッドが残っている可能性があるため、メモリーと待機ハンドルはプロセス終了まで解放しない
    }
}
