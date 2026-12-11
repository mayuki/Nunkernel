// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Nunkernel.GuestCpu;

/// <summary>Counters of the kernel's CPU for guest code (<see cref="KernelCpu"/>).</summary>
/// <param name="Engine">The engine's own: blocks, code, exits, its interpreter.</param>
/// <param name="Runs">Calls of kw_run.</param>
/// <param name="NativeInstructions">Guest instructions that ran as blocks' code.</param>
/// <param name="InEngine">With NUNKERNEL_CPU_TIMES=1: the time in the engine.</param>
/// <param name="InRun">With NUNKERNEL_CPU_TIMES=1: the time in kw_run as a whole.</param>
public sealed record GuestCpuStatistics(CpuEngineStatistics Engine, long Runs, long NativeInstructions, TimeSpan InEngine = default, TimeSpan InRun = default);

/// <summary>
/// The kernel's CPU for guest code (docs/guest-cpu-engine.md): the kernel's contract with its CPU (upstream
/// include/kw_emu.h, which upstream's emulator kwemu answers in upstream's kernel) answered by the engine
/// (<see cref="CpuEngine"/>). The guest's code runs on the engine, which has every instruction of the guest's CPU
/// (its blocks, and its own interpreter behind them), and every event the kernel sees is made here as the contract
/// has them.
/// </summary>
/// <remarks>
/// <para>
/// This is a part of the kernel, not of its host: it reads the kernel's structures (<c>struct kw_cpu</c>,
/// <c>struct kw_regs</c>, the page tables), and it is under the kernel's license. A host has no reference to this
/// assembly, and says nothing to it but through the kernel: what a machine was asked for goes to it and what it
/// reports comes from it as words in a page of the kernel's memory, by exports of the kernel
/// (kernel/cpu/kw_emu.c; <see cref="Seat.Option"/>, <see cref="Seat.Text"/>, <see cref="Seat.Close"/>). Where the
/// kernel's assembly holds this, the kernel's code calls it and it uses that kernel's memory. Beside a kernel
/// compiled when it starts, a host binds the kernel's imports to it and gives it each instance's memory
/// (<see cref="KwEmu.Open"/>).
/// </para>
/// <para>
/// The kernel is built without kwemu (eng/build-kernel.sh): the functions of the contract are in it calls of
/// imports of the module <see cref="ImportModule"/> (kernel/cpu/kw_emu.c), which are <see cref="Seat.Imports"/>.
/// All of the contract is answered here, and the kernel has no other CPU.
/// </para>
/// <para>
/// The engine reads the guest's page tables itself (the Sv48 layout of include/kw_emu.h: it never writes an entry,
/// and where an entry lacks a bit the access is a fault, which the kernel answers), and drops what it knows at the
/// kernel's flushes. Code is translated the first time it is reached.
/// </para>
/// <para>
/// What is other than kwemu has it: a store into code takes effect when the code's page is next entered from
/// another page, at the next IC IVAU of the code or at a flush of its mapping, not at the next instruction: as on
/// hardware, which asks for the IC IVAU. NZCV in an event's registers is what the guest's code can still read:
/// flags that the code is about to set again without reading them may be older ones.
/// </para>
/// <para>
/// Several CPUs (an SMP kernel): every CPU is an instance of the kernel in threads of its own, with its own
/// <c>struct kw_cpu</c>, and has an engine of its own here, with its own code and TLBs (<see cref="Seat"/>). The
/// engines know of each other (<see cref="CpuEnginePeers"/>): atomic instructions are the host's locked ones, an
/// IC IVAU on one CPU reaches every engine before it runs another block, and generated code reads the CPU's word of
/// pending interrupts at every block, so that another CPU's request (a TLB flush, say) does not wait for the end
/// of a slice. The kernel has every CPU flush its own TLB.
/// </para>
/// </remarks>
public sealed unsafe partial class KernelCpu : IDisposable
{
    private const int EventBudget = 0, EventSyscall = 1, EventFault = 2, EventIllegal = 3, EventBreakpoint = 4, EventMisaligned = 5, EventInterrupt = 6;
    private const int AccessRead = 0, AccessWrite = 1, AccessExec = 2;
    // struct kw_cpu's public fields
    private const int CpuPhysBase = 0, CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const int RegsNzcv = 264;
    // (blocks made as CIL: from 128 to 512 Node.js's session takes the same, a stretch being a tenth of a
    // microsecond of the engine's interpreter, and the JIT's threads a sixth less at 256 than at 128, a third at 512)
    private const int DefaultIlHot = 256;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128, PpnMask = (1UL << 44) - 1;

    private readonly CpuEngineOptions _options;
    private readonly Lock _gate = new();
    private volatile Core[] _cores = [];

