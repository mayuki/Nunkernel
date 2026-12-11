// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Nunkernel.GuestCpu.Arm64Asm;

namespace Nunkernel.GuestCpu;

/// <summary>
/// AArch64 user code for an arm64 host. A guest instruction is a host instruction, so the work is to decide what
/// each one is: copied (its word as it is, with a register field rewritten where that guest register lives in
/// another host register), rewritten (whatever names memory or the pc: loads and stores, whose address the TLB
/// turns into the host's, and transfers, which are links between blocks as on x64) or emulated (TPIDR_EL0, which
/// is the host thread's own). Anything else ends the block, and is the interpreter's.
/// </summary>
/// <remarks>
/// <para>
/// The guest's code runs in the host's process: an instruction copied by mistake would read the host's memory
/// through the guest's pointer, or change what the host keeps. So copying goes by an allow-list. An instruction is
/// copied when the x64 back end has a translation for it (those are instructions that kwemu shows the guest, each
/// checked against another emulator), when the host's CPU has the extension it is of, and when this translator
/// knows which of its fields are general registers.
/// </para>
/// <para>
/// NZCV, FPCR, FPSR and V0 to V31 are the host's own while generated code runs, so whatever sets or reads them is
/// copied and nothing is saved in between: the engine's own checks (the TLB's, a guard's, the budget's) are made
/// with CBZ, CBNZ and TBNZ, which leave the flags alone. Exits are exact, as on x64.
/// </para>
/// </remarks>
internal unsafe sealed class Arm64Translator : ITranslator
{
    /// <summary>What a field of an instruction that names a general register does with it. Sp: 31 is SP there, not the zero register.</summary>
    [Flags]
    private enum Rf : byte { Read = 1, Write = 2, Sp = 4 }

    // What a host instruction is for, for the count by kind (CpuEngineOptions.CountKinds): the guest's own
    // instruction (copied, or the one its translation comes down to); a look into the TLB or another check of an
    // access; making an address; a guest register that no host register holds, loaded or stored; the budget; what
    // a transfer takes beside its branch (a guard, the jump cache, a call's return address); what is emulated.
    internal const int Kinds = 7;
    private const int Own = 0, Looks = 1, Address = 2, Register = 3, Charge = 4, Transfer = 5, Emulated = 6;

    private readonly CpuEngine _e;
    private readonly Arm64Asm a;
    private readonly CpuEngineOptions _opt;
    private readonly Translator _known; // the x64 back end, for what it knows of instructions; it makes no code here
    private readonly Arm64Features _has;
    private readonly bool _soft, _shared;
    private readonly int _tlbBits;
    private bool _bounce; // the block is one instruction, whose memory is the engine's window (CpuEngine.Bounce)

    private int[] _map = null!;
    private CpuEngine.RegisterMap _m = null!;
    private CpuEngine.Arm64Exits _x; // the ways out that the block being made reaches: its region's
    private CpuEngine.PageCode _page = null!;
    private readonly uint[] _insn = new uint[128];
    private readonly int[] _segment = new int[128];
    private readonly int[] _refers = new int[32];
    private int _count, _index, _segmentEnd;
    private ulong _pc0;
    private byte* _source, _entry, _insnStart;

    // What the block's code leaves to the part behind it, which runs rarely: each a branch to fill in there
    private readonly List<(nint At, ulong Target, nint Host)> _taken = [];  // a conditional branch to a block of the page
    private readonly List<(nint At, ulong Target)> _guards = [];            // a conditional branch into another page
    private readonly List<(nint At, ulong Target)> _links = [];             // a jump to a block of the page that is not made yet
    private readonly List<Guard> _guarded = [];                             // a jump into another page
    private readonly List<(nint At, int Reg, int Info, ulong Pc, nint Resume, int Aligned)> _misses = [];
    private readonly List<(nint At, int Info, ulong Pc)> _handBacks = [];
    private readonly List<(nint At, bool Reload)> _indirect = [];
    private readonly List<(nint At, nint Back)> _deep = [];                  // a guest call that finds the stack of calls full
    private readonly List<nint> _others = [];                               // a guest return that is not the last call's
    private readonly List<(nint At, int Reg, int Info, ulong Pc, nint Resume, int Refund)> _groupMisses = [];

    // Accesses in groups, as on x64 (Translator.Groups.cs, whose analysis this back end asks for): by instruction
    // its group or -1, and its base register less the group's base. And the group whose address (or addend) S1
    // holds where the instruction being made begins (-1: none): an access of a group that is not its first is
    // never where the engine comes back to after a miss, so it may count on the register. What S1 holds is
    // stored in the group's slot only before an instruction that uses S1 for something else, and only if an
    // access of the group follows (KeepS1): by group, whether the block's code so far has stored it.
    private readonly int[] _groupOf = new int[128], _groupRel = new int[128];
    private int _s1Group = -1;
    private readonly bool[] _groupStored = new bool[CpuEngine.GroupSlots];
    private readonly List<nint> _stops = [];

    private struct Guard
    {
        public nint LoadSlot, LoadId, Fail, Jump, Host;
        public ulong Target;
        public uint PageId;
    }

    public Arm64Translator(CpuEngine e)
    {
        _e = e; a = e.A64; _opt = e.Opt; _soft = !e.Opt.FixedOffset; _shared = e.Opt.Peers is not null;
        _known = new Translator(e, everything: true);
        _has = e.HostFeatures;
        _tlbBits = System.Numerics.BitOperations.Log2((uint)e.Opt.TlbEntries);
    }

    // ---- what is translated ----

    public bool Supported(uint w)
    {
        if (!_known.Supported(w)) return false;
        switch ((w >> 25) & 0xF)
        {
            case 4 or 6 or 12 or 14:
                {
                    bool vec = ((w >> 26) & 1) != 0;
                    uint cls = (w >> 28) & 3;
                    if (cls == 0 && !vec)
                    {
                        // CAS is the host's own instruction, and so is the store-exclusive where other CPUs share
                        // the memory; alone, a store-exclusive is a store when the engine's monitor says so
                        bool o2 = ((w >> 23) & 1) != 0, o1 = ((w >> 21) & 1) != 0;
                        return o2 ? !o1 || _has.Atomics : !_shared || _has.Atomics;
                    }
                    if (cls == 3 && !vec && ((w >> 24) & 1) == 0 && ((w >> 21) & 1) != 0 && ((w >> 10) & 3) == 0)
                        return (w & 0x3FFFFC00) == 0x38BFC000 ? _has.Lrcpc : _has.Atomics;
                    return true;
                }
            case 7 or 15:
                if ((w & 0xFFFE0C00) == 0x4E280800) return _has.Aes;
                if ((w & 0xBFE0FC00) == 0x0EE0E000) return _has.Pmull;
                if ((w & 0xFFE08C00) == 0x5E000000) return ((w >> 12) & 7) < 4 ? _has.Sha1 : _has.Sha256;
                if ((w & 0xFFFE0C00) == 0x5E280800) return ((w >> 12) & 31) < 2 ? _has.Sha1 : _has.Sha256;
                if ((w & 0xFFE0B000) == 0xCE608000) return ((w >> 10) & 3) == 3 ? _has.Sha3 : _has.Sha512;
                if ((w & 0xFFFFFC00) == 0xCEC08000) return _has.Sha512;
                if ((w & 0xFFC08000) == 0xCE000000 || (w & 0xFFE00000) == 0xCE800000) return _has.Sha3;
                return true;
            default:
                return true;
        }
    }

    private static bool IsJump(uint w) => (w & 0x7C000000) == 0x14000000;
    private static bool IsCondBranch(uint w) => (w & 0xFF000010) == 0x54000000 || (w & 0x7E000000) == 0x34000000 || (w & 0x7E000000) == 0x36000000;
    private static bool IsEnd(uint w) => ((w & 0xFF9FFC1F) == 0xD61F0000 && ((w >> 21) & 3) != 3) || (w & 0xFFE0001F) == 0xD4000001 || (w & 0xFFFFFFE0) == 0xD50B7520;

    private static long Sext(uint v, int bits) => (long)((ulong)v << (64 - bits)) >> (64 - bits);

    private static ulong BranchTarget(ulong pc, uint w)
    {
        if ((w & 0x7C000000) == 0x14000000) return pc + (ulong)(Sext(w & 0x3FFFFFF, 26) << 2);
        if ((w & 0x7E000000) == 0x36000000) return pc + (ulong)(Sext((w >> 5) & 0x3FFF, 14) << 2);
        return pc + (ulong)(Sext((w >> 5) & 0x7FFFF, 19) << 2);
    }

