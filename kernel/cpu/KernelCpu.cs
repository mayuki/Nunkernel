// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nunkernel.GuestCpu;

/// <summary>Counters of the kernel's CPU for guest code (<see cref="KernelCpu"/>).</summary>
/// <param name="Engine">The engine's own: blocks, code, exits.</param>
/// <param name="Runs">Calls of kwemu's run loop that the host took.</param>
/// <param name="NativeInstructions">Guest instructions that ran as machine code.</param>
/// <param name="Interpreted">Guest instructions that kwemu's interpreter ran for the engine: those without a translation and those handed back.</param>
/// <param name="InterpreterCalls">Calls of the interpreter for them.</param>
/// <param name="Untranslated">The instructions without a translation that the interpreter was called for most (the first of a run), by their word with the register fields cleared, and how often.</param>
public sealed record GuestCpuStatistics(
    CpuEngineStatistics Engine, long Runs, long NativeInstructions, long Interpreted, long InterpreterCalls, IReadOnlyList<(uint Word, long Count)> Untranslated,
    TimeSpan InEngine = default, TimeSpan InInterpreter = default, TimeSpan InRun = default)
{
    /// <summary>
    /// Calls of kwemu's own run loop, by what they were for (<see cref="KwemuReasons"/>): none when the engine
    /// runs every instruction and makes every event itself.
    /// </summary>
    public IReadOnlyList<long> KwemuCalls { get; init; } = [];

    /// <summary>What <see cref="KwemuCalls"/> counts, in its order.</summary>
    public static IReadOnlyList<string> KwemuReasons { get; } =
        ["a slice with nothing left, or an interrupt, at the entry", "the last instructions of a slice, or an interrupt", "no code at the pc", "an instruction without a translation", "an instruction handed back", "code not made yet"];
}

/// <summary>
/// The kernel's CPU for guest code (docs/guest-cpu-engine.md): the kernel's contract with its CPU (upstream
/// include/kw_emu.h, which upstream's emulator kwemu answers) answered by the engine (<see cref="CpuEngine"/>). The
/// guest's code runs on the engine, which has every instruction of the guest's CPU (its blocks, and its own
/// interpreter behind them), and every event the kernel sees is made here as the contract has them.
/// </summary>
/// <remarks>
/// <para>
/// This is a part of the kernel, not of its host: it reads the kernel's structures (<c>struct kw_cpu</c>,
/// <c>struct kw_regs</c>, the page tables) and stands where kwemu stands in upstream's kernel, and it is under the
/// kernel's license. A host has no reference to this assembly. It finds <see cref="KernelCpu"/> by name beside the
/// kernel, gives it each instance's memory (<see cref="Seat.Attach"/>) and binds the kernel's imports to it, and
/// prints what it reports. Everything a host uses is public and of types of the runtime's own, so that it can be
/// found and called without this assembly's types.
/// </para>
/// <para>
/// The repository's kernel is built without kwemu (eng/build-kernel.sh): the functions of the contract are there
/// calls of imports of the module <see cref="ImportModule"/> (kernel/cpu/kw_emu.c), which are
/// <see cref="Seat.Imports"/>: all of the contract is answered here, and the kernel has no other CPU.
/// </para>
/// <para>
/// A kernel that has kwemu in it (upstream's, or one built with --kwemu) can be run on this CPU too: its Wasm is
/// rewritten when it is loaded (<see cref="Prepare"/>, <see cref="KernelCpuHooks"/>), so that kwemu's run loop and
/// the flushes that are functions of the file call the one import <see cref="Import"/>
/// (<see cref="Seat.Hook"/>); what the linker has put into the kernel's own functions (kw_cpu_init, kw_set_isa)
/// stays kwemu's. With NUNKERNEL_CPU_KWEMU=1 such a kernel has it as it was before the engine had an interpreter
/// for everything, to compare: kwemu itself, the body of that loop, is then called for what the engine's blocks
/// do not have (an instruction without a translation, one that hands itself back, an interrupt, the end of a
/// short slice) and makes those events.
/// </para>
/// <para>
/// The engine reads the guest's page tables itself, as kwemu does (the Sv48 layout of include/kw_emu.h: it never
/// writes an entry, and where an entry lacks a bit the access is a fault, which the kernel answers), and drops
/// what it knows at the kernel's flushes. Code is translated the first time it is reached.
/// </para>
/// <para>
/// What is weaker than kwemu: a store into code takes effect when the code's page is next entered from another
/// page, at the next IC IVAU of the code or at a flush of its mapping, not at the next instruction: as on hardware,
/// which asks for the IC IVAU. NZCV in an event's registers is what the guest's code can still read: flags that the code is about to
/// set again without reading them may be older ones.
/// </para>
/// <para>
/// Several CPUs (an SMP kernel): every CPU is an instance of the kernel in threads of its own, with its own
/// <c>struct kw_cpu</c>, and has an engine of its own here, with its own code and TLBs (<see cref="Seat"/>). The
/// engines know of each other (<see cref="CpuEnginePeers"/>): atomic instructions are the host's locked ones, an
/// IC IVAU on one CPU reaches every engine before it runs another block, and generated code reads the CPU's word of
/// pending interrupts at every block, as kwemu does, so that another CPU's request (a TLB flush, say) does not wait
/// for the end of a slice. The kernel has every CPU flush its own TLB.
/// </para>
/// </remarks>
public sealed unsafe class KernelCpu : IDisposable
{
    private const int EventBudget = 0, EventSyscall = 1, EventFault = 2, EventIllegal = 3, EventBreakpoint = 4, EventMisaligned = 5, EventInterrupt = 6;
    private const int AccessRead = 0, AccessWrite = 1, AccessExec = 2;
    private const int ForEntry = 0, ForSliceEnd = 1, ForNoCode = 2, ForUntranslated = 3, ForHandBack = 4, ForNotMade = 5;
    // struct kw_cpu's public fields
    private const int CpuPhysBase = 0, CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const int RegsNzcv = 264;
    // A budget from which a slice may end before it is used up (the kernel's slices are of 200,000 instructions; a
    // single step has a budget of one, and a profiler's period can be anything)
    private const long LongSlice = 4096;
    // (blocks made as CIL: from 128 to 512 Node.js's session takes the same, a stretch being a tenth of a
    // microsecond of the engine's interpreter, and the JIT's threads a sixth less at 256 than at 128, a third at 512)
    private const int DefaultIlHot = 256;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128, PpnMask = (1UL << 44) - 1;