    /// <param name="severalCpus">The kernel may start more CPUs than one: their engines are peers.</param>
    /// <param name="engine">
    /// What the engine makes of the guest's code, by name (<see cref="Engines"/>): "interpreter", nothing, its
    /// interpreter runs all of it; "il", blocks of hot code as CIL for the runtime's JIT, with the interpreter for
    /// the rest; "jit", blocks as machine code of the engine's own (x64 or arm64), with the interpreter for what has
    /// no translation. Null: the best this process can have, or what NUNKERNEL_CPU_BACKEND says (il, none). One
    /// that this process cannot have gives way to the next (jit, il, interpreter), and <see cref="Notes"/> says so.
    /// </param>
    /// <param name="shared">
    /// For one more CPU of a machine: what the machine's first has to share (<see cref="Shared"/>). Each CPU of a
    /// machine is an instance of the kernel, with the kernel's assembly loaded for itself and this type in it.
    /// </param>
    public KernelCpu(bool severalCpus = false, string? engine = null, object? shared = null)
    {
        // (NUNKERNEL_CPU_CACHE_MB: the size of a CPU's code cache; NUNKERNEL_CPU_MAP, _TLB, _GROUPS: the guest
        // registers held in host registers, as 31,8,9,...; the TLB's entries; 0 for no access groups: to try others)
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var defaults = new CpuEngineOptions();
        CpuBackend asked = engine switch
        {
            null => defaults.Backend,
            "interpreter" => CpuBackend.None,
            "il" => CpuBackend.Il,
            "jit" => CpuBackend.Native,
            _ => throw new ArgumentException($"no such engine for guest code: {engine} ({string.Join(", ", Engines)})", nameof(engine)),
        };
        CpuBackend backend = asked == CpuBackend.Native && !CpuEngine.IsSupported ? CpuBackend.Il : asked;
        if (backend == CpuBackend.Il && !CpuEngine.IlSupported) backend = CpuBackend.None;
        // (asked for by name and not to be had: said in the log. Without a name the best is taken, silently)
        if (engine is not null && backend != asked)
            _gaveWay = $"the guest CPU engine cannot be \"{engine}\" in this process ({(asked == CpuBackend.Native ? "it makes x64 code, with AVX2, and arm64 code, for Linux and Windows" : "the runtime compiles no dynamic methods here")}): it is \"{NameOf(backend)}\"";

        _options = new CpuEngineOptions
        {
            SvcExits = true,
            CodeCacheBytes = Env("NUNKERNEL_CPU_CACHE_MB") is { } mb ? int.Parse(mb) << 20 : defaults.CodeCacheBytes,
            Mapped = Env("NUNKERNEL_CPU_MAP") is { } map ? [.. map.Split(',').Select(int.Parse)] : defaults.Mapped,
            TlbEntries = Env("NUNKERNEL_CPU_TLB") is { } tlb ? int.Parse(tlb) : defaults.TlbEntries,
            AccessGroups = Env("NUNKERNEL_CPU_GROUPS") != "0",
            Spaces = Env("NUNKERNEL_CPU_SPACES") is { } spaces ? int.Parse(spaces) : defaults.Spaces,
            // (each address space with the registers its own code refers to most, unless a map is given or
            // NUNKERNEL_CPU_ADAPT=0 says no)
            AdaptRegisters = Env("NUNKERNEL_CPU_MAP") is null && Env("NUNKERNEL_CPU_ADAPT") != "0",
            Peers = severalCpus || shared is not null ? new CpuEnginePeers(shared) : null,
            PollInterrupts = severalCpus,
            // Where the engine makes no machine code of its own, its blocks are CIL for the runtime's JIT; where the
            // runtime compiles no dynamic methods either, it makes no blocks and interprets (NUNKERNEL_CPU_BACKEND=none too)
            Backend = backend,
            // (blocks made as CIL: code is interpreted by the engine until
            // it has been reached so often, NUNKERNEL_CPU_IL_HOT; then its block is compiled in the background.
            // 0: at once, before it runs)
            IlHot = Env("NUNKERNEL_CPU_IL_HOT") is { } hot ? int.Parse(hot) : DefaultIlHot,
            // The engine runs every instruction itself, behind its blocks by its interpreter
            Complete = true,
        };
    }

    /// <summary>
    /// Whether this process can have the engine: it makes x64 code and arm64 code, for Linux and for Windows, and
    /// elsewhere its blocks as CIL, wherever the runtime compiles dynamic methods.
    /// </summary>
    public static bool IsSupported => CpuEngine.IsSupported || CpuEngine.IlSupported || CpuEngine.AloneSupported;

    /// <summary>
    /// The module of the kernel's imports that are this CPU: the kernel is linked with kernel/cpu/kw_emu.c
    /// (eng/build-kernel.sh), in which the functions of the contract are calls of these imports. A host binds each
    /// to the function of the same name in <see cref="Seat.Imports"/>.
    /// </summary>
    public const string ImportModule = "kw_emu";

    /// <summary>The version of the contract that this CPU answers (KW_ABI_VERSION of include/kw_emu.h).</summary>
    public const int AbiVersion = 4;

    /// <summary>Whether the engine's blocks are CIL for the runtime's JIT here (<see cref="CpuBackend.Il"/>), and not machine code of its own.</summary>
    public bool MakesCil => _options.Backend == CpuBackend.Il;

    /// <summary>Whether the engine makes no blocks here and interprets everything (<see cref="CpuBackend.None"/>).</summary>
    public bool Interprets => _options.Backend == CpuBackend.None;