    /// <summary>
    /// The fields of an instruction that is copied which name general registers, and what the instruction does
    /// with each. (FP and vector registers need none: V0 to V31 are the host's.)
    /// </summary>
    private static int Fields(uint w, Span<(int At, Rf How)> f)
    {
        const Rf R = Rf.Read, W = Rf.Write;
        uint op0 = (w >> 25) & 0xF;
        if (op0 is 8 or 9)
        {
            switch ((w >> 23) & 7)
            {
                case 2: // ADD, SUB of an immediate: SP as an operand and, where the flags are not set, as the result
                    f[0] = (0, ((w >> 29) & 1) == 0 ? W | Rf.Sp : W); f[1] = (5, R | Rf.Sp);
                    return 2;
                case 4: // AND, ORR, EOR of an immediate to a register or SP; ANDS to a register
                    f[0] = (0, ((w >> 29) & 3) != 3 ? W | Rf.Sp : W); f[1] = (5, R);
                    return 2;
                case 5: // MOVN, MOVZ; MOVK keeps the rest of its register
                    f[0] = (0, ((w >> 29) & 3) == 3 ? R | W : W);
                    return 1;
                case 6: // SBFM, UBFM; BFM keeps the rest of its register
                    f[0] = (0, ((w >> 29) & 3) == 1 ? R | W : W); f[1] = (5, R);
                    return 2;
                default: // EXTR
                    f[0] = (0, W); f[1] = (5, R); f[2] = (16, R);
                    return 3;
            }
        }
        if (op0 is 5 or 13)
        {
            if (((w >> 28) & 1) == 0)
            {
                // The extended form of ADD and SUB takes SP as its first operand and, without flags, as the result
                bool extended = ((w >> 24) & 1) != 0 && ((w >> 21) & 1) != 0;
                f[0] = (0, extended && ((w >> 29) & 1) == 0 ? W | Rf.Sp : W); f[1] = (5, extended ? R | Rf.Sp : R); f[2] = (16, R);
                return 3;
            }
            switch ((w >> 21) & 0xF)
            {
                case 2: // CCMN, CCMP: bits 0 to 3 are flags; the second operand is a register or an immediate
                    f[0] = (5, R);
                    if (((w >> 11) & 1) != 0) return 1;
                    f[1] = (16, R);
                    return 2;
                case 6 when ((w >> 30) & 1) != 0: // one operand: RBIT, REV, CLZ, CLS
                    f[0] = (0, W); f[1] = (5, R);
                    return 2;
                case >= 8: // MADD, MSUB, the long multiplies
                    f[0] = (0, W); f[1] = (5, R); f[2] = (16, R); f[3] = (10, R);
                    return 4;
                default: // ADC, SBC; CSEL and its kin; divisions and shifts by a register
                    f[0] = (0, W); f[1] = (5, R); f[2] = (16, R);
                    return 3;
            }
        }
        // FP and vectors: the conversions to and from general registers, with or without a binary point, and
        // the moves between a general register and an element
        if ((w & 0x5F200000) == 0x1E000000)
        {
            f[0] = (((w >> 17) & 3) == 1 ? 5 : 0, ((w >> 17) & 3) == 1 ? R : W); // SCVTF, UCVTF from; FCVTZS, FCVTZU to
            return 1;
        }
        if ((w & 0x5F20FC00) == 0x1E200000)
        {
            uint opcode = (w >> 16) & 7;
            bool from = (opcode & 6) == 2 || opcode == 7; // SCVTF, UCVTF, FMOV from a general register
            f[0] = (from ? 5 : 0, from ? R : W);
            return 1;
        }
        if ((w & 0x9FE08400) == 0x0E000400 && ((w >> 29) & 1) == 0)
        {
            switch ((w >> 11) & 15)
            {
                case 1 or 3: f[0] = (5, R); return 1; // DUP, INS from a general register
                case 5 or 7: f[0] = (0, W); return 1; // SMOV, UMOV
            }
        }
        return 0;
    }

    // ---- guest registers ----

    private static int File(int g) => CpuEngine.A64File + g * 8;

    /// <summary>The host register that holds guest register g (31: SP) now: its own, or the scratch register, loaded.</summary>
    private int Src(int g, int scratch)
    {
        _refers[g]++;
        if (_map[g] >= 0) return _map[g];
        int was = As(Register);
        a.Ldr(3, scratch, State, File(g));
        a.Kind = was;
        return scratch;
    }

    /// <summary>What is written from here on is of a kind; gives the kind before, to go back to.</summary>
    private int As(int kind)
    {
        int was = a.Kind;
        a.Kind = kind;
        return was;
    }

    /// <summary>As <see cref="Src"/>, where 31 is the zero register.</summary>
    private int SrcZ(int g, int scratch) => g == 31 ? Zr : Src(g, scratch);

    /// <summary>The host register to make guest register g's new value in; <see cref="Commit"/> afterwards.</summary>
    private int Dst(int g, int scratch) => _map[g] >= 0 ? _map[g] : scratch;

    private void Commit(int g, int h)
    {
        _refers[g]++;
        if (_map[g] >= 0) return;
        int was = As(Register);
        a.Str(3, h, State, File(g));
        a.Kind = was;
    }

    /// <summary>The instruction itself, with each general register it names in the host register that holds it.</summary>
    private void Copy(uint w)
    {
        Span<(int At, Rf How)> fields = stackalloc (int, Rf)[4];
        int n = Fields(w, fields);
        Span<int> guest = stackalloc int[4], scratch = stackalloc int[4];
        ReadOnlySpan<int> free = [S0, S1, S2, S3]; // (S0 first: with one such register S1 is left alone, which LeavesS1 counts on)
        int used = 0;
        uint loaded = 0, written = 0;
        for (int i = 0; i < n; i++)
        {
            var (at, how) = fields[i];
            int g = (int)(w >> at) & 31;
            if (g == 31 && (how & Rf.Sp) == 0) continue; // the zero register
            _refers[g]++;
            int h = _map[g];
            if (h < 0)
            {
                // In the engine's state: through a register of the engine's, the same one for a register named twice
                int k = 0;
                while (k < used && guest[k] != g) k++;
                if (k == used)
                {
                    guest[used] = g; scratch[used] = free[used];
                    used++;
                }
                h = scratch[k];
                if ((how & Rf.Read) != 0 && (loaded >> k & 1) == 0)
                {
                    int was = As(Register);
                    a.Ldr(3, h, State, File(g));
                    a.Kind = was;
                    loaded |= 1u << k;
                }
                if ((how & Rf.Write) != 0) written |= 1u << k;
            }
            w = w & ~(31u << at) | (uint)h << at;
        }
        a.Emit(w);
        a.Kind = Register;
        for (int k = 0; k < used; k++)
            if ((written >> k & 1) != 0) a.Str(3, scratch[k], State, File(guest[k]));
        a.Kind = Own;
    }

    // ---- a block ----

