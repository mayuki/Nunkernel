using System.Runtime.InteropServices;
using Nunkernel.GuestCpu;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>Counters of the guest CPU engine (<see cref="KernelOptions.EnableGuestCpu"/>).</summary>
/// <param name="Engine">The engine's own: blocks, code, exits.</param>
/// <param name="Runs">Calls of kwemu's run loop that the host took.</param>
/// <param name="NativeInstructions">Guest instructions that ran as machine code.</param>
/// <param name="Interpreted">Guest instructions that kwemu's interpreter ran for the engine: those without a translation and those handed back.</param>
/// <param name="InterpreterCalls">Calls of the interpreter for them.</param>
/// <param name="Untranslated">The instructions without a translation that the interpreter was called for most (the first of a run), by their word with the register fields cleared, and how often.</param>
public sealed record GuestCpuStatistics(
    CpuEngineStatistics Engine, long Runs, long NativeInstructions, long Interpreted, long InterpreterCalls, IReadOnlyList<(uint Word, long Count)> Untranslated);

/// <summary>
/// The guest's CPU on the host's side (docs/guest-cpu-engine.md): where the kernel calls kwemu's run loop, the host
/// runs the guest's code as machine code (<see cref="CpuEngine"/>) and calls kwemu itself, the body of that loop,
/// only for what the engine does not have: an instruction without a translation, an instruction that hands itself
/// back (an access that faults or crosses a page, a store into translated code, floating point that the host does
/// not compute as A64 does), and the end of a slice. The events the kernel sees are kwemu's, but for a system call
/// and for the fault of an access within one page, which the host makes as kwemu does.
/// </summary>
/// <remarks>
/// The kernel's Wasm is rewritten for it (<see cref="KernelCpuHooks"/>). The engine reads the guest's page tables
/// itself, as kwemu does (the Sv48 layout of include/kw_emu.h: it never writes an entry, and where an entry lacks a
/// bit the access is kwemu's, which raises the fault), and drops what it knows at the kernel's flushes. Code is
/// translated the first time it is reached; kwemu's own JIT is off.
/// <para>
/// What is weaker than kwemu: a store into code takes effect when the code's page is next entered from another
/// page, at the next IC IVAU of the code or at a flush of its mapping, not at the next instruction: as on hardware,
/// which asks for the IC IVAU. NZCV in an event's registers is what the guest's code can still read: flags that the code is about to
/// set again without reading them may be older ones. One CPU only: the atomic and exclusive instructions are
/// translated as plain accesses, and the monitor of LDXR and STXR is the engine's own (closed at every entry from
/// the kernel, which is where the kernel clears kwemu's).
/// </para>
/// <para>
/// A guest CPU is a <c>struct kw_cpu</c> of the kernel's, and has an engine of its own here, with its own code and
/// TLBs, used by the thread that runs that CPU.
/// </para>
/// </remarks>
internal sealed unsafe class GuestCpuHost : IDisposable
{
    private const int EventBudget = 0, EventSyscall = 1, EventFault = 2, AccessRead = 0, AccessWrite = 1;
    // struct kw_cpu's public fields
    private const int CpuPhysBase = 0, CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const int RegsNzcv = 264;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128, PpnMask = (1UL << 44) - 1;

    private readonly CpuEngineOptions _options;
    private readonly bool _countHandBacks = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_UNTRANSLATED") is not null;
    private readonly Lock _gate = new();
    private volatile Core[] _cores = [];
    [ThreadStatic] private static Core? t_core;
    private Func<long, long, int> _interpret = null!;
    private Action<long> _flushKwemu = null!;
    private byte* _mem;
    private ulong _memSize;

    public GuestCpuHost()
    {
        // (NUNKERNEL_CPU_CACHE_MB: the size of a CPU's code cache; NUNKERNEL_CPU_MAP, _TLB, _GROUPS: the guest
        // registers held in host registers, as 31,8,9,...; the TLB's entries; 0 for no access groups: to try others)
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var defaults = new CpuEngineOptions();
        _options = new CpuEngineOptions
        {
            SvcExits = true,
            CodeCacheBytes = Env("NUNKERNEL_CPU_CACHE_MB") is { } mb ? int.Parse(mb) << 20 : defaults.CodeCacheBytes,
            Mapped = Env("NUNKERNEL_CPU_MAP") is { } map ? [.. map.Split(',').Select(int.Parse)] : defaults.Mapped,
            TlbEntries = Env("NUNKERNEL_CPU_TLB") is { } tlb ? int.Parse(tlb) : defaults.TlbEntries,
            AccessGroups = Env("NUNKERNEL_CPU_GROUPS") != "0",
        };
    }

    /// <summary>Whether this process can have the engine: it makes x64 code for Linux.</summary>
    public static bool IsSupported => CpuEngine.IsSupported;

