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
/// only for what the engine does not have: an instruction without a translation, an access that faults or crosses a
/// page, a store into translated code, and the end of a slice. Every event the kernel sees is still kwemu's.
/// </summary>
/// <remarks>
/// The kernel's Wasm is rewritten for it (<see cref="KernelCpuHooks"/>). The engine reads the guest's page tables
/// itself, as kwemu does (the Sv48 layout of include/kw_emu.h: it never writes an entry, and where an entry lacks a
/// bit the access is kwemu's, which raises the fault), and drops what it knows at the kernel's flushes. Code is
/// translated the first time it is reached; kwemu's own JIT is off.
/// <para>
/// What is weaker than kwemu: a store into translated code takes effect at once when generated code makes it, but
/// when kwemu's interpreter makes it for the engine (a vector store, say) only at the next IC IVAU of that code or
/// flush of its mapping, as on hardware. One CPU only.
/// </para>
/// </remarks>
internal sealed unsafe class GuestCpuHost : IGuestPages, IDisposable
{
    private const int EventBudget = 0;
    // struct kw_cpu's public fields
    private const int CpuPhysBase = 0, CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32;
    private const int RegsNzcv = 264;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128, PpnMask = (1UL << 44) - 1;

    private readonly CpuEngine _engine;
    private readonly Dictionary<uint, long> _untranslated = [];
    private Func<long, long, int> _interpret = null!;
    private byte* _mem;
    private ulong _memSize, _physBase, _pgd;
    private long _cpu = -1;
    private long _runs, _native, _interpreted, _interpreterCalls;

    public GuestCpuHost()
    {
        _engine = new CpuEngine(new CpuEngineOptions(), this);
    }

    /// <summary>Whether this process can have the engine: it makes x64 code for Linux.</summary>
    public static bool IsSupported => RuntimeInformation.ProcessArchitecture == Architecture.X64 && OperatingSystem.IsLinux();

    public GuestCpuStatistics Statistics => new(_engine.Statistics, _runs, _native, _interpreted, _interpreterCalls,
        [.. _untranslated.GroupBy(p => p.Key & ~0x1F03FFu, p => p.Value).Select(g => (Word: g.Key, Count: g.Sum()))
            .OrderByDescending(p => p.Count).Take(40)]);

    /// <summary>
    /// Diagnostics (NUNKERNEL_CPU_UNTRANSLATED=file): every instruction word that began a run of untranslated
    /// instructions and how many times, a line each, for a disassembler to sum by instruction.
    /// </summary>
    public void WriteUntranslated(string path)
        => File.WriteAllLines(path, _untranslated.OrderByDescending(p => p.Value).Select(p => $"{p.Key:x8} {p.Value}"));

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
                case CpuExit.Unsupported:
                    {
                        count = _engine.ExitCount;
                        uint word = _engine.ExitWord;
                        // IC IVAU: the guest announces new code at the address in Xt
                        if ((word & 0xFFFFFFE0) == 0xD50B7520 && (word & 31) != 31) codeChangedAt = regs[word & 31];
                        ref long n = ref CollectionsMarshal.GetValueRefOrAddDefault(_untranslated, word, out _);
                        n++;
                        break;
                    }
                case CpuExit.HandBack:
                    storedInto = _engine.HandBackStore;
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
