// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;

namespace Nunkernel.GuestCpu;

/// <summary>What the engine asks of the part that knows the host's instructions.</summary>
internal interface ITranslator
{
    /// <summary>Makes the code of the block at pc, or finds that its first instruction has none (a block without an entry).</summary>
    CpuEngine.Block Translate(ulong pc, CpuEngine.PageCode page, CpuEngine.Form form);

    /// <summary>Whether the instruction has a translation.</summary>
    bool Supported(uint word);
}

/// <summary>
/// The extensions of the host's CPU that a copied instruction may need. An instruction of one that the host lacks
/// is not copied, whatever kwemu shows the guest: it is the interpreter's.
/// </summary>
internal readonly record struct Arm64Features(bool Aes, bool Pmull, bool Sha1, bool Sha256, bool Sha512, bool Sha3, bool Atomics, bool Lrcpc)
{
    public static Arm64Features All => new(true, true, true, true, true, true, true, true);

    /// <summary>What the process's own CPU has, as the operating system tells it.</summary>
    public static Arm64Features OfProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            // (IsProcessorFeaturePresent: one flag for AES, PMULL, SHA-1 and SHA-256; SHA-3 and SHA-512 are told
            // from Windows 11 24H2 on, and read as absent before)
            const uint Crypto = 30, AtomicInstructions = 34, LrcpcInstructions = 45, Sha3Instructions = 64, Sha512Instructions = 65;
            bool crypto = Has(Crypto);
            return new(crypto, crypto, crypto, crypto, Has(Sha512Instructions), Has(Sha3Instructions), Has(AtomicInstructions), Has(LrcpcInstructions));

            static bool Has(uint feature) => CpuEngine.IsProcessorFeaturePresent(feature) != 0;
        }
        // Linux: AT_HWCAP
        ulong caps = CpuEngine.getauxval(16);
        return new((caps & 1 << 3) != 0, (caps & 1 << 4) != 0, (caps & 1 << 5) != 0, (caps & 1 << 6) != 0, (caps & 1 << 21) != 0, (caps & 1 << 17) != 0,
            (caps & 1 << 8) != 0, (caps & 1 << 15) != 0);
    }
}

// The engine on an arm64 host: the ways into generated code and out of it, the links between blocks, and the CPU
// that runs the code, which is the process's own or, for testing, an emulated one (Arm64Emulated).
public sealed unsafe partial class CpuEngine
{
    // The arm64 back end's part of the engine's state, where the x64 back end has its constants (arm64 has none:
    // a vector instruction is the guest's own). The guest registers that no host register holds, while generated
    // code runs; where the register file is; the host's FPCR; TPIDR_EL0; the host instructions counted.
    internal const int A64File = SConst, A64Regs = A64File + 32 * 8, A64HostFpcr = A64Regs + 8, A64Tpidr = A64HostFpcr + 8, A64Host = A64Tpidr + 8,
        A64BounceAddend = A64Host + 8, // what to add to a guest address in the window of an access in two pages (SBounceAddend, within reach)
        A64Kinds = A64BounceAddend + 8, // the host instructions counted, by what they are for (Arm64Translator.Kinds of them)
        A64Unaligned = A64Kinds + 8 * Arm64Translator.Kinds; // the accesses counted that were not at a multiple of their size

    /// <summary>The host instructions that generated code counted itself running, by what they are for (<see cref="CpuEngineOptions.CountKinds"/>); null: not counted so.</summary>
    private long[]? HostInstructionsOf
    {
        get
        {
            if (!Arm || !Opt.CountKinds) return null;
            var of = new long[Arm64Translator.Kinds];
            for (int k = 0; k < of.Length; k++) of[k] = *(long*)(_state + A64Kinds + 8 * k);
            return of;
        }
    }

    /// <summary>Where the window of an access in two pages is (<see cref="Bounce"/>).</summary>
    internal byte* BounceWindow => _state + SBounce;