    public CpuEngine.Block Translate(ulong pc, CpuEngine.PageCode page, CpuEngine.Form form)
    {
        _pc0 = pc; _page = page; _source = page.Source;
        _m = page.Map; _map = _m.Host;
        Array.Clear(_refers);
        _taken.Clear(); _guards.Clear(); _links.Clear(); _guarded.Clear(); _misses.Clear(); _handBacks.Clear(); _indirect.Clear(); _deep.Clear(); _others.Clear(); _groupMisses.Clear(); _stops.Clear();
        ulong pageEnd = (pc | 0xFFF) + 1;
        _count = 0;
        bool ended = false, unsupported = false;
        _bounce = form == CpuEngine.Form.Bounced;
        int most = _bounce ? 1 : _opt.MaxBlock;
        for (ulong p = pc; p < pageEnd && _count < most; p += 4)
        {
            uint w = *(uint*)(_source + (p & 0xFFF));
            if (!Supported(w)) { unsupported = true; break; }
            _insn[_count++] = w;
            if (IsJump(w) || IsEnd(w)) { ended = true; break; }
        }
        if (_count == 0)
        {
            int run = 1;
            for (ulong p = pc + 4; p < pageEnd && run < most; p += 4, run++)
            {
                uint w = *(uint*)(_source + (p & 0xFFF));
                if (Supported(w) || Translator.HostSees(w)) break;
            }
            return new CpuEngine.Block
            {
                InterpCount = run, FirstWord = *(uint*)(_source + (pc & 0xFFF)),
                SourceAt = _e.ArenaAdd(new ReadOnlySpan<uint>(_source + (pc & 0xFFF), run)),
            };
        }
        if (_soft && form == CpuEngine.Form.Grouped && _opt.AccessGroups) _known.FindGroups(_insn.AsSpan(0, _count), _groupOf, _groupRel);
        else Array.Fill(_groupOf, -1, 0, _count);
        _s1Group = -1;
        // The budget is charged by the stretch between two conditional branches, so that a side exit owes nothing
        int stretches = 0;
        for (int i = 0, from = 0; i < _count; i++)
        {
            _segment[i] = 0;
            if (IsCondBranch(_insn[i]) || i == _count - 1) { _segment[from] = i + 1 - from; from = i + 1; stretches++; }
        }

        _x = _e.ExitsNear(_m, a.P);
        _entry = a.P;
        _counted = null;
        CountStretch();
        // Entry: the budget covers the whole block, and nothing waits for this CPU. A block of one stretch is
        // charged here; the way out gives it back.
        bool charged = stretches == 1;
        a.Kind = Charge;
        if (charged) a.AddI12(true, Budget, Budget, (uint)_count, sub: true);
        else a.AddI12(true, S0, Budget, (uint)_count, sub: true);
        _stops.Add((nint)a.Branch(WordTbz(charged ? Budget : S0, 63, nonzero: true)));
        if (_opt.PollInterrupts)
        {
            a.Ldr(3, S0, State, CpuEngine.SIrq);
            a.Ldr(2, S0, S0, 0);
            if (_shared)
            {
                a.Ldr(2, S1, State, CpuEngine.SPoll);
                a.OrrRR(false, S0, S0, S1);
            }
            _stops.Add((nint)a.Branch(WordCbz(false, S0, nonzero: true)));
        }
        else if (_shared)
        {
            a.Ldr(2, S0, State, CpuEngine.SPoll);
            _stops.Add((nint)a.Branch(WordCbz(false, S0, nonzero: true)));
        }

        for (int i = 0; i < _count; i++)
        {
            if (_segment[i] != 0)
            {
                if (i != 0) CountStretch();
                a.Kind = Charge;
                if (!charged) a.AddI12(true, Budget, Budget, (uint)_segment[i], sub: true);
                _segmentEnd = i + _segment[i] - 1;
            }
            _index = i;
            KeepS1();
            _insnStart = a.P;
            a.Kind = Own;
            Emit(_insn[i], pc + (ulong)i * 4);
        }
        a.Kind = Transfer; // (a block that ends where no jump of the guest's does)
        if (!ended)
        {
            ulong next = pc + (ulong)_count * 4;
            if (unsupported) Exit(CpuEngine.ExitUnsupported, next);
            else if (_bounce) Exit(CpuEngine.ExitBounce, next); // (the engine has the window's bytes to put back before anything else runs)
            else DirectJump(next);
        }
        CountStretch(last: true);
        a.Kind = Own;
        Behind(pc, charged);

        var block = new CpuEngine.Block { Entry = (nint)_entry, Count = _count, FirstWord = _insn[0] };
        for (int g = 0; g < 32; g++) block.Refers |= (ulong)Math.Min(_refers[g], 3) << 2 * g;
        block.SourceAt = _e.ArenaAdd(_insn.AsSpan(0, _count));
        block.DepsAt = _e.ArenaAdd([]);
        return block;
    }

    /// <summary>
    /// What the block's code branches to and rarely runs, behind it: B.cond, CBZ and TBZ reach a megabyte or less,
    /// so these ways out cannot be in a part of the cache of their own, as on x64.
    /// </summary>
    private void Behind(ulong pc, bool charged)
    {
        // The budget does not cover the block, or something waits for this CPU
        foreach (nint at in _stops) Patch((byte*)at, a.P);
        if (charged) a.AddI12(true, Budget, Budget, (uint)_count);
        Exit(CpuEngine.ExitBudget, pc);

        foreach (var (at, target) in _guards)
        {
            Patch((byte*)at, a.P);
            Guarded(target);
        }
        // The words of the jumps into other pages: where the page's slot is, and the page the jump was linked to
        if (_guarded.Count != 0 && ((nint)a.P & 7) != 0) a.Data(0);
        byte* words = a.P;
        foreach (Guard g in _guarded)
        {
            Patch((byte*)g.LoadSlot, a.P);
            ulong slot = (ulong)_e.SlotAddress(g.Target >> 12);
            a.Data((uint)slot); a.Data((uint)(slot >> 32));
            Patch((byte*)g.LoadId, a.P);
            a.Data(g.PageId); a.Data(0);
        }
        for (int i = 0; i < _guarded.Count; i++)
        {
            Guard g = _guarded[i];
            byte* stub = Leave((nint)g.Jump, (nint)(words + 16 * i + 8), g.Target, 0);
            Patch((byte*)g.Fail, stub);
            if (g.Host == 0) Patch((byte*)g.Jump, stub);
        }
        foreach (var (at, target, host) in _taken)
        {
            Patch((byte*)at, a.P);
            if (host != 0) a.B((byte*)host);
            else Leave(0, 0, target, at);
        }
        foreach (var (at, target) in _links) Patch((byte*)at, Leave(at, 0, target, 0));
        foreach (var (at, reg, info, missPc, resume, aligned) in _misses)
        {
            Patch((byte*)at, a.P);
            if (aligned != 0)
            {
                // The look took the address for a multiple of the access's size, and it is not one, or the entry
                // is of another page. S2 = the entry's word again; S3 = the page of the access's last byte: the
                // entry's own, and the access is the look's after all.
                a.EorRR(true, S2, S2, S3);
                a.AddI12(true, S3, reg, (uint)(aligned - 1));
                a.AndI(true, S3, S3, ~0xFFFUL);
                a.EorRR(true, S2, S2, S3);
                byte* miss = a.Branch(WordCbz(true, S2, nonzero: true));
                if (_opt.CountKinds)
                {
                    a.Ldr(3, S2, State, CpuEngine.A64Unaligned);
                    a.AddI12(true, S2, S2, 1);
                    a.Str(3, S2, State, CpuEngine.A64Unaligned);
                }
                a.B((byte*)at + 4);
                Patch(miss, a.P);
            }
            if (reg != S0) a.MovRR(true, S0, reg);
            // (X30 says which access it is. Not by a BL: that would be a call the host never sees return.)
            PatchAdr(a.Adr(Lr), a.P + 4);
            a.B(_x.TlbMiss);
            var site = (CpuEngine.MissSite*)a.P;
            a.P += sizeof(CpuEngine.MissSite);
            site->Info = info;
            site->Resume = checked((int)((byte*)resume - ((byte*)site + 8)));
            site->Pc = missPc;
        }
        foreach (var (at, reg, info, missPc, resume, refund) in _groupMisses)
        {
            // S3 = the page of the range's last byte. In one page with its first: the TLB may take the page, and
            // the check is made again. Else the block goes on in its plain form: by this B, once that form is
            // made. (The engine writes a B over the ADR when a load's check for the group's stores keeps failing:
            // CpuEngine.MissOfOthers.)
            Patch((byte*)at, a.P);
            if (reg != S0) a.MovRR(true, S0, reg);
            a.AndI(true, S1, S0, ~0xFFFUL);
            a.EorRR(true, S1, S1, S3);
            byte* straddles = a.Branch(WordCbz(true, S1, nonzero: true));
            PatchAdr(a.Adr(Lr), a.P + 4);
            a.B(_x.TlbMiss);
            var site = (CpuEngine.MissSite*)a.P;
            a.P += sizeof(CpuEngine.MissSite);
            site->Info = info;
            site->Resume = checked((int)((byte*)resume - ((byte*)site + 8)));
            site->Pc = missPc;
            Patch(straddles, a.P);
            a.AddI12(true, Budget, Budget, (uint)refund); // what the stretch was charged for this instruction and those behind it
            byte* patch = a.Branch(WordB);
            Patch(patch, a.P);
            a.MovI(S0, (ulong)_e.PlainSites.Count);
            _e.PlainSites.Add(new CpuEngine.PlainSite { PatchAt = (nint)patch, Pc = missPc });
            a.B(_x.ExitPlainCommon);
        }
        foreach (var (at, info, backPc) in _handBacks)
        {
            Patch((byte*)at, a.P);
            a.MovI(S0, (ulong)info);
            a.Str(2, S0, State, CpuEngine.SInfo);
            Exit(CpuEngine.ExitHandBack, backPc);
        }
        foreach (nint at in _others)
        {
            Patch((byte*)at, a.P);
            IndirectJump();
        }
        foreach (var (at, reload) in _indirect)
        {
            Patch((byte*)at, a.P);
            if (reload) a.Ldr(3, S0, S1, JcLow); // (the pc again, from the jump cache's entry, which had it)
            a.B(_x.IndirectMiss);
        }
        foreach (var (at, back) in _deep)
        {
            // Guest calls nested deeper than their stack: it starts anew, and the returns that find nothing of
            // theirs there go through the jump cache
            Patch((byte*)at, a.P);
            a.Ldr(3, S2, State, CpuEngine.SSpBase);
            a.MovToSp(S2);
            a.B((byte*)back);
        }
    }