    public GuestCpuStatistics Statistics
    {
        get
        {
            Core[] cores = _cores;
            var untranslated = new Dictionary<uint, long>();
            foreach (Core c in cores)
                foreach (var (word, n) in c.Untranslated) untranslated[word & ~0x1F03FFu] = untranslated.GetValueOrDefault(word & ~0x1F03FFu) + n;
            CpuEngineStatistics engine = default;
            foreach (Core c in cores)
            {
                CpuEngineStatistics e = c.Engine.Statistics;
                engine = cores[0] == c ? e : new(engine.Blocks + e.Blocks, engine.Instructions + e.Instructions, engine.CodeBytes + e.CodeBytes,
                    engine.StubBytes + e.StubBytes, engine.TranslateTime + e.TranslateTime, engine.NativeExits + e.NativeExits,
                    engine.LinkExits + e.LinkExits, engine.IndirectMisses + e.IndirectMisses, engine.TlbFills + e.TlbFills,
                    engine.HandBacks + e.HandBacks, engine.Invalidated + e.Invalidated, engine.PageRefills + e.PageRefills,
                    engine.CacheFlushes + e.CacheFlushes, engine.Flushes + e.Flushes, engine.Faults + e.Faults, engine.StoresIntoCode + e.StoresIntoCode);
            }
            return new(engine, cores.Sum(c => c.Runs), cores.Sum(c => c.Native), cores.Sum(c => c.Interpreted), cores.Sum(c => c.InterpreterCalls),
                [.. untranslated.Select(p => (Word: p.Key, Count: p.Value)).OrderByDescending(p => p.Count).Take(40)]);
        }
    }

    /// <summary>
    /// Diagnostics (NUNKERNEL_CPU_UNTRANSLATED=file): every instruction word that began a run of untranslated
    /// instructions and how many times, a line each, for a disassembler to sum by instruction.
    /// </summary>
    public void WriteUntranslated(string path)
    {
        Core[] cores = _cores;
        static IEnumerable<string> Lines(IEnumerable<Dictionary<uint, long>> counts)
            => counts.SelectMany(d => d).GroupBy(p => p.Key, p => p.Value).Select(g => (Word: g.Key, Count: g.Sum()))
                .OrderByDescending(p => p.Count).Select(p => $"{p.Word:x8} {p.Count}");
        File.WriteAllLines(path, Lines(cores.Select(c => c.Untranslated)));
        // And the translated instructions that generated code handed back (a fault, a case that is the interpreter's)
        File.WriteAllLines(path + ".handback", Lines(cores.Select(c => c.HandedBack)));
        if (Environment.GetEnvironmentVariable("NUNKERNEL_CPU_DUMP") is { Length: > 0 } dump && cores.Length > 0) cores[0].Engine.DumpCode(dump);
    }