    /// <summary>The ways out of generated code for one register map, in one region of the cache.</summary>
    internal struct Arm64Exits
    {
        public byte* ExitCommon, ExitWithPc, ExitLinkCommon, ExitPlainCommon, IndirectMiss, TlbMiss;
    }

    // B reaches 128 MiB either way, and the cache is larger. So the cache is regions of 64 MiB, each beginning with
    // what its blocks must reach whatever else is far: the ways out, once for every register map, and veneers, the
    // few instructions that carry a jump on to a block which a B does not reach (a load of the address from
    // behind them, and a BR). A block's own branches never leave the block's region by more than a B's reach.
    private const int IslandBytes = 1024; // of one map's ways out
    private int _regionBytes, _reach, _poolBytes, _blockRoom;
    private byte*[] _poolNext = [];
    private readonly Dictionary<(int Region, nint Target), nint> _veneers = [];
    private bool _poolFull;
    private long _skipped, _veneersMade;

    private int Regions => (int)((_codeBytes + (long)_regionBytes - 1) / _regionBytes);
    private int RegionOf(byte* p) => (int)((p - _code) / _regionBytes);
    /// <summary>Where a region's own part begins: its ways out, then its veneers, then blocks. (The first region's is behind the ways in.)</summary>
    private byte* RegionStart(int r) => r == 0 ? _stubEnd : _code + (long)r * _regionBytes;
    private byte* RegionEnd(int r) => _code + (long)(r + 1) * _regionBytes is var end && end < _hotEnd ? end : _hotEnd;
    private int PrefixBytes => MapsMost * IslandBytes + _poolBytes;
    private byte* PoolStart(int r) => RegionStart(r) + MapsMost * IslandBytes;

    private void InitRegionsArm64()
    {
        _regionBytes = Opt.Arm64RegionBytes;
        _reach = Opt.Arm64Reach;
        _poolBytes = Math.Max(_regionBytes / 64, 1024) & ~15;
        _blockRoom = Math.Min(1 << 16, _regionBytes / 4);
        if (_regionBytes < PrefixBytes + 2 * _blockRoom || _regionBytes < _stubEnd - _code || _reach < _regionBytes || _reach > (1 << 27) - (1 << 21))
            throw new ArgumentException("the regions of the arm64 code cache: one must hold its ways out, its veneers and blocks, and a B must cross it");
        _poolNext = new byte*[Regions];
        ResetRegionsArm64();
        // (the code's memory is the emulated CPU's region by region; the first blocks are in the region behind
        // the ways in, which is the first one unless those fill it)
        int first = RegionOf(_stubEnd + PrefixBytes);
        Emulated?.Map(RegionStart(first), (nuint)(RegionEnd(first) - RegionStart(first)));
    }

    /// <summary>The cache is emptied: so are the veneers, which lead to blocks. The ways out stay.</summary>
    private void ResetRegionsArm64()
    {
        for (int r = 0; r < _poolNext.Length; r++) _poolNext[r] = PoolStart(r);
        _veneers.Clear();
        _poolFull = false;
        _skipped = 0;
    }

    /// <summary>Whether there is room for another block: in the region the blocks are written in, or in the next one.</summary>
    private bool RoomArm64
    {
        get
        {
            if (_poolFull) return false; // (a jump found no veneer: it leaves for the engine every time until the cache is emptied)
            int r = RegionOf(HotP);
            if (RegionEnd(r) - HotP >= _blockRoom) return true;
            return r + 1 < Regions && RegionEnd(r + 1) - RegionStart(r + 1) >= PrefixBytes + _blockRoom;
        }
    }

    /// <summary>Before a block is made: on to the next region where this one has no room for a block.</summary>
    private void StepRegionArm64()
    {
        int r = RegionOf(HotP);
        if (RegionEnd(r) - HotP >= _blockRoom) return;
        byte* next = RegionStart(r + 1);
        _skipped += next + PrefixBytes - HotP;
        HotP = next + PrefixBytes;
        Emulated?.Map(next, (nuint)(RegionEnd(r + 1) - next));
    }