    /// <summary>Out of generated code, with the reason and the pc to go on at.</summary>
    private void Exit(int reason, ulong pc)
    {
        int was = As(Transfer);
        a.MovI(S1, pc);
        a.MovI(S0, (ulong)reason);
        a.B(_x.ExitWithPc);
        a.Kind = was;
    }

    /// <summary>
    /// The way out for a jump to a block that is not there, or that may not be entered as it is: the engine has
    /// the block made and writes a B to it at the site's instruction. With no instruction given that is this
    /// way's own first one, which a conditional branch leads to.
    /// </summary>
    private byte* Leave(nint patchAt, nint guardAt, ulong target, nint condAt)
    {
        byte* at = a.P;
        int index = _e.Sites.Count;
        _e.Sites.Add(new CpuEngine.Site { PatchAt = patchAt != 0 ? patchAt : (nint)at, GuardAt = guardAt, Target = target, CondAt = condAt });
        a.MovI(S0, (ulong)index);
        a.B(_x.ExitLinkCommon);
        return at;
    }

    // Where the stretch being made adds its host instructions to the engine's count (CpuEngineOptions.CountHostInstructions),
    // and, counted by kind, to each kind's
    private byte* _counted;
    private long _countedFrom;
    private readonly nint[] _countedOf = new nint[Kinds];
    private readonly long[] _countedFromOf = new long[Kinds];

    private void CountStretch(bool last = false)
    {
        if (!_opt.CountHostInstructions) return;
        if (_counted != null)
        {
            *(uint*)_counted |= checked((uint)(a.Written - _countedFrom)) << 10; // (the ADD's immediate, twelve bits)
            if (_opt.CountKinds)
                for (int k = 0; k < Kinds; k++) *(uint*)_countedOf[k] |= checked((uint)(a.WrittenOf[k] - _countedFromOf[k])) << 10;
        }
        _counted = null;
        if (last) return;
        a.Ldr(3, S0, State, CpuEngine.A64Host);
        _counted = a.P;
        a.AddI12(true, S0, S0, 0);
        a.Str(3, S0, State, CpuEngine.A64Host);
        if (_opt.CountKinds)
        {
            for (int k = 0; k < Kinds; k++)
            {
                a.Ldr(3, S0, State, CpuEngine.A64Kinds + 8 * k);
                _countedOf[k] = (nint)a.P;
                a.AddI12(true, S0, S0, 0);
                a.Str(3, S0, State, CpuEngine.A64Kinds + 8 * k);
            }
            Array.Copy(a.WrittenOf, _countedFromOf, Kinds);
        }
        _countedFrom = a.Written;
    }

    private void Emit(uint w, ulong pc)
    {
        switch ((w >> 25) & 0xF)
        {
            case 8 or 9 when ((w >> 23) & 7) <= 1:
                {
                    // ADR and ADRP: the address is known here
                    int rd = (int)w & 31;
                    if (rd == 31) return;
                    long imm = Sext((w >> 5 & 0x7FFFF) << 2 | w >> 29 & 3, 21);
                    int d = Dst(rd, S0);
                    a.MovI(d, (w >> 31) != 0 ? (pc & ~0xFFFUL) + (ulong)(imm << 12) : pc + (ulong)imm);
                    Commit(rd, d);
                    return;
                }
            case 10 or 11: Branch(w, pc); return;
            case 4 or 6 or 12 or 14: LoadStore(w, pc); return;
            default: Copy(w); return;
        }
    }

    // ---- transfers ----

    /// <summary>
    /// A transfer to the block at a guest pc: a B to its code, which the engine writes once there is such code.
    /// With a conditional branch (its word, without a target) the transfer is made when that branch is taken: the
    /// branch goes to the block where it reaches it, or else to a B behind this block's code. Into another page the
    /// jump is guarded by that page's slot, as on x64.
    /// </summary>
    private void DirectJump(ulong target, uint conditional = 0, bool call = false)
    {
        if (target >> 12 != _pc0 >> 12)
        {
            if (conditional != 0) _guards.Add(((nint)a.Branch(conditional), target));
            else Guarded(target, call);
            return;
        }
        nint host = _opt.NoChain ? 0 : target == _pc0 ? (nint)_entry : _e.EntryInPage(_page, target);
        if (host != 0) host = (nint)_e.Near(a.P, (byte*)host); // (itself, a veneer where a B does not reach it, or nothing)
        if (conditional == 0)
        {
            if (host == 0) _links.Add(((nint)a.Branch(call ? WordBl : WordB), target));
            else if (call) a.Bl((byte*)host);
            else a.B((byte*)host);
            return;
        }
        byte* at = a.Branch(conditional);
        if (host != 0 && Reaches(at, (byte*)host)) Patch(at, (byte*)host);
        else _taken.Add(((nint)at, target, host));
    }

    private void Guarded(ulong target, bool call = false)
    {
        uint pageId = 0;
        nint host = _opt.NoChain ? 0 : _e.EntryAcross(target, out pageId);
        if (host != 0 && (host = (nint)_e.Near(a.P, (byte*)host)) == 0) pageId = 0;
        var g = new Guard { Target = target, Host = host, PageId = pageId };
        int was = As(Transfer);
        g.LoadSlot = (nint)a.LdrLiteral(true, S0);
        a.Ldr(2, S0, S0, 0);
        g.LoadId = (nint)a.LdrLiteral(false, S1);
        a.EorRR(false, S0, S0, S1);
        g.Fail = (nint)a.Branch(WordCbz(false, S0, nonzero: true));
        a.Kind = was;
        g.Jump = (nint)a.P;
        if (host == 0) a.Branch(call ? WordBl : WordB);
        else if (call) a.Bl((byte*)host);
        else a.B((byte*)host);
        _guarded.Add(g);
    }

    // The jump cache's entries, from the engine's state: too far for an offset, so in two steps
    private const int JcHigh = CpuEngine.SJc >> 12, JcLow = CpuEngine.SJc & 0xFFF;

    /// <summary>S0 = the guest pc to go to: through the jump cache, if it has the pc and the pc's page is still the one it had.</summary>
    private void IndirectJump()
    {
        if (_opt.NoChain) { a.B(_x.IndirectMiss); return; }
        int was = As(Transfer);
        a.Ubfx(S1, S0, 2, System.Numerics.BitOperations.Log2(CpuEngine.JcSize));
        a.AddRR(true, S1, State, S1, 5);
        a.AddI12(true, S1, S1, JcHigh, shifted: true);
        a.Ldp(S2, S3, S1, JcLow);
        a.EorRR(true, S2, S2, S0);
        _indirect.Add(((nint)a.Branch(WordCbz(true, S2, nonzero: true)), false));
        a.Ubfx(S2, S0, 12, System.Numerics.BitOperations.Log2(CpuEngine.SlotCount));
        a.AddRR(true, S2, State, S2, 2);
        a.Ldr(2, S2, S2, CpuEngine.SSlots);
        a.Ldr(2, S0, S1, JcLow + 16);
        a.EorRR(false, S2, S2, S0);
        _indirect.Add(((nint)a.Branch(WordCbz(false, S2, nonzero: true)), true));
        a.Kind = was;
        a.Br(S3);
    }

    /// <summary>
    /// A guest call is a host call, so that the host predicts the guest's return: the guest's return address (in a
    /// register) and where the host's call returns to are pushed on the host's stack, for the guest's RET to find.
    /// Gives the ADR of the host's return address, to fill in where the call's instruction ends. Uses S2.
    /// </summary>
    private byte* PushReturn(int address)
    {
        int was = As(Transfer);
        a.Ldr(3, S2, State, CpuEngine.SSpLimit);
        a.SubFromSp(S2, S2);
        byte* deep = a.Branch(WordTbz(S2, 63, nonzero: true));
        _deep.Add(((nint)deep, (nint)a.P));
        byte* back = a.Adr(S2);
        a.StpPre(address, S2, Sp, -16);
        a.Kind = was;
        return back;
    }

