// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using static Nunkernel.GuestCpu.Asm;

namespace Nunkernel.GuestCpu;

/// <summary>
/// AArch64 to x64 in one pass over a block: no intermediate representation and no register allocation. Nine or ten
/// guest registers live in host registers for good, the others are operands in the register file; NZCV stays in the
/// host's flags from the instruction that sets it to the ones that read it, and is stored only where a later reader
/// could not find it there. A block is the instructions from an entry to the first unconditional transfer, within one
/// page; conditional branches leave it by side exits, which are jumps straight to their targets' blocks.
/// The integer instructions of A64 are translated, the atomics and the exclusives (for one CPU), and of FP and
/// AdvSIMD the loads, the stores and what the guests at hand run most; a block ends before anything else, and that
/// instruction is the interpreter's.
/// </summary>
/// <remarks>
/// Exits are exact: wherever generated code is left, the register file holds what the instructions before the pc it
/// names have done, and NZCV is stored unless nothing can read it before it is set again.
/// </remarks>
internal unsafe sealed partial class Translator : ITranslator
{
    [Flags]
    internal enum Fc
    {
        None = 0,
        Reads = 1,        // reads NZCV
        Sets = 2,         // writes all of NZCV
        Clob = 4,         // its translation changes the host's flags
        CondBr = 8,       // a conditional branch: a side exit
        Jump = 16,        // B or BL: ends the block, target known
        End = 32,         // BR, BLR, RET, SVC: ends the block, target unknown here
        Unknown = 64,     // not translated
    }

    private readonly CpuEngine _e;
    private readonly Asm a;
    private int[] _map = null!;             // of the page that is being translated: by guest register, its host register or -1
    private CpuEngine.RegisterMap _m = null!; // and its ways out of generated code
    private readonly CpuEngineOptions _opt;
    private readonly bool _soft;
    private readonly bool _shared; // other CPUs run on this memory
    private readonly Dictionary<ulong, bool> _live = [];
    private readonly List<uint> _deps = [];

    // The block being translated.
    private readonly uint[] _insn = new uint[128];
    private readonly Fc[] _fc = new Fc[128];
    private int _count;
    private ulong _pc0;
    private byte* _source;                           // the page of guest memory the block is made from
    private CpuEngine.PageCode _page = null!;
    private bool _hostFlags, _memFlags;
    private readonly int[] _segment = new int[128]; // instructions charged where instruction i starts (0: none)
    private int _segmentEnd;                         // the last instruction of the stretch being emitted
    private byte* _insnStart;                        // where the code of the instruction being emitted starts
    private readonly int _rb;                        // the host register that counts the budget down

    /// <param name="everything">
    /// As on a host that has every extension the translations use. For the arm64 back end, which asks this
    /// translator only what it knows of an instruction (<see cref="Supported"/>) and makes no x64 code.
    /// </param>
    public Translator(CpuEngine e, bool everything = false)
    {
        _e = e; a = e.A; _opt = e.Opt; _soft = !e.Opt.FixedOffset; _shared = e.Opt.Peers is not null; _rb = e.BudgetReg;
        _fma = everything || System.Runtime.Intrinsics.X86.Fma.IsSupported;
        _avx2 = everything || System.Runtime.Intrinsics.X86.Avx2.IsSupported;
        _bmi2 = everything || (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported && Environment.GetEnvironmentVariable("NUNKERNEL_CPU_BMI2") != "0");
        _aes = everything || System.Runtime.Intrinsics.X86.Aes.IsSupported;
        _clmul = everything || System.Runtime.Intrinsics.X86.Pclmulqdq.IsSupported;
        _sha = everything || (System.Runtime.Intrinsics.X86.X86Base.IsSupported && (System.Runtime.Intrinsics.X86.X86Base.CpuId(7, 0).Ebx & 1 << 29) != 0);
    }

    /// <summary>An instruction of the block's page; elsewhere 0, which no reader takes for more than "unknown".</summary>
    private uint Word(ulong pc)
    {
        if (pc >> 12 != _pc0 >> 12) return 0;
        uint w = *(uint*)(_source + (pc & 0xFFF));
        // What the look-ahead reads outside the block is part of what the block's code rests on.
        if (pc < _pc0 || pc >= _pc0 + (ulong)_count * 4) { _deps.Add((uint)(pc & 0xFFF)); _deps.Add(w); }
        return w;
    }

    // ---- classification (flags and control flow), shared by the scan and by the look-ahead ----

    private static long Sext(uint v, int bits) => (long)((ulong)v << (64 - bits)) >> (64 - bits);

    private Fc Classify(uint w)
    {
        // (a part of the instruction set that the CPU is told to leave out: no instruction, for every back end)
        if (_e.LeftOut(w)) return Fc.Unknown;
        uint op0 = (w >> 25) & 0xF;
        switch (op0)
        {
            case 8 or 9: // data processing, immediate
                switch ((w >> 23) & 7)
                {
                    case 0 or 1: return Fc.None;
                    case 2: return ((w >> 29) & 1) != 0 ? Fc.Sets : Fc.None;
                    case 4:
                        {
                            uint opc = (w >> 29) & 3;
                            if (!DecodeBitMask((int)(w >> 22) & 1, (int)(w >> 10) & 63, (int)(w >> 16) & 63, (w >> 31) != 0, out _)) return Fc.Unknown;
                            if (opc == 3) return Fc.Sets;
                            return opc == 1 && ((w >> 5) & 31) == 31 ? Fc.None : Fc.Clob;
                        }
                    case 5:
                        {
                            uint opc = (w >> 29) & 3;
                            if ((w >> 31) == 0 && ((w >> 22) & 1) != 0) return Fc.Unknown;
                            return opc == 1 ? Fc.Unknown : opc == 3 ? Fc.Clob : Fc.None;
                        }
                    case 6:
                        if (((w >> 22) & 1) != w >> 31 || ((w >> 31) == 0 && ((w >> 10) & 0x20 | (w >> 16) & 0x20) != 0)) return Fc.Unknown;
                        return ((w >> 29) & 3) == 3 ? Fc.Unknown : Fc.Clob;
                    case 7:
                        if (((w >> 22) & 1) != w >> 31 || ((w >> 31) == 0 && ((w >> 10) & 0x20) != 0)) return Fc.Unknown;
                        return (w & 0x60200000) == 0 ? Fc.Clob : Fc.Unknown;
                    default: return Fc.Unknown;
                }
            case 10 or 11: // branches, system
                if ((w & 0x7C000000) == 0x14000000) return Fc.Jump;
                if ((w & 0xFF000010) == 0x54000000) return Fc.Reads | Fc.CondBr;
                if ((w & 0x7E000000) == 0x34000000 || (w & 0x7E000000) == 0x36000000) return Fc.CondBr | Fc.Clob;
                if ((w & 0xFF9FFC1F) == 0xD61F0000 && ((w >> 21) & 3) != 3) return Fc.End;
                if ((w & 0xFFE0001F) == 0xD4000001) return _opt.SvcExits ? Fc.End : Fc.Unknown;
                if ((w & 0xFFFFFFE0) == 0xD50B7520) return Fc.End;                                      // IC IVAU: the engine's to see
                if ((w & 0xFFFFF01F) == 0xD503201F) return Fc.None;                                     // hints
                if ((w & 0xFFFFF01F) == 0xD503301F) return ((w >> 5) & 7) is 4 or 5 or 6 ? Fc.None : Fc.Unknown; // DSB, DMB, ISB
                if ((w & 0xFFDFFFE0) == 0xD51BD040) return Fc.None;                                     // MSR and MRS of TPIDR_EL0
                if ((w & 0xFFFFFFE0) is 0xD53B4400 or 0xD53B00E0 or 0xD53B0020) return Fc.None;           // MRS of FPCR, DCZID_EL0, CTR_EL0
                if ((w & 0xFFFFFFE0) == 0xD53B4200) return Fc.Reads | Fc.Clob;                          // MRS of NZCV
                if ((w & 0xFFFFFFE0) == 0xD51B4200) return Fc.Sets;                                     // MSR of NZCV
                if ((w & 0xFFFFFFE0) is 0xD53B4420 or 0xD51B4420 or 0xD51B4400) return Fc.Clob;           // MRS and MSR of FPSR, MSR of FPCR
                if ((w & 0xFFFFFFE0) == 0xD50B7420) return Fc.Clob;                                     // DC ZVA
                if ((w & 0xFFFFFFE0) is 0xD50B7A20 or 0xD50B7B20 or 0xD50B7E20) return _soft ? Fc.Clob : Fc.None; // DC CVAC, CVAU, CIVAC
                return Fc.Unknown;
            case 4 or 6 or 12 or 14: // loads and stores
                return ClassifyMemory(w);
            case 5 or 13: // data processing, register
                if (((w >> 28) & 1) == 0)
                {
                    bool extended = ((w >> 24) & 1) != 0 && ((w >> 21) & 1) != 0;
                    if (extended ? ((w >> 22) & 3) != 0 || ((w >> 10) & 7) > 4 : ((w >> 31) == 0 && ((w >> 15) & 1) != 0) || (((w >> 24) & 1) != 0 && ((w >> 22) & 3) == 3))
                        return Fc.Unknown; // an extended form with a size, a shift past a W register, a rotate in arithmetic
                    if (((w >> 24) & 1) == 0)
                    {
                        uint opc = (w >> 29) & 3;
                        if (opc == 3) return Fc.Sets;
                        bool mov = opc == 1 && ((w >> 21) & 1) == 0 && ((w >> 22) & 3) == 0 && ((w >> 10) & 63) == 0 && ((w >> 5) & 31) == 31;
                        return mov ? Fc.None : Fc.Clob;
                    }
                    if (((w >> 29) & 1) != 0) return Fc.Sets;
                    bool sub = ((w >> 30) & 1) != 0;
                    if (((w >> 21) & 1) == 0)
                    {
                        bool lea = !sub && ((w >> 22) & 3) == 0 && ((w >> 10) & 63) <= 3 && ((w >> 5) & 31) != 31 && ((w >> 16) & 31) != 31;
                        return lea ? Fc.None : Fc.Clob;
                    }
                    return !sub && ((w >> 10) & 7) <= 3 ? Fc.None : Fc.Clob;
                }
                switch ((w >> 21) & 0xF)
                {
                    case 0: return ((w >> 10) & 63) != 0 ? Fc.Unknown : Fc.Reads | (((w >> 29) & 1) != 0 ? Fc.Sets : Fc.Clob);
                    case 2: return ((w >> 29) & 1) != 0 && ((w >> 10) & 1) == 0 && ((w >> 4) & 1) == 0 ? Fc.Reads | Fc.Sets : Fc.Unknown;
                    case 4: return ((w >> 29) & 1) == 0 && ((w >> 11) & 1) == 0 ? Fc.Reads : Fc.Unknown;
                    case 6:
                        {
                            if (((w >> 29) & 1) != 0) return Fc.Unknown;
                            uint opcode = (w >> 10) & 63;
                            if (((w >> 30) & 1) != 0) return ((w >> 16) & 31) == 0 && opcode <= 5 && (opcode != 3 || (w >> 31) != 0) ? Fc.Clob : Fc.Unknown;
                            return opcode is 2 or 3 or 8 or 9 or 10 or 11 ? Fc.Clob : Fc.Unknown;
                        }
                    case >= 8:
                        {
                            if (((w >> 29) & 3) != 0) return Fc.Unknown;
                            uint op31 = (w >> 21) & 7;
                            bool sf = (w >> 31) != 0;
                            if (op31 == 0) return Fc.Clob;
                            if (!sf) return Fc.Unknown;
                            if (op31 is 1 or 5) return Fc.Clob;
                            return op31 is 2 or 6 && ((w >> 15) & 1) == 0 ? Fc.Clob : Fc.Unknown;
                        }
                    default: return Fc.Unknown;
                }
            case 7 or 15: // FP and SIMD
                return Vector(w, 0, 0, emit: false);
            default: return Fc.Unknown;
        }
    }