    /// <summary>The ways out for a register map that code at an address reaches: those of the address's region, made when first asked for.</summary>
    internal Arm64Exits ExitsNear(RegisterMap map, byte* at)
    {
        int r = RegionOf(at);
        if (!map.HasExits[r])
        {
            var a = A64;
            byte* hot = a.P;
            long written = a.Written;
            (int calls, int returns) = (a.Calls, a.Returns);
            byte* from = a.P = RegionStart(r) + map.Id * IslandBytes;
            map.Exits[r] = EmitExitsArm64(map);
            if (a.P - from > IslandBytes) throw new InvalidOperationException("the ways out of a register map take more room than a region has for them");
            CodeWritten(from, a.P);
            _stubCalls += a.Calls - calls; _stubReturns += a.Returns - returns;
            a.P = hot;
            a.Written = written;
            map.HasExits[r] = true;
        }
        return map.Exits[r];
    }

    /// <summary>
    /// Where a B at an address goes to arrive at a target: the target itself where the B reaches it, else a veneer
    /// in the address's region (one for a target, whoever jumps there). Null where the region has no room for
    /// another: the cache is then emptied before the next block is made.
    /// </summary>
    internal byte* Near(byte* at, byte* target)
    {
        long distance = target - at;
        if (distance > -_reach && distance < _reach) return target;
        int r = RegionOf(at);
        if (_veneers.TryGetValue((r, (nint)target), out nint known)) return (byte*)known;
        byte* veneer = _poolNext[r];
        if (veneer + 16 > PoolStart(r) + _poolBytes)
        {
            _poolFull = true;
            return null;
        }
        _poolNext[r] = veneer + 16;
        *(uint*)veneer = 0x58000050;        // ldr x16, the word behind the BR
        *(uint*)(veneer + 4) = 0xD61F0200;  // br x16 (X16 is free between two guest instructions, and a jump to a block is between two)
        *(ulong*)(veneer + 8) = (ulong)target;
        CodeWritten(veneer, veneer + 8);
        _veneers.Add((r, (nint)target), (nint)veneer);
        _veneersMade++;
        return veneer;
    }

    /// <summary>
    /// The instruction at an address becomes a branch to a target, through a veneer where the target is out of
    /// reach: a B or a BL stays what it is (a guest call's is the host's call), anything else becomes a B. False
    /// where there is no veneer to be had, and nothing is changed.
    /// </summary>
    private bool BranchArm64(byte* at, byte* target)
    {
        byte* to = Near(at, target);
        if (to == null) return false;
        if ((*(uint*)at & 0x7C000000) == 0x14000000) Arm64Asm.Patch(at, to); else Arm64Asm.WriteB(at, to);
        CodeWritten(at, at + 4);
        return true;
    }

    /// <summary>The engine makes arm64 code (<see cref="CpuEngineOptions.HostArchitecture"/>).</summary>
    internal readonly bool Arm;
    internal readonly Arm64Asm A64 = new();
    /// <summary>The CPU that runs generated code where the process's own cannot: null on an arm64 host.</summary>
    internal readonly Arm64Emulated? Emulated;
    private byte* _emulatedRegs;