    private void Branch(uint w, ulong pc)
    {
        bool callRet = _e.CallRet && !_opt.NoChain;
        if ((w & 0x7C000000) == 0x14000000)
        {
            ulong target = BranchTarget(pc, w);
            if ((w >> 31) == 0) { DirectJump(target); return; }
            a.Kind = Transfer;
            int d = Dst(30, S0);
            a.MovI(d, pc + 4);
            Commit(30, d);
            a.Kind = Own;
            if (!callRet) { DirectJump(target); return; }
            byte* back = PushReturn(d);
            DirectJump(target, call: true);
            PatchAdr(back, a.P);
            a.Kind = Transfer;
            DirectJump(pc + 4); // where the callee's return lands
        }
        else if ((w & 0xFF000010) == 0x54000000)
        {
            int cond = (int)w & 15;
            if (cond >= 14) DirectJump(BranchTarget(pc, w)); // B.AL: what follows in the block is dead code
            else DirectJump(BranchTarget(pc, w), WordBCond(cond));
        }
        else if ((w & 0x7E000000) == 0x34000000) DirectJump(BranchTarget(pc, w), w & 0xFF000000 | (uint)SrcZ((int)w & 31, S0));
        else if ((w & 0x7E000000) == 0x36000000) DirectJump(BranchTarget(pc, w), w & 0xFFF80000 | (uint)SrcZ((int)w & 31, S0));
        else if ((w & 0xFF9FFC1F) == 0xD61F0000)
        {
            int rn = (int)(w >> 5) & 31;
            int kind = (int)(w >> 21) & 3; // 0 BR, 1 BLR, 2 RET
            int t = SrcZ(rn, S0);
            a.Kind = Transfer;
            if (t != S0) a.MovRR(true, S0, t);
            if (kind == 1)
            {
                int d = Dst(30, S1);
                a.MovI(d, pc + 4);
                Commit(30, d);
                if (callRet)
                {
                    byte* back = PushReturn(d);
                    byte* toJump = a.Branch(WordBl);
                    PatchAdr(back, a.P);
                    DirectJump(pc + 4);
                    Patch(toJump, a.P);
                }
            }
            else if (kind == 2 && callRet)
            {
                // The return address that the matching call pushed: the host's own return goes where that call
                // returns to. (Another return address: through the jump cache, behind the block's code.)
                a.Ldp(S1, S2, Sp, 0);
                a.EorRR(true, S1, S1, S0);
                _others.Add((nint)a.Branch(WordCbz(true, S1, nonzero: true)));
                a.AddI12(true, Sp, Sp, 16);
                a.Kind = Own;
                a.Ret(S2);
                return;
            }
            a.Kind = Own;
            IndirectJump();
        }
        else if ((w & 0xFFFFFFE0) == 0xD50B7520)
        {
            // IC IVAU: the engine's to see
            a.Kind = Transfer;
            a.Str(3, SrcZ((int)w & 31, S0), State, CpuEngine.SInfo2);
            Exit(CpuEngine.ExitCode, pc + 4);
        }
        else if ((w & 0xFFE0001F) == 0xD4000001) Exit(CpuEngine.ExitSyscall, pc + 4);
        else SystemOp(w, pc);
    }

    private void SystemOp(uint w, ulong pc)
    {
        int rt = (int)w & 31;
        if ((w & 0xFFFFF01F) == 0xD503201F) return;                 // a hint: nothing, as in kwemu
        if ((w & 0xFFFFF01F) == 0xD503301F) { a.Emit(w); return; }  // DSB, DMB, ISB: themselves
        if ((w & 0xFFDFFFE0) == 0xD51BD040)
        {
            // TPIDR_EL0 is the host thread's own: the guest's is in the engine's state
            a.Kind = Emulated;
            if (((w >> 21) & 1) == 0) a.Str(3, SrcZ(rt, S0), State, CpuEngine.A64Tpidr);
            else if (rt != 31)
            {
                int d = Dst(rt, S0);
                a.Ldr(3, d, State, CpuEngine.A64Tpidr);
                Commit(rt, d);
            }
        }
        else if ((w & 0xFFFFFFE0) is 0xD53B4400 or 0xD53B4420 or 0xD53B4200)
        {
            // MRS of FPCR, FPSR and NZCV: the host's are the guest's
            if (rt == 31) return;
            int d = Dst(rt, S0);
            a.Emit(w & ~31u | (uint)d);
            Commit(rt, d);
        }
        else if ((w & 0xFFFFFFE0) == 0xD51B4200) a.Emit(w & ~31u | (uint)SrcZ(rt, S0));
        else if ((w & 0xFFFFFFE0) == 0xD51B4400)
        {
            // MSR of FPCR: the bits kwemu keeps. (The others are traps of floating-point exceptions and modes that
            // kwemu's CPU does not have: none may reach the host's.)
            int t = SrcZ(rt, S0);
            a.Kind = Emulated;
            a.AndI(false, S0, t, CpuEngine.FpcrMask);
            a.Kind = Own;
            a.Msr(Fpcr, S0);
        }
        else if ((w & 0xFFFFFFE0) == 0xD51B4420)
        {
            int t = SrcZ(rt, S0);
            a.Kind = Emulated;
            a.MovI(S1, CpuEngine.FpsrMask);
            a.AndRR(false, S0, t, S1);
            a.Kind = Own;
            a.Msr(Fpsr, S0);
        }
        else if ((w & 0xFFFFFFE0) is 0xD53B00E0 or 0xD53B0020)
        {
            // What kwemu's CPU says of itself, not the host's: DC ZVA of 64 bytes; cache lines of 64 bytes, IC IVAU needed
            if (rt == 31) return;
            int d = Dst(rt, S0);
            a.MovI(d, (w & 0xFFFFFFE0) == 0xD53B00E0 ? 4UL : 0x8444C004UL);
            Commit(rt, d);
        }
        else if ((w & 0xFFFFFFE0) == 0xD50B7420)
        {
            // DC ZVA: the 64 bytes around the address, which no page boundary divides. (The host's own DC ZVA
            // may clear more, or be forbidden.)
            int t = SrcZ(rt, S0);
            a.Kind = Address;
            a.AndI(true, S0, t, ~63UL);
            int add = Probe(S0, 64, true, pc);
            a.AddRR(true, S0, S0, add);
            a.Kind = Emulated;
            for (int i = 0; i < 4; i++) a.Stp(Zr, Zr, S0, 16 * i);
        }
        else if ((w & 0xFFFFFFE0) is 0xD50B7A20 or 0xD50B7B20 or 0xD50B7E20)
        {
            // DC CVAC, CVAU, CIVAC: no cache to clean, but the address must be one the guest may read
            if (!_soft) return;
            int t = SrcZ(rt, S0);
            if (t == Zr) { a.MovI(S0, 0); t = S0; }
            Probe(t, 1, false, pc);
        }
        else throw new InvalidOperationException($"no translation for {w:x8}");
    }

    // ---- loads and stores ----

    /// <summary>
    /// The check of an access of so many bytes at the guest address in a register: the TLB's entry for the
    /// address's page must be of the page of the access's last byte. Gives the register that holds what to add to
    /// the address (S1; with the guest's memory at a fixed offset, the register of its base, and no check).
    /// S2 and S3 are used. On a miss the engine fills the TLB and runs the instruction's code again from its
    /// start, or has the interpreter run the instruction: nothing of it may have happened before the check.
    /// </summary>
    private int Probe(int reg, int bytes, bool write, ulong pc, bool aligned = false)
    {
        if (!_soft) return TlbR;
        // What the stretch was charged for this instruction and those behind it comes back if the interpreter runs it
        int info = (write ? 1 : 0) | bytes << 1 | (_segmentEnd + 1 - _index) << 16;
        if (_bounce)
        {
            // The instruction's memory is the engine's window. Bytes that are not in it are not this instruction's
            // as the engine knew it: then the interpreter has it, and nothing has happened yet.
            a.Kind = Looks;
            a.Ldr(3, S1, State, CpuEngine.A64BounceAddend);
            a.AddRR(true, S2, reg, S1);
            a.MovI(S3, (ulong)_e.BounceWindow);
            a.SubRR(true, S2, S2, S3);
            a.AddI12(true, S3, S2, (uint)(bytes - 1));
            a.OrrRR(true, S2, S2, S3);
            a.LsrI(true, S2, S2, System.Numerics.BitOperations.Log2(CpuEngine.BounceBytes));
            _handBacks.Add(((nint)a.Branch(WordCbz(true, S2, nonzero: true)), (_segmentEnd + 1 - _index) << 8, pc));
            a.Kind = Own;
            return S1;
        }
        aligned &= bytes > 1 && _opt.AlignedLooks;
        _misses.Add(((nint)Look(reg, bytes, write, aligned), reg, info, pc, (nint)_insnStart, aligned ? bytes : 0));
        return S1;
    }

    /// <summary>
    /// The look into the TLB itself: S1 = what to add to the address in a register, S3 = the page of the access's
    /// last byte; gives the branch that is taken when the entry is not of that page. S2 is used.
    /// <para>
    /// The aligned kind, for an access of a power of two of bytes, is an instruction less: the address's page
    /// and its bits below the size are compared with the entry at once, so an address that is not a multiple of
    /// the size takes the branch as well, with S2 = the entry's word ^ S3. What is behind the branch then looks
    /// as the other kind does.
    /// </para>
    /// </summary>
    private byte* Look(int reg, int bytes, bool write, bool aligned = false)
    {
        int was = As(Looks);
        try { return LookItself(reg, bytes, write, aligned); }
        finally { a.Kind = was == Looks ? Own : was; }
    }