    public bool Supported(uint w) => (Classify(w) & Fc.Unknown) == 0;

    /// <summary>What an instruction does to NZCV and to control (for the IL translator's look-ahead): what its classification says.</summary>
    internal Fc ClassOf(uint w) => Classify(w);

    /// <summary>The target of a direct branch (B, BL, B.cond, CBZ, CBNZ, TBZ, TBNZ).</summary>
    internal static ulong TargetOf(ulong pc, uint w) => BranchTarget(pc, w);

    /// <summary>The bit mask of a logical immediate; false: not an encoding there is.</summary>
    internal static bool BitMask(int n, int imms, int immr, bool sf, out ulong mask) => DecodeBitMask(n, imms, immr, sf, out mask);

    private static ulong BranchTarget(ulong pc, uint w)
    {
        if ((w & 0x7C000000) == 0x14000000) return pc + (ulong)(Sext(w & 0x3FFFFFF, 26) << 2);
        if ((w & 0x7E000000) == 0x36000000) return pc + (ulong)(Sext((w >> 5) & 0x3FFF, 14) << 2);
        return pc + (ulong)(Sext((w >> 5) & 0x7FFFF, 19) << 2); // B.cond, CBZ, CBNZ
    }

    /// <summary>Whether NZCV as it is on arrival at pc can be read before something sets it.</summary>
    private bool FlagsLiveAt(ulong pc, int depth = 0)
    {
        if (_opt.AlwaysSaveFlags) return true;
        if (depth == 0 && _live.TryGetValue(pc, out bool known)) return known;
        bool live = Scan(pc, depth);
        if (depth == 0) _live[pc] = live;
        return live;

        bool Scan(ulong p, int d)
        {
            for (int k = 0; k < 24; k++, p += 4)
            {
                uint w = Word(p);
                Fc c = Classify(w);
                if ((c & Fc.Reads) != 0) return true;
                if ((c & Fc.Sets) != 0) return false;
                if ((c & Fc.Unknown) != 0) return true;
                if ((c & Fc.End) != 0) return !_opt.AbiFlags || (w & 0xFFE0001F) == 0xD4000001;
                if ((c & Fc.Jump) != 0)
                {
                    if (_opt.AbiFlags && (w >> 31) != 0) return false; // BL
                    p = BranchTarget(p, w) - 4;
                    continue;
                }
                if ((c & Fc.CondBr) != 0)
                {
                    if (d >= 3) return true;
                    if (FlagsLiveAt(BranchTarget(p, w), d + 1)) return true;
                }
            }
            return true;
        }
    }

    /// <summary>Whether the flags that instruction i sets must be stored: some reader will not find them in the host's.</summary>
    private bool NeedSave(int i)
    {
        if (_opt.AlwaysSaveFlags) return true;
        bool valid = true;
        ulong pc = _pc0 + (ulong)(i + 1) * 4;
        for (int j = i + 1; j < _count; j++, pc += 4)
        {
            Fc c = _fc[j];
            if ((c & Fc.Reads) != 0 && !valid) return true;
            if ((c & Fc.CondBr) != 0 && FlagsLiveAt(BranchTarget(pc, _insn[j]))) return true;
            if ((c & Fc.Sets) != 0) return false;
            if ((c & Fc.Clob) != 0) valid = false;
            if ((c & Fc.Jump) != 0)
            {
                if (_opt.AbiFlags && (_insn[j] >> 31) != 0) return false;
                return FlagsLiveAt(BranchTarget(pc, _insn[j]));
            }
            if ((c & Fc.End) != 0) return !_opt.AbiFlags || (_insn[j] & 0xFFE0001F) == 0xD4000001;
        }
        return FlagsLiveAt(pc); // the block ends by falling through
    }

    // ---- registers and flags ----

    /// <summary>How often the block made last refers to each guest register (what a register map is chosen by).</summary>
    internal readonly int[] Refers = new int[32];

    private int Src(int g, int scratch)
    {
        Refers[g]++;
        int h = _map[g];
        if (h >= 0) return h;
        a.MovRM(true, scratch, R14, CpuEngine.Reg(g));
        return scratch;
    }

    private int SrcZ(int g, int scratch)
    {
        if (g != 31) return Src(g, scratch);
        a.MovRI(scratch, 0);
        return scratch;
    }

    private int Dst(int g, int scratch) => _map[g] >= 0 ? _map[g] : scratch;

    /// <summary>
    /// Whether a guest register (31: none here) lives in the register file only. Such a register can be the memory
    /// operand of a host instruction instead of being loaded first; <see cref="File"/> is where it is, from R14.
    /// </summary>
    private bool InFile(int g) => g != 31 && _map[g] < 0;
    private static int File(int g) => CpuEngine.Reg(g);
    private void Commit(int g, int h) { Refers[g]++; if (_map[g] < 0) a.MovMR(true, R14, CpuEngine.Reg(g), h); }
    private int DstZ(int g, int scratch) => g == 31 ? scratch : Dst(g, scratch);
    private void CommitZ(int g, int h) { if (g != 31) Commit(g, h); }

    private void EnsureFlags(ulong pc)
    {
        if (_hostFlags && !a.FlagsDirty) return;
        if (!_memFlags) throw new InvalidOperationException($"NZCV is neither in the host's flags nor stored at {pc:x}");
        a.Movzx16M(RAX, R13, CpuEngine.SFlags);
        a.AddAl(0x7F);
        a.Sahf();
        _hostFlags = true;
        a.FlagsDirty = false;
    }

    private void SetFlags(int i)
    {
        _hostFlags = true;
        a.FlagsDirty = false;
        _memFlags = false;
        if (NeedSave(i))
        {
            a.Lahf(); a.SetoAl(); a.MovM16R(R13, CpuEngine.SFlags, RAX);
            _memFlags = true;
        }
    }

    /// <summary>The x64 condition for an A64 condition when CF is the inverse of C (as after a compare).</summary>
    private static int Cc(int cond) => cond switch
    {
        0 => CcE, 1 => CcNE, 2 => CcAE, 3 => CcB, 4 => CcS, 5 => CcNS, 6 => CcO, 7 => CcNO,
        8 => CcA, 9 => CcBE, 10 => CcGE, 11 => CcL, 12 => CcG, 13 => CcLE,
        _ => throw new InvalidOperationException(),
    };

    private static bool DecodeBitMask(int n, int imms, int immr, bool sf, out ulong mask)
    {
        mask = 0;
        if (!sf && n != 0) return false;
        int len = 31 - BitOperations.LeadingZeroCount((uint)(n << 6 | (~imms & 0x3F)));
        if (len < 1) return false;
        int esize = 1 << len, levels = esize - 1, s = imms & levels, r = immr & levels;
        if (s == levels) return false;
        ulong elemMask = esize == 64 ? ulong.MaxValue : (1UL << esize) - 1;
        ulong welem = (1UL << (s + 1)) - 1;
        ulong elem = r == 0 ? welem : ((welem >> r) | (welem << (esize - r))) & elemMask;
        mask = elem;
        for (int size = esize; size < 64; size *= 2) mask |= mask << size;
        if (!sf) mask &= 0xFFFFFFFF;
        return true;
    }

