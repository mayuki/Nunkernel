using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Native;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Host;

/// <summary>Counters of the guest JIT.</summary>
/// <param name="Enabled">The host offers the JIT.</param>
/// <param name="Requested">The kernel's kwemu asked for it.</param>
/// <param name="Compiled">Modules compiled and installed.</param>
/// <param name="Live">Modules installed now.</param>
/// <param name="MaxLive">Most modules installed at once.</param>
/// <param name="Freed">Slots kwemu released.</param>
/// <param name="Failed">Compiles that failed, plus rejected calls.</param>
/// <param name="Discarded">Compiles whose slot was freed or reused before they finished.</param>
/// <param name="CompileMilliseconds">Time spent compiling (on the background compiler thread).</param>
/// <param name="MaxCompileMilliseconds">Longest single compile.</param>
/// <param name="Bytes">Total size of the Wasm modules compiled.</param>
/// <param name="ILBytes">Total size of the IL generated for them.</param>
/// <param name="Unloaded">Released modules whose code the runtime has unloaded.</param>
/// <param name="SplitRegions">Blocks, loops and sequences of huge functions compiled into methods of their own (<see cref="FunctionSplitOptions"/>).</param>
/// <param name="Chained">Modules compiled that enter other modules themselves, by a tail call (chaining).</param>
/// <param name="Split">Modules with a function too large for the JIT to optimize whole, which was split.</param>
/// <param name="Recompiled">Modules compiled again because a method came out past the JIT's limits (<see cref="LinkedModule.Attempts"/>).</param>
/// <param name="Unoptimized">Modules that still have a method past the JIT's limits, which runs unoptimized.</param>
/// <param name="RegistersInMemory">Guest registers that the compiled modules use in the register file instead of loading them into a local (<see cref="LinkedModule.RegistersInMemory"/>).</param>
/// <param name="Simd">Modules compiled that use SIMD (v128) instructions.</param>
/// <param name="NativeCompiled">Modules compiled straight to machine code (<see cref="NativeJit"/>).</param>
/// <param name="NativeFallbacks">Modules the native compiler does not handle, compiled to CIL instead.</param>
/// <param name="NativeMilliseconds">Time spent compiling to machine code.</param>
/// <param name="MaxNativeMilliseconds">Longest single native compile.</param>
/// <param name="NativeCodeBytes">Machine code generated.</param>
/// <param name="Promoted">Native modules that turned out hot and were compiled to CIL as well (tiered mode).</param>
public sealed record JitStatistics(
    bool Enabled, bool Requested, long Compiled, int Live, int MaxLive, long Freed, long Failed, long Discarded,
    double CompileMilliseconds, double MaxCompileMilliseconds, long Bytes, long ILBytes, long Unloaded, long SplitRegions = 0, long Chained = 0,
    long Split = 0, long Recompiled = 0, long Unoptimized = 0, long RegistersInMemory = 0, long Simd = 0,
    long NativeCompiled = 0, long NativeFallbacks = 0, double NativeMilliseconds = 0, double MaxNativeMilliseconds = 0, long NativeCodeBytes = 0,
    long Promoted = 0)
{
    /// <summary>The counters of two CPUs together (each CPU of an SMP kernel has a JIT of its own).</summary>
    public static JitStatistics operator +(JitStatistics a, JitStatistics b) => new(
        a.Enabled || b.Enabled, a.Requested || b.Requested, a.Compiled + b.Compiled, a.Live + b.Live, a.MaxLive + b.MaxLive, a.Freed + b.Freed,
        a.Failed + b.Failed, a.Discarded + b.Discarded, a.CompileMilliseconds + b.CompileMilliseconds,
        Math.Max(a.MaxCompileMilliseconds, b.MaxCompileMilliseconds), a.Bytes + b.Bytes, a.ILBytes + b.ILBytes, a.Unloaded + b.Unloaded,
        a.SplitRegions + b.SplitRegions, a.Chained + b.Chained, a.Split + b.Split, a.Recompiled + b.Recompiled, a.Unoptimized + b.Unoptimized,
        a.RegistersInMemory + b.RegistersInMemory, a.Simd + b.Simd, a.NativeCompiled + b.NativeCompiled, a.NativeFallbacks + b.NativeFallbacks,
        a.NativeMilliseconds + b.NativeMilliseconds, Math.Max(a.MaxNativeMilliseconds, b.MaxNativeMilliseconds), a.NativeCodeBytes + b.NativeCodeBytes,
        a.Promoted + b.Promoted);
}