    private byte* LookItself(int reg, int bytes, bool write, bool aligned)
    {
        a.Ubfx(S1, reg, 12, _tlbBits);
        a.AddRR(true, S1, write ? TlbW : TlbR, S1, 4);
        a.Ldp(S2, S1, S1, 0);
        // (the whole of the entry's word is compared: an empty entry is all ones, which is no page's address)
        if (aligned) a.AndI(true, S3, reg, ~0xFFFUL | (uint)(bytes - 1));
        else
        {
            int last = reg;
            if (bytes > 1)
            {
                a.AddI12(true, S3, reg, (uint)(bytes - 1));
                last = S3;
            }
            a.AndI(true, S3, last, ~0xFFFUL);
        }
        a.EorRR(true, S2, S2, S3);
        return a.Branch(WordCbz(true, S2, nonzero: true));
    }

    /// <summary>The guest address in a register must be a multiple of bytes: otherwise the instruction raises an event, which is the interpreter's to make.</summary>
    private void RequireAligned(int reg, int bytes, ulong pc)
    {
        if (bytes == 1) return;
        int info = (_segmentEnd + 1 - _index) << 8;
        int was = As(Looks);
        if (bytes == 2) _handBacks.Add(((nint)a.Branch(WordTbz(reg, 0, nonzero: true)), info, pc));
        else
        {
            a.Ubfx(S1, reg, 0, bytes == 4 ? 2 : bytes == 8 ? 3 : 4);
            _handBacks.Add(((nint)a.Branch(WordCbz(true, S1, nonzero: true)), info, pc));
        }
        a.Kind = was;
    }

    /// <summary>The base register (31: SP) moves by an amount, after the access.</summary>
    private void WriteBack(int rn, long imm)
    {
        if (imm == 0) return;
        _refers[rn]++;
        if (_map[rn] >= 0) { a.AddI(_map[rn], _map[rn], imm); return; }
        a.Kind = Register;
        a.Ldr(3, S2, State, File(rn));
        a.Kind = Own;
        a.AddI(S2, S2, imm);
        a.Kind = Register;
        a.Str(3, S2, State, File(rn));
        a.Kind = Own;
    }

    /// <summary>A load or store of one register at [n + m]: the form with a register offset, of the same size and kind as the guest's instruction.</summary>
    private static uint AccessWord(uint size, bool vec, uint opc, int rt, int n, int m)
        => size << 30 | 0x38206800 | (vec ? 1u << 26 : 0) | opc << 22 | (uint)m << 16 | (uint)n << 5 | (uint)rt;

    private void LoadStore(uint w, ulong pc)
    {
        uint cls = (w >> 28) & 3;
        bool vec = ((w >> 26) & 1) != 0;
        if (_groupOf[_index] >= 0) GroupedAccess(w, pc);
        else if (cls == 0)
        {
            if (vec) Structure(w, pc); else Exclusive(w, pc);
        }
        else if (cls == 1) Literal(w, pc);
        else if (cls == 2) Pair(w, pc);
        else if (((w >> 24) & 1) == 0 && ((w >> 21) & 1) != 0 && ((w >> 10) & 3) == 0) Atomic(w, pc);
        else Single(w, pc);
    }

    /// <summary>
    /// Before an instruction is made: what S1 holds for a group is stored in the group's slot if the instruction
    /// uses S1 for something else and an access of the group follows it. This is behind the instruction before,
    /// not part of this one: where the engine comes back to this instruction after a miss, S1 holds nothing.
    /// </summary>
    private void KeepS1()
    {
        int g = _s1Group;
        if (g < 0) return;
        uint w = _insn[_index];
        if (_groupOf[_index] == g && _known.GroupAt(g).First != _index) return;
        if (LeavesS1(w)) return;
        _s1Group = -1;
        if (_groupStored[g]) return;
        for (int j = _index + 1; j < _count; j++)
        {
            if (_groupOf[j] != g) continue;
            int was = As(Address);
            a.Str(3, S1, State, CpuEngine.SGroup + 8 * g);
            a.Kind = was;
            _groupStored[g] = true;
            return;
        }
    }

    /// <summary>
    /// Whether what an instruction comes to leaves S1 as it was: ADR and ADRP, and an instruction that is copied
    /// with one register at most that no host register holds (<see cref="Copy"/> takes S0 for the first).
    /// </summary>
    private bool LeavesS1(uint w)
    {
        switch ((w >> 25) & 0xF)
        {
            case 8 or 9 when ((w >> 23) & 7) <= 1: return true;
            case 10 or 11 or 4 or 6 or 12 or 14: return false;
        }
        Span<(int At, Rf How)> fields = stackalloc (int, Rf)[4];
        int n = Fields(w, fields), first = -1;
        for (int i = 0; i < n; i++)
        {
            var (at, how) = fields[i];
            int r = (int)(w >> at) & 31;
            if (r == 31 && (how & Rf.Sp) == 0 || _map[r] >= 0) continue;
            if (first >= 0 && first != r) return false;
            first = r;
        }
        return true;
    }

    /// <summary>
    /// The access of an instruction that is of a group: accesses through one base register at constant offsets,
    /// within a few hundred bytes. The group's first access checks that the whole range lies in one page of the
    /// TLB (for stores if the group has one: what may be written may be read), and the others go without a look.
    /// What the group keeps for them is one of two things, whichever makes its accesses of fewer instructions
    /// (<see cref="ChooseForm"/>): the host address of a place in the range, where each access is its own
    /// instruction with the offset it has from there, and reads no base register at all; or what to add to a guest
    /// address, where each access is at the base register and that, as an access outside a group is. Where the
    /// range is in two pages, or a load's check for the group's stores finds a page that may not be written, the
    /// block goes on in its plain form, which checks every access on its own.
    /// </summary>
    private void GroupedAccess(uint w, ulong pc)
    {
        int i = _index, g = _groupOf[i];
        var (lo, hi, first, stores) = _known.GroupAt(g);
        Translator.GroupAccess(w, out int rn, out int offset, out _, out bool store, out int writeBack);
        int slot = CpuEngine.SGroup + 8 * g;
        bool pair = ((w >> 28) & 3) == 2;
        int b = -1; // the host register with the base register's value, where it is read
        long adjust = offset; // the access is at that register's value plus this
        if (first == i)
        {
            // (the base register's value is the group's base here: nothing has moved it yet)
            b = Src(rn, S0);
            int from = b;
            if (lo != 0)
            {
                a.Kind = Address;
                a.AddI(S0, b, lo);
                a.Kind = Own;
                from = S0;
            }
            int refund = _segmentEnd + 1 - _index;
            int info = (stores ? 1 : 0) | (hi - lo) << 1 | CpuEngine.MissOfGroup | (stores && !store ? CpuEngine.MissOfOthers : 0) | refund << 16;
            _groupMisses.Add(((nint)Look(from, hi - lo, stores), from, info, pc, (nint)_insnStart, refund));
            ChooseForm(g, lo, _map[rn] < 0);
            a.Kind = Address;
            if (_groupHost[g])
            {
                // S1 = what to add to a guest address: from here on the host address of the place in the range
                a.AddRR(true, S1, from, S1);
                if (_groupPlace[g] != lo) a.AddI(S1, S1, _groupPlace[g] - lo);
            }
            _groupStored[g] = false;
            // (an access at what S1 is added to is at the range's start, which is at hand)
            b = from;
            adjust -= lo;
        }
        else
        {
            if (_s1Group != g)
            {
                a.Kind = Address;
                a.Ldr(3, S1, State, slot);
            }
            if (!_groupHost[g])
            {
                a.Kind = Own;
                b = Src(rn, S0);
            }
        }
        a.Kind = Own;

        int rt = (int)w & 31, rt2 = (int)(w >> 10) & 31, at;
        bool vec = ((w >> 26) & 1) != 0;
        long distance;
        if (_groupHost[g])
        {
            at = S1;
            distance = _groupRel[i] + offset - _groupPlace[g];
        }
        else if (pair)
        {
            // (a pair has no form with a register for an offset)
            a.Kind = Address;
            a.AddRR(true, S0, b, S1);
            a.Kind = Own;
            at = S0;
            distance = adjust;
        }
        else
        {
            // The access as one outside a group is: at the guest address, and what S1 holds
            if (adjust != 0)
            {
                a.Kind = Address;
                a.AddI(S0, b, adjust);
                a.Kind = Own;
                b = S0;
            }
            uint size = w >> 30, opc = (w >> 22) & 3;
            bool load = vec ? (opc & 1) != 0 : opc != 0;
            if (vec) a.Emit(AccessWord(size, true, opc, rt, b, S1));
            else if (load)
            {
                int d = LoadInto(rt, S2);
                a.Emit(AccessWord(size, false, opc, d, b, S1));
                Loaded(rt, d);
            }
            else a.Emit(AccessWord(size, false, opc, SrcZ(rt, S2), b, S1));
            WriteBack(rn, writeBack);
            _s1Group = g;
            return;
        }

        // The access itself, at a host address and so far from it: by the instruction's own offset where that
        // holds the distance, else from an address made of the two
        if (!Holds(w, distance))
        {
            a.Kind = Address;
            a.AddI(S0, at, distance);
            a.Kind = Own;
            at = S0;
            distance = 0;
        }
        if (pair)
        {
            uint opc = w >> 30;
            bool load = ((w >> 22) & 1) != 0;
            int scale = vec ? 2 + (int)opc : opc == 2 ? 3 : 2;
            uint word = w & 0xFE400000 | 0x01000000 | ((uint)(distance >> scale) & 0x7F) << 15 | (uint)at << 5;
            if (vec) a.Emit(word | (uint)rt2 << 10 | (uint)rt);
            else if (load)
            {
                int d = LoadInto(rt, S2), d2 = LoadInto(rt2, S3);
                a.Emit(word | (uint)d2 << 10 | (uint)d);
                Loaded(rt, d); Loaded(rt2, d2);
            }
            else
            {
                int s = SrcZ(rt, S2), s2 = SrcZ(rt2, S3);
                a.Emit(word | (uint)s2 << 10 | (uint)s);
            }
        }
        else
        {
            uint size = w >> 30, opc = (w >> 22) & 3;
            bool load = vec ? (opc & 1) != 0 : opc != 0;
            int scale = vec && (opc & 2) != 0 ? 4 : (int)size;
            // The form with a scaled offset, or the one with a small offset of any kind
            uint form = distance >= 0 && (distance & ((1 << scale) - 1)) == 0 && distance >> scale < 4096
                ? 0x39000000 | (uint)(distance >> scale) << 10
                : 0x38000000 | ((uint)distance & 0x1FF) << 12;
            uint word = size << 30 | form | (vec ? 1u << 26 : 0) | opc << 22 | (uint)at << 5;
            if (vec) a.Emit(word | (uint)rt);
            else if (load)
            {
                int d = LoadInto(rt, S2);
                a.Emit(word | (uint)d);
                Loaded(rt, d);
            }
            else a.Emit(word | (uint)SrcZ(rt, S2));
        }
        WriteBack(rn, writeBack);
        _s1Group = g;
    }