    // ---- the block ----

    private byte* _entry;
    private int _index;
    private bool _cold;
    private bool _coldDirty;
    private readonly List<(nint At, nint Fail, nint Guard, ulong Target, bool Linked)> _links = [];
    private readonly List<(nint Jcc, ulong Target)> _guards = [];
    private readonly List<(nint Jcc, int Info, ulong Pc, nint Resume)> _misses = [];
    private readonly List<(nint Jcc, int Info, ulong Pc)> _handBacks = [];

    /// <summary>
    /// Makes the block that starts at pc from the page's words: its code, or, when its first instruction has no
    /// translation, how many instructions in a row are the interpreter's.
    /// </summary>
    public CpuEngine.Block Translate(ulong pc, CpuEngine.PageCode page, CpuEngine.Form form = CpuEngine.Form.Grouped)
    {
        bool plain = form != CpuEngine.Form.Grouped;
        _pc0 = pc; _page = page; _source = page.Source; _plain = plain; _bounce = form == CpuEngine.Form.Bounced;
        _m = page.Map; _map = _m.Host;
        Array.Clear(Refers);
        int most = _bounce ? 1 : _opt.MaxBlock;
        _count = 0;
        _deps.Clear(); _live.Clear(); _links.Clear(); _guards.Clear(); _misses.Clear(); _handBacks.Clear(); _groupMisses.Clear();
        bool ended = false, unsupported = false;
        ulong pageEnd = (pc | 0xFFF) + 1;
        for (ulong p = pc; p < pageEnd && _count < most; p += 4)
        {
            uint w = *(uint*)(_source + (p & 0xFFF));
            Fc c = Classify(w);
            if ((c & Fc.Unknown) != 0) { unsupported = true; break; }
            _insn[_count] = w; _fc[_count] = c; _count++;
            if ((c & (Fc.Jump | Fc.End)) != 0) { ended = true; break; }
        }
        if (_count == 0)
        {
            // Untranslated instructions fall through or raise an event, so a run of them is the interpreter's in one
            // go. It stops before an IC IVAU that is not its first: the host must see each of those.
            int run = 1;
            for (ulong p = pc + 4; p < pageEnd && run < most; p += 4, run++)
            {
                uint w = *(uint*)(_source + (p & 0xFFF));
                if ((Classify(w) & Fc.Unknown) == 0 || HostSees(w)) break;
            }
            return new CpuEngine.Block
            {
                InterpCount = run, FirstWord = *(uint*)(_source + (pc & 0xFFF)),
                SourceAt = _e.ArenaAdd(new ReadOnlySpan<uint>(_source + (pc & 0xFFF), run)),
            };
        }
        if (_soft && !plain && _opt.AccessGroups) FindGroups(); else Array.Fill(_groupOf, -1, 0, _count);
        // The budget is charged by the stretch between two conditional branches, so that a side exit owes nothing.
        for (int i = 0, from = 0; i < _count; i++)
        {
            _segment[i] = 0;
            if ((_fc[i] & Fc.CondBr) != 0 || i == _count - 1) { _segment[from] = i + 1 - from; from = i + 1; }
        }

        while (((nint)a.P & 15) != 0) a.Int3();
        _entry = a.P;
        _counted = null;
        CountStretch();
        _hostFlags = false; _memFlags = true; a.FlagsDirty = true;
        _fpcrChecked = false;
        _rcxGroup = -1;
        _known = 0;

        // Entry: the budget covers the whole block (and no interrupt is pending).
        a.AluI(CMP, true, _rb, _count);
        byte* stopA = a.Jcc(CcL), stopB = null;
        if (_opt.PollInterrupts)
        {
            // (and, with several CPUs, nothing from another CPU's engine waits: one test for both)
            a.MovRM(true, RAX, R13, CpuEngine.SIrq);
            if (_shared)
            {
                a.MovRM(false, RAX, RAX, 0);
                a.AluRM(OR, false, RAX, R13, CpuEngine.SPoll);
            }
            else a.AluMI(CMP, false, RAX, 0, 0);
            stopB = a.Jcc(CcNE);
        }
        else if (_shared)
        {
            a.AluMI(CMP, false, R13, CpuEngine.SPoll, 0);
            stopB = a.Jcc(CcNE);
        }

        for (int i = 0; i < _count;)
        {
            if (_segment[i] != 0)
            {
                if (i != 0) CountStretch();
                a.Lea(true, _rb, _rb, -_segment[i]);
                _segmentEnd = i + _segment[i] - 1;
            }
            _index = i;
            _insnStart = a.P;
            // (what the instruction before left in RCX, if it was an access of a group: the next one may want the same)
            _rcxWas = _rcxGroup; _rcxGroup = -1;
            int made = Emit(_insn[i], pc + (ulong)i * 4, i);
            for (int k = 0; k < made; k++) Follow(_insn[i + k], pc + (ulong)(i + k) * 4);
            i += made;
        }

        if (!ended)
        {
            ulong next = pc + (ulong)_count * 4;
            if (unsupported)
            {
                MovPc(next);
                a.MovRI(RAX, CpuEngine.ExitUnsupported);
                a.JmpTo(_m.ExitCommon);
            }
            else if (_bounce)
            {
                // The engine has the window's bytes to put back before anything else runs
                MovPc(next);
                a.MovRI(RAX, CpuEngine.ExitBounce);
                a.JmpTo(_m.ExitCommon);
            }
            else DirectJump(next);
        }

        // What rarely runs goes to its own part of the cache, away from the blocks.
        CountStretch(last: true);
        byte* hot = ToCold();
        Patch32(stopA, a.P);
        if (stopB != null) Patch32(stopB, a.P);
        MovPc(pc);
        a.MovRI(RAX, CpuEngine.ExitBudget);
        a.JmpTo(_m.ExitCommon);
        foreach (var (jcc, target) in _guards)
        {
            Patch32((byte*)jcc, a.P);
            Guarded(target, call: false);
        }
        foreach (var (at, fail, guard, target, linked) in _links)
        {
            if (fail != 0) Patch32((byte*)fail, a.P);
            if (!linked) Patch32((byte*)at, a.P);
            a.MovRI(RAX, (ulong)_e.Sites.Count);
            _e.Sites.Add(new CpuEngine.Site { PatchAt = at, GuardAt = guard, Target = target });
            a.JmpTo(_m.ExitLinkCommon);
        }
        foreach (var (jcc, info, at, resume) in _misses)
        {
            Patch32((byte*)jcc, a.P);
            CpuEngine.MissSite* site = ToTlbMiss();
            site->Info = info;
            site->Resume = checked((int)((byte*)resume - ((byte*)site + 8)));
            site->Pc = at;
        }
        EmitGroupMisses();
        foreach (var (jcc, info, at) in _handBacks)
        {
            Patch32((byte*)jcc, a.P);
            if ((info & 1) != 0) { a.Lahf(); a.SetoAl(); a.MovM16R(R13, CpuEngine.SFlags, RAX); } // NZCV was in the host's flags alone
            a.MovMI32(false, R13, CpuEngine.SInfo, info);
            MovPc(at);
            a.MovRI(RAX, CpuEngine.ExitHandBack);
            a.JmpTo(_m.ExitCommon);
        }
        ToHot(hot);

        var block = new CpuEngine.Block { Entry = (nint)_entry, Count = _count, FirstWord = _insn[0] };
        for (int g = 0; g < 32; g++) block.Refers |= (ulong)Math.Min(Refers[g], 3) << 2 * g;
        block.SourceAt = _e.ArenaAdd(_insn.AsSpan(0, _count));
        block.DepsCount = _deps.Count / 2;
        block.DepsAt = _e.ArenaAdd(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_deps));
        return block;
    }

    /// <summary>CLREX: the interpreter's, and the host must see each one (the engine's monitor depends on it).</summary>
    internal static bool HostSees(uint w) => (w & 0xFFFFF0FF) == 0xD503305F;

    // Where the stretch being made adds its host instructions to the engine's count, and what the assembler had
    // written when it began (CpuEngineOptions.CountHostInstructions)
    private byte* _counted;
    private long _countedFrom, _writtenHot;

    /// <summary>
    /// A stretch of the block's own code begins (or, last, the block's code ends): the one before is told how many
    /// instructions it came to, and this one gets the three that add its number to the count. They leave the
    /// host's flags alone, which may hold the guest's across a stretch's start.
    /// </summary>
    private void CountStretch(bool last = false)
    {
        if (!_opt.CountHostInstructions) return;
        if (_counted != null) *(int*)_counted = checked((int)(a.Written - _countedFrom));
        _counted = null;
        if (last) return;
        a.MovRM(true, RAX, R13, CpuEngine.SHost);
        a.Lea(true, RAX, RAX, 0x1000); // (a number that takes four bytes, which the stretch's own is written over)
        _counted = a.P - 4;
        a.MovMR(true, R13, CpuEngine.SHost, RAX);
        _countedFrom = a.Written;
    }

    private byte* ToCold()
    {
        if (_cold) throw new InvalidOperationException("already emitting cold code");
        _cold = true;
        _writtenHot = a.Written;
        byte* hot = a.P;
        a.P = _e.ColdP;
        _coldDirty = a.FlagsDirty;
        return hot;
    }

    private void ToHot(byte* hot)
    {
        _cold = false;
        a.Written = _writtenHot; // (what is written for what rarely happens is not counted)
        _e.ColdP = a.P;
        a.P = hot;
        a.FlagsDirty = _coldDirty;
    }

    private void MovPc(ulong pc)
    {
        if (pc <= int.MaxValue) a.MovMI32(true, R14, CpuEngine.OffPc, (int)pc);
        else { a.MovRI(RAX, pc); a.MovMR(true, R14, CpuEngine.OffPc, RAX); }
    }

    /// <summary>
    /// A transfer to the block at a guest pc. Within the page it is a jump (a call, for a guest call) to that block's
    /// code, through a stub that has the block made and patches the jump while there is none. To another page it
    /// first compares that page's slot with the page the jump was linked to.
    /// </summary>
    private void DirectJump(ulong target, int cc = -1, bool call = false)
    {
        if (target >> 12 != _pc0 >> 12)
        {
            if (cc >= 0) _guards.Add(((nint)a.Jcc(cc), target));
            else Guarded(target, call);
            return;
        }
        nint host = _opt.NoChain ? 0 : target == _pc0 ? (nint)_entry : _e.EntryInPage(_page, target);
        if (host != 0)
        {
            if (call) a.CallTo((byte*)host); else if (cc < 0) a.JmpTo((byte*)host); else a.JccTo(cc, (byte*)host);
            return;
        }
        _links.Add(((nint)(call ? a.Call() : cc < 0 ? a.Jmp() : a.Jcc(cc)), 0, 0, target, false));
    }

    private void Guarded(ulong target, bool call)
    {
        uint pageId = 0;
        nint host = _opt.NoChain ? 0 : _e.EntryAcross(target, out pageId);
        byte* guard = a.CmpMI32(R13, CpuEngine.SSlots + (int)((target >> 12) & (CpuEngine.SlotCount - 1)) * 4, (int)pageId);
        byte* fail = a.Jcc(CcNE);
        byte* at = call ? a.Call() : a.Jmp();
        if (host != 0) Patch32(at, (byte*)host);
        _links.Add(((nint)at, (nint)fail, (nint)guard, target, host != 0));
    }

    /// <summary>RAX = the guest pc to go to: through the jump cache, if it has the pc and the pc's page is still the one it had.</summary>
    private void IndirectJump()
    {
        if (_opt.NoChain) { a.JmpTo(_m.IndirectMiss); return; }
        a.LeaScaled(true, RCX, RAX, 3, 0);
        a.AluI(AND, false, RCX, (CpuEngine.JcSize - 1) * CpuEngine.JcEntry);
        a.AluRMIdx(CMP, true, RAX, R13, RCX, 0, CpuEngine.SJc);
        a.JccTo(CcNE, _m.IndirectMiss);
        a.MovRR(true, RDX, RAX);
        a.Shift(SHR, true, RDX, 12);
        a.AluI(AND, false, RDX, CpuEngine.SlotCount - 1);
        a.MovRMIdx32(RDX, R13, RDX, 2, CpuEngine.SSlots);
        a.AluRMIdx(CMP, false, RDX, R13, RCX, 0, CpuEngine.SJc + 16);
        a.JccTo(CcNE, _m.IndirectMiss);
        a.JmpMemIdx(R13, RCX, 0, CpuEngine.SJc + 8);
    }

    /// <summary>Translates the instruction at index i; returns how many instructions it covered.</summary>
    private int Emit(uint w, ulong pc, int i)
    {
        uint op0 = (w >> 25) & 0xF;
        switch (op0)
        {
            case 8 or 9:
                switch ((w >> 23) & 7)
                {
                    case 0 or 1: Adr(w, pc); return 1;
                    case 2: AddSubImm(w, i); return 1;
                    case 4: LogicalImm(w, i); return 1;
                    case 5: return MoveWide(w, i);
                    case 6: Bitfield(w); return 1;
                    default: Extr(w); return 1;
                }
            case 10 or 11: Branch(w, pc); return 1;
            case 4 or 6 or 12 or 14: LoadStore(w, pc); return 1;
            case 7 or 15: Vector(w, pc, i, emit: true); return 1;
            default:
                if (((w >> 28) & 1) == 0)
                {
                    if (((w >> 24) & 1) == 0) LogicalShifted(w, i);
                    else if (((w >> 21) & 1) == 0) AddSubShifted(w, i);
                    else AddSubExtended(w, i);
                    return 1;
                }
                switch ((w >> 21) & 0xF)
                {
                    case 0: AdcSbc(w, pc, i); break;
                    case 2: Ccmp(w, pc, i); break;
                    case 4: Csel(w, pc); break;
                    case 6: if (((w >> 30) & 1) != 0) return Dp1(w, i); Dp2(w); break;
                    default: Dp3(w); break;
                }
                return 1;
        }
    }

    // ---- data processing, immediate ----

    private void Adr(uint w, ulong pc)
    {
        int rd = (int)w & 31;
        long imm = Sext(((w >> 5) & 0x7FFFF) << 2 | ((w >> 29) & 3), 21);
        ulong value = (w >> 31) == 0 ? pc + (ulong)imm : (pc & ~0xFFFUL) + (ulong)(imm << 12);
        if (rd == 31) return;
        int d = Dst(rd, RAX);
        a.MovRI(d, value);
        Commit(rd, d);
    }

    private void AddSubImm(uint w, int i)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int imm = (int)((w >> 10) & 0xFFF) << (((w >> 22) & 1) != 0 ? 12 : 0);
        int rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (s && _map[rn] < 0 && (rd == 31 ? sub : sf && rd == rn))
        {
            // CMP of a register in the file, or 64-bit ADDS and SUBS of one to itself: on the file
            a.AluMI(rd == 31 ? CMP : sub ? SUB : ADD, sf, R14, File(rn), imm);
            if (!sub) a.Cmc();
            SetFlags(i);
            return;
        }
        int n = Src(rn, RAX);
        if (!s)
        {
            int d = Dst(rd, RAX);
            a.Lea(sf, d, n, sub ? -imm : imm);
            Commit(rd, d);
            return;
        }
        if (rd == 31)
        {
            if (sub) a.AluI(CMP, sf, n, imm);
            else { a.MovRR(sf, RAX, n); a.AluI(ADD, sf, RAX, imm); a.Cmc(); }
        }
        else
        {
            int d = Dst(rd, RAX);
            if (d != n) a.MovRR(sf, d, n);
            a.AluI(sub ? SUB : ADD, sf, d, imm);
            if (!sub) a.Cmc();
            Commit(rd, d);
        }
        SetFlags(i);
    }

    private void LogicalImm(uint w, int i)
    {
        bool sf = (w >> 31) != 0;
        int opc = (int)(w >> 29) & 3, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        DecodeBitMask((int)(w >> 22) & 1, (int)(w >> 10) & 63, (int)(w >> 16) & 63, sf, out ulong imm);
        if (opc == 1 && rn == 31)
        {
            int dm = Dst(rd, RAX);
            a.MovRI(dm, imm);
            Commit(rd, dm);
            return;
        }
        int op = opc switch { 1 => OR, 2 => XOR, _ => AND };
        bool fits = !sf || (long)imm == (int)(long)imm;
        int imm32 = (int)(uint)imm;
        if (opc == 3 && rd == 31)
        {
            if (fits && InFile(rn)) a.TestMI(sf, R14, File(rn), imm32);
            else
            {
                int t = SrcZ(rn, RAX);
                if (fits) a.TestI(sf, t, imm32);
                else { a.MovRI(RCX, imm); a.Test(true, t, RCX); }
            }
            a.Stc();
            SetFlags(i);
            return;
        }
        if (sf && fits && rd == rn && InFile(rn))
        {
            // A 64-bit register in the file with itself: on the file
            a.AluMI(op, true, R14, File(rn), imm32);
            if (opc == 3) { a.Stc(); SetFlags(i); }
            return;
        }
        int n = SrcZ(rn, RAX), d = Dst(rd, RAX);
        if (!fits) a.MovRI(RCX, imm);
        if (d != n) a.MovRR(sf, d, n);
        if (fits) a.AluI(op, sf, d, imm32); else a.Alu(op, true, d, RCX);
        if (opc == 3) a.Stc();
        Commit(rd, d);
        if (opc == 3) SetFlags(i);
    }

    private int MoveWide(uint w, int i)
    {
        bool sf = (w >> 31) != 0;
        int opc = (int)(w >> 29) & 3, pos = (int)((w >> 21) & 3) * 16, rd = (int)w & 31;
        ulong imm16 = (w >> 5) & 0xFFFF;
        if (opc == 3)
        {
            if (rd == 31) return 1;
            int d = Src(rd, RAX);
            a.Shift(ROR, sf, d, pos);
            a.MovR16I(d, (int)imm16);
            a.Shift(ROL, sf, d, pos);
            if (!sf && pos == 0) a.MovRR(false, d, d);
            Commit(rd, d);
            return 1;
        }
        ulong value = imm16 << pos;
        if (opc == 0) value = ~value;
        int k = 1;
        for (; i + k < _count; k++)
        {
            uint nx = _insn[i + k];
            if ((nx & 0xFF80001F) != ((w & 0x80000000) | 0x72800000 | (uint)rd)) break; // MOVK of the same width to rd
            int p = (int)((nx >> 21) & 3) * 16;
            value = (value & ~(0xFFFFUL << p)) | (ulong)((nx >> 5) & 0xFFFF) << p;
        }
        if (!sf) value &= 0xFFFFFFFF;
        if (rd != 31)
        {
            int d = Dst(rd, RAX);
            a.MovRI(d, value);
            Commit(rd, d);
        }
        return k;
    }

    private void Bitfield(uint w)
    {
        bool sf = (w >> 31) != 0;
        int opc = (int)(w >> 29) & 3, immr = (int)(w >> 16) & 63, imms = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int size = sf ? 64 : 32;
        if (rd == 31) return;
        if (opc == 1)
        {
            int nn = SrcZ(rn, RAX);
            if (nn != RAX) a.MovRR(true, RAX, nn);
            ulong m;
            a.Shift(SHL, sf, RAX, size - 1 - imms);
            if (imms >= immr) { a.Shift(SHR, sf, RAX, size - 1 - imms + immr); m = Ones(imms - immr + 1); }
            else { a.Shift(SHR, sf, RAX, immr - 1 - imms); m = Ones(imms + 1) << (size - immr); }
            if (!sf && size - 1 - imms == 0 && (imms >= immr ? immr : immr - 1 - imms) == 0) a.MovRR(false, RAX, RAX);
            ulong keep = ~m;
            if (!sf) keep &= 0xFFFFFFFF;
            int cur = Src(rd, RCX);
            a.MovRI(RDX, keep);
            a.Alu(AND, sf, RDX, cur);
            a.Alu(OR, sf, RDX, RAX);
            if (_map[rd] >= 0) a.MovRR(sf, _map[rd], RDX); else a.MovMR(true, R14, CpuEngine.Reg(rd), RDX);
            return;
        }
        bool signed = opc == 0;
        int n = SrcZ(rn, RAX), d = Dst(rd, RAX);
        if (imms >= immr && immr == 0 && imms == 7) { if (signed) a.Movsx8(sf, d, n); else a.Movzx8(d, n); }
        else if (imms >= immr && immr == 0 && imms == 15) { if (signed) a.Movsx16(sf, d, n); else a.Movzx16(d, n); }
        else if (imms >= immr && immr == 0 && imms == 31 && sf) { if (signed) a.Movsxd(d, n); else a.MovRR(false, d, n); }
        else
        {
            int left = size - 1 - imms, right = imms >= immr ? size - 1 - imms + immr : immr - 1 - imms;
            if (d != n || (!sf && left == 0 && right == 0)) a.MovRR(sf, d, n);
            a.Shift(SHL, sf, d, left);
            a.Shift(signed ? SAR : SHR, sf, d, right);
        }
        Commit(rd, d);

        static ulong Ones(int n) => n >= 64 ? ulong.MaxValue : (1UL << n) - 1;
    }

    private void Extr(uint w)
    {
        bool sf = (w >> 31) != 0;
        int rm = (int)(w >> 16) & 31, lsb = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return;
        if (lsb == 0)
        {
            int m0 = SrcZ(rm, RAX), d0 = Dst(rd, RAX);
            if (d0 != m0 || !sf) a.MovRR(sf, d0, m0);
            Commit(rd, d0);
            return;
        }
        if (rn == rm)
        {
            int n0 = SrcZ(rn, RAX), d0 = Dst(rd, RAX);
            if (d0 != n0) a.MovRR(sf, d0, n0);
            a.Shift(ROR, sf, d0, lsb);
            Commit(rd, d0);
            return;
        }
        int n = SrcZ(rn, RAX);
        if (n != RAX) a.MovRR(true, RAX, n);
        int m = SrcZ(rm, RCX);
        if (m != RCX) a.MovRR(true, RCX, m);
        a.Shift(SHL, sf, RAX, (sf ? 64 : 32) - lsb);
        a.Shift(SHR, sf, RCX, lsb);
        a.Alu(OR, sf, RAX, RCX);
        int d = Dst(rd, RAX);
        if (d != RAX) a.MovRR(sf, d, RAX);
        Commit(rd, d);
    }

    // ---- branches ----

    private void Branch(uint w, ulong pc)
    {
        bool callRet = _e.CallRet && !_opt.NoChain;
        if ((w & 0x7C000000) == 0x14000000)
        {
            ulong target = BranchTarget(pc, w);
            if ((w >> 31) == 0) { DirectJump(target); return; }
            int d = Dst(30, RAX); a.MovRI(d, pc + 4); Commit(30, d);
            if (!callRet) { DirectJump(target); return; }
            PushReturn(pc + 4);
            DirectJump(target, call: true);
            DirectJump(pc + 4); // where the callee's return lands
        }
        else if ((w & 0xFF000010) == 0x54000000)
        {
            int cond = (int)w & 15;
            ulong target = BranchTarget(pc, w);
            if (cond >= 14) { DirectJump(target); return; } // B.AL: what follows in the block is dead code
            EnsureFlags(pc);
            DirectJump(target, Cc(cond));
        }
        else if ((w & 0x7E000000) == 0x34000000)
        {
            bool sf = (w >> 31) != 0, nz = ((w >> 24) & 1) != 0;
            int rt = (int)w & 31;
            if (InFile(rt)) a.AluMI(CMP, sf, R14, File(rt), 0);
            else { int t = SrcZ(rt, RAX); a.Test(sf, t, t); }
            DirectJump(BranchTarget(pc, w), nz ? CcNE : CcE);
        }
        else if ((w & 0x7E000000) == 0x36000000)
        {
            int bit = (int)((w >> 31) << 5 | ((w >> 19) & 31));
            bool nz = ((w >> 24) & 1) != 0;
            int t = SrcZ((int)w & 31, RAX);
            if (bit < 31) a.TestI(false, t, 1 << bit); else a.Bt(true, t, bit);
            DirectJump(BranchTarget(pc, w), bit < 31 ? (nz ? CcNE : CcE) : (nz ? CcB : CcAE));
        }
        else if ((w & 0xFF9FFC1F) == 0xD61F0000)
        {
            int rn = (int)(w >> 5) & 31, kind = (int)(w >> 21) & 3; // 0 BR, 1 BLR, 2 RET
            int t = SrcZ(rn, RAX);
            if (t != RAX) a.MovRR(true, RAX, t);
            if (kind == 1) { int d = Dst(30, RCX); a.MovRI(d, pc + 4); Commit(30, d); }
            if (kind == 1 && callRet)
            {
                PushReturn(pc + 4);
                byte* toJump = a.Call();
                DirectJump(pc + 4);
                Patch32(toJump, a.P);
            }
            else if (kind == 2 && callRet)
            {
                // The return address that the matching call pushed: the host's own return goes there.
                a.AluRM(CMP, true, RAX, RSP, 8);
                byte* other = a.Jcc8(CcNE);
                a.RetImm(8);
                a.Here8(other);
            }
            IndirectJump();
        }
        else if ((w & 0xFFFFFFE0) == 0xD50B7520)
        {
            a.MovMR(true, R13, CpuEngine.SInfo2, SrcZ((int)w & 31, RAX));
            MovPc(pc + 4);
            a.MovRI(RAX, CpuEngine.ExitCode);
            a.JmpTo(_m.ExitCommon);
        }
        else if ((w & 0xFFE0001F) == 0xD4000001)
        {
            MovPc(pc + 4);
            a.MovRI(RAX, CpuEngine.ExitSyscall);
            a.JmpTo(_m.ExitCommon);
        }
        else SystemOp(w, pc); // or a hint: nothing
    }

    /// <summary>
    /// To the engine for an access that missed, with what the engine needs to know of the access right behind: it
    /// finds that by the return address of a call, or, where generated code makes no calls, by RCX. The jump is
    /// the five bytes before the site either way (the engine may make it a jump over the site).
    /// </summary>
    private CpuEngine.MissSite* ToTlbMiss()
    {
        if (_e.CallRet) a.CallTo(_m.TlbMiss);
        else
        {
            a.LeaRip(RCX, 5);
            a.JmpTo(_m.TlbMissJumped);
        }
        var site = (CpuEngine.MissSite*)a.P;
        a.P += sizeof(CpuEngine.MissSite);
        return site;
    }

    /// <summary>Pushes the guest's return address for the host call that follows. Must not use RAX.</summary>
    private void PushReturn(ulong ret)
    {
        a.AluRM(CMP, true, RSP, R13, CpuEngine.SSpLimit);
        byte* deep = a.Jcc(CcB);
        byte* back = a.P;
        byte* hot = ToCold();
        Patch32(deep, a.P); a.MovRM(true, RSP, R13, CpuEngine.SSpBase); a.JmpTo(back);
        ToHot(hot);
        if (ret <= int.MaxValue) a.PushImm((int)ret);
        else { a.MovRI(RDX, ret); a.Push(RDX); }
    }

    // ---- loads and stores ----

    /// <summary>
    /// RAX = a guest address; leaves the host address there. On a miss the instruction is the engine's to sort out:
    /// it fills the TLB and runs the instruction's code again, or the interpreter runs the instruction. With ownMiss
    /// the miss jumps to the returned place instead.
    /// </summary>
    private byte* Probe(int bytes, bool write, ulong pc, bool ownMiss = false)
    {
        if (_bounce)
        {
            // The instruction's memory is the engine's window (CpuEngine.Bounce). Bytes that are not in it are not
            // this instruction's as the engine knew it: then the interpreter has it, and nothing has happened yet.
            a.AluRM(ADD, true, RAX, R13, CpuEngine.SBounceAddend);
            a.Lea(true, RCX, RAX, -CpuEngine.SBounce);
            a.Alu(SUB, true, RCX, R13);
            a.AluI(CMP, true, RCX, CpuEngine.BounceBytes - bytes);
            byte* outside = a.Jcc(CcA);
            if (!ownMiss) HandBackJump(outside, pc);
            return outside;
        }
        int tlb = write ? CpuEngine.STlbW : CpuEngine.STlbR;
        // What the stretch was charged for this instruction and those behind it comes back if the interpreter runs it.
        int info = (write ? 1 : 0) | bytes << 1 | (_segmentEnd + 1 - _index) << 16;
        byte* miss;
        TlbIndex();
        if (bytes == 1) a.MovRR(true, RDX, RAX); else a.Lea(true, RDX, RAX, bytes - 1);
        a.AluI(AND, true, RDX, -4096);
        a.AluRMIdx(CMP, true, RDX, R13, RCX, 0, tlb);
        miss = a.Jcc(CcNE);
        if (!ownMiss) _misses.Add(((nint)miss, info, pc, (nint)_insnStart));
        a.AluRMIdx(ADD, true, RAX, R13, RCX, 0, tlb + 8);
        return miss;
    }

    // The guest registers whose values the block's code so far has fixed (ADRP, ADR, MOVZ and its kin, and what is
    // made of those by an immediate or a move), and the values: an access through one is at an address known now.
    private uint _known;
    private readonly ulong[] _value = new ulong[32];

    /// <summary>After an instruction's code is made: what it does to the registers with known values.</summary>
    private void Follow(uint w, ulong pc)
    {
        int rd = (int)w & 31, rn = (int)(w >> 5) & 31, rm = (int)(w >> 16) & 31;
        void Set(int r, ulong value) { _known |= 1u << r; _value[r] = value; }
        if ((w & 0x1F000000) == 0x10000000)
        {
            // ADR and ADRP
            if (rd == 31) return;
            long imm = Sext((w >> 5 & 0x7FFFF) << 2 | w >> 29 & 3, 21);
            Set(rd, (w >> 31) != 0 ? (pc & ~0xFFFUL) + (ulong)(imm << 12) : pc + (ulong)imm);
            return;
        }
        if ((w & 0x1F800000) == 0x12800000)
        {
            // MOVN, MOVZ; MOVK of a known value
            if (rd == 31) return;
            bool sf = (w >> 31) != 0;
            int opc = (int)(w >> 29) & 3, pos = (int)(w >> 21 & 3) * 16;
            ulong imm16 = w >> 5 & 0xFFFF, value;
            if (opc == 3)
            {
                if ((_known & 1u << rd) == 0) return;
                value = _value[rd] & ~(0xFFFFUL << pos) | imm16 << pos;
            }
            else if (opc == 1) { _known &= ~(1u << rd); return; }
            else value = opc == 0 ? ~(imm16 << pos) : imm16 << pos;
            Set(rd, sf ? value : value & 0xFFFFFFFF);
            return;
        }
        if ((w & 0x3F800000) == 0x11000000 && (w >> 31) != 0 && rd != 31)
        {
            // ADD and SUB of an immediate, 64 bits, without flags, to a register that is not SP
            if (rn != 31 && (_known & 1u << rn) != 0)
            {
                ulong imm = (ulong)(w >> 10 & 0xFFF) << ((w >> 22 & 1) != 0 ? 12 : 0);
                Set(rd, (w >> 30 & 1) != 0 ? _value[rn] - imm : _value[rn] + imm);
            }
            else _known &= ~(1u << rd);
            return;
        }
        if ((w & 0xFFE0FFE0) == 0xAA0003E0 && rd != 31)
        {
            // MOV Xd, Xm
            if (rm != 31 && (_known & 1u << rm) != 0) Set(rd, _value[rm]); else _known &= ~(1u << rd);
            return;
        }
        uint written = Writes(w);
        if (written != uint.MaxValue && GroupAccess(w, out int b, out _, out _, out _, out int writeBack) && writeBack != 0) written |= 1u << b;
        _known = written == uint.MaxValue ? 0 : _known & ~written;
    }

    /// <summary>
    /// The check of an access at a guest address that is known when the block is made: the TLB entry's place and the
    /// page to compare with are constants. Leaves the page in RDX and what to add in RCX: the bytes are at
    /// [RCX + RDX + the address's offset in its page]. False, and no code: not such an access (in two pages, or
    /// no TLB to look into here).
    /// </summary>
    private bool ProbeAt(ulong address, int bytes, bool write, ulong pc)
    {
        if (!_soft || _bounce || _cold || address >> 48 != 0 || (address & 0xFFF) + (ulong)bytes > 4096) return false;
        int entry = (write ? CpuEngine.STlbW : CpuEngine.STlbR) + (int)(address >> 12 & (ulong)(_opt.TlbEntries - 1)) * 16;
        a.MovRI(RDX, address & ~0xFFFUL);
        a.CmpRM(true, RDX, R13, entry);
        byte* other = a.Jcc(CcNE);
        a.MovRM(true, RCX, R13, entry + 8);
        // A miss: as any, with the address where the engine looks for it
        byte* hot = ToCold();
        Patch32(other, a.P);
        a.MovRI(RAX, address);
        int info = (write ? 1 : 0) | bytes << 1 | (_segmentEnd + 1 - _index) << 16;
        _misses.Add(((nint)a.Jmp(), info, pc, (nint)_insnStart));
        ToHot(hot);
        return true;
    }

    /// <summary>RCX = where the TLB's entry for the guest address in RAX is, from the TLB's start.</summary>
    private void TlbIndex()
    {
        if (_bmi2) a.Rorx(RCX, RAX, 8);
        else
        {
            a.MovRR(true, RCX, RAX);
            a.Shift(SHR, true, RCX, 8);
        }
        a.AluI(AND, false, RCX, (_opt.TlbEntries - 1) << 4);
    }

    private void LoadStore(uint w, ulong pc)
    {
        uint cls = (w >> 28) & 3;
        int rt = (int)w & 31, rn = (int)(w >> 5) & 31;
        if (_groupOf[_index] >= 0) { GroupedAccess(w, pc); return; }
        if (cls == 0) { if (((w >> 26) & 1) != 0) VecStruct(w, pc); else Exclusive(w, pc); return; }
        if (((w >> 26) & 1) != 0) { VecLoadStore(w, pc); return; }
        if (cls == 3 && (w & 0x01200C00) == 0x00200000) { AtomicOp(w, pc); return; }
        if (cls == 1)
        {
            int opc = (int)(w >> 30);
            if (opc == 3) return;
            ulong addr = pc + (ulong)(Sext((w >> 5) & 0x7FFFF, 19) << 2);
            int size = opc == 1 ? 3 : 2;
            int d = DstZ(rt, RCX);
            if (ProbeAt(addr, 1 << size, false, pc))
            {
                d = DstZ(rt, RAX);
                a.Load(size, opc == 2, true, d, RCX, RDX, (int)(addr & 0xFFF));
            }
            else if (_soft)
            {
                a.MovRI(RAX, addr);
                Probe(1 << size, false, pc);
                d = DstZ(rt, RCX);
                a.Load(size, opc == 2, true, d, RAX, -1, 0);
            }
            else if (addr <= int.MaxValue) a.Load(size, opc == 2, true, d, R15, -1, (int)addr);
            else { a.MovRI(RAX, addr); a.Load(size, opc == 2, true, d, R15, RAX, 0); }
            CommitZ(rt, d);
            return;
        }
        if (cls == 2)
        {
            int opc = (int)(w >> 30), mode = (int)(w >> 23) & 3, rt2 = (int)(w >> 10) & 31;
            bool load = ((w >> 22) & 1) != 0, signed = opc == 1;
            int size = opc == 2 ? 3 : 2, bytes = 1 << size;
            int disp = (int)Sext((w >> 15) & 0x7F, 7) << size;
            int acc = mode == 1 ? 0 : disp;
            int b = Src(rn, RAX);
            if (_soft)
            {
                if (b != RAX || acc != 0) a.Lea(true, RAX, b, acc);
                byte* miss = Probe(2 * bytes, !load, pc, ownMiss: true);
                Pair(0); Pair(bytes);
                byte* back = a.P;
                if (mode is 1 or 3) { int bb = Src(rn, RAX); a.Lea(true, bb, bb, disp); Commit(rn, bb); }
                // No entry for both halves at once (RAX is still the guest address): each half is looked up, the
                // second first, so that nothing is loaded or stored before both are there.
                byte* hot = ToCold();
                Patch32(miss, a.P);
                a.MovMR(true, R13, CpuEngine.SScratch, RAX);
                a.Lea(true, RAX, RAX, bytes);
                Probe(bytes, !load, pc);
                a.MovMR(true, R13, CpuEngine.SScratch + 8, RAX);
                a.MovRM(true, RAX, R13, CpuEngine.SScratch);
                Probe(bytes, !load, pc);
                Pair(0, first: true);
                a.MovRM(true, RAX, R13, CpuEngine.SScratch + 8);
                Pair(0, second: true);
                a.JmpTo(back);
                ToHot(hot);
                return;

                void Pair(int at, bool first = false, bool second = false)
                {
                    bool one = at == 0 && !second;
                    if (first || second) one = first;
                    int r = one ? rt : rt2, scratch = one ? RCX : RDX;
                    if (load) { int d = DstZ(r, scratch); a.Load(size, signed, true, d, RAX, -1, at); CommitZ(r, d); }
                    else a.Store(size, SrcZ(r, scratch), RAX, -1, at);
                }
            }
            if (load)
            {
                int d1 = DstZ(rt, RCX), d2 = DstZ(rt2, RDX);
                if (rt == rn)
                {
                    a.Load(size, signed, true, d2, R15, b, acc + bytes); CommitZ(rt2, d2);
                    a.Load(size, signed, true, d1, R15, b, acc); CommitZ(rt, d1);
                }
                else
                {
                    a.Load(size, signed, true, d1, R15, b, acc); CommitZ(rt, d1);
                    a.Load(size, signed, true, d2, R15, b, acc + bytes); CommitZ(rt2, d2);
                }
            }
            else
            {
                a.Store(size, SrcZ(rt, RCX), R15, b, acc);
                a.Store(size, SrcZ(rt2, RDX), R15, b, acc + bytes);
            }
            if (mode is 1 or 3) { a.Lea(true, b, b, disp); Commit(rn, b); }
            return;
        }

        // A single register.
        {
            int size = (int)(w >> 30), opc = (int)(w >> 22) & 3;
            if (opc == 2 && size == 3) return; // PRFM
            bool store = opc == 0, signed = opc >= 2, to64 = opc == 2;
            int mode = 0, disp; // 0 offset, 1 post-index, 3 pre-index
            if (rn != 31 && (_known & 1u << rn) != 0 && (((w >> 24) & 1) != 0 || (((w >> 21) & 1) == 0 && ((w >> 10) & 1) == 0)))
            {
                // Through a register whose value the block's code has fixed, at a constant offset and without a
                // change of the register: the address is known now
                long offset = ((w >> 24) & 1) != 0 ? (long)((w >> 10) & 0xFFF) << size : Sext((w >> 12) & 0x1FF, 9);
                ulong address = _value[rn] + (ulong)offset;
                if (ProbeAt(address, 1 << size, store, pc))
                {
                    if (store) a.Store(size, SrcZ(rt, RAX), RCX, RDX, (int)(address & 0xFFF));
                    else { int d = DstZ(rt, RAX); a.Load(size, signed, to64, d, RCX, RDX, (int)(address & 0xFFF)); CommitZ(rt, d); }
                    return;
                }
            }
            int b = Src(rn, RAX);
            if (((w >> 24) & 1) != 0) disp = (int)((w >> 10) & 0xFFF) << size;
            else if (((w >> 21) & 1) != 0)
            {
                int rm = (int)(w >> 16) & 31, option = (int)(w >> 13) & 7, shift = ((w >> 12) & 1) != 0 ? size : 0;
                int m = SrcZ(rm, RCX);
                if (option == 2) { a.MovRR(false, RCX, m); m = RCX; }
                else if (option == 6) { a.Movsxd(RCX, m); m = RCX; }
                a.LeaIdx(true, RAX, b, m, shift, 0);
                b = RAX; disp = 0;
            }
            else
            {
                disp = (int)Sext((w >> 12) & 0x1FF, 9);
                mode = (int)(w >> 10) & 3;
                if (mode == 2) mode = 0;
            }
            int acc = mode == 1 ? 0 : disp;
            if (_soft)
            {
                if (b != RAX || acc != 0) a.Lea(true, RAX, b, acc);
                Probe(1 << size, store, pc);
                if (store) a.Store(size, SrcZ(rt, RCX), RAX, -1, 0);
                else { int d = DstZ(rt, RCX); a.Load(size, signed, to64, d, RAX, -1, 0); CommitZ(rt, d); }
                if (mode != 0) { int bb = Src(rn, RAX); a.Lea(true, bb, bb, disp); Commit(rn, bb); }
                return;
            }
            if (store) a.Store(size, SrcZ(rt, RCX), R15, b, acc);
            else { int d = DstZ(rt, RCX); a.Load(size, signed, to64, d, R15, b, acc); CommitZ(rt, d); }
            if (mode != 0) { a.Lea(true, b, b, disp); Commit(rn, b); }
        }
    }

    // ---- data processing, register ----

    private static int ShiftKind(int type) => type switch { 0 => SHL, 1 => SHR, 2 => SAR, _ => ROR };

    private void LogicalShifted(uint w, int i)
    {
        bool sf = (w >> 31) != 0, inv = ((w >> 21) & 1) != 0;
        int opc = (int)(w >> 29) & 3, type = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, imm6 = (int)(w >> 10) & 63;
        int rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (opc == 1 && !inv && type == 0 && imm6 == 0 && rn == 31)
        {
            if (rd == 31) return;
            // (between a host register and the file: one move)
            if (InFile(rm) && _map[rd] >= 0) { a.MovRM(sf, _map[rd], R14, File(rm)); return; }
            if (sf && rm != 31 && _map[rm] >= 0 && _map[rd] < 0) { a.MovMR(true, R14, File(rd), _map[rm]); return; }
            int m0 = SrcZ(rm, RAX), d0 = Dst(rd, RAX);
            if (d0 != m0 || !sf) a.MovRR(sf, d0, m0);
            Commit(rd, d0);
            return;
        }
        if (rd == 31 && opc != 3) return;
        int op = opc switch { 1 => OR, 2 => XOR, _ => AND };
        // The second operand as it is in the file, where nothing is done to it first
        bool file = InFile(rm) && imm6 == 0 && !inv;
        int m2 = file ? -1 : SrcZ(rm, RCX);
        if (imm6 != 0 || inv)
        {
            if (m2 != RCX) a.MovRR(true, RCX, m2);
            a.Shift(ShiftKind(type), sf, RCX, imm6);
            if (inv) a.Not(sf, RCX);
            m2 = RCX;
        }
        int n = SrcZ(rn, RAX);
        if (opc == 3 && rd == 31)
        {
            if (file) a.TestMR(sf, R14, File(rm), n); else a.Test(sf, n, m2);
            a.Stc();
            SetFlags(i);
            return;
        }
        int d = Dst(rd, RAX);
        if (file)
        {
            if (d != n) a.MovRR(sf, d, n);
            a.AluRM(op, sf, d, R14, File(rm));
        }
        else if (d == n) a.Alu(op, sf, d, m2);
        else if (d == m2) a.Alu(op, sf, d, n);
        else { a.MovRR(sf, d, n); a.Alu(op, sf, d, m2); }
        if (opc == 3) a.Stc();
        Commit(rd, d);
        if (opc == 3) SetFlags(i);
    }

    /// <summary>n plus or minus the second operand, which is the host register m2 or (m2 &lt; 0) the guest register fileM as the file has it.</summary>
    private void AddSubCore(bool sf, bool sub, bool s, int n, int m2, int rd, int i, int fileM = -1)
    {
        void Op(int op, int dst)
        {
            if (m2 < 0) a.AluRM(op, sf, dst, R14, File(fileM)); else a.Alu(op, sf, dst, m2);
        }

        if (s && rd == 31)
        {
            if (sub) Op(CMP, n);
            else { a.MovRR(sf, RAX, n); Op(ADD, RAX); a.Cmc(); }
            SetFlags(i);
            return;
        }
        int d = Dst(rd, RAX);
        if (!sub)
        {
            if (d == n) Op(ADD, d);
            else if (d == m2) a.Alu(ADD, sf, d, n);
            else { a.MovRR(sf, d, n); Op(ADD, d); }
            if (s) a.Cmc();
        }
        else if (d == n) Op(SUB, d);
        else if (d == m2)
        {
            a.MovRR(sf, RAX, n);
            a.Alu(SUB, sf, RAX, m2);
            a.MovRR(sf, d, RAX);
        }
        else { a.MovRR(sf, d, n); Op(SUB, d); }
        Commit(rd, d);
        if (s) SetFlags(i);
    }

    private void AddSubShifted(uint w, int i)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int type = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, imm6 = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (!s && rd == 31) return;
        if (!s && !sub && type == 0 && imm6 <= 3 && rn != 31 && rm != 31)
        {
            int n0 = Src(rn, RAX), m0 = Src(rm, RCX), d0 = Dst(rd, RAX);
            a.LeaIdx(sf, d0, n0, m0, imm6, 0);
            Commit(rd, d0);
            return;
        }
        if (imm6 == 0 && InFile(rm))
        {
            // The second operand as it is in the file
            AddSubCore(sf, sub, s, SrcZ(rn, RAX), -1, rd, i, rm);
            return;
        }
        int m2 = SrcZ(rm, RCX);
        if (imm6 != 0)
        {
            if (m2 != RCX) a.MovRR(true, RCX, m2);
            a.Shift(ShiftKind(type), sf, RCX, imm6);
            m2 = RCX;
        }
        int n = SrcZ(rn, RAX);
        AddSubCore(sf, sub, s, n, m2, rd, i);
    }

    private void AddSubExtended(uint w, int i)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int rm = (int)(w >> 16) & 31, option = (int)(w >> 13) & 7, imm3 = (int)(w >> 10) & 7, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int m = SrcZ(rm, RCX);
        switch (option)
        {
            case 0: a.Movzx8(RCX, m); break;
            case 1: a.Movzx16(RCX, m); break;
            case 2: a.MovRR(false, RCX, m); break;
            case 4: a.Movsx8(true, RCX, m); break;
            case 5: a.Movsx16(true, RCX, m); break;
            case 6: a.Movsxd(RCX, m); break;
            default: if (m != RCX) a.MovRR(true, RCX, m); break;
        }
        int n = Src(rn, RAX);
        if (!s && !sub && imm3 <= 3)
        {
            int d = Dst(rd, RAX);
            a.LeaIdx(sf, d, n, RCX, imm3, 0);
            Commit(rd, d);
            return;
        }
        a.Shift(SHL, true, RCX, imm3);
        AddSubCore(sf, sub, s, n, RCX, rd, i);
    }

    private void AdcSbc(uint w, ulong pc, int i)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        EnsureFlags(pc);
        int n = SrcZ(rn, RAX), m = SrcZ(rm, RCX);
        if (!sub) a.Cmc();
        int op = sub ? SBB : ADC, d = DstZ(rd, RAX);
        if (d == n) a.Alu(op, sf, d, m);
        else if (d == m) { a.MovRR(sf, RAX, n); a.Alu(op, sf, RAX, m); a.MovRR(sf, d, RAX); }
        else { a.MovRR(sf, d, n); a.Alu(op, sf, d, m); }
        if (s && !sub) a.Cmc();
        CommitZ(rd, d);
        if (s) SetFlags(i);
    }

    private void Ccmp(uint w, ulong pc, int i)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, isImm = ((w >> 11) & 1) != 0;
        int rm = (int)(w >> 16) & 31, cond = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, nzcv = (int)w & 15;
        EnsureFlags(pc);
        int n = SrcZ(rn, RDX);
        int m = isImm ? -1 : SrcZ(rm, RCX);
        byte* toElse = cond < 14 ? a.Jcc8(Cc(cond ^ 1)) : null;
        if (sub) { if (isImm) a.AluI(CMP, sf, n, rm); else a.Alu(CMP, sf, n, m); }
        else
        {
            a.MovRR(sf, RAX, n);
            if (isImm) a.AluI(ADD, sf, RAX, rm); else a.Alu(ADD, sf, RAX, m);
            a.Cmc();
        }
        if (toElse != null)
        {
            byte* toEnd = a.Jmp8();
            a.Here8(toElse);
            a.MovRI(RAX, CpuEngine.FlagsFromNzcv((uint)nzcv << 28));
            a.AddAl(0x7F);
            a.Sahf();
            a.Here8(toEnd);
        }
        SetFlags(i);
    }

    private void Csel(uint w, ulong pc)
    {
        bool sf = (w >> 31) != 0;
        int kind = (int)((w >> 30) & 1) << 1 | (int)((w >> 10) & 1); // 0 sel, 1 inc, 2 inv, 3 neg
        int rm = (int)(w >> 16) & 31, cond = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return;
        EnsureFlags(pc);
        if (rn == 31 && rm == 31 && kind == 1 && cond < 14)
        {
            a.Setcc(Cc(cond ^ 1), RCX);
            int dc = Dst(rd, RAX);
            a.Movzx8(dc, RCX);
            Commit(rd, dc);
            return;
        }
        int t = SrcZ(rm, RCX);
        switch (kind)
        {
            case 1: a.Lea(sf, RCX, t, 1); t = RCX; break;
            case 2: if (t != RCX) a.MovRR(true, RCX, t); a.Not(sf, RCX); t = RCX; break;
            case 3: if (t != RCX) a.MovRR(true, RCX, t); a.Not(sf, RCX); a.Lea(sf, RCX, RCX, 1); t = RCX; break;
        }
        int n = SrcZ(rn, RAX), d = Dst(rd, RAX);
        if (cond >= 14) { if (d != n || !sf) a.MovRR(sf, d, n); }
        else if (d == n) a.Cmov(Cc(cond ^ 1), sf, d, t);
        else if (d == t) a.Cmov(Cc(cond), sf, d, n);
        else { a.MovRR(sf, d, n); a.Cmov(Cc(cond ^ 1), sf, d, t); }
        Commit(rd, d);
    }

    private void Dp2(uint w)
    {
        bool sf = (w >> 31) != 0;
        int rm = (int)(w >> 16) & 31, opcode = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return;
        int m = SrcZ(rm, RCX);
        if (m != RCX) a.MovRR(true, RCX, m);
        if (opcode is 2 or 3)
        {
            bool signed = opcode == 3;
            int nn = SrcZ(rn, RAX);
            if (nn != RAX) a.MovRR(true, RAX, nn);
            a.Test(sf, RCX, RCX);
            byte* zero = a.Jcc8(CcE), minus1 = null;
            if (signed) { a.AluI(CMP, sf, RCX, -1); minus1 = a.Jcc8(CcE); a.Cqo(sf); a.MulDiv(7, sf, RCX); }
            else { a.MovRI(RDX, 0); a.MulDiv(6, sf, RCX); }
            byte* end = a.Jmp8();
            a.Here8(zero);
            a.MovRI(RAX, 0);
            if (signed)
            {
                byte* end2 = a.Jmp8();
                a.Here8(minus1);
                a.Neg(sf, RAX);
                a.Here8(end2);
            }
            a.Here8(end);
            int dd = Dst(rd, RAX);
            if (dd != RAX || !sf) a.MovRR(sf, dd, RAX);
            Commit(rd, dd);
            return;
        }
        int n = SrcZ(rn, RAX), d = Dst(rd, RAX);
        if (d != n) a.MovRR(sf, d, n);
        a.ShiftCl(opcode switch { 8 => SHL, 9 => SHR, 10 => SAR, _ => ROR }, sf, d);
        Commit(rd, d);
    }

    private int Dp1(uint w, int i)
    {
        bool sf = (w >> 31) != 0;
        int opcode = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return 1;
        if (opcode == 0)
        {
            // RBIT and a CLZ of its result into the same register count trailing zeros
            if (i + 1 < _count && _insn[i + 1] == ((w & 0x80000000) | 0x5AC01000 | (uint)rd << 5 | (uint)rd))
            {
                int nt = SrcZ(rn, RAX), dt = Dst(rd, RAX);
                a.Tzcnt(sf, dt, nt);
                Commit(rd, dt);
                return 2;
            }
            int nr = SrcZ(rn, RAX);
            if (nr != RAX) a.MovRR(true, RAX, nr);
            a.Bswap(sf, RAX);
            Swap(4, 0x0F0F0F0F0F0F0F0F);
            Swap(2, 0x3333333333333333);
            Swap(1, 0x5555555555555555);
            Finish();
            return 1;
        }
        if (opcode == 1)
        {
            int nr = SrcZ(rn, RAX);
            if (nr != RAX) a.MovRR(true, RAX, nr);
            Swap(8, 0x00FF00FF00FF00FF);
            Finish();
            return 1;
        }
        int n = SrcZ(rn, RAX), d = Dst(rd, RAX);
        if (opcode == 4) a.Lzcnt(sf, d, n);
        else if (opcode == 5)
        {
            // CLS: the leading bits that equal the sign, less the sign itself
            a.MovRR(true, RCX, n);
            if (n != RAX) a.MovRR(true, RAX, n);
            a.Sar1(sf, RCX);
            a.Alu(XOR, sf, RAX, RCX);
            a.Lzcnt(sf, RAX, RAX);
            a.Lea(false, d, RAX, -1);
        }
        else
        {
            if (d != n) a.MovRR(sf, d, n);
            if (opcode == 3 || !sf) a.Bswap(sf, d);
            else { a.Bswap(true, d); a.Shift(ROR, true, d, 32); }
        }
        Commit(rd, d);
        return 1;

        // RAX: the groups of `by` bits change places with their neighbours
        void Swap(int by, ulong mask)
        {
            a.MovRR(sf, RCX, RAX);
            a.Shift(SHR, sf, RCX, by);
            if (sf) { a.MovRI(RDX, mask); a.Alu(AND, true, RCX, RDX); a.Alu(AND, true, RAX, RDX); }
            else { a.AluI(AND, false, RCX, (int)(uint)mask); a.AluI(AND, false, RAX, (int)(uint)mask); }
            a.Shift(SHL, sf, RAX, by);
            a.Alu(OR, sf, RAX, RCX);
        }

        void Finish()
        {
            int dd = Dst(rd, RAX);
            if (dd != RAX) a.MovRR(sf, dd, RAX);
            Commit(rd, dd);
        }
    }

    private void Dp3(uint w)
    {
        bool sf = (w >> 31) != 0, neg = ((w >> 15) & 1) != 0;
        int op31 = (int)(w >> 21) & 7, rm = (int)(w >> 16) & 31, ra = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return;
        int n = SrcZ(rn, RAX);
        if (op31 is 2 or 6)
        {
            if (n != RAX) a.MovRR(true, RAX, n);
            int mh = SrcZ(rm, RCX);
            a.MulDiv(op31 == 2 ? 5 : 4, true, mh);
            if (_map[rd] >= 0) a.MovRR(true, _map[rd], RDX); else a.MovMR(true, R14, CpuEngine.Reg(rd), RDX);
            return;
        }
        if (op31 == 0)
        {
            if (n != RAX) a.MovRR(true, RAX, n);
            a.Imul(sf, RAX, SrcZ(rm, RCX));
        }
        else
        {
            if (op31 == 1) a.Movsxd(RAX, n); else a.MovRR(false, RAX, n);
            int m = SrcZ(rm, RCX);
            if (op31 == 1) a.Movsxd(RCX, m); else a.MovRR(false, RCX, m);
            a.Imul(true, RAX, RCX);
        }
        if (neg) a.Neg(sf, RAX);
        if (ra != 31) a.Alu(ADD, sf, RAX, Src(ra, RCX));
        int d = Dst(rd, RAX);
        if (d != RAX || !sf) a.MovRR(sf, d, RAX);
        Commit(rd, d);
    }
}