    // The host registers that hold guest registers: all but the engine's own (Arm64Asm), X18 and SP
    private static readonly int[] s_hostRegsArm64 = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 19, 20, 21, 22, 23, 29];
    // Twenty-two of these are held: SP, X0 to X11, X19 to X23, the frame pointer, the link register, X26 and X27.
    // By what the blocks that run refer to (as the register maps are chosen: CpuEngineOptions.AdaptRegisters),
    // those hold 89% of a Node.js script's references to registers and 86% of the .NET SDK script's; the next
    // ones (X16, X12, X24, X25) are 1 to 2% each, of one of the two.
    private static readonly int[] s_mappedArm64 = [31, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 19, 20, 21, 22, 29, 30, 26, 27, 23, 16, 12, 24, 25, 13, 14, 28, 15, 17];

    /// <summary>Where the next block's code goes.</summary>
    internal byte* HotP
    {
        get => Arm ? A64.P : A.P;
        set { if (Arm) A64.P = value; else A.P = value; }
    }

    /// <summary>The features of the CPU that runs generated code.</summary>
    internal Arm64Features HostFeatures => Emulated is not null ? Arm64Features.All : Arm64Features.OfProcess();

    private const int Frame = 176; // X19 to X30, and D8 to D15, which the caller has the engine keep

    /// <summary>
    /// The ways out of generated code for one register map. The guest's state is the host's own while generated
    /// code runs: the mapped registers in host registers, the others in the engine's state, V0 to V31, FPCR, FPSR
    /// and NZCV in the host's. Everything goes back to the register file at every exit.
    /// </summary>
    private Arm64Exits EmitExitsArm64(RegisterMap map)
    {
        var a = A64;
        const int S0 = Arm64Asm.S0, S1 = Arm64Asm.S1, S3 = Arm64Asm.S3, State = Arm64Asm.State, Sp = Arm64Asm.Sp;
        int[] host = map.Host;
        var exits = new Arm64Exits();

        // S0 = the reason, S1 = the guest's pc
        exits.ExitWithPc = a.P;
        a.Ldr(3, S3, State, A64Regs);
        a.Str(3, S1, S3, 256);

        // S0 = the reason
        exits.ExitCommon = a.P;
        a.Ldr(3, S1, State, A64Regs);
        for (int g = 0; g < 32; g++) if (host[g] >= 0) a.Str(3, host[g], S1, g * 8);
        // (the host registers that held guest registers are free from here on)
        for (int g = 0; g < 32; g++)
            if (host[g] < 0) { a.Ldr(3, 0, State, A64File + g * 8); a.Str(3, 0, S1, g * 8); }
        a.Ldr(3, 0, State, A64Tpidr);
        a.Str(3, 0, S1, 280);
        a.Str(3, Arm64Asm.Budget, State, SBudget);
        a.Mrs(0, Arm64Asm.Nzcv);
        a.Str(2, 0, State, SFlags);
        a.Mrs(0, Arm64Asm.Fpsr);
        a.Str(2, 0, S1, 272);
        a.Mrs(0, Arm64Asm.Fpcr);
        a.Str(2, 0, S1, 268);
        // The host's FPCR, which the runtime expects as it left it (written only where the guest's is another:
        // a write of FPCR is slow on some CPUs)
        a.Ldr(3, 1, State, A64HostFpcr);
        a.CmpRR(true, 0, 1);
        byte* same = a.Branch(Arm64Asm.WordBCond(Arm64Asm.Eq));
        a.Msr(Arm64Asm.Fpcr, 1);
        Arm64Asm.Patch(same, a.P);
        for (int v = 0; v < 32; v += 2) a.StpQ(v, v + 1, S1, 288 + 16 * v);
        // Whatever guest calls had pushed goes, and the entry under them that no return matches
        a.Ldr(3, 1, State, SSpBase);
        a.AddI12(true, Sp, 1, 16);
        a.MovRR(false, 0, S0);
        for (int i = 0; i < 4; i++) a.LdpD(8 + 2 * i, 9 + 2 * i, Sp, 96 + 16 * i);
        for (int i = 0; i < 5; i++) a.Ldp(19 + 2 * i, 20 + 2 * i, Sp, 16 + 16 * i);
        a.LdpPost(29, 30, Sp, Frame);
        a.Ret();

        exits.ExitLinkCommon = a.P; // S0 = the site
        a.Str(2, S0, State, SInfo);
        a.MovI(S0, ExitLink);
        a.B(exits.ExitCommon);

        exits.ExitPlainCommon = a.P; // S0 = the site
        a.Str(2, S0, State, SInfo);
        a.MovI(S0, ExitPlain);
        a.B(exits.ExitCommon);

        exits.IndirectMiss = a.P; // S0 = the guest pc
        a.MovRR(true, S1, S0);
        a.MovI(S0, ExitIndirect);
        a.B(exits.ExitWithPc);

        // S0 = the guest address, X30 = which access it is: where what the engine needs to know of it lies
        exits.TlbMiss = a.P;
        a.Str(3, S0, State, SInfo2);
        a.Str(3, Arm64Asm.Lr, State, SResume);
        a.MovI(S0, ExitTlbMiss);
        a.B(exits.ExitCommon);
        return exits;
    }

    /// <summary>The way into generated code for one register map, as a function of the host's.</summary>
    private byte* EmitEnterArm64(RegisterMap map)
    {
        var a = A64;
        const int S0 = Arm64Asm.S0, S1 = Arm64Asm.S1, S3 = Arm64Asm.S3, State = Arm64Asm.State, Sp = Arm64Asm.Sp;
        int[] host = map.Host;

        // X0 = the register file, X1 = the engine's state, X2 = the code to run, X3 = the memory's base
        byte* enter = a.P;
        a.StpPre(29, 30, Sp, -Frame);
        for (int i = 0; i < 5; i++) a.Stp(19 + 2 * i, 20 + 2 * i, Sp, 16 + 16 * i);
        for (int i = 0; i < 4; i++) a.StpD(8 + 2 * i, 9 + 2 * i, Sp, 96 + 16 * i);
        a.MovRR(true, State, 1);
        a.Str(3, 0, State, A64Regs);
        // The bottom of the stack of guest calls: an entry that no return address matches. And how far down
        // guest calls may push: so much from here, and no further than the floor of the thread's stack
        a.MovI(S0, ulong.MaxValue);
        a.StpPre(S0, Arm64Asm.Zr, Sp, -16);
        a.MovFromSp(S0);
        a.Str(3, S0, State, SSpBase);
        a.MovI(9, CallStackBytes);
        a.SubRR(true, 9, S0, 9);
        a.MovI(10, SSpFloor);
        a.LdrRR(3, 10, State, 10);
        a.CmpRR(true, 9, 10);
        a.Csel(9, 9, 10, Arm64Asm.Hi);
        a.Str(3, 9, State, SSpLimit);
        a.MovRR(true, S1, 0);
        a.MovRR(true, S3, 2);
        if (Opt.FixedOffset) a.MovRR(true, Arm64Asm.TlbR, 3);
        else
        {
            a.MovI(S0, STlbR);
            a.AddRR(true, Arm64Asm.TlbR, State, S0);
            a.MovI(S0, STlbW);
            a.AddRR(true, Arm64Asm.TlbW, State, S0);
        }
        a.Mrs(9, Arm64Asm.Fpcr);
        a.Str(3, 9, State, A64HostFpcr);
        a.Ldr(2, 10, S1, 268);
        a.AndI(false, 10, 10, FpcrMask);
        a.CmpRR(true, 9, 10);
        byte* same = a.Branch(Arm64Asm.WordBCond(Arm64Asm.Eq));
        a.Msr(Arm64Asm.Fpcr, 10);
        Arm64Asm.Patch(same, a.P);
        a.Ldr(2, 9, S1, 272);
        a.Msr(Arm64Asm.Fpsr, 9);
        for (int v = 0; v < 32; v += 2) a.LdpQ(v, v + 1, S1, 288 + 16 * v);
        a.Ldr(3, 9, S1, 280);
        a.Str(3, 9, State, A64Tpidr);
        for (int g = 0; g < 32; g++)
            if (host[g] < 0) { a.Ldr(3, 9, S1, g * 8); a.Str(3, 9, State, A64File + g * 8); }
        a.Ldr(3, Arm64Asm.Budget, State, SBudget);
        a.Ldr(2, 9, State, SFlags);
        a.Msr(Arm64Asm.Nzcv, 9);
        for (int g = 0; g < 32; g++) if (host[g] >= 0) a.Ldr(3, host[g], S1, g * 8);
        a.Br(S3);
        while (((nint)a.P & 63) != 0) a.Brk(0);
        return enter;
    }

    private int EnterArm64(byte* regs, nint host)
    {
        if (OperatingSystem.IsWindows()) *(nuint*)(_state + SSpFloor) = StackFloor();
        if (Emulated is null) return Map.Enter(regs, _state, (byte*)host, (byte*)Opt.FixedOffsetBase);
        *(nuint*)(_state + SSpFloor) = Emulated.StackFloor;
        if (regs != _emulatedRegs)
        {
            Emulated.Map(regs, 800);
            _emulatedRegs = regs;
        }
        return Emulated.Call((byte*)Map.Enter, regs, _state, (byte*)host, (byte*)Opt.FixedOffsetBase);
    }

    /// <summary>
    /// A jump that left for a block that was not there goes to it from now on. The site's own instruction becomes
    /// a B (it was one, or the first instruction of the way out); a conditional branch that led to it goes to the
    /// block itself where it reaches that far. False where the block is out of reach and no veneer is to be had:
    /// the jump then goes on leaving for the engine.
    /// </summary>
    private bool LinkArm64(Site site, byte* target)
    {
        if (!BranchArm64((byte*)site.PatchAt, target)) return false;
        byte* cond = (byte*)site.CondAt;
        if (cond != null && Arm64Asm.Reaches(cond, target))
        {
            Arm64Asm.Patch(cond, target);
            CodeWritten(cond, cond + 4);
        }
        return true;
    }

    /// <summary>
    /// A block that is gone: its first instructions become a way out that names its pc. They are written over the
    /// block's own (six at most, and no block is as short): nothing enters a block that is gone but at its entry,
    /// since what came back into its middle, a miss or a guest return, came back before anything was checked.
    /// </summary>
    private void GoneArm64(Block b)
    {
        var a = A64;
        byte* hot = a.P, entry = (byte*)b.Entry;
        long written = a.Written;
        Arm64Exits exits = ExitsNear(b.Page.Map, entry);
        a.P = entry;
        a.MovI(Arm64Asm.S1, b.Pc);
        a.MovI(Arm64Asm.S0, ExitGone);
        a.B(exits.ExitWithPc);
        CodeWritten(entry, a.P);
        a.P = hot;
        a.Written = written;
    }

    /// <summary>
    /// Instructions were written or changed in [from, to): the CPU that runs them must not go on with what it
    /// read there before. On x64 the CPU sees to that itself.
    /// </summary>
    internal void CodeWritten(byte* from, byte* to)
    {
        if (!Arm || to <= from) return;
        // (counted and timed: on Windows it is a call of the system's for every block and every link)
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Emulated is not null) Emulated.CodeWritten(from, to);
        else if (OperatingSystem.IsWindows()) FlushInstructionCache(GetCurrentProcess(), from, (nuint)(to - from));
        else __clear_cache(from, to);
        _codeFlushTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        _codeFlushes++;
    }

    private long _codeFlushes, _codeFlushTicks;

    // (the compiler's runtime library, which the .NET runtime itself is linked against)
    [LibraryImport("libgcc_s.so.1")]
    private static partial void __clear_cache(void* start, void* end);

    [LibraryImport("kernel32")]
    private static partial int FlushInstructionCache(nint process, void* address, nuint size);

    [LibraryImport("kernel32")]
    internal static partial int IsProcessorFeaturePresent(uint feature);

    [LibraryImport("libc")]
    internal static partial ulong getauxval(ulong type);
}