    // What a group keeps for its accesses: the host address of a place in its range (and where from the group's
    // base that place is), or what to add to a guest address
    private readonly bool[] _groupHost = new bool[CpuEngine.GroupSlots];
    private readonly long[] _groupPlace = new long[CpuEngine.GroupSlots];

    /// <summary>Whether an access's own form with an offset holds a distance: a pair's seven bits, scaled; a single register's twelve, scaled, or nine of any kind.</summary>
    private static bool Holds(uint w, long distance)
    {
        bool vec = ((w >> 26) & 1) != 0;
        if (((w >> 28) & 3) == 2)
        {
            uint size = w >> 30;
            int s = vec ? 2 + (int)size : size == 2 ? 3 : 2;
            return (distance & ((1 << s) - 1)) == 0 && distance >> s is >= -64 and <= 63;
        }
        int scale = vec && ((w >> 22) & 2) != 0 ? 4 : (int)(w >> 30);
        return distance >= 0 && (distance & ((1 << scale) - 1)) == 0 && distance >> scale < 4096 || distance is >= -256 and < 256;
    }

    /// <summary>
    /// Decides what a group keeps, at its first access, by the instructions its accesses come to beyond the
    /// accesses themselves. With a host address: one to make it, one more where it is not of the range's start,
    /// and one for each access whose own offset does not hold its distance. With what to add to a guest address:
    /// one for each pair, one for each other access at an offset, and one to read the base register for each
    /// access where no host register has it.
    /// </summary>
    private void ChooseForm(int g, int lo, bool displaced)
    {
        int adds = 0, farFromBase = 0, farFromStart = 0;
        for (int j = _index; j < _count; j++)
        {
            if (_groupOf[j] != g) continue;
            uint w = _insn[j];
            Translator.GroupAccess(w, out _, out int offset, out _, out _, out _);
            long distance = _groupRel[j] + offset;
            if (!Holds(w, distance)) farFromBase++;
            if (!Holds(w, distance - lo)) farFromStart++;
            // (the first access has the range's start at hand)
            if (((w >> 28) & 3) == 2 || offset != 0 && !(j == _index && offset == lo)) adds++;
            if (displaced && j != _index) adds++;
        }
        int fromStart = 1 + farFromStart, fromBase = 1 + (lo != 0 ? 1 : 0) + farFromBase;
        _groupHost[g] = Math.Min(fromStart, fromBase) <= adds;
        _groupPlace[g] = fromBase < fromStart ? 0 : lo;
    }

    /// <summary>A general register that a load gives a value: the access's word names what this returns, and <see cref="Loaded"/> follows the access.</summary>
    private int LoadInto(int rt, int scratch) => rt == 31 ? Zr : Dst(rt, scratch);

    private void Loaded(int rt, int h)
    {
        if (rt != 31) Commit(rt, h);
    }

    private void Single(uint w, ulong pc)
    {
        uint size = w >> 30, opc = (w >> 22) & 3;
        bool vec = ((w >> 26) & 1) != 0;
        int rt = (int)w & 31, rn = (int)(w >> 5) & 31;
        if (!vec && size == 3 && opc == 2) return; // PRFM: nothing
        int scale = vec && (opc & 2) != 0 ? 4 : (int)size, bytes = 1 << scale;
        bool load = vec ? (opc & 1) != 0 : opc != 0;
        long imm = 0, writeBack = 0;
        int b = Src(rn, S0), address = b;
        if (((w >> 24) & 1) != 0) imm = (long)((w >> 10) & 0xFFF) << scale;
        else if (((w >> 21) & 1) == 0)
        {
            long imm9 = Sext((w >> 12) & 0x1FF, 9);
            uint mode = (w >> 10) & 3;
            // (0: no index; 1: after the access; 3: before it; 2 is LDTR and STTR, which are LDUR and STUR for user code)
            if (mode != 1) imm = imm9;
            if (mode is 1 or 3) writeBack = imm9;
        }
        else
        {
            // A register offset, extended and scaled as the instruction says
            int rm = (int)(w >> 16) & 31, m = SrcZ(rm, S1);
            a.Kind = Address;
            a.AddExtended(S0, b, m, (int)(w >> 13) & 7, ((w >> 12) & 1) != 0 ? scale : 0);
            a.Kind = Own;
            address = S0;
        }
        if (imm != 0)
        {
            a.Kind = Address;
            a.AddI(S0, b, imm);
            a.Kind = Own;
            address = S0;
        }
        // (what compiled code loads and stores of a general register is nearly always at a multiple of its size;
        // sixteen bytes of a vector register are often at a multiple of eight only)
        int add = Probe(address, bytes, !load, pc, aligned: bytes <= 8);
        if (vec) a.Emit(AccessWord(size, true, opc, rt, address, add));
        else if (load)
        {
            int d = LoadInto(rt, S2);
            a.Emit(AccessWord(size, false, opc, d, address, add));
            Loaded(rt, d);
        }
        else a.Emit(AccessWord(size, false, opc, SrcZ(rt, S2), address, add));
        WriteBack(rn, writeBack);
    }

    private void Literal(uint w, ulong pc)
    {
        uint opc = w >> 30;
        bool vec = ((w >> 26) & 1) != 0;
        int rt = (int)w & 31;
        if (!vec && opc == 3) return; // PRFM
        ulong address = pc + (ulong)(Sext((w >> 5) & 0x7FFFF, 19) << 2);
        // The same load from a register: of four or eight bytes, or LDRSW; of S, D or Q
        (uint size, uint kind) = vec ? (opc == 2 ? 0u : opc + 2, opc == 2 ? 3u : 1u) : (opc == 1 ? 3u : 2u, opc == 2 ? 2u : 1u);
        a.Kind = Address;
        a.MovI(S0, address);
        a.Kind = Own;
        int bytes = vec ? 4 << (int)opc : opc == 1 ? 8 : 4;
        int add = Probe(S0, bytes, false, pc, aligned: (address & (ulong)(bytes - 1)) == 0);
        if (vec) a.Emit(AccessWord(size, true, kind, rt, S0, add));
        else
        {
            int d = LoadInto(rt, S2);
            a.Emit(AccessWord(size, false, kind, d, S0, add));
            Loaded(rt, d);
        }
    }

