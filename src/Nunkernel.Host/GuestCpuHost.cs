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
/// and for the fault of a store-exclusive, which the host makes as kwemu does.
/// </summary>
/// <remarks>
/// The kernel's Wasm is rewritten for it (<see cref="KernelCpuHooks"/>). The engine reads the guest's page tables
/// itself, as kwemu does (the Sv48 layout of include/kw_emu.h: it never writes an entry, and where an entry lacks a
/// bit the access is kwemu's, which raises the fault), and drops what it knows at the kernel's flushes. Code is
/// translated the first time it is reached; kwemu's own JIT is off.
/// <para>
/// What is weaker than kwemu: a store into code takes effect at once only where the engine has translated that
/// code and makes the store itself; otherwise at the next IC IVAU of the code or flush of its mapping, as on
/// hardware. NZCV in an event's registers is what the guest's code can still read: flags that the code is about to
/// set again without reading them may be older ones. One CPU only: the atomic and exclusive instructions are
/// translated as plain accesses, and the monitor of LDXR and STXR is the engine's own (closed at every entry from
/// the kernel, which is where the kernel clears kwemu's).
/// </para>
/// </remarks>
internal sealed unsafe class GuestCpuHost : IGuestPages, IDisposable
{
    private const int EventBudget = 0, EventSyscall = 1, EventFault = 2, AccessWrite = 1;
    // struct kw_cpu's public fields
    private const int CpuPhysBase = 0, CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const int RegsNzcv = 264;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128, PpnMask = (1UL << 44) - 1;

    private readonly CpuEngine _engine;
    private readonly Dictionary<uint, long> _untranslated = [], _handedBack = [];
    private Func<long, long, int> _interpret = null!;
    private byte* _mem;
    private ulong _memSize, _physBase, _pgd;
    private long _cpu = -1;
    private long _runs, _native, _interpreted, _interpreterCalls;
    private readonly bool _countHandBacks = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_UNTRANSLATED") is not null;

    public GuestCpuHost()
    {
        // (NUNKERNEL_CPU_CACHE_MB: the size of the code cache, for diagnostics)
        int megabytes = int.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_CPU_CACHE_MB"), out int mb) ? mb : 512;
        // (NUNKERNEL_CPU_MAP, _TLB, _GROUPS: the guest registers held in host registers, as 31,8,9,...; the TLB's
        // entries; 0 for no access groups: to try others)
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var defaults = new CpuEngineOptions();
        var options = new CpuEngineOptions
        {
            SvcExits = true, CodeCacheBytes = megabytes << 20,
            Mapped = Env("NUNKERNEL_CPU_MAP") is { } map ? [.. map.Split(',').Select(int.Parse)] : defaults.Mapped,
            TlbEntries = Env("NUNKERNEL_CPU_TLB") is { } tlb ? int.Parse(tlb) : defaults.TlbEntries,
            AccessGroups = Env("NUNKERNEL_CPU_GROUPS") != "0",
        };
        _engine = new CpuEngine(options, this);
        if (_countHandBacks) Console.Error.WriteLine($"[host] cpu: generated code at {_engine.CodeRange.Address:x}, {_engine.CodeRange.Bytes >> 20} MiB");
    }

    /// <summary>Whether this process can have the engine: it makes x64 code for Linux.</summary>
    public static bool IsSupported => CpuEngine.IsSupported;

    public GuestCpuStatistics Statistics => new(_engine.Statistics, _runs, _native, _interpreted, _interpreterCalls,
        [.. _untranslated.GroupBy(p => p.Key & ~0x1F03FFu, p => p.Value).Select(g => (Word: g.Key, Count: g.Sum()))
            .OrderByDescending(p => p.Count).Take(40)]);