    /// <summary>What a host's log should say of this CPU when it starts, a line each.</summary>
    public string[] Notes
    {
        get
        {
            List<string> notes = [];
            if (_gaveWay is not null) notes.Add(_gaveWay);
            if (MakesCil) notes.Add("the guest CPU engine makes its blocks as CIL for the runtime's JIT");
            if (Interprets) notes.Add("the guest CPU engine makes no blocks: it interprets the guest's code");
            if (ReturnsAreChecked) notes.Add("this process has a shadow stack: the guest CPU engine makes the guest's calls and returns jumps");
            return [.. notes];
        }
    }

    /// <summary>Why a process cannot have this CPU (<see cref="IsSupported"/> false), for a host's log.</summary>
    public static string Unsupported
        => $"the guest CPU engine needs a 64-bit process, and this one is {RuntimeInformation.ProcessArchitecture} on {RuntimeInformation.OSDescription}";

    /// <summary>The names a host can ask for an engine by (the constructor's engine).</summary>
    public static string[] Engines => ["interpreter", "il", "jit"];

    private readonly string? _gaveWay;

    private static string NameOf(CpuBackend backend) => backend switch { CpuBackend.None => "interpreter", CpuBackend.Il => "il", _ => "jit" };

    /// <summary>Which engine this is, by the name a host asks for one (<see cref="Engines"/>).</summary>
    public string Engine => NameOf(_options.Backend);