/// <summary>
/// The host side of kwemu's JIT tier (upstream js/core/jit.ts; contract in src/emu/jitcore.zig). kwemu translates hot
/// blocks of guest code into small Wasm modules (importing env.memory and env.table, exporting f(x, cpu, irqp, jl))
/// and asks the host to install them in a slot of the kernel's function table; it then enters a block through
/// call_indirect instead of interpreting it.
/// </summary>
/// <remarks>
/// Each module is compiled to CIL against the kernel's compiled module (<see cref="WasmCompiler.CompileLinked"/>): the
/// code uses the kernel's memory and table directly, and its entry point replaces the slot's stub in the table. The
/// largest of kwemu's modules (a region of up to 16 blocks in one function, a loop over a br_table) are past the
/// JIT's size limits, so their functions are split into several methods (<see cref="FunctionSplitOptions"/>).
/// <para>
/// CoreCLR's JIT compiles about twenty times slower than a browser's baseline Wasm compiler, so compiling inside
/// kw_host_jit_compile would stall the guest. Instead the import copies the module, answers "installed" at once and
/// leaves the slot's stub in place; a background thread compiles the module and then swaps its entry point in. The
/// contract allows this: a stub answers "handed back at op 0", so until the code arrives the interpreter keeps running
/// the block. A free (or a compile into the same slot) before the background compile finishes discards its result.
/// </para>
/// <para>
/// The modules go into collectible assemblies, sixteen that a compiler thread compiles for this host one after
/// another into each (<see cref="ModulesPerAssembly"/>). A module stays referenced while it is installed; a free
/// puts the stub back and drops the reference, and the code is unloaded with its assembly: once all of that
/// assembly's modules are released and no thread (a parked kernel task included) runs any of them.
/// </para>
/// <para>
/// Chaining (upstream's cap_chain): told that tail calls pay, kwemu ends a module with the lookup of the next block
/// and a return_call_indirect into that block's slot, instead of returning to its run loop for every transfer. The
/// compiler turns that into a CIL tail call, which the JIT compiles to a jump: the modules run in one frame however
/// many follow one another. A slot whose code has not arrived yet still holds its stub, which hands the block back to
/// the interpreter as it does when the run loop enters it.
/// </para>
/// <para>
/// SIMD (upstream's cap_simd and cap_fma): kwemu translates the guest's AdvSIMD, AES, SHA and PMULL instructions to
/// Wasm SIMD, which the compiler turns into <see cref="System.Runtime.Intrinsics.Vector128{T}"/> operations; without
/// it they run through the interpreter even inside compiled code. Its relaxed multiply-adds are always fused here
/// (<see cref="System.Runtime.Intrinsics.Vector128.FusedMultiplyAdd(System.Runtime.Intrinsics.Vector128{double}, System.Runtime.Intrinsics.Vector128{double}, System.Runtime.Intrinsics.Vector128{double})"/>),
/// which is what the FMA capability promises.
/// </para>
/// </remarks>
internal sealed class JitHost
{
    private const int CapAvailable = 1, CapMem32 = 2, CapTable = 16, CapSimd = 32, CapFma = 64, CapTail = 128, CapChain = 512;
    private const int MaxModule = 1 << 20;
    private const int MaxLogged = 5;

    /// <param name="Promote">A module that runs as native code and has turned out hot: compiled to CIL, it replaces the native code as the slot's function.</param>
    internal sealed record Request(JitHost Owner, int Slot, long Generation, byte[] Module, bool Promote = false)
    {
        /// <summary>When the module was queued (<see cref="HostProfile"/>).</summary>
        public long Queued { get; } = HostProfile.Now();
    }

    /// <summary>A slot's native code (and, in tiered mode, what its promotion needs and brings).</summary>
    private sealed class NativeSlot(NativeModule code, byte[]? module, long generation)
    {
        public NativeModule Code { get; } = code;
        public byte[]? Module { get; } = module;
        public long Generation { get; } = generation;
        public bool Promoting { get; set; }
        public LinkedModule? Promoted { get; set; }
    }

    /// <summary>
    /// The background threads that compile modules, and their queue: one set for a kernel, whose CPUs each have a
    /// <see cref="JitHost"/> of their own (an SMP kernel's CPUs take turns being the busy one, and a thread that
    /// belonged to an idle CPU would compile nothing).
    /// </summary>
    internal sealed class CompilerPool(int threads)
    {
        private readonly Channel<Request> _queue = Channel.CreateUnbounded<Request>();
        private readonly Lock _lock = new();
        private Thread[]? _compilers;

        public int Threads { get; } = threads;

        public void Enqueue(Request request)
        {
            if (_compilers is null)
            {
                lock (_lock)
                {
                    // CoreCLR's JIT runs on these threads, beside the kernel's
                    _compilers ??= [.. Enumerable.Range(0, Threads).Select(i => new Thread(() => CompileLoop(i)) { IsBackground = true, Name = $"kwemu JIT compiler {i}" })];
                    foreach (var t in _compilers.Where(t => t.ThreadState.HasFlag(System.Threading.ThreadState.Unstarted))) t.Start();
                }
            }
            _queue.Writer.TryWrite(request);
        }