    /// <summary>
    /// Diagnostics (NUNKERNEL_CPU_UNTRANSLATED=file): every instruction word that began a run of untranslated
    /// instructions and how many times, a line each, for a disassembler to sum by instruction.
    /// </summary>
    public void WriteUntranslated(string path)
    {
        File.WriteAllLines(path, _untranslated.OrderByDescending(p => p.Value).Select(p => $"{p.Key:x8} {p.Value}"));
        // And the translated instructions that generated code handed back (a fault, a case that is the interpreter's)
        File.WriteAllLines(path + ".handback", _handedBack.OrderByDescending(p => p.Value).Select(p => $"{p.Key:x8} {p.Value}"));
        if (Environment.GetEnvironmentVariable("NUNKERNEL_CPU_DUMP") is { Length: > 0 } dump) _engine.DumpCode(dump);
    }

    /// <summary>The instantiated kernel: its memory, and kwemu's own run loop.</summary>
    public void Attach(WasmInstance instance)
    {
        _mem = instance.Memory.Pointer;
        _memSize = instance.Memory.Size;
        _interpret = instance.GetFunction<Func<long, long, int>>(KernelCpuHooks.RunExport);
    }

    /// <summary>A call from a rewritten function of the kernel (through kw_host_jit_compile).</summary>
    public int Hook(long a, long b, int slot)
    {
        switch (slot)
        {
            case KernelCpuHooks.SlotRun:
                return Run(a, b);
            case KernelCpuHooks.SlotFlushAll:
                _engine.FlushAll();
                return 0;
            case KernelCpuHooks.SlotFlushRange:
                _engine.FlushRange((ulong)a, (ulong)b);
                return 0;
            default:
                throw new InvalidOperationException($"kw_host_jit_compile called for slot {slot} while the host runs guest code");
        }
    }