    /// <summary>
    /// The engine in a few words, for a log: what it makes of the guest's code (the instruction set of its machine
    /// code, CIL, or nothing), and whether an emulated CPU runs its code (NUNKERNEL_CPU_HOST, for testing).
    /// </summary>
    public string Description => _options.Backend switch
    {
        CpuBackend.None => "the guest CPU engine, its interpreter alone",
        CpuBackend.Il => "the guest CPU engine, blocks as CIL for the runtime's JIT",
        _ => $"the guest CPU engine, {(CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64")} code"
            + (CpuEngine.DefaultHostIsEmulated ? " on an emulated CPU (NUNKERNEL_CPU_HOST)" : ""),
    };

    /// <summary>
    /// Whether the host checks returns against a shadow stack (Windows, on CPUs that have one): the engine then
    /// does without the host's calls and returns for the guest's (<see cref="CpuEngine.ReturnsAreChecked"/>).
    /// </summary>
    public static bool ReturnsAreChecked => CpuEngine.ReturnsAreChecked;

    public GuestCpuStatistics Statistics
    {
        get
        {
            Core[] cores = _cores;
            CpuEngineStatistics engine = default;
            foreach (Core c in cores) engine += c.Engine.Statistics;
            // (what the engine interpreted itself, CpuEngine.Interpreter.cs, it counted with what its code ran)
            return new(engine, cores.Sum(c => c.Runs), cores.Sum(c => c.Native) - engine.OwnInstructions,
                Stopwatch.GetElapsedTime(0, cores.Sum(c => c.EngineTicks)), Stopwatch.GetElapsedTime(0, cores.Sum(c => c.RunTicks)));
        }
    }

    /// <summary>
    /// The counters by name, as numbers a host can show or a test can read without this assembly's types
    /// (<see cref="Statistics"/> has them all): times in milliseconds, sizes in bytes. Of "instructions", those of
    /// "instructionsInBlocks" ran as blocks' code and those of "instructionsInterpreted" in the engine's interpreter;
    /// of the latter, "instructionsNotInBlocks" are what blocks do not hold (the rest is the first tier of the CIL
    /// back end: code whose block is not made yet).
    /// </summary>
    public IReadOnlyDictionary<string, long> Counters
    {
        get
        {
            GuestCpuStatistics c = Statistics;
            CpuEngineStatistics e = c.Engine;
            return new Dictionary<string, long>
            {
                ["instructions"] = c.NativeInstructions + e.OwnInstructions,
                ["instructionsInBlocks"] = c.NativeInstructions,
                ["instructionsInterpreted"] = e.OwnInstructions,
                ["instructionsNotInBlocks"] = e.OwnStepped,
                ["decodedPages"] = e.DecodedPages,
                ["runs"] = c.Runs,
                ["blocks"] = e.Blocks,
                ["blockInstructions"] = e.Instructions,
                ["translateMilliseconds"] = (long)e.TranslateTime.TotalMilliseconds,
                ["codeBytes"] = e.CodeBytes + e.StubBytes,
                ["exits"] = e.NativeExits,
                ["linkExits"] = e.LinkExits,
                ["indirectMisses"] = e.IndirectMisses,
                ["tlbFills"] = e.TlbFills,
                ["faults"] = e.Faults,
                ["handBacks"] = e.HandBacks,
                ["addressSpaceChanges"] = e.Switches,
                ["entriesBroughtBack"] = e.BroughtBack,
            };
        }
    }

    /// <summary>What the CPU did, as lines for a host's log (the CLI's <c>-v</c>).</summary>
    public string[] Report()
    {
        GuestCpuStatistics c = Statistics;
        CpuEngineStatistics e = c.Engine;
        List<string> lines = [];
        lines.Add($"[host] cpu: {c.NativeInstructions:N0} instructions in blocks, {e.OwnInstructions:N0} interpreted ({100.0 * e.OwnInstructions / Math.Max(1, c.NativeInstructions + e.OwnInstructions):F2}%) in {e.OwnStretches:N0} stretches; {c.Runs:N0} runs, {e.NativeExits:N0} exits from blocks ({e.LinkExits:N0} to link, {e.IndirectMisses:N0} indirect, {e.TlbFills:N0} TLB fills, {e.Faults:N0} faults, {e.HandBacks:N0} handed back, {e.TwoPageAccesses:N0} accesses in two pages)");
        if (e.DecodedPages != 0)
            lines.Add($"[host] cpu: the interpreter has the decoded form of {e.DecodedPages:N0} pages of code ({e.DecodedPages * 16:N0} KiB)");
        if (c.InRun > TimeSpan.Zero)
            lines.Add($"[host] cpu: {c.InRun.TotalMilliseconds:F0} ms in kw_run, of which {c.InEngine.TotalMilliseconds:F0} ms in the engine ({e.InBlocks.TotalMilliseconds:F0} in blocks made as CIL)");
        if (e.IlBytes > 0)
            lines.Add($"[host] cpu: blocks as CIL: {e.IlBytes / 1024:N0} KiB of CIL, the JIT's part {e.JitTime.TotalMilliseconds:F0} ms; {e.IlCompiledLater:N0} compiled in the background (waiting for the JIT {e.JitWait.TotalMilliseconds / Math.Max(1, e.IlCompiledLater + e.IlPromoted):F1} ms each), {e.IlPromoted:N0} promoted to regions, {e.IlStretches:N0} stretches interpreted before their code was made and {e.IlPendingHits:N0} before it was compiled");
        lines.Add($"[host] cpu: {e.Blocks:N0} blocks of {e.Instructions:N0} instructions translated in {e.TranslateTime.TotalMilliseconds:F0} ms, {e.CodeBytes / 1024:N0} KiB of code and {e.StubBytes / 1024:N0} KiB of stubs; {e.Invalidated:N0} blocks invalidated, {e.StoresIntoCode:N0} pages of code stored into, {e.PageRefills:N0} page slots filled ({e.PagesChecked:N0} pages checked block by block), {e.Flushes:N0} flushes of the mappings, {e.CacheFlushes} of the code; {e.Switches:N0} changes of the address space ({e.BroughtBack:N0} entries brought back in {e.SwitchTime.TotalMilliseconds:F0} ms){(e.Announced > 0 ? $"; {e.Announced:N0} pages checked for other CPUs' new code" : "")}");
        if (e.MapChanges != 0)
            lines.Add($"[host] cpu: {e.RegisterMaps} register maps, changed {e.MapChanges:N0} times for an address space");
        if (e.Veneers != 0)
            lines.Add($"[host] cpu: {e.Veneers:N0} veneers, for jumps to blocks that a branch does not reach");
        if (e.HostInstructions != 0)
            lines.Add($"[host] cpu: {e.HostInstructions:N0} host instructions in the blocks' own code, {(double)e.HostInstructions / Math.Max(1, c.NativeInstructions):F4} a guest instruction (NUNKERNEL_CPU_COUNT)");
        if (e.HostInstructionsOf is { } of)
            lines.Add("[host] cpu: of them, a guest instruction: " + string.Join(", ", of.Select((n, k) => $"{CpuEngineStatistics.KindNames[k]} {(double)n / Math.Max(1, c.NativeInstructions):F3}")));
        if (e.UnalignedLooks != 0)
            lines.Add($"[host] cpu: {e.UnalignedLooks:N0} accesses that were not at a multiple of their size, each six instructions that are not counted above");
        if (e.CodeFlushes != 0)
            lines.Add($"[host] cpu: the instruction cache told of new code {e.CodeFlushes:N0} times, in {e.CodeFlushTime.TotalMilliseconds:F0} ms");
        return [.. lines];
    }

    /// <summary>
    /// What the CPUs of one machine share (new code announced to all, the lock of what no instruction of the host's
    /// makes atomic), for the CPUs after the first to be made with; null: a machine of one CPU. Of the runtime's own
    /// types, so that it goes from one load of the kernel's assembly to another.
    /// </summary>
    public object? Shared => _options.Peers?.Shared;

    /// <summary>
    /// One instance of the kernel, which is one CPU of an SMP kernel, and the CPU (<c>struct kw_cpu</c>) that its
    /// threads run, one of them at a time. Nothing is given to it when it is made: what it is to be it is told by
    /// the kernel's host through the kernel (<see cref="Option"/>), the kernel's memory it has from the kernel
    /// (<see cref="Memory"/>), and the engines of the other CPUs of its machine it finds by that memory
    /// (<see cref="Cpu"/>). Its CPU is made at the first thing that is asked of it.
    /// </summary>
    public sealed class Seat
    {
        private KernelCpu? _host;
        private readonly Dictionary<string, string> _asked = [];
        private readonly string[]?[] _lines = new string[4][];
        private string? _peersKey;
        private Core[] _cores = [];
        private Core? _last;
        internal byte* Mem;
        internal ulong MemSize;

        internal Seat()
        {
        }

        /// <summary>
        /// The CPU, made of what was asked for when something is first asked of it. With more instances of the
        /// kernel than one, what the CPUs' engines share is kept for the process under the address of the kernel's
        /// memory, which is the same for all of a machine's instances and no other machine's: of the runtime's own
        /// types, since each instance has this type from its own load of the kernel's assembly.
        /// </summary>
        private KernelCpu Cpu()
        {
            if (_host is { } host) return host;
            Memory();
            string? engine = _asked.GetValueOrDefault("engine");
            if (!_asked.TryGetValue("instances", out string? count) || int.Parse(count, CultureInfo.InvariantCulture) <= 1)
                return _host = new KernelCpu(false, engine);
            AppDomain all = AppDomain.CurrentDomain;
            string key = $"Nunkernel.Kernel.Cpu.Peers@{(nint)Mem:x}";
            lock (all)
            {
                // (what is shared, and how many CPUs have it)
                object[]? known = all.GetData(key) as object[];
                host = new KernelCpu(true, engine, known?[0]);
                if (known is null) all.SetData(key, known = [host.Shared!, new StrongBox<int>()]);
                ((StrongBox<int>)known[1]).Value++;
                _peersKey = key;
            }
            return _host = host;
        }

        /// <summary>
        /// kw_option: something the machine was asked for, "name=value" in the kernel's page for such words
        /// (kernel/cpu/kw_emu.c), before the CPU is made. "engine": what the engine makes of the guest's code
        /// (<see cref="Engines"/>); "instances": how many instances of the kernel the machine may come to have
        /// (more than one: their CPUs' engines are peers). 0: taken, or a name of no use here; -1: no value of
        /// that name, and the page has why.
        /// </summary>
        internal int Option(long words, long size)
        {
            Memory();
            if (size <= 0 || (ulong)words > MemSize || (ulong)size > MemSize - (ulong)words) throw new InvalidOperationException($"kw_option: words of {size} bytes at {words:x}");
            var page = new Span<byte>(Mem + words, (int)size);
            int end = page.IndexOf((byte)0);
            string text = Encoding.UTF8.GetString(page[..(end < 0 ? page.Length : end)]);
            int eq = text.IndexOf('=');
            string name = eq < 0 ? text : text[..eq], value = eq < 0 ? "" : text[(eq + 1)..];
            string? wrong = name switch
            {
                "engine" when !Engines.Contains(value) => $"no such engine for guest code: {value} ({string.Join(", ", Engines)})",
                "instances" when !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _) => $"not a number of instances: {value}",
                "engine" or "instances" when _host is not null => $"the kernel's CPU is made, and its {name} is not to be changed",
                _ => null,
            };
            if (wrong is not null)
            {
                Write(page, wrong);
                return -1;
            }
            if (name is "engine" or "instances") _asked[name] = value;
            return 0;
        }

        /// <summary>
        /// kw_text: a line of a kind into the kernel's page for such words, and its length; -1: the kind has no
        /// such line. The lines of a kind are made when its line 0 is asked for. Kinds: 0, what the CPU is
        /// (<see cref="Description"/>); 1, what a log should say when it starts (<see cref="Notes"/>); 2, what it
        /// did (<see cref="Report"/>); 3, what it counts, "name=number" (<see cref="Counters"/>).
        /// </summary>
        internal int Text(int kind, int index, long words, long size)
        {
            if ((uint)kind >= (uint)_lines.Length || index < 0) return -1;
            KernelCpu cpu = Cpu();
            if (size <= 0 || (ulong)words > MemSize || (ulong)size > MemSize - (ulong)words) throw new InvalidOperationException($"kw_text: words of {size} bytes at {words:x}");
            if (index == 0)
            {
                _lines[kind] = kind switch
                {
                    0 => [cpu.Description],
                    1 => cpu.Notes,
                    2 => cpu.Report(),
                    _ => [.. cpu.Counters.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key}={c.Value}"))],
                };
            }
            if (_lines[kind] is not { } lines || index >= lines.Length) return -1;
            return Write(new Span<byte>(Mem + words, (int)size), lines[index]);
        }

        // (as much of a text as the page holds, whole characters, and the zero byte after it)
        private static int Write(Span<byte> page, string text)
        {
            Encoding.UTF8.GetEncoder().Convert(text, page[..^1], flush: true, out _, out int length, out _);
            page[length] = 0;
            return length;
        }

        /// <summary>kw_close: the instance runs no more, and the CPU lets go of what it holds outside the kernel's memory.</summary>
        internal void Close()
        {
            if (_host is not { } host) return;
            host.Dispose();
            _host = null;
            _cores = [];
            _last = null;
            if (_peersKey is not { } key) return;
            AppDomain all = AppDomain.CurrentDomain;
            lock (all)
            {
                if (all.GetData(key) is object[] known && --((StrongBox<int>)known[1]).Value == 0) all.SetData(key, null);
            }
            _peersKey = null;
        }

        /// <summary>
        /// The functions of the contract, for the kernel's imports of <see cref="ImportModule"/>:
        /// by the imports' names, each a delegate of the import's own signature (the kernel's pointers and 64-bit
        /// values are long, its 32-bit values int).
        /// </summary>
        public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
        {
            ["kw_cpu_init"] = new Action<long, long, int>(CpuInit),
            ["kw_run"] = new Func<long, long, int>(Run),
            ["kw_set_pgd"] = new Action<long, long>(SetPgd),
            ["kw_flush_tlb_all"] = new Action<long>(FlushAll),
            ["kw_flush_tlb_range"] = new Action<long, long, long>(FlushRange),
            ["kw_clear_reservation"] = new Action<long>(ClearReservation),
            ["kw_isa_supported"] = new Func<long>(IsaSupported),
            ["kw_set_isa"] = new Func<long, long, long>(SetIsa),
            ["kw_host_reset"] = new Action<long>(Reset),
            ["kw_option"] = new Func<long, long, int>(Option),
            ["kw_text"] = new Func<int, int, long, long, int>(Text),
            ["kw_close"] = new Action(Close),
        };

        internal int Run(long cpu, long regs) => CoreOf(cpu, make: true)!.Run(regs);
        internal void SetPgd(long cpu, long pgd) => CoreOf(cpu, make: true)!.SetPgd((ulong)pgd);
        internal void FlushAll(long cpu) => CoreOf(cpu, make: false)?.FlushAll();
        internal void FlushRange(long cpu, long start, long end)
        {
            if (CoreOf(cpu, make: false) is not { } core) return;
            core.FlushFrom = (ulong)start;
            core.FlushRange((ulong)end);
        }
        internal void ClearReservation(long cpu) => CoreOf(cpu, make: false)?.ClearReservation();
        internal static long IsaSupported() => (long)CpuEngine.IsaAll;
        internal long SetIsa(long cpu, long isa) => (long)CoreOf(cpu, make: true)!.SetIsa((ulong)isa);
        internal void Reset(long cpu) => CoreOf(cpu, make: true)!.Reset();

        /// <summary>
        /// kw_cpu_init: the CPU's block is cleared and the CPU is as new, with every optional part of the
        /// instruction set. The kernel says how large it has made the block and which version of the contract it
        /// was built with (kernel/cpu/kw_emu.c).
        /// </summary>
        internal void CpuInit(long cpu, long size, int abi)
        {
            if (abi != AbiVersion)
                throw new InvalidOperationException($"the kernel was built with version {abi} of its contract with its CPU (include/kw_emu.h); this CPU answers version {AbiVersion}");
            Memory();
            if (size < Core.BlockUsed || (ulong)cpu > MemSize || (ulong)size > MemSize - (ulong)cpu)
                throw new InvalidOperationException($"kw_cpu_init: a CPU's block of {size} bytes at {cpu:x}");
            NativeMemory.Clear(Mem + cpu, (nuint)size);
            CoreOf(cpu, make: true)!.Reset();
        }

        /// <summary>
        /// The instantiated kernel's memory, from a host: for a kernel whose assembly is not this type's (one
        /// compiled when it starts). In the kernel's own assembly nobody says it (<see cref="Memory"/>).
        /// </summary>
        public void Attach(nint memory, ulong size)
        {
            Mem = (byte*)memory;
            MemSize = size;
        }

        /// <summary>
        /// The kernel's memory where nobody has said it: this type is then in the kernel's own assembly, whose
        /// state has where the instance's memory is and how much of it there is (the static fields "Mem" and
        /// "MemSize" of "Wasm.State", which the kernel's compiled code reads its memory by, set when the kernel
        /// was instantiated). The CPU uses the memory of the kernel it is in, as the kernel's code does.
        /// </summary>
        private void Memory()
        {
            if (Mem is not null) return;
            const BindingFlags field = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
            Type? state = typeof(KernelCpu).Assembly.GetType("Wasm.State");
            if (state?.GetField("Mem", field)?.GetValue(null) is not Pointer mem || state.GetField("MemSize", field)?.GetValue(null) is not ulong size
                || Pointer.Unbox(mem) is null)
                throw new InvalidOperationException("the kernel's CPU for guest code was not given the kernel's memory, and is not in an instantiated kernel's assembly");
            Mem = (byte*)Pointer.Unbox(mem);
            MemSize = size;
        }

        /// <summary>The engine of a guest CPU: the one used last, or found, or (for a CPU that runs now) made.</summary>
        private Core? CoreOf(long cpuAddress, bool make)
        {
            Core? core = _last;
            if (core is not null && core.Address == cpuAddress) return core;
            foreach (Core c in _cores)
                if (c.Address == cpuAddress) return _last = c;
            if (!make) return null; // a CPU that has run no guest code yet has nothing to flush
            KernelCpu host = Cpu();
            core = new Core(host, this, cpuAddress);
            _cores = [.. _cores, core];
            lock (host._gate) host._cores = [.. host._cores, core];
            return _last = core;
        }
    }

    public void Dispose()
    {
        // (NUNKERNEL_CPU_DUMP=file: the first CPU's code, before the engines go)
        if (Environment.GetEnvironmentVariable("NUNKERNEL_CPU_DUMP") is { Length: > 0 } dump && _cores.Length > 0) _cores[0].Engine.DumpCode(dump);
        foreach (Core c in _cores) c.Engine.Dispose();
    }

    /// <summary>One guest CPU: its engine, and what the engine knows of that CPU's address space.</summary>
    private sealed class Core : IGuestPages
    {
        public readonly KernelCpu Host;
        public readonly Seat Seat;
        public readonly long Address;
        public readonly CpuEngine Engine;
        public long Runs, Native;
        public long EngineTicks, RunTicks; // (NUNKERNEL_CPU_TIMES=1)
        public ulong FlushFrom;
        private readonly byte* _mem;
        private readonly ulong _memSize;
        private ulong _physBase, _pgd = ulong.MaxValue;

        public Core(KernelCpu host, Seat seat, long address)
        {
            Host = host; Seat = seat; Address = address;
            _mem = seat.Mem; _memSize = seat.MemSize;
            Engine = new CpuEngine(host._options, this);
            // (a kernel that was restored from a snapshot has set its CPU's options in another process)
            if (*(ulong*)(_mem + address + BlockMagic) == Magic) Engine.SetIsa(*(ulong*)(_mem + address + BlockIsa));
        }

        // What this CPU keeps in the block behind struct kw_cpu's public fields, which is the CPU's own and is in a
        // snapshot of the kernel's memory: a word that says the rest is its own, and the optional parts of the
        // instruction set that the kernel left on (kw_set_isa).
        public const int BlockMagic = 128, BlockIsa = 136, BlockUsed = 144;
        private const ulong Magic = 0x3155_5043_4B4E_554E; // "NUNKCPU1"

        /// <summary>kw_set_pgd: another address space is the CPU's, or the same one with nothing known of it.</summary>
        public void SetPgd(ulong pgd)
        {
            *(ulong*)(_mem + Address + CpuPgd) = pgd;
            Engine.Monitor = null;
            FlushAll();
        }

        /// <summary>kw_clear_reservation.</summary>
        public void ClearReservation() => Engine.Monitor = null;

        /// <summary>kw_set_isa: the optional parts of the instruction set that are run from now on, which is the result.</summary>
        public ulong SetIsa(ulong isa)
        {
            isa = Engine.SetIsa(isa);
            *(ulong*)(_mem + Address + BlockMagic) = Magic;
            *(ulong*)(_mem + Address + BlockIsa) = isa;
            return isa;
        }

        /// <summary>
        /// kw_cpu_init and kw_host_reset: nothing that was known of any address space or made of any code stays.
        /// (The optional parts of the instruction set are what the block says: all of them in a block just cleared.)
        /// </summary>
        public void Reset()
        {
            _pgd = ulong.MaxValue;
            ForgetWalks();
            Engine.Monitor = null;
            Engine.SetIsa(*(ulong*)(_mem + Address + BlockMagic) == Magic ? *(ulong*)(_mem + Address + BlockIsa) : CpuEngine.IsaAll);
            Engine.ForgetCode();
            Engine.FlushAll();
        }

        /// <summary>
        /// The kernel flushes everything of this CPU. Where that is for another address space (kw_set_pgd, which has
        /// stored the new one by then), the engine keeps what it knew of the one that leaves; otherwise everything
        /// goes.
        /// </summary>
        public void FlushAll()
        {
            ForgetWalks();
            if (!TakeSpace()) Engine.FlushAll();
        }

        public void FlushRange(ulong end)
        {
            ForgetWalks();
            Engine.FlushRange(FlushFrom, end);
        }

        /// <summary>Follows the CPU to another address space, if it is in one; false: it is where it was.</summary>
        private bool TakeSpace()
        {
            byte* cpu = _mem + Address;
            ulong pgd = *(ulong*)(cpu + CpuPgd);
            if (pgd == _pgd) return false;
            ForgetWalks();
            _pgd = pgd;
            _physBase = *(ulong*)(cpu + CpuPhysBase);
            Engine.SwitchSpace(pgd);
            return true;
        }

        // (diagnostics: NUNKERNEL_CPU_TIMES=1 times the engine and kw_run as a whole)
        private static readonly bool s_times = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_TIMES") == "1";

        /// <summary>kw_run: runs guest code from regs until an event, which is the result.</summary>
        public int Run(long regsAddress)
        {
            if (!s_times) return RunCore(regsAddress);
            long t = Stopwatch.GetTimestamp();
            int ev = RunCore(regsAddress);
            RunTicks += Stopwatch.GetTimestamp() - t;
            return ev;
        }

        private int RunCore(long regsAddress)
        {
            Runs++;
            byte* cpu = _mem + Address;
            ulong* regs = (ulong*)(_mem + regsAddress);
            ForgetWalks(); // (the kernel has run)
            // Another address space than the last time, or the first call
            TakeSpace();
            long budget = *(long*)(cpu + CpuBudget);
            ulong irq = *(ulong*)(cpu + CpuIrqPending);
            // As the contract has it: an interrupt that waits first, then a slice with nothing left; nothing has run
            if (irq != 0 && *(uint*)(_mem + irq) != 0) return Event(cpu, EventInterrupt);
            if (budget <= 0) return Event(cpu, EventBudget);
            // (with several CPUs generated code reads the word at every block, and leaves as for the end of a slice)
            Engine.InterruptWord = irq != 0 ? (uint*)(_mem + irq) : null;

            uint* nzcv = (uint*)((byte*)regs + RegsNzcv);
            Engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
            // The kernel clears the exclusive monitor on its way back to the guest (kw_clear_reservation); it is
            // closed here too, where every such way arrives
            Engine.Monitor = null;
            ulong notMadeAt = ulong.MaxValue;
            while (true)
            {
                long before = budget;
                long t0 = s_times ? Stopwatch.GetTimestamp() : 0;
                Engine.CounterBase = *(long*)(cpu + CpuIcount); // (the guest's counter counts its instructions)
                CpuExit exit = Engine.Run((byte*)regs, ref budget);
                if (s_times) EngineTicks += Stopwatch.GetTimestamp() - t0;
                long ran = before - budget;
                *(long*)(cpu + CpuIcount) += ran;
                Native += ran;

                if (exit == CpuExit.NoBlock)
                {
                    // Code is translated the first time it is reached; what has no translation the engine
                    // interprets when it comes to it again
                    if (ran == 0 && notMadeAt == regs[32]) throw new InvalidOperationException($"the engine makes nothing of the code at {regs[32]:x}");
                    notMadeAt = regs[32];
                    Engine.Translate(regs[32]);
                    continue;
                }
                *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                *(long*)(cpu + CpuBudget) = budget;
                switch (exit)
                {
                    case CpuExit.Stop:
                        // The engine ran the slice to its last instruction, or found an interrupt waiting
                        if (irq != 0 && *(uint*)(_mem + irq) != 0) return Event(cpu, EventInterrupt);
                        if (budget <= 0) return Event(cpu, EventBudget);
                        continue;
                    case CpuExit.Syscall:
                        // SVC has retired and pc is past it
                        return Event(cpu, EventSyscall);
                    case CpuExit.Fault:
                        // An access to a page that is not there for it: pc at the instruction
                        return Event(cpu, EventFault, Engine.FaultExec ? AccessExec : Engine.FaultWrite ? AccessWrite : AccessRead, Engine.FaultAddress);
                    case CpuExit.Illegal or CpuExit.Breakpoint:
                        // No instruction of the guest's CPU, or one EL0 may not run; a BRK: pc at it, and its word
                        return Event(cpu, exit == CpuExit.Illegal ? EventIllegal : EventBreakpoint, 0, regs[32], Engine.ExitWord);
                    case CpuExit.Misaligned:
                        // A pc that is not a multiple of four, or an exclusive access that is not aligned: the address
                        return Event(cpu, EventMisaligned, 0, Engine.FaultAddress);
                    default:
                        // (the engine runs every instruction itself: nothing is left for another to run)
                        throw new InvalidOperationException($"the engine came back with {exit} at {regs[32]:x}");
                }
            }
        }

        /// <summary>An event in the CPU's structure, as the contract has one: its kind is what kw_run returns.</summary>
        private static int Event(byte* cpu, int kind, int access = 0, ulong address = 0, ulong word = 0)
        {
            *(uint*)(cpu + CpuEvKind) = (uint)kind;
            *(uint*)(cpu + CpuEvAccess) = (uint)access;
            *(ulong*)(cpu + CpuEvAddr) = address;
            *(ulong*)(cpu + CpuEvInsn) = word;
            return kind;
        }

        // ---- the guest's page tables ----

        // The last table of the walks made since the kernel ran last, by the 2 MiB it is for. The tables above it do
        // not change while the kernel does not run; what another CPU's kernel changes in them is flushed on this CPU
        // before a table is given up, and every flush (and every return from the kernel) empties this. The pages an
        // address space had in use are looked up again at every change of the address space, thousands at a time
        // and many of them neighbours: three of a walk's four steps are the same for them.
        private const int WalkRegions = 64;
        private readonly ulong[] _walkRegion = new ulong[WalkRegions], _walkTable = new ulong[WalkRegions];

        private void ForgetWalks() => Array.Clear(_walkRegion);

        public byte* ResolveExec(ulong vpage) => Walk(vpage, PteX | PteU | PteA);

        public byte* ResolveData(ulong vpage, bool write) => Walk(vpage, write ? PteW | PteU | PteA | PteD : PteR | PteU | PteA);

        /// <summary>
        /// The walk of the contract's page tables (include/kw_emu.h): four levels of 512 entries, leaves at the last
        /// level only, and an entry that lacks one of the bits the access needs is no page for the access.
        /// </summary>
        private byte* Walk(ulong vpage, ulong need)
        {
            ulong va = vpage << 12, table = _pgd, pte, region = vpage >> 9;
            int known = (int)(region & (WalkRegions - 1));
            if (_walkRegion[known] == region + 1)
            {
                pte = *(ulong*)(_mem + _physBase + _walkTable[known] + (vpage & 511) * 8);
                if ((pte & PteV) == 0 || (pte & (PteR | PteW | PteX)) == 0) return null;
            }
            else
            {
                for (int level = 3; ; level--)
                {
                    ulong at = _physBase + table + ((va >> (12 + 9 * level)) & 511) * 8;
                    if (at + 8 > _memSize) return null;
                    pte = *(ulong*)(_mem + at);
                    if ((pte & PteV) == 0) return null;
                    if ((pte & (PteR | PteW | PteX)) != 0)
                    {
                        if (level != 0) return null;
                        break;
                    }
                    if (level == 0) return null;
                    table = ((pte >> 10) & PpnMask) << 12;
                    if (level == 1 && _physBase + table + 4096 <= _memSize)
                    {
                        _walkRegion[known] = region + 1;
                        _walkTable[known] = table;
                    }
                }
            }
            if ((pte & need) != need || (pte & (PteW | PteR)) == PteW) return null;
            ulong page = _physBase + (((pte >> 10) & PpnMask) << 12);
            return page + 4096 <= _memSize ? _mem + page : null;
        }
    }
}