        private void CompileLoop(int compiler)
        {
            var reader = _queue.Reader;
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var request)) request.Owner.CompileInBackground(request, compiler);
            }
        }

        public void Stop() => _queue.Writer.TryComplete();

        /// <summary>Waits for the threads to end, after <see cref="Stop"/>: they finish the modules queued first.</summary>
        public bool Join(TimeSpan timeout)
        {
            Thread[] compilers;
            lock (_lock) compilers = _compilers ?? [];
            var waited = Stopwatch.StartNew();
            foreach (var thread in compilers)
            {
                if (thread.ThreadState.HasFlag(System.Threading.ThreadState.Unstarted)) continue;
                var left = timeout - waited.Elapsed;
                if (!thread.Join(left > TimeSpan.Zero ? left : TimeSpan.Zero)) return false;
            }
            return true;
        }
    }

    private readonly bool _enabled, _chaining, _registerHomes, _simd, _nativeRequested, _tiered;
    private NativeJit? _native;
    private readonly Dictionary<int, NativeSlot> _nativeSlots = [];
    private long _nativeCompiled, _nativeFallbacks, _nativeTicks, _maxNativeTicks, _nativeCodeBytes, _promoted;
    // Native compiles on a thread of their own (unless NUNKERNEL_JIT_NATIVE_SYNC=1: inside kw_host_jit_compile), which
    // also promotes the hot modules in tiered mode
    private static readonly bool s_nativeSync = Environment.GetEnvironmentVariable("NUNKERNEL_JIT_NATIVE_SYNC") == "1";
    private static readonly long s_promoteAt = long.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_JIT_PROMOTE"), out long p) ? p : 100_000;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Request> _nativeQueue = new();
    private readonly SemaphoreSlim _nativeSignal = new(0);
    private Thread? _nativeThread;
    private readonly CompilerPool _pool;
    private readonly bool _ownsPool;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    // Per slot (kwemu's view): the stub it held before its first compile, and a generation that every compile and
    // free advances, so that a background result for an older request is discarded
    private readonly Dictionary<int, nint> _saved = [];
    private readonly Dictionary<int, long> _generation = [];
    private readonly Dictionary<int, LinkedModule> _installed = [];
    // Per compiler thread, and that thread's alone: the assembly its next module for this host goes into
    private readonly LinkedAssembly?[] _assemblies;
    private readonly List<WeakReference> _released = [];
    private CompiledModule? _kernel;
    private FunctionTable? _table;
    private bool _requested, _stopped;
    private long _nextGeneration, _compiled, _freed, _failed, _discarded, _bytes, _ilBytes, _splitRegions, _chained, _unloaded, _ticks, _maxTicks;
    private long _split, _recompiled, _unoptimized, _registersInMemory, _simdModules;
    private int _maxLive, _logged;

    /// <param name="chaining">Offer tail calls and chaining: compiled modules enter one another without returning to kwemu's run loop.</param>
    /// <param name="registerHomes">Compile the guest registers a module holds in locals as the register file's memory (registerHomes of <see cref="WasmCompiler.CompileLinked"/>).</param>
    /// <param name="compilerThreads">The background compiler threads; 0: as many as the machine suggests (<see cref="CompilerThreads"/>).</param>
    /// <param name="simd">Offer SIMD and fused multiply-adds: kwemu translates the guest's vector and crypto instructions too.</param>
    /// <param name="pool">The compiler threads to share with other CPUs' hosts; null: threads of this host's own.</param>
    /// <param name="native">Compile modules straight to machine code where the native compiler can (<see cref="NativeJit"/>).</param>
    /// <param name="tiered">Native code first, and the modules that turn out hot compiled to CIL in the background (implies <paramref name="native"/>).</param>
    public JitHost(bool enabled, bool chaining, bool registerHomes, int compilerThreads, Action<string> log, bool simd = true, CompilerPool? pool = null,
        bool native = false, bool tiered = false)
    {
        _enabled = enabled;
        _nativeRequested = native || tiered;
        _tiered = tiered;
        _simd = simd;
        _chaining = chaining;
        _registerHomes = registerHomes;
        _ownsPool = pool is null;
        _pool = pool ?? new CompilerPool(CompilerThreads(compilerThreads, Environment.ProcessorCount));
        _assemblies = new LinkedAssembly?[_pool.Threads];
        _log = log;
    }

    /// <summary>
    /// The number of compiler threads: the requested one, or, for 0, the machine's processors less the one the kernel
    /// runs on (it runs one guest task at a time), four at most. A module waits for a free thread, and its code runs
    /// interpreted until it is compiled; but two threads already keep up with the benchmark's workloads (one makes
    /// them 7% slower, a third changes nothing).
    /// </summary>
    internal static int CompilerThreads(int requested, int processors)
        => requested > 0 ? Math.Min(requested, 64) : Math.Clamp(processors - 1, 1, 4);

    /// <summary>Binds to the kernel instance; call after instantiation, before _start.</summary>
    public void Attach(WasmInstance kernel)
    {
        _kernel = kernel.Compiled;
        _table = kernel.Table;
        if (_nativeRequested && _enabled)
        {
            if (!NativeJit.IsSupported) _log("[jit] native compilation needs x64 Linux with SSE4.1, SSSE3, POPCNT, LZCNT and BMI1: compiling to CIL");
            else if (!kernel.Memory.IsGuarded || !kernel.Compiled.GuardedMemory) _log("[jit] native compilation needs a guarded memory: compiling to CIL");
            else _native = NativeJit.For(kernel);
        }
    }

    /// <summary>
    /// What runs the guest's code with this host, in a few words: kwemu's interpreter alone, or its JIT and what
    /// the JIT's modules are compiled to. Known once the kernel is attached. (Whether the kernel's kwemu ever asks
    /// for the JIT that is offered is known only afterwards: <see cref="JitStatistics.Requested"/>.)
    /// </summary>
    public string Description
        => !_enabled ? "kwemu's interpreter"
            : _native is null ? "kwemu's JIT, compiled to CIL"
            : _tiered ? "kwemu's JIT, compiled to machine code first and to CIL where it is hot"
            : "kwemu's JIT, compiled to machine code";

    /// <summary>The kernel exited: stop compiling.</summary>
    public void Stop()
    {
        if (_native is not null && NativeRuntime.Counting)
        {
            var c = NativeRuntime.Counts;
            _log($"[jit] native: {c.Entries} entries, {c.Chained} chained entries, {c.Calls} calls, {c.ManagedTailCalls} tail calls into managed code");
        }
        lock (_lock) _stopped = true;
        _nativeSignal.Release();
        if (_ownsPool) _pool.Stop();
        _extraQueue.Writer.TryComplete();
        if (s_extraCompiles > 0)
            Console.Error.WriteLine(FormattableString.Invariant($"[host] jit extra: {Interlocked.Read(ref _extraCount)} modules compiled {s_extraCompiles} more times, {Interlocked.Read(ref _extraTicks) * 1000.0 / Stopwatch.Frequency:F0} ms"));
    }

    /// <summary>Waits for this host's own threads (native compiles; the compilers if it has a pool of its own) to end, after <see cref="Stop"/>.</summary>
    public bool Join(TimeSpan timeout)
    {
        var waited = Stopwatch.StartNew();
        if (Volatile.Read(ref _nativeThread) is { } native && !native.Join(timeout)) return false;
        var left = timeout - waited.Elapsed;
        return !_ownsPool || _pool.Join(left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    public JitStatistics Statistics
    {
        get
        {
            lock (_lock)
            {
                SweepReleased();
                return new(_enabled, _requested, _compiled, _installed.Count + _nativeSlots.Count, _maxLive, _freed, _failed, _discarded,
                    _ticks * 1000.0 / Stopwatch.Frequency, _maxTicks * 1000.0 / Stopwatch.Frequency, _bytes, _ilBytes, _unloaded, _splitRegions, _chained,
                    _split, _recompiled, _unoptimized, _registersInMemory, _simdModules, _nativeCompiled, _nativeFallbacks,
                    _nativeTicks * 1000.0 / Stopwatch.Frequency, _maxNativeTicks * 1000.0 / Stopwatch.Frequency, _nativeCodeBytes, _promoted);
            }
        }
    }

    /// <summary>
    /// The emit buffer kwemu passed to kw_host_jit_compile last; 0: none yet. It lies inside this CPU's struct kw_cpu,
    /// which is how a stats kernel's counters are found (<see cref="HostProfile.KwemuStats"/>).
    /// </summary>
    public long EmitBuffer { get; private set; }

    /// <summary>
    /// kw_host_jit_caps(): available, 32-bit memory, the kernel's table as env.table, SIMD with fused multiply-adds,
    /// and (with chaining) tail calls that pay and chaining, which needs both of those.
    /// </summary>
    public int Caps()
    {
        _requested = true;
        if (!_enabled || _table is null) return 0;
        return CapAvailable | CapMem32 | CapTable | (_simd ? CapSimd | CapFma : 0) | (_chaining ? CapTail | CapChain : 0);
    }

    /// <summary>
    /// kw_host_jit_compile(ptr, len, slot, flags): queues the module and answers "installed, and compiles are costly
    /// here" (<see cref="s_compileResult"/>), or -1 when it cannot be taken. The slot keeps its stub until the
    /// background compile has finished.
    /// </summary>
    public int Compile(long ptr, long length, int slot, int flags, LinearMemory memory)
    {
        if ((uint)slot >= KwCacheProfile.EventBase)
        {
            KwCacheProfile.Event(memory, ptr, length, (uint)slot);
            return 0;
        }
        try
        {
            if (!_enabled || _table is null) throw new InvalidOperationException("the JIT is not enabled");
            if (length <= 0 || length > MaxModule) throw new ArgumentException($"bad module size {length}");
            var bytes = memory.GetSpan((ulong)ptr, (int)length).ToArray(); // kwemu reuses its emit buffer
            if (_native is not null && s_nativeSync && TryCompileNative(slot, bytes))
            {
                EmitBuffer = ptr;
                return s_compileResult;
            }
            Request request;
            bool replaced;
            int live;
            lock (_lock)
            {
                if (_stopped) throw new InvalidOperationException("the kernel exited");
                if (!ValidSlot(slot)) throw new ArgumentException($"bad slot {slot}");
                replaced = _saved.ContainsKey(slot);
                ReleaseSlot(slot);
                request = new Request(this, slot, ++_nextGeneration, bytes);
                _generation[slot] = request.Generation;
                live = _saved.Count;
            }
            EmitBuffer = ptr;
            if (HostProfile.Enabled)
            {
                HostProfile.JitTaken(slot, replaced, live, bytes);
                HostProfile.KwemuRing(memory);
                HostProfile.JitQueued();
            }
            if (s_dumpDirectory is not null) File.WriteAllBytes(Path.Combine(s_dumpDirectory, $"{request.Generation:D6}.wasm"), bytes);
            if (s_extraCompiles > 0) StartExtraCompiler();
            if (_native is not null && !s_nativeSync) EnqueueNative(request);
            else _pool.Enqueue(request);
            return s_compileResult;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            Warn($"compile into slot {slot} refused: {ex.Message}");
            return -1;
        }
    }

    /// <summary>
    /// What kw_host_jit_compile returns for a module it takes: 2, or NUNKERNEL_JIT_COST. A result N &gt; 0 tells kwemu
    /// that this host's compiles are costly: blocks decoded from then on run 2^(N-1) times kwemu's built-in threshold
    /// of instructions before they are compiled, up to a factor kwemu bounds (2 in unkernel 0.3.0, so 2 and above
    /// double it: to 524,288 instructions with the repository's kernel, whose kwemu is built with 262,144
    /// (kernel/patches), and to 262,144 with upstream's own, built with 131,072). 0 has no opinion and leaves kwemu's
    /// threshold as it is; a kwemu from before the result had this meaning takes any result but a negative one as
    /// "installed".
    /// </summary>
    /// <remarks>
    /// CoreCLR's JIT takes 12 ms of a compiler thread for a module, and the modules the lower threshold adds are the
    /// ones that run least: with 2 the .NET SDK benchmark's boot is 6% shorter on unkernel 0.3.0's kernel, and the
    /// repository's kernel, with its larger nursery and block table, does best at 2^19
    /// (docs/dotnet-guest-performance.md, "Calibrating the cache" and "The repository's own kernel").
    /// </remarks>
    private static readonly int s_compileResult = CompileResult(Environment.GetEnvironmentVariable("NUNKERNEL_JIT_COST"));

    /// <summary>The result for a value of NUNKERNEL_JIT_COST: the number when it is one from 0 to 30, otherwise 2.</summary>
    internal static int CompileResult(string? setting)
        => int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out int cost) && cost <= 30 ? cost : 2;

    /// <summary>
    /// For looking at kwemu's modules (NUNKERNEL_JIT_DUMP=directory): each one taken is written there, numbered in
    /// order, and compiles.csv gets a line for each one compiled (number, bytes of Wasm, bytes of IL, regions split
    /// off, milliseconds from the Wasm to the IL, milliseconds in the JIT).
    /// </summary>
    private static readonly string? s_dumpDirectory = DumpDirectory(Environment.GetEnvironmentVariable("NUNKERNEL_JIT_DUMP"));

    private static readonly Lock s_dumpLock = new();

    private static string? DumpDirectory(string? setting)
        => string.IsNullOrEmpty(setting) ? null : Directory.CreateDirectory(setting).FullName;

    /// <summary>
    /// A compile into a slot that holds compiled code (after a second kw_cpu_init) replaces it and keeps the original
    /// stub; a first compile saves the stub (under the lock).
    /// </summary>
    private void ReleaseSlot(int slot)
    {
        if (_installed.Remove(slot, out var old))
        {
            _table![slot] = _saved[slot];
            Released(old);
        }
        else if (_nativeSlots.Remove(slot, out var native))
        {
            _table![slot] = _saved[slot];
            _native!.Uninstall(slot);
            if (native.Promoted is { } promoted) Released(promoted);
        }
        else _saved.TryAdd(slot, _table![slot]);
    }

    /// <summary>
    /// Compiles the module to machine code and installs it at once (on the kernel's thread: it takes about a
    /// millisecond). False for a module the native compiler does not handle.
    /// </summary>
    private bool TryCompileNative(int slot, byte[] bytes)
    {
        long start = Stopwatch.GetTimestamp();
        if (!CompileNative(slot, bytes, out var code, out bool simd)) return false;
        long ticks = Stopwatch.GetTimestamp() - start;
        lock (_lock)
        {
            if (_stopped) throw new InvalidOperationException("the kernel exited");
            if (!ValidSlot(slot)) throw new ArgumentException($"bad slot {slot}");
            ReleaseSlot(slot);
            _generation[slot] = ++_nextGeneration; // a background compile for the slot is now out of date
            InstallNative(slot, _nextGeneration, bytes, code, simd, ticks);
        }
        return true;
    }

    /// <summary>The module as machine code, or false (counted as a fallback) when the native compiler does not handle it.</summary>
    private bool CompileNative(int slot, byte[] bytes, out NativeModule code, out bool simd)
    {
        code = null!;
        simd = false;
        try
        {
            var module = WasmModule.Parse(bytes);
            simd = UsesSimd(module);
            code = _native!.Compile(module, countEntries: _tiered);
            return true;
        }
        catch (NotSupportedException ex)
        {
            Interlocked.Increment(ref _nativeFallbacks);
            if (Environment.GetEnvironmentVariable("NUNKERNEL_JIT_NATIVE_VERBOSE") is not null) _log($"[jit] slot {slot} compiled to CIL: {ex.Message}");
            return false;
        }
        catch (Exception ex) when (ex is not WasmFormatException)
        {
            // A failure of the native compiler (a spike): the module goes to CIL like one it does not handle
            Interlocked.Increment(ref _nativeFallbacks);
            Warn($"native compile into slot {slot} failed, compiling to CIL: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Puts native code into the slot (under the lock; the slot's stub is saved and the generation current).</summary>
    private void InstallNative(int slot, long generation, byte[] bytes, NativeModule code, bool simd, long ticks)
    {
        _native!.Install(slot, code);
        _nativeSlots[slot] = new NativeSlot(code, _tiered ? bytes : null, generation);
        _nativeCompiled++;
        _nativeTicks += ticks;
        _maxNativeTicks = Math.Max(_maxNativeTicks, ticks);
        _nativeCodeBytes += code.CodeSize;
        _bytes += bytes.Length;
        if (code.TailCalls > 0) _chained++;
        if (simd) _simdModules++;
        _compiled++;
        _maxLive = Math.Max(_maxLive, _installed.Count + _nativeSlots.Count);
    }

    private void EnqueueNative(Request request)
    {
        if (_nativeThread is null)
        {
            lock (_lock)
            {
                if (_nativeThread is null)
                {
                    _nativeThread = new Thread(NativeLoop) { IsBackground = true, Name = "kwemu native JIT" };
                    _nativeThread.Start();
                }
            }
        }
        _nativeQueue.Enqueue(request);
        _nativeSignal.Release();
    }

    /// <summary>
    /// The native compiler's thread: compiles what kw_host_jit_compile queued (a module it does not handle goes to the
    /// CIL compilers) and, in tiered mode, looks at the native modules' entry counters every 10 ms and sends those past
    /// NUNKERNEL_JIT_PROMOTE entries (100,000 by default) to the CIL compilers to be promoted.
    /// </summary>
    private void NativeLoop()
    {
        while (true)
        {
            _nativeSignal.Wait(_tiered ? 10 : Timeout.Infinite);
            if (Volatile.Read(ref _stopped)) return;
            while (_nativeQueue.TryDequeue(out var request))
            {
                lock (_lock)
                {
                    if (!_generation.TryGetValue(request.Slot, out long current) || current != request.Generation)
                    {
                        _discarded++;
                        continue; // freed or recompiled before its turn
                    }
                }
                long start = Stopwatch.GetTimestamp();
                if (!CompileNative(request.Slot, request.Module, out var code, out bool simd))
                {
                    _pool.Enqueue(request);
                    continue;
                }
                long ticks = Stopwatch.GetTimestamp() - start;
                lock (_lock)
                {
                    if (_stopped || !_generation.TryGetValue(request.Slot, out long current) || current != request.Generation)
                    {
                        _discarded++;
                        continue;
                    }
                    InstallNative(request.Slot, request.Generation, request.Module, code, simd, ticks);
                }
                if (HostProfile.Enabled) HostProfile.JitInstalled(request.Queued);
            }
            if (_tiered) PromoteHot();
        }
    }

    private void PromoteHot()
    {
        List<Request>? hot = null;
        lock (_lock)
        {
            foreach (var (slot, native) in _nativeSlots)
            {
                if (native.Promoting || native.Module is null || native.Code.Entries < s_promoteAt) continue;
                native.Promoting = true;
                (hot ??= []).Add(new Request(this, slot, native.Generation, native.Module, Promote: true));
            }
        }
        if (hot is not null)
            foreach (var request in hot) _pool.Enqueue(request);
    }

    /// <summary>kw_host_jit_free(slot): puts the slot's original function back (and discards a compile in progress).</summary>
    public void Free(int slot)
    {
        int live;
        lock (_lock)
        {
            if (_table is null || !_saved.Remove(slot, out nint stub))
            {
                _failed++;
                Warn($"free of slot {slot}, which holds no compiled block");
                return;
            }
            _generation.Remove(slot);
            _table[slot] = stub;
            _freed++;
            if (_installed.Remove(slot, out var linked)) Released(linked);
            if (_nativeSlots.Remove(slot, out var native))
            {
                _native!.Uninstall(slot);
                if (native.Promoted is { } promoted) Released(promoted);
            }
            live = _saved.Count;
        }
        if (HostProfile.Enabled) HostProfile.JitFreed(slot, live);
    }

    /// <param name="compiler">The compiler thread it runs on, by its number in the pool.</param>
    internal void CompileInBackground(Request request, int compiler)
    {
        if (HostProfile.Enabled) HostProfile.JitDequeued(request.Queued);
        lock (_lock)
        {
            if (_stopped) return;
            if (!_generation.TryGetValue(request.Slot, out long current) || current != request.Generation)
            {
                _discarded++;
                return; // freed or recompiled before its turn
            }
        }
        long start = Stopwatch.GetTimestamp(), emitted;
        LinkedModule linked;
        bool simd;
        try
        {
            var module = WasmModule.Parse(request.Module);
            simd = UsesSimd(module);
            ref var assembly = ref _assemblies[compiler];
            if (assembly is null || assembly.Modules >= s_modulesPerAssembly) assembly = new LinkedAssembly();
            linked = WasmCompiler.CompileLinked(module, _kernel!, "f", registerHomes: _registerHomes, assembly: assembly);
            // The slot's stub and f must have the same type: kwemu enters it with call_indirect
            if (linked.CanonicalTypeId != _table!.TypeId(request.Slot)) throw new InvalidOperationException($"f has type {linked.Type}, not the slot's");
            emitted = Stopwatch.GetTimestamp();
            linked.Prepare(); // compile the code here (the regions split off f too), not at the first call on a kernel thread
        }
        catch (Exception ex)
        {
            // The stub stays: kwemu keeps interpreting the block (it hands back at op 0) until it frees the slot
            _assemblies[compiler] = null; // what the compile left there is unfinished: the next module starts another
            Interlocked.Increment(ref _failed);
            Warn($"compile into slot {request.Slot} failed: {ex.Message}");
            return;
        }
        long ticks = Stopwatch.GetTimestamp() - start;
        if (HostProfile.Enabled) HostProfile.JitCompiled(ticks);
        if (s_dumpDirectory is not null)
        {
            // Per module: its number, the bytes of Wasm and of IL, the regions split off, and the milliseconds to the IL and in the JIT
            string line = FormattableString.Invariant($"{request.Generation},{request.Module.Length},{linked.ILSize},{linked.SplitRegions},{(emitted - start) * 1000.0 / Stopwatch.Frequency:F3},{(start + ticks - emitted) * 1000.0 / Stopwatch.Frequency:F3}\n");
            lock (s_dumpLock) File.AppendAllText(Path.Combine(s_dumpDirectory, "compiles.csv"), line);
        }
        lock (_lock)
        {
            _ticks += ticks;
            _maxTicks = Math.Max(_maxTicks, ticks);
            _bytes += request.Module.Length;
            _ilBytes += linked.ILSize;
            _splitRegions += linked.SplitRegions;
            if (linked.TailCalls > 0) _chained++;
            if (linked.SplitRegions > 0) _split++;
            if (linked.Attempts > 1) _recompiled++;
            if (linked.Measured.Load > 1) _unoptimized++;
            _registersInMemory += linked.RegistersInMemory;
            if (simd) _simdModules++;
            if (_stopped || !_generation.TryGetValue(request.Slot, out long current) || current != request.Generation)
            {
                _discarded++;
                return; // freed or recompiled while it compiled
            }
            if (request.Promote)
            {
                // The slot's function becomes the CIL code: kwemu's run loop and the CIL modules enter it. Native
                // modules still chain to the native code (the JIT's record of the slot stays), so that a chain never
                // goes from native code into managed code and back, which would pile the trampolines' frames up.
                if (!_nativeSlots.TryGetValue(request.Slot, out var native) || native.Generation != request.Generation)
                {
                    _discarded++;
                    return;
                }
                Volatile.Write(ref _table![request.Slot], linked.EntryPoint);
                native.Promoted = linked;
                _promoted++;
                return;
            }
            // A pointer-sized store: a kernel thread entering the slot sees the stub or the code, both valid
            Volatile.Write(ref _table![request.Slot], linked.EntryPoint);
            if (HostProfile.Enabled) HostProfile.JitInstalled(request.Queued);
            _installed[request.Slot] = linked;
            _compiled++;
            _maxLive = Math.Max(_maxLive, _installed.Count);
        }
        if (s_extraCompiles > 0) _extraQueue.Writer.TryWrite(request);
    }

    /// <summary>
    /// The modules of a host that a compiler thread puts into one collectible assembly, one after another: 16, or
    /// NUNKERNEL_JIT_GROUP (1: an assembly for each module). Each CPU's host has assemblies of its own: its modules
    /// are compiled against its copy of the kernel, and an assembly holds modules of one host (<see cref="LinkedAssembly"/>).
    /// </summary>
    /// <remarks>
    /// The runtime gives every collectible assembly heaps, a block of code and memory mappings of its own, and unloads
    /// each on the finalizer thread. With an assembly per module, the .NET SDK benchmark's boot has 33,000 memory
    /// mappings (Linux allows a process 65,530 by default) and the finalizer thread works 2.3 s; with 16 modules in
    /// each it has 4,000, the finalizer thread works 0.1 s, the process's memory peaks 200 MiB lower and the boot is
    /// 3% shorter. The price is that a released module's code stays loaded until every module of its assembly is
    /// released: one that stays installed holds back fifteen others' code at most, and 64 in each gave no shorter
    /// a boot (docs/dotnet-guest-performance.md, "Modules that share an assembly").
    /// </remarks>
    private static readonly int s_modulesPerAssembly = ModulesPerAssembly(Environment.GetEnvironmentVariable("NUNKERNEL_JIT_GROUP"));

    /// <summary>The number for a value of NUNKERNEL_JIT_GROUP: the value when it is one from 1 to 1024, otherwise 16.</summary>
    internal static int ModulesPerAssembly(string? setting)
        => int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out int modules) && modules is >= 1 and <= 1024 ? modules : 16;

    /// <summary>
    /// An experiment (NUNKERNEL_JIT_EXTRA=N): every module is compiled N more times on a thread of its own and thrown
    /// away, after the real one is in its slot, to see what the compilers' work costs the guest beside the wait.
    /// </summary>
    private static readonly int s_extraCompiles = int.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_JIT_EXTRA"), out int n) ? n : 0;
    private readonly Channel<Request> _extraQueue = Channel.CreateUnbounded<Request>();
    private long _extraTicks, _extraCount;
    private bool _extraStarted;

    private void StartExtraCompiler()
    {
        lock (_lock)
        {
            if (_extraStarted) return;
            _extraStarted = true;
        }
        new Thread(ExtraCompileLoop) { IsBackground = true, Name = "kwemu JIT extra compiles" }.Start();
    }

    private void ExtraCompileLoop()
    {
        var reader = _extraQueue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var request))
            {
                lock (_lock)
                {
                    if (_stopped) return;
                }
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < s_extraCompiles; i++)
                    WasmCompiler.CompileLinked(WasmModule.Parse(request.Module), _kernel!, "f", registerHomes: _registerHomes).Prepare();
                Interlocked.Add(ref _extraTicks, Stopwatch.GetTimestamp() - start);
                Interlocked.Increment(ref _extraCount);
            }
        }
    }

    /// <summary>Whether a module has SIMD instructions (for the statistics).</summary>
    private static bool UsesSimd(WasmModule module)
    {
        foreach (var body in module.Bodies)
        {
            var reader = new InstructionReader(body.Code.Span);
            while (reader.Read(out var ins))
                if (ins.IsSimd) return true;
        }
        return false;
    }

    private void Released(LinkedModule linked)
    {
        _released.Add(new WeakReference(linked.KeepAlive[^1]));
        if (_released.Count >= _sweepAt) SweepReleased();
    }

    // The length of the list at which it is swept again: twice what the last sweep left on it, since a released
    // module stays on it while another module of its assembly is installed
    private int _sweepAt = 1024;

    /// <summary>Counts the released modules the runtime has unloaded.</summary>
    private void SweepReleased()
    {
        int alive = 0;
        for (int i = 0; i < _released.Count; i++)
        {
            if (_released[i].IsAlive) _released[alive++] = _released[i];
            else _unloaded++;
        }
        _released.RemoveRange(alive, _released.Count - alive);
        _sweepAt = Math.Max(1024, 2 * alive);
    }

    /// <summary>An existing, non-null table entry that is not slot 0 (under the lock).</summary>
    private bool ValidSlot(int slot)
        => slot > 0 && slot < _table!.Length && (_saved.ContainsKey(slot) || _table[slot] != 0);

    private void Warn(string message)
    {
        if (Interlocked.Increment(ref _logged) > MaxLogged) return;
        _log($"[jit] {message}{(_logged == MaxLogged ? " (further JIT messages suppressed)" : "")}");
    }
}