    /// <summary>kw_run: runs guest code from regs until an event, which is the result.</summary>
    private int Run(long cpuAddress, long regsAddress)
    {
        _runs++;
        byte* cpu = _mem + cpuAddress;
        ulong* regs = (ulong*)(_mem + regsAddress);
        ulong pgd = *(ulong*)(cpu + CpuPgd);
        if (pgd != _pgd || cpuAddress != _cpu)
        {
            // Another address space than the last time, or the first call: nothing the engine knows holds
            _pgd = pgd;
            _cpu = cpuAddress;
            _physBase = *(ulong*)(cpu + CpuPhysBase);
            _engine.FlushAll();
        }
        long budget = *(long*)(cpu + CpuBudget);
        ulong irq = *(ulong*)(cpu + CpuIrqPending);
        if (budget <= 0 || (irq != 0 && *(uint*)(_mem + irq) != 0)) return _interpret(cpuAddress, regsAddress);

        uint* nzcv = (uint*)((byte*)regs + RegsNzcv);
        _engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
        // The kernel clears the exclusive monitor on its way back to the guest; the engine's is closed here, where
        // every such way arrives
        _engine.Monitor = null;
        while (true)
        {
            long before = budget;
            CpuExit exit = _engine.Run((byte*)regs, ref budget);
            long ran = before - budget;
            *(long*)(cpu + CpuIcount) += ran;
            _native += ran;

            if (exit == CpuExit.NoBlock)
            {
                // Code is translated the first time it is reached
                TranslateResult made = _engine.Translate(regs[32]);
                if (made == TranslateResult.Native) continue;
                if (made == TranslateResult.Interpreted) exit = CpuExit.Unsupported;
            }

            // What comes now is the interpreter's: how many instructions of it
            int count = 1;
            byte* storedInto = null;
            ulong codeChangedAt = ulong.MaxValue;
            switch (exit)
            {
                case CpuExit.Stop:
                    // The budget does not cover the next block: kwemu ends the slice (and makes its event)
                    *nzcv = CpuEngine.NzcvFromFlags(_engine.Flags);
                    *(long*)(cpu + CpuBudget) = budget;
                    return _interpret(cpuAddress, regsAddress);
                case CpuExit.NoBlock:
                    break; // no code there: kwemu raises the fault
                case CpuExit.Syscall:
                    // SVC has retired and pc is past it: the event as kwemu makes it
                    *nzcv = CpuEngine.NzcvFromFlags(_engine.Flags);
                    *(long*)(cpu + CpuBudget) = budget;
                    *(ulong*)(cpu + CpuEvKind) = EventSyscall; // and no access
                    *(ulong*)(cpu + CpuEvAddr) = 0;
                    *(ulong*)(cpu + CpuEvInsn) = 0;
                    return EventSyscall;
                case CpuExit.Unsupported:
                    {
                        count = _engine.ExitCount;
                        uint word = _engine.ExitWord;
                        // IC IVAU: the guest announces new code at the address in Xt
                        if ((word & 0xFFFFFFE0) == 0xD50B7520 && (word & 31) != 31) codeChangedAt = regs[word & 31];
                        if ((word & 0xFFFFF0FF) == 0xD503305F) _engine.Monitor = null; // CLREX
                        ref long n = ref CollectionsMarshal.GetValueRefOrAddDefault(_untranslated, word, out _);
                        n++;
                        break;
                    }
                case CpuExit.HandBack:
                    storedInto = _engine.HandBackStore;
                    if (_countHandBacks && (regs[32] & 3) == 0 && regs[32] >> 48 == 0 && ResolveExec(regs[32] >> 12) is var at && at != null)
                    {
                        ref long times = ref CollectionsMarshal.GetValueRefOrAddDefault(_handedBack, *(uint*)(at + (regs[32] & 0xFFF)), out _);
                        times++;
                    }
                    if (StoreExclusive(regs) is int outcome)
                    {
                        if (outcome == EventFault)
                        {
                            *nzcv = CpuEngine.NzcvFromFlags(_engine.Flags);
                            *(long*)(cpu + CpuBudget) = budget;
                            *(uint*)(cpu + CpuEvKind) = EventFault;
                            *(uint*)(cpu + CpuEvAccess) = AccessWrite;
                            *(ulong*)(cpu + CpuEvInsn) = 0;
                            return EventFault;
                        }
                        budget--;
                        _native++;
                        *(long*)(cpu + CpuIcount) += 1;
                        if (budget > 0) continue;
                        *nzcv = CpuEngine.NzcvFromFlags(_engine.Flags);
                        *(long*)(cpu + CpuBudget) = budget;
                        return _interpret(cpuAddress, regsAddress);
                    }
                    break;
                default:
                    throw new InvalidOperationException($"the engine came back with {exit}");
            }

            long slice = Math.Min(count, budget);
            *nzcv = CpuEngine.NzcvFromFlags(_engine.Flags);
            *(long*)(cpu + CpuBudget) = slice;
            int ev = _interpret(cpuAddress, regsAddress);
            long done = slice - *(long*)(cpu + CpuBudget);
            budget -= done;
            _interpreted += done;
            _interpreterCalls++;
            if (storedInto != null) _engine.Revalidate(storedInto);
            if (codeChangedAt != ulong.MaxValue) _engine.CodeChanged(codeChangedAt);
            if (ev != EventBudget || budget <= 0)
            {
                *(long*)(cpu + CpuBudget) = budget;
                return ev;
            }
            _engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
        }
    }

    /// <summary>
    /// A store-exclusive (STXR and its kin, one register) that generated code handed back: the monitor it must pass is
    /// the engine's, which kwemu's interpreter does not know, so the host makes the store, or says which fault it is.
    /// Null: not that instruction (or one that raises an alignment event), kwemu runs it; EventBudget: done, it has
    /// retired; EventFault: the store faults, the event's address is set.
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
        bool holds = _engine.Monitor is var (address, n) && address == va && n == bytes;
        _engine.Monitor = null;
        ulong status = 1;
        if (holds)
        {
            byte* page = va >> 48 == 0 ? ResolveData(va >> 12, write: true) : null;
            if (page == null)
            {
                *(ulong*)(_mem + _cpu + CpuEvAddr) = va;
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
            _engine.Revalidate(page);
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
    /// kwemu's walk (src/emu/kwemu.zig, translate): four levels of 512 entries, leaves at the last level only, and an
    /// entry that lacks one of the bits the access needs is a fault, which is not the engine's to raise.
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

    public void Dispose() => _engine.Dispose();
}