    private void Pair(uint w, ulong pc)
    {
        uint opc = w >> 30, mode = (w >> 23) & 3;
        bool vec = ((w >> 26) & 1) != 0, load = ((w >> 22) & 1) != 0;
        int rt = (int)w & 31, rt2 = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31;
        int scale = vec ? 2 + (int)opc : opc == 2 ? 3 : 2;
        long imm7 = Sext((w >> 15) & 0x7F, 7) << scale;
        int b = Src(rn, S0), address = b;
        if (mode != 1 && imm7 != 0)
        {
            a.Kind = Address;
            a.AddI(S0, b, imm7);
            a.Kind = Own;
            address = S0;
        }
        int add = Probe(address, 2 << scale, !load, pc);
        a.Kind = Address;
        a.AddRR(true, S0, address, add);
        a.Kind = Own;
        // The pair itself, at the host address and with no offset
        uint word = w & 0xFE400000 | 0x01000000 | (uint)S0 << 5;
        if (vec) a.Emit(word | (uint)rt2 << 10 | (uint)rt);
        else if (load)
        {
            int d = LoadInto(rt, S2), d2 = LoadInto(rt2, S3);
            a.Emit(word | (uint)d2 << 10 | (uint)d);
            Loaded(rt, d); Loaded(rt2, d2);
        }
        else
        {
            int s = SrcZ(rt, S2), s2 = SrcZ(rt2, S3);
            a.Emit(word | (uint)s2 << 10 | (uint)s);
        }
        if (mode is 1 or 3) WriteBack(rn, imm7);
    }

    /// <summary>LD1 to LD4 and ST1 to ST4, of whole registers and of single elements, and LD1R: the instruction itself at the host address.</summary>
    private void Structure(uint w, ulong pc)
    {
        bool q = ((w >> 30) & 1) != 0, post = ((w >> 23) & 1) != 0, load = ((w >> 22) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31;
        int bytes;
        if (((w >> 24) & 1) == 0)
        {
            int registers = ((w >> 12) & 15) switch { 7 => 1, 10 or 8 => 2, 6 or 4 => 3, _ => 4 };
            bytes = registers * (q ? 16 : 8);
        }
        else
        {
            int opcode = (int)(w >> 13) & 7, size = (int)(w >> 10) & 3;
            int registers = ((opcode & 1) << 1 | (int)(w >> 21) & 1) + 1;
            int scale = (opcode >> 1) switch { 0 => 0, 1 => 1, 2 => size == 0 ? 2 : 3, _ => size };
            bytes = registers << scale;
        }
        int b = Src(rn, S0);
        int add = Probe(b, bytes, !load, pc);
        a.Kind = Address;
        a.AddRR(true, S0, b, add);
        a.Kind = Own;
        a.Emit(w & ~(1u << 23 | 31u << 16 | 31u << 5) | (uint)S0 << 5);
        if (!post) return;
        if (rm == 31) { WriteBack(rn, bytes); return; }
        // The base moves by a register
        _refers[rn]++;
        int m = Src(rm, S2);
        if (_map[rn] >= 0) a.AddRR(true, _map[rn], _map[rn], m);
        else
        {
            a.Kind = Register;
            a.Ldr(3, S1, State, File(rn));
            a.Kind = Own;
            a.AddRR(true, S1, S1, m);
            a.Kind = Register;
            a.Str(3, S1, State, File(rn));
            a.Kind = Own;
        }
    }

    /// <summary>
    /// LDAR and STLR, which are themselves; CAS, which is the host's; and the exclusives. LDXR opens the engine's
    /// monitor on its bytes and loads. STXR stores if the monitor is open on exactly its bytes, and closes it
    /// either way: alone on the memory that is a store, with other CPUs a compare-and-swap against what the LDXR
    /// read (as on x64, and in kwemu and QEMU: it fails when another CPU changed the bytes, not when they changed
    /// and changed back). The host's own exclusives would not do: the engine's accesses between the two, a look
    /// into the TLB among them, may make the store fail every time.
    /// </summary>
    private void Exclusive(uint w, ulong pc)
    {
        uint size = w >> 30;
        int bytes = 1 << (int)size, rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        bool load = ((w >> 22) & 1) != 0;
        int b = Src(rn, S0);
        RequireAligned(b, bytes, pc);
        if (((w >> 23) & 1) != 0)
        {
            int add = Probe(b, bytes, !load || ((w >> 21) & 1) != 0, pc, aligned: true);
            a.Kind = Address;
            a.AddRR(true, S1, b, add);
            a.Kind = Own;
            uint word = w & ~(31u << 16 | 31u << 5 | 31u) | (uint)S1 << 5;
            if (((w >> 21) & 1) != 0)
            {
                // CAS: Rs is what to compare with, and what was there afterwards
                int s = rs == 31 ? Zr : Src(rs, S2);
                a.Emit(word | (uint)s << 16 | (uint)SrcZ(rt, S3));
                if (rs != 31) Commit(rs, s);
            }
            else if (load)
            {
                int d = LoadInto(rt, S2);
                a.Emit(word | 31u << 16 | (uint)d);
                Loaded(rt, d);
            }
            else a.Emit(word | 31u << 16 | (uint)SrcZ(rt, S2));
            return;
        }
        if (load)
        {
            // (The monitor is open before the access: the interpreter, should it make the access for the engine,
            // has then left the engine's monitor as its own.)
            a.Kind = Emulated;
            a.Str(3, b, State, CpuEngine.SExclAddr);
            a.MovI(S1, (ulong)bytes);
            a.Str(2, S1, State, CpuEngine.SExclSize);
            a.Kind = Own;
            int add = Probe(b, bytes, false, pc, aligned: true);
            int d = rt == 31 ? S2 : Dst(rt, S2);
            a.Emit(AccessWord(size, false, 1, d, b, add));
            a.Kind = Emulated;
            if (_shared) a.Str(3, d, State, CpuEngine.SExclValue); // what the store-exclusive must still find
            a.Kind = Own;
            Loaded(rt, d);
            return;
        }
        a.Kind = Emulated;
        a.Ldr(3, S1, State, CpuEngine.SExclAddr);
        a.EorRR(true, S1, S1, b);
        byte* other = a.Branch(WordCbz(true, S1, nonzero: true));
        a.Ldr(2, S1, State, CpuEngine.SExclSize);
        a.AddI12(false, S1, S1, (uint)bytes, sub: true);
        byte* otherSize = a.Branch(WordCbz(false, S1, nonzero: true));
        byte* differs = null;
        {
            int add = Probe(b, bytes, true, pc, aligned: true);
            if (_shared)
            {
                a.Kind = Emulated;
                a.AddRR(true, S1, b, add);
                a.Ldr(3, S2, State, CpuEngine.SExclValue);
                a.MovRR(true, S3, S2);
                // CASAL: S2 is what must be there, and is what was there afterwards
                int t = SrcZ(rt, S0);
                a.Kind = Own;
                a.Emit(size << 30 | 0x08E0FC00 | (uint)S2 << 16 | (uint)S1 << 5 | (uint)t);
                a.Kind = Emulated;
                a.EorRR(true, S2, S2, S3);
                differs = a.Branch(WordCbz(true, S2, nonzero: true));
            }
            else
            {
                int t = SrcZ(rt, S2);
                a.Kind = Own;
                a.Emit(AccessWord(size, false, 0, t, b, add));
            }
        }
        a.Kind = Emulated;
        int status = rs == 31 ? S2 : Dst(rs, S2);
        a.MovI(status, 0);
        byte* done = a.Branch(WordB);
        Patch(other, a.P); Patch(otherSize, a.P);
        if (differs != null) Patch(differs, a.P);
        a.MovI(status, 1);
        Patch(done, a.P);
        a.MovI(S1, ulong.MaxValue);
        a.Str(3, S1, State, CpuEngine.SExclAddr);
        a.Kind = Own;
        if (rs != 31) Commit(rs, status);
    }

    /// <summary>LD&lt;op&gt;, SWP and LDAPR: the instruction itself at the host address.</summary>
    private void Atomic(uint w, ulong pc)
    {
        int bytes = 1 << (int)(w >> 30), rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        bool acquire = (w & 0x3FFFFC00) == 0x38BFC000; // LDAPR: a load
        int b = Src(rn, S0);
        RequireAligned(b, bytes, pc);
        int add = Probe(b, bytes, !acquire, pc, aligned: true);
        a.Kind = Address;
        a.AddRR(true, S1, b, add);
        a.Kind = Own;
        uint word = w & ~(31u << 16 | 31u << 5 | 31u) | (uint)S1 << 5;
        int s = acquire ? Zr : SrcZ(rs, S2);
        int d = LoadInto(rt, S3);
        a.Emit(word | (uint)s << 16 | (uint)d);
        Loaded(rt, d);
    }
}