    /// <summary>The instantiated kernel: its memory, kwemu's own run loop and its flush.</summary>
    public void Attach(WasmInstance instance)
    {
        _mem = instance.Memory.Pointer;
        _memSize = instance.Memory.Size;
        _interpret = instance.GetFunction<Func<long, long, int>>(KernelCpuHooks.RunExport);
        _flushKwemu = instance.GetFunction<Action<long>>(KernelCpuHooks.FlushExport);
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
            case KernelCpuHooks.SlotFlushFrom:
                if (CoreOf(a, make: false) is { } from) from.FlushFrom = (ulong)b;
                return 0;
            case KernelCpuHooks.SlotFlushTo:
                if (CoreOf(a, make: false) is { } to) to.Engine.FlushRange(to.FlushFrom, (ulong)b);
                return 0;
            default:
                throw new InvalidOperationException($"kw_host_jit_compile called for slot {slot} while the host runs guest code");
        }
    }

    /// <summary>The engine of a guest CPU: the one this thread used last, or found, or (for a CPU that runs now) made.</summary>
    private Core? CoreOf(long cpuAddress, bool make)
    {
        Core? core = t_core;
        if (core is not null && core.Address == cpuAddress && core.Host == this) return core;
        foreach (Core c in _cores)
            if (c.Address == cpuAddress) return t_core = c;
        if (!make) return null; // a CPU that has run no guest code yet has nothing to flush
        lock (_gate)
        {
            core = new Core(this, cpuAddress);
            _cores = [.. _cores, core];
        }
        if (_countHandBacks) Console.Error.WriteLine($"[host] cpu: generated code at {core.Engine.CodeRange.Address:x}, {core.Engine.CodeRange.Bytes >> 20} MiB");
        return t_core = core;
    }

    public void Dispose()
    {
        foreach (Core c in _cores) c.Engine.Dispose();
    }

    /// <summary>One guest CPU: its engine, and what the engine knows of that CPU's address space.</summary>
    private sealed class Core : IGuestPages
    {
        public readonly GuestCpuHost Host;
        public readonly long Address;
        public readonly CpuEngine Engine;
        public readonly Dictionary<uint, long> Untranslated = [], HandedBack = [];
        public long Runs, Native, Interpreted, InterpreterCalls;
        public ulong FlushFrom;
        private readonly byte* _mem;
        private readonly ulong _memSize;
        private ulong _physBase, _pgd = ulong.MaxValue;
        private bool _flushingKwemu;

        public Core(GuestCpuHost host, long address)
        {
            Host = host; Address = address;
            _mem = host._mem; _memSize = host._memSize;
            Engine = new CpuEngine(host._options, this);
        }

        public void FlushAll()
        {
            if (!_flushingKwemu) Engine.FlushAll();
        }

        /// <summary>
        /// kwemu runs from regs within the budget of the CPU's structure. If generated code has run an IC IVAU since
        /// kwemu ran last, kwemu has not seen it: what it decoded is checked again first, which its flush asks for.
        /// </summary>
        private int Interpret(long regsAddress)
        {
            if (Engine.TakeCodeAnnounced())
            {
                _flushingKwemu = true; // (the flush calls the host like any other, and this one is not the kernel's)
                Host._flushKwemu(Address);
                _flushingKwemu = false;
            }
            return Host._interpret(Address, regsAddress);
        }

        /// <summary>kw_run: runs guest code from regs until an event, which is the result.</summary>
        public int Run(long regsAddress)
        {
            Runs++;
            byte* cpu = _mem + Address;
            ulong* regs = (ulong*)(_mem + regsAddress);
            ulong pgd = *(ulong*)(cpu + CpuPgd);
            if (pgd != _pgd)
            {
                // Another address space than the last time, or the first call: nothing the engine knows holds
                _pgd = pgd;
                _physBase = *(ulong*)(cpu + CpuPhysBase);
                Engine.FlushAll();
            }
            long budget = *(long*)(cpu + CpuBudget);
            ulong irq = *(ulong*)(cpu + CpuIrqPending);
            if (budget <= 0 || (irq != 0 && *(uint*)(_mem + irq) != 0)) return Interpret(regsAddress);

            uint* nzcv = (uint*)((byte*)regs + RegsNzcv);
            Engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
            // The kernel clears the exclusive monitor on its way back to the guest; the engine's is closed here, where
            // every such way arrives
            Engine.Monitor = null;
            while (true)
            {
                long before = budget;
                CpuExit exit = Engine.Run((byte*)regs, ref budget);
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
                        // The budget does not cover the next block: kwemu ends the slice (and makes its event)
                        *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        return Interpret(regsAddress);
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
                        *(uint*)(cpu + CpuEvKind) = EventFault;
                        *(uint*)(cpu + CpuEvAccess) = (uint)(Engine.FaultWrite ? AccessWrite : AccessRead);
                        *(ulong*)(cpu + CpuEvAddr) = Engine.FaultAddress;
                        *(ulong*)(cpu + CpuEvInsn) = 0;
                        return EventFault;
                    case CpuExit.Unsupported:
                        {
                            count = Engine.ExitCount;
                            uint word = Engine.ExitWord;
                            if ((word & 0xFFFFF0FF) == 0xD503305F) Engine.Monitor = null; // CLREX
                            ref long n = ref CollectionsMarshal.GetValueRefOrAddDefault(Untranslated, word, out _);
                            n++;
                            break;
                        }
                    case CpuExit.HandBack:
                        if (Host._countHandBacks && (regs[32] & 3) == 0 && regs[32] >> 48 == 0 && ResolveExec(regs[32] >> 12) is var at && at != null)
                        {
                            ref long times = ref CollectionsMarshal.GetValueRefOrAddDefault(HandedBack, *(uint*)(at + (regs[32] & 0xFFF)), out _);
                            times++;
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
                            return Interpret(regsAddress);
                        }
                        break;
                    default:
                        throw new InvalidOperationException($"the engine came back with {exit}");
                }

                long slice = Math.Min(count, budget);
                *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                *(long*)(cpu + CpuBudget) = slice;
                int ev = Interpret(regsAddress);
                long done = slice - *(long*)(cpu + CpuBudget);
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
                switch (size)
                {
                    case 0: *at = (byte)value; break;
                    case 1: *(ushort*)at = (ushort)value; break;
                    case 2: *(uint*)at = (uint)value; break;
                    default: *(ulong*)at = value; break;
                }
                Engine.Revalidate(page);
                status = 0;
            }
            if (rs != 31) regs[rs] = status;
            regs[32] = pc + 4;
            return EventBudget;
        }

        // ---- the guest's page tables ----

        public byte* ResolveExec(ulong vpage) => Walk(vpage, PteX | PteU | PteA);

        public byte* ResolveData(ulong vpage, bool write) => Walk(vpage, write ? PteW | PteU | PteA | PteD : PteR | PteU | PteA);

        /// <summary>
        /// kwemu's walk (src/emu/kwemu.zig, translate): four levels of 512 entries, leaves at the last level only, and
        /// an entry that lacks one of the bits the access needs is a fault, which is not the engine's to raise.
        /// </summary>
        private byte* Walk(ulong vpage, ulong need)
        {
            ulong va = vpage << 12, table = _pgd, pte;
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
            }
            if ((pte & need) != need || (pte & (PteW | PteR)) == PteW) return null;
            ulong page = _physBase + (((pte >> 10) & PpnMask) << 12);
            return page + 4096 <= _memSize ? _mem + page : null;
        }
    }
}