    private readonly CpuEngineOptions _options, _optionsAlone;
    private readonly bool _countHandBacks = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_UNTRANSLATED") is not null;
    private readonly Lock _gate = new();
    private volatile Core[] _cores = [];

    /// <param name="severalCpus">The kernel may start more CPUs than one: their engines are peers.</param>
    /// <param name="interpret">Make no code for the guest's code: the engine's interpreter runs all of it (as NUNKERNEL_CPU_BACKEND=none).</param>
    public KernelCpu(bool severalCpus = false, bool interpret = false)
    {
        // (NUNKERNEL_CPU_CACHE_MB: the size of a CPU's code cache; NUNKERNEL_CPU_MAP, _TLB, _GROUPS: the guest
        // registers held in host registers, as 31,8,9,...; the TLB's entries; 0 for no access groups: to try others)
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var defaults = new CpuEngineOptions();
        CpuEnginePeers? peers = severalCpus ? new CpuEnginePeers() : null;
        // The engine runs every instruction itself, behind its blocks by its interpreter, and every event is made
        // here. (NUNKERNEL_CPU_KWEMU=1, for a kernel that has kwemu in it: kwemu's interpreter behind the blocks, as
        // before, to compare. A kernel whose CPU this is has no other.)
        _options = Options(Env("NUNKERNEL_CPU_KWEMU") != "1");
        _optionsAlone = _options.Complete ? _options : Options(true);

        CpuEngineOptions Options(bool complete) => new()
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
            Peers = peers,
            PollInterrupts = severalCpus,
            // Where the engine makes no machine code of its own, its blocks are CIL for the runtime's JIT; where the
            // runtime compiles no dynamic methods either, it makes no blocks and interprets (NUNKERNEL_CPU_BACKEND=none too)
            Backend = interpret ? CpuBackend.None
                : CpuEngine.IsSupported || defaults.Backend == CpuBackend.None ? defaults.Backend : CpuEngine.IlSupported ? CpuBackend.Il : CpuBackend.None,
            // (blocks made as CIL: code is interpreted, by the engine itself where it can and else by kwemu, until
            // it has been reached so often, NUNKERNEL_CPU_IL_HOT; then its block is compiled in the background.
            // 0: at once, before it runs)
            IlHot = Env("NUNKERNEL_CPU_IL_HOT") is { } hot ? int.Parse(hot) : DefaultIlHot,
            Complete = complete,
        };
    }

    /// <summary>
    /// Whether this process can have the engine: it makes x64 code and arm64 code, for Linux and for Windows, and
    /// elsewhere its blocks as CIL, wherever the runtime compiles dynamic methods.
    /// </summary>
    public static bool IsSupported => CpuEngine.IsSupported || CpuEngine.IlSupported || CpuEngine.AloneSupported;

    /// <summary>
    /// The import of the kernel that its prepared functions call (<see cref="Prepare"/>): a host binds it to the
    /// <see cref="Seat.Hook"/> of the instance's seat. (An import the kernel has already, kwemu's for its JIT,
    /// which is off: see <see cref="KernelCpuHooks"/>.)
    /// </summary>
    public const string Import = "kw_host_jit_compile";

    /// <summary>
    /// The exports of a prepared kernel that are kwemu's own run loop, (cpu, regs) -> event, and its flush of a
    /// CPU's TLBs, (cpu): what <see cref="Seat.Attach"/> takes, for NUNKERNEL_CPU_KWEMU=1.
    /// </summary>
    public const string RunExport = KernelCpuHooks.RunExport, FlushExport = KernelCpuHooks.FlushExport;

    /// <summary>
    /// The kernel's module with the functions of kwemu's contract that run guest code and flush its TLBs rewritten
    /// to come here (<see cref="KernelCpuHooks.Rewrite"/>), for a host to compile in the kernel's place; null, and
    /// why, where the module does not have them as this expects.
    /// </summary>
    public static byte[]? Prepare(byte[] kernel, out string? reason) => KernelCpuHooks.Rewrite(kernel, out reason);

    /// <summary>Whether a module is a prepared kernel (<see cref="Prepare"/>): by its exports' names.</summary>
    public static bool IsPrepared(IEnumerable<string> exports) => exports.Contains(RunExport);

    /// <summary>
    /// The module of the imports of a kernel whose CPU this is: a kernel that is linked with kernel/cpu/kw_emu.c in
    /// kwemu's place (eng/build-kernel.sh), in which the functions of the contract are calls of these imports. A
    /// host binds each to the function of the same name in <see cref="Seat.Imports"/>. Such a kernel needs no
    /// preparing, and has no other CPU.
    /// </summary>
    public const string ImportModule = KernelCpuHooks.ImportModule;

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
            if (MakesCil) notes.Add("the guest CPU engine makes its blocks as CIL for the runtime's JIT");
            if (Interprets) notes.Add("the guest CPU engine makes no blocks: it interprets the guest's code");
            if (ReturnsAreChecked) notes.Add("this process has a shadow stack: the guest CPU engine makes the guest's calls and returns jumps");
            return [.. notes];
        }
    }

    /// <summary>Why a process cannot have this CPU (<see cref="IsSupported"/> false), for a host's log.</summary>
    public static string Unsupported
        => $"the guest CPU engine needs a 64-bit process, and this one is {RuntimeInformation.ProcessArchitecture} on {RuntimeInformation.OSDescription}";

    /// <summary>
    /// The engine in a few words, for a log: the instruction set of the code it makes, and whether an emulated CPU
    /// runs that code (NUNKERNEL_CPU_HOST, for testing).
    /// </summary>
    public static string Description
        => $"the guest CPU engine, {(CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64")} code"
            + (CpuEngine.DefaultHostIsEmulated ? " on an emulated CPU (NUNKERNEL_CPU_HOST)" : "");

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
            var untranslated = new Dictionary<uint, long>();
            foreach (Core c in cores)
                lock (c.Untranslated)
                    foreach (var (word, n) in c.Untranslated) untranslated[word & ~0x1F03FFu] = untranslated.GetValueOrDefault(word & ~0x1F03FFu) + n;
            CpuEngineStatistics engine = default;
            foreach (Core c in cores) engine += c.Engine.Statistics;
            // (what the engine interpreted itself, CpuEngine.Interpreter.cs, it counted with what its code ran)
            return new(engine, cores.Sum(c => c.Runs), cores.Sum(c => c.Native) - engine.OwnInstructions, cores.Sum(c => c.Interpreted), cores.Sum(c => c.InterpreterCalls),
                [.. untranslated.Select(p => (Word: p.Key, Count: p.Value)).OrderByDescending(p => p.Count).Take(40)],
                Stopwatch.GetElapsedTime(0, cores.Sum(c => c.EngineTicks)), Stopwatch.GetElapsedTime(0, cores.Sum(c => c.InterpreterTicks)),
                Stopwatch.GetElapsedTime(0, cores.Sum(c => c.RunTicks)))
            {
                KwemuCalls = [.. Enumerable.Range(0, GuestCpuStatistics.KwemuReasons.Count).Select(k => cores.Sum(c => c.Kwemu[k]))],
            };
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
                ["instructionsByKwemu"] = c.Interpreted,
                ["kwemuCalls"] = c.KwemuCalls.Sum(),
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
        long all = c.NativeInstructions + c.Interpreted;
        List<string> lines = [];
        lines.Add($"[host] cpu: {c.NativeInstructions:N0} instructions as machine code, {c.Interpreted:N0} interpreted ({100.0 * c.Interpreted / Math.Max(1, all):F2}%) in {c.InterpreterCalls:N0} calls; {c.Runs:N0} runs, {e.NativeExits:N0} exits from machine code ({e.LinkExits:N0} to link, {e.IndirectMisses:N0} indirect, {e.TlbFills:N0} TLB fills, {e.Faults:N0} faults, {e.HandBacks:N0} handed back, {e.TwoPageAccesses:N0} accesses in two pages)");
        // (a kernel whose CPU this is has no kwemu to call)
        bool alone = _cores is { Length: > 0 } cores && cores.All(core => core.Seat.Alone);
        lines.Add(alone ? "[host] cpu: the kernel has no kwemu: this is its CPU for guest code"
            : c.KwemuCalls.Sum() == 0 ? "[host] cpu: kwemu's run loop was not called"
            : "[host] cpu: kwemu's run loop called " + string.Join(", ", c.KwemuCalls.Select((n, k) => (n, k)).Where(p => p.n != 0).Select(p => $"{p.n:N0} times for {GuestCpuStatistics.KwemuReasons[p.k]}")));
        if (c.InRun > TimeSpan.Zero)
            lines.Add($"[host] cpu: {c.InRun.TotalMilliseconds:F0} ms in kw_run, of which {c.InEngine.TotalMilliseconds:F0} ms in the engine ({e.InBlocks.TotalMilliseconds:F0} in blocks made as CIL) and {c.InInterpreter.TotalMilliseconds:F0} ms in kwemu's interpreter for it");
        if (e.IlBytes > 0)
            lines.Add($"[host] cpu: blocks as CIL: {e.IlBytes / 1024:N0} KiB of CIL, the JIT's part {e.JitTime.TotalMilliseconds:F0} ms; {e.IlCompiledLater:N0} compiled in the background (waiting for the JIT {e.JitWait.TotalMilliseconds / Math.Max(1, e.IlCompiledLater + e.IlPromoted):F1} ms each), {e.IlPromoted:N0} promoted to regions, {e.IlStretches:N0} stretches interpreted before their code was made and {e.IlPendingHits:N0} before it was compiled");
        if (e.OwnStretches > 0)
            lines.Add($"[host] cpu: the engine's own interpreter: {e.OwnInstructions:N0} instructions in {e.OwnStretches:N0} stretches"
                + (alone ? "" : $", {e.OwnLeftOver:N0} of them left to kwemu's from an instruction that is not its own"));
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
        if (c.Untranslated.Count > 0)
            lines.Add("[host] cpu: untranslated instructions (word with its register fields cleared, times): " + string.Join(", ", c.Untranslated.Select(u => $"{u.Word:x8} {u.Count:N0}")));
        return [.. lines];
    }

    /// <summary>
    /// Diagnostics (NUNKERNEL_CPU_UNTRANSLATED=file): every instruction word that began a run of untranslated
    /// instructions and how many times, a line each, for a disassembler to sum by instruction.
    /// </summary>
    public void WriteUntranslated(string path)
    {
        Core[] cores = _cores;
        static IEnumerable<string> Lines(IEnumerable<Dictionary<uint, long>> counts)
            => counts.SelectMany(d => { lock (d) return d.ToArray(); }).GroupBy(p => p.Key, p => p.Value).Select(g => (Word: g.Key, Count: g.Sum()))
                .OrderByDescending(p => p.Count).Select(p => $"{p.Word:x8} {p.Count}");
        File.WriteAllLines(path, Lines(cores.Select(c => c.Untranslated)));
        // And the translated instructions that generated code handed back (a fault, a case that is the interpreter's)
        File.WriteAllLines(path + ".handback", Lines(cores.Select(c => c.HandedBack)));
        if (Environment.GetEnvironmentVariable("NUNKERNEL_CPU_DUMP") is { Length: > 0 } dump && cores.Length > 0) cores[0].Engine.DumpCode(dump);
    }

    /// <summary>A place for one instance of the kernel, which is one CPU of an SMP kernel: made before the instance, for its imports.</summary>
    public Seat NewSeat() => new(this);

    /// <summary>
    /// One instance of the kernel: its own exports of kwemu's run loop and flush, and the CPU (<c>struct kw_cpu</c>)
    /// that its threads run, one of them at a time.
    /// </summary>
    public sealed class Seat
    {
        private readonly KernelCpu _host;
        private Core[] _cores = [];
        private Core? _last;
        internal Func<long, long, int>? Interpret;
        internal Action<long>? FlushKwemu;
        internal byte* Mem;
        internal ulong MemSize;

        internal Seat(KernelCpu host) => _host = host;

        /// <summary>Whether the kernel has no CPU but this one: it was attached without kwemu's exports.</summary>
        internal bool Alone => Interpret is null;

        /// <summary>
        /// The functions of the contract, for the imports of a kernel whose CPU this is (<see cref="ImportModule"/>):
        /// by the imports' names, each a delegate of the import's own signature (the kernel's pointers and 64-bit
        /// values are long, its 32-bit values int).
        /// </summary>
        public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
        {
            ["kw_cpu_init"] = new Action<long, long, int>(CpuInit),
            ["kw_run"] = new Func<long, long, int>((cpu, regs) => CoreOf(cpu, make: true)!.Run(regs)),
            ["kw_set_pgd"] = new Action<long, long>((cpu, pgd) => CoreOf(cpu, make: true)!.SetPgd((ulong)pgd)),
            ["kw_flush_tlb_all"] = new Action<long>(cpu => CoreOf(cpu, make: false)?.FlushAll()),
            ["kw_flush_tlb_range"] = new Action<long, long, long>((cpu, start, end) =>
            {
                if (CoreOf(cpu, make: false) is not { } core) return;
                core.FlushFrom = (ulong)start;
                core.FlushRange((ulong)end);
            }),
            ["kw_clear_reservation"] = new Action<long>(cpu => CoreOf(cpu, make: false)?.ClearReservation()),
            ["kw_isa_supported"] = new Func<long>(() => (long)CpuEngine.IsaAll),
            ["kw_set_isa"] = new Func<long, long, long>((cpu, isa) => (long)CoreOf(cpu, make: true)!.SetIsa((ulong)isa)),
            ["kw_host_reset"] = new Action<long>(cpu => CoreOf(cpu, make: true)!.Reset()),
        };

        /// <summary>
        /// kw_cpu_init: the CPU's block is cleared and the CPU is as new, with every optional part of the
        /// instruction set. The kernel says how large it has made the block and which version of the contract it
        /// was built with (kernel/cpu/kw_emu.c).
        /// </summary>
        private void CpuInit(long cpu, long size, int abi)
        {
            if (abi != AbiVersion)
                throw new InvalidOperationException($"the kernel was built with version {abi} of its contract with its CPU (include/kw_emu.h); this CPU answers version {AbiVersion}");
            if (size < Core.BlockUsed || (ulong)cpu > MemSize || (ulong)size > MemSize - (ulong)cpu)
                throw new InvalidOperationException($"kw_cpu_init: a CPU's block of {size} bytes at {cpu:x}");
            NativeMemory.Clear(Mem + cpu, (nuint)size);
            CoreOf(cpu, make: true)!.Reset();
        }

        /// <summary>
        /// The instantiated kernel: its memory, and its exports of kwemu's own run loop and flush
        /// (<see cref="RunExport"/>, <see cref="FlushExport"/>), which are called only with NUNKERNEL_CPU_KWEMU=1.
        /// </summary>
        public void Attach(nint memory, ulong size, Func<long, long, int>? kwemuRun, Action<long>? kwemuFlush)
        {
            Mem = (byte*)memory;
            MemSize = size;
            Interpret = kwemuRun;
            FlushKwemu = kwemuFlush;
        }

        /// <summary>A call from a rewritten function of the kernel (through kw_host_jit_compile): a is the CPU.</summary>
        public int Hook(long a, long b, int slot)
        {
            switch (slot)
            {
                case KernelCpuHooks.SlotRun:
                    return CoreOf(a, make: true)!.Run(b);
                case KernelCpuHooks.SlotFlushAll:
                    CoreOf(a, make: false)?.FlushAll();
                    return 0;
                case KernelCpuHooks.SlotSetPgd:
                    CoreOf(a, make: false)?.SetPgd();
                    return 0;
                case KernelCpuHooks.SlotFlushFrom:
                    if (CoreOf(a, make: false) is { } from) from.FlushFrom = (ulong)b;
                    return 0;
                case KernelCpuHooks.SlotFlushTo:
                    CoreOf(a, make: false)?.FlushRange((ulong)b);
                    return 0;
                default:
                    throw new InvalidOperationException($"kw_host_jit_compile called for slot {slot} while the host runs guest code");
            }
        }

        /// <summary>The engine of a guest CPU: the one used last, or found, or (for a CPU that runs now) made.</summary>
        private Core? CoreOf(long cpuAddress, bool make)
        {
            Core? core = _last;
            if (core is not null && core.Address == cpuAddress) return core;
            foreach (Core c in _cores)
                if (c.Address == cpuAddress) return _last = c;
            if (!make) return null; // a CPU that has run no guest code yet has nothing to flush
            core = new Core(_host, this, cpuAddress);
            _cores = [.. _cores, core];
            lock (_host._gate) _host._cores = [.. _host._cores, core];
            if (_host._countHandBacks) Console.Error.WriteLine($"[host] cpu: generated code at {core.Engine.CodeRange.Address:x}, {core.Engine.CodeRange.Bytes >> 20} MiB");
            return _last = core;
        }
    }

    public void Dispose()
    {
        // (NUNKERNEL_CPU_UNTRANSLATED=file: what the engine's blocks did not run, before the engines go)
        if (Environment.GetEnvironmentVariable("NUNKERNEL_CPU_UNTRANSLATED") is { Length: > 0 } untranslated && _cores.Length > 0) WriteUntranslated(untranslated);
        foreach (Core c in _cores) c.Engine.Dispose();
    }

    /// <summary>One guest CPU: its engine, and what the engine knows of that CPU's address space.</summary>
    private sealed class Core : IGuestPages
    {
        public readonly KernelCpu Host;
        public readonly Seat Seat;
        public readonly long Address;
        public readonly CpuEngine Engine;
        public readonly Dictionary<uint, long> Untranslated = [], HandedBack = [];
        public long Runs, Native, Interpreted, InterpreterCalls;
        public readonly long[] Kwemu = new long[6]; // (calls of kwemu's run loop, by ForEntry and the others)
        public long EngineTicks, InterpreterTicks, RunTicks; // (NUNKERNEL_CPU_TIMES=1)
        public ulong FlushFrom;
        private readonly byte* _mem;
        private readonly ulong _memSize;
        private readonly bool _whole; // (the engine runs everything: no call of kwemu's run loop)
        private ulong _physBase, _pgd = ulong.MaxValue;
        private bool _flushingKwemu;

        public Core(KernelCpu host, Seat seat, long address)
        {
            Host = host; Seat = seat; Address = address;
            _mem = seat.Mem; _memSize = seat.MemSize;
            _whole = seat.Alone || host._options.Complete;
            Engine = new CpuEngine(seat.Alone ? host._optionsAlone : host._options, this);
            // (a kernel that was restored from a snapshot has set its CPU's options in another process)
            if (seat.Alone && *(ulong*)(_mem + address + BlockMagic) == Magic) Engine.SetIsa(*(ulong*)(_mem + address + BlockIsa));
        }

        // What this CPU keeps in the block behind struct kw_cpu's public fields, which is the CPU's own and is in a
        // snapshot of the kernel's memory: a word that says the rest is its own, and the optional parts of the
        // instruction set that the kernel left on (kw_set_isa). Only in a kernel that has no kwemu: there the
        // block is kwemu's.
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
            _setPgd = false;
            _pgd = ulong.MaxValue;
            ForgetWalks();
            Engine.Monitor = null;
            Engine.SetIsa(*(ulong*)(_mem + Address + BlockMagic) == Magic ? *(ulong*)(_mem + Address + BlockIsa) : CpuEngine.IsaAll);
            Engine.ForgetCode();
            Engine.FlushAll();
        }

        /// <summary>
        /// The kernel flushes everything of this CPU. Where that is for another address space (kw_set_pgd, which has
        /// stored the new one by then), the engine keeps what it knew of the one that leaves; otherwise, or where a
        /// kernel flushes before it stores, everything goes.
        /// </summary>
        public void FlushAll()
        {
            if (_flushingKwemu) return;
            _setPgd = false;
            ForgetWalks();
            if (!TakeSpace()) Engine.FlushAll();
        }

        /// <summary>
        /// kw_set_pgd begins (it has not stored the new address space yet). Its own flush of everything follows and
        /// is taken for the change; should a kernel's not come, the next run flushes for it.
        /// </summary>
        public void SetPgd() => _setPgd = true;

        private bool _setPgd;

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

        /// <summary>
        /// kwemu runs from regs within the budget of the CPU's structure. If generated code has run an IC IVAU since
        /// kwemu ran last, kwemu has not seen it: what it decoded is checked again first, which its flush asks for.
        /// </summary>
        private int Interpret(long regsAddress, int why)
        {
            Kwemu[why]++;
            if (Engine.TakeCodeAnnounced())
            {
                _flushingKwemu = true; // (the flush calls the host like any other, and this one is not the kernel's)
                Seat.FlushKwemu?.Invoke(Address);
                _flushingKwemu = false;
            }
            return (Seat.Interpret ?? throw new InvalidOperationException("the kernel's own run loop of kwemu was asked for and is not there"))(Address, regsAddress);
        }

        // (diagnostics: NUNKERNEL_CPU_TIMES=1 times the engine, the interpreter's calls for it, and kw_run as a whole)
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
            // Another address space than the last time (if the kernel's flush for it came before it was the CPU's),
            // or the first call
            if (!TakeSpace() && _setPgd) Engine.FlushAll();
            _setPgd = false;
            long budget = *(long*)(cpu + CpuBudget), slice = budget;
            ulong irq = *(ulong*)(cpu + CpuIrqPending);
            bool whole = _whole;
            if (budget <= 0 || (irq != 0 && *(uint*)(_mem + irq) != 0))
            {
                if (!whole) return Interpret(regsAddress, ForEntry);
                // As kwemu has it: an interrupt that waits first, then a slice with nothing left; nothing has run
                return Event(cpu, irq != 0 && *(uint*)(_mem + irq) != 0 ? EventInterrupt : EventBudget);
            }
            // (with several CPUs generated code reads the word at every block, and leaves as for the end of a slice:
            // kwemu then finds the interrupt on its entry)
            Engine.InterruptWord = irq != 0 ? (uint*)(_mem + irq) : null;

            uint* nzcv = (uint*)((byte*)regs + RegsNzcv);
            Engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
            // The kernel clears the exclusive monitor on its way back to the guest; the engine's is closed here, where
            // every such way arrives
            Engine.Monitor = null;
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
                    // Code is translated the first time it is reached
                    TranslateResult made = Engine.Translate(regs[32]);
                    if (made == TranslateResult.Native) continue;
                    if (made == TranslateResult.Interpreted) exit = CpuExit.Unsupported;
                }

                // What comes now is the interpreter's: how many instructions of it
                int count = 1;
                switch (exit)
                {
                    case CpuExit.Stop:
                        // The budget does not cover the next block (or an interrupt is pending)
                        *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        if (whole)
                        {
                            // (the engine ran the slice to its last instruction, or found an interrupt waiting)
                            if (irq != 0 && *(uint*)(_mem + irq) != 0) return Event(cpu, EventInterrupt);
                            if (budget <= 0) return Event(cpu, EventBudget);
                            continue;
                        }
                        if ((budget == 0 || slice >= LongSlice) && !(irq != 0 && *(uint*)(_mem + irq) != 0))
                        {
                            // A slice of the kernel's usual length is over here, some instructions early: what is
                            // left of it (fewer than a block's) stays in the budget, and the count is exact. kwemu
                            // would run them one by one, a block decoded for it at every slice's end.
                            *(ulong*)(cpu + CpuEvKind) = EventBudget;
                            *(ulong*)(cpu + CpuEvAddr) = 0;
                            *(ulong*)(cpu + CpuEvInsn) = 0;
                            return EventBudget;
                        }
                        // A short one (a single step, the end of a profiler's period) is kwemu's to end exactly,
                        // and an interrupt is kwemu's to report
                        return Interpret(regsAddress, ForSliceEnd);
                    case CpuExit.NoBlock:
                        break; // no code there: kwemu raises the fault
                    case CpuExit.Syscall:
                        // SVC has retired and pc is past it: the event as kwemu makes it
                        *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        *(ulong*)(cpu + CpuEvKind) = EventSyscall; // and no access
                        *(ulong*)(cpu + CpuEvAddr) = 0;
                        *(ulong*)(cpu + CpuEvInsn) = 0;
                        return EventSyscall;
                    case CpuExit.Fault:
                        // An access to a page that is not there for it: the event as kwemu makes it, pc at the instruction
                        *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        return Event(cpu, EventFault, Engine.FaultExec ? AccessExec : Engine.FaultWrite ? AccessWrite : AccessRead, Engine.FaultAddress);
                    case CpuExit.Illegal or CpuExit.Breakpoint:
                        // No instruction of the guest's CPU, or one EL0 may not run; a BRK: pc at it, and its word
                        *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        return Event(cpu, exit == CpuExit.Illegal ? EventIllegal : EventBreakpoint, 0, regs[32], Engine.ExitWord);
                    case CpuExit.Misaligned:
                        // A pc that is not a multiple of four, or an exclusive access that is not aligned: the address
                        *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        return Event(cpu, EventMisaligned, 0, Engine.FaultAddress);
                    case CpuExit.Interpret:
                        // Code not made yet, or compiled meanwhile: kwemu's till then
                        count = Engine.ExitCount;
                        break;
                    case CpuExit.Unsupported:
                        {
                            count = Engine.ExitCount;
                            uint word = Engine.ExitWord;
                            if ((word & 0xFFFFF0FF) == 0xD503305F) Engine.Monitor = null; // CLREX
                            lock (Untranslated)
                            {
                                ref long n = ref CollectionsMarshal.GetValueRefOrAddDefault(Untranslated, word, out _);
                                n++;
                            }
                            break;
                        }
                    case CpuExit.HandBack:
                        if (Host._countHandBacks && (regs[32] & 3) == 0 && regs[32] >> 48 == 0 && ResolveExec(regs[32] >> 12) is var at && at != null)
                        {
                            lock (HandedBack)
                            {
                                ref long times = ref CollectionsMarshal.GetValueRefOrAddDefault(HandedBack, *(uint*)(at + (regs[32] & 0xFFF)), out _);
                                times++;
                            }
                        }
                        if (StoreExclusive(regs) is int outcome)
                        {
                            if (outcome == EventFault)
                            {
                                *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                                *(long*)(cpu + CpuBudget) = budget;
                                *(uint*)(cpu + CpuEvKind) = EventFault;
                                *(uint*)(cpu + CpuEvAccess) = AccessWrite;
                                *(ulong*)(cpu + CpuEvInsn) = 0;
                                return EventFault;
                            }
                            budget--;
                            Native++;
                            *(long*)(cpu + CpuIcount) += 1;
                            if (budget > 0) continue;
                            *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                            *(long*)(cpu + CpuBudget) = budget;
                            return Interpret(regsAddress, ForHandBack);
                        }
                        break;
                    default:
                        throw new InvalidOperationException($"the engine came back with {exit}");
                }

                long part = Math.Min(count, budget);
                *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                *(long*)(cpu + CpuBudget) = part;
                long t1 = s_times ? Stopwatch.GetTimestamp() : 0;
                int ev = Interpret(regsAddress, exit switch { CpuExit.NoBlock => ForNoCode, CpuExit.Unsupported => ForUntranslated, CpuExit.HandBack => ForHandBack, _ => ForNotMade });
                if (s_times) InterpreterTicks += Stopwatch.GetTimestamp() - t1;
                long done = part - *(long*)(cpu + CpuBudget);
                budget -= done;
                Interpreted += done;
                InterpreterCalls++;
                if (ev != EventBudget || budget <= 0)
                {
                    *(long*)(cpu + CpuBudget) = budget;
                    return ev;
                }
                Engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
            }
        }

        /// <summary>An event in the CPU's structure, as kwemu leaves one: its kind is what kw_run returns.</summary>
        private static int Event(byte* cpu, int kind, int access = 0, ulong address = 0, ulong word = 0)
        {
            *(uint*)(cpu + CpuEvKind) = (uint)kind;
            *(uint*)(cpu + CpuEvAccess) = (uint)access;
            *(ulong*)(cpu + CpuEvAddr) = address;
            *(ulong*)(cpu + CpuEvInsn) = word;
            return kind;
        }

        /// <summary>
        /// A store-exclusive (STXR and its kin, one register) that generated code handed back: the monitor it must
        /// pass is the engine's, which kwemu's interpreter does not know, so the host makes the store, or says which
        /// fault it is. Null: not that instruction (or one that raises an alignment event), kwemu runs it;
        /// EventBudget: done, it has retired; EventFault: the store faults, the event's address is set.
        /// </summary>
        private int? StoreExclusive(ulong* regs)
        {
            ulong pc = regs[32];
            byte* code = (pc & 3) == 0 && pc >> 48 == 0 ? ResolveExec(pc >> 12) : null;
            if (code == null) return null;
            uint w = *(uint*)(code + (pc & 0xFFF));
            if ((w & 0x3FE07C00) != 0x08007C00) return null;
            int size = (int)(w >> 30), bytes = 1 << size, rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
            ulong va = regs[rn]; // 31: SP, which is where x[31] would be
            if ((va & (ulong)(bytes - 1)) != 0) return null;
            bool holds = Engine.Monitor is var (address, n) && address == va && n == bytes;
            Engine.Monitor = null;
            ulong status = 1;
            if (holds)
            {
                byte* page = va >> 48 == 0 ? ResolveData(va >> 12, write: true) : null;
                if (page == null)
                {
                    *(ulong*)(_mem + Address + CpuEvAddr) = va;
                    return EventFault;
                }
                ulong value = rt == 31 ? 0 : regs[rt];
                byte* at = page + (va & 0xFFF);
                if (Host._options.Peers is not null)
                {
                    // Several CPUs: the store is made only if the bytes are still what the load-exclusive read
                    // (Interlocked's overloads for the narrow widths are .NET 9's)
                    ulong read = Engine.MonitorValue;
                    bool stored = size switch
                    {
                        0 => Interlocked.CompareExchange(ref *at, (byte)value, (byte)read) == (byte)read,
                        1 => Interlocked.CompareExchange(ref *(ushort*)at, (ushort)value, (ushort)read) == (ushort)read,
                        2 => Interlocked.CompareExchange(ref *(uint*)at, (uint)value, (uint)read) == (uint)read,
                        _ => Interlocked.CompareExchange(ref *(ulong*)at, value, read) == read,
                    };
                    if (stored) status = 0;
                }
                else
                {
                    switch (size)
                    {
                        case 0: *at = (byte)value; break;
                        case 1: *(ushort*)at = (ushort)value; break;
                        case 2: *(uint*)at = (uint)value; break;
                        default: *(ulong*)at = value; break;
                    }
                    status = 0;
                }
                if (status == 0) Engine.Revalidate(page);
            }
            if (rs != 31) regs[rs] = status;
            regs[32] = pc + 4;
            return EventBudget;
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
        /// kwemu's walk (src/emu/kwemu.zig, translate): four levels of 512 entries, leaves at the last level only, and
        /// an entry that lacks one of the bits the access needs is a fault, which is not the engine's to raise.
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
