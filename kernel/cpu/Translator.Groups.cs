// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Nunkernel.GuestCpu.Asm;

namespace Nunkernel.GuestCpu;

// Accesses in groups. Most loads and stores of a block go through a few base registers at small constant offsets:
// a frame through SP or the frame pointer, an object through the register that holds it. The accesses of such a
// group are within a few hundred bytes of each other, so nearly always in one page, and then one look into the
// TLB serves them all: the first access of the group checks the whole range and keeps what to add to a guest
// address, the others only add it. That takes the look-up off the path from a base register to the value loaded
// through it, and most of its instructions out of the block. A group that stores is checked for stores, also when
// its first access is a load: what may be written may be read.
//
// When the range is not within one page, the block cannot go on like that. It continues in a plain translation of
// itself from that instruction, one that checks every access on its own. So it does where a group that stores is
// checked by a load and the page may not be written now: a page that may be read and not yet written (a clean
// page, a shared one) is common, its loads must not wait for the store's fault, and the fault is the store's to
// raise, not the load's.
internal unsafe sealed partial class Translator
{
    /// <summary>The bytes that the accesses of a group may span.</summary>
    internal const int GroupSpan = 512;

    private struct Group
    {
        public int Lo, Hi;      // the bytes accessed, from the value of the base register where the group starts
        public int Count, First, FirstStore; // FirstStore: -1 without a store

    }

    private readonly Group[] _groups = new Group[CpuEngine.GroupSlots];
    private readonly int[] _groupOf = new int[128];   // by instruction: its group, or -1
    private readonly int[] _groupRel = new int[128];  // by instruction: its base register less the group's base
    private readonly int[] _regGroup = new int[32], _regDelta = new int[32];
    private readonly List<(nint Jcc, int Info, ulong Pc, nint Resume, int Refund)> _groupMisses = [];
    private bool _plain;
    private bool _bounce; // one instruction alone, its memory the engine's window
    // The group whose addend RCX holds behind the instruction just made (-1: none), and behind the one before it. An
    // access that only adds is never where the engine comes back to after a miss, so it may count on the register.
    private int _rcxGroup = -1, _rcxWas = -1;

    /// <summary>A load or store that can be of a group: through a base register at a constant offset.</summary>
    internal static bool GroupAccess(uint w, out int rn, out int offset, out int bytes, out bool store, out int writeBack)
    {
        rn = (int)(w >> 5) & 31; offset = 0; bytes = 0; store = false; writeBack = 0;
        if (((w >> 25) & 5) != 4) return false;
        uint cls = (w >> 28) & 3, size = w >> 30;
        bool vec = ((w >> 26) & 1) != 0;
        if (cls == 2)
        {
            int scale = vec ? 2 + (int)size : size == 2 ? 3 : 2;
            int imm = (int)Sext((w >> 15) & 0x7F, 7) << scale, mode = (int)(w >> 23) & 3;
            offset = mode == 1 ? 0 : imm;
            bytes = 2 << scale;
            store = ((w >> 22) & 1) == 0;
            writeBack = mode is 1 or 3 ? imm : 0;
            return true;
        }
        if (cls != 3) return false;
        uint opc = (w >> 22) & 3;
        if (!vec && size == 3 && opc == 2) return false; // PRFM
        int s = vec ? ((opc & 2) != 0 ? 4 : (int)size) : (int)size;
        bytes = 1 << s;
        store = vec ? (opc & 1) == 0 : opc == 0;
        if (((w >> 24) & 1) != 0) { offset = (int)((w >> 10) & 0xFFF) << s; return true; }
        if (((w >> 21) & 1) != 0) return false; // a register offset, an atomic
        int imm9 = (int)Sext((w >> 12) & 0x1FF, 9), m = (int)(w >> 10) & 3;
        offset = m == 1 ? 0 : imm9;
        writeBack = m is 1 or 3 ? imm9 : 0;
        return true;
    }

    /// <summary>
    /// The general registers an instruction writes, as bits (bit 31: SP), other than the base register of a
    /// <see cref="GroupAccess"/> with writeback. All of them when in doubt.
    /// </summary>
    internal static uint Writes(uint w)
    {
        uint op0 = (w >> 25) & 0xF, rd = w & 31;
        uint Zr(uint r) => r == 31 ? 0 : 1u << (int)r;
        switch (op0)
        {
            case 8 or 9:
                {
                    uint kind = (w >> 23) & 7;
                    // ADD and SUB without flags, and the logical ones but ANDS, write SP for register 31
                    bool sp = kind == 2 ? ((w >> 29) & 1) == 0 : kind == 4 && ((w >> 29) & 3) != 3;
                    return sp ? 1u << (int)rd : Zr(rd);
                }
            case 10 or 11:
                if ((w & 0xFC000000) == 0x94000000 || (w & 0xFFFFFC1F) == 0xD63F0000) return 1u << 30; // BL, BLR
                if ((w & 0xFFF00000) == 0xD5300000) return Zr(rd);                                       // MRS
                return 0;
            case 5 or 13:
                {
                    // ADD and SUB of an extended register without flags write SP for register 31
                    bool sp = ((w >> 28) & 1) == 0 && ((w >> 24) & 1) != 0 && ((w >> 21) & 1) != 0 && ((w >> 29) & 1) == 0;
                    return sp ? 1u << (int)rd : Zr(rd);
                }
            case 4 or 6 or 12 or 14:
                {
                    uint cls = (w >> 28) & 3, rt2 = (w >> 10) & 31, rs = (w >> 16) & 31;
                    bool vec = ((w >> 26) & 1) != 0, load = ((w >> 22) & 1) != 0;
                    if (cls == 0) return vec ? uint.MaxValue : Zr(rd) | Zr(rs);       // exclusives, CAS; structures with a post-index
                    if (cls == 1) return vec ? 0 : Zr(rd);
                    if (cls == 2) return vec || !load ? 0 : Zr(rd) | Zr(rt2);
                    if (((w >> 24) & 1) == 0 && ((w >> 21) & 1) != 0 && ((w >> 10) & 3) == 0) return Zr(rd) | Zr(rs); // atomics
                    if (vec) return 0;
                    return ((w >> 22) & 3) == 0 ? 0 : Zr(rd);
                }
            case 7 or 15: return Zr(rd); // (a conversion or a move to a general register)
            default: return uint.MaxValue;
        }
    }

    /// <summary>Finds the block's groups: which instruction's access is of which, and the range of each.</summary>
    private void FindGroups()
    {
        // (Most blocks have no two accesses that could be of one group: those are done here)
        int accesses = 0;
        for (int i = 0; i < _count; i++)
        {
            _groupOf[i] = -1;
            if (((_insn[i] >> 25) & 5) == 4 && ((_insn[i] >> 28) & 3) >= 2) accesses++;
        }
        if (accesses < 2) return;
        int groups = 0;
        Array.Fill(_regGroup, -1);
        for (int i = 0; i < _count; i++)
        {
            uint w = _insn[i];
            if (GroupAccess(w, out int rn, out int offset, out int bytes, out bool store, out int writeBack))
            {
                int g = _regGroup[rn], rel = _regDelta[rn] + offset;
                if (g >= 0 && Math.Max(_groups[g].Hi, rel + bytes) - Math.Min(_groups[g].Lo, rel) > GroupSpan) g = -1;
                if (g < 0)
                {
                    if (groups == _groups.Length) { ClearWritten(w); continue; }
                    g = groups++;
                    _groups[g] = new Group { Lo = offset, Hi = offset + bytes, First = i, FirstStore = -1 };
                    _regGroup[rn] = g; _regDelta[rn] = 0;
                    rel = offset;
                }
                ref Group group = ref _groups[g];
                group.Lo = Math.Min(group.Lo, rel); group.Hi = Math.Max(group.Hi, rel + bytes);
                group.Count++;
                if (store && group.FirstStore < 0) group.FirstStore = i;
                _groupOf[i] = g; _groupRel[i] = _regDelta[rn];
                _regDelta[rn] += writeBack;
                ClearWritten(w);
                continue;
            }
            // A register that becomes another one's value plus a constant is of that one's group
            uint rd = w & 31, rs = (w >> 5) & 31;
            if ((w & 0xBF000000) == 0x91000000 && _regGroup[rs] >= 0) // ADD and SUB of an immediate, 64 bits, no flags (also MOV to and from SP)
            {
                int imm = (int)((w >> 10) & 0xFFF) << (((w >> 22) & 1) != 0 ? 12 : 0);
                if (((w >> 22) & 2) == 0)
                {
                    int g = _regGroup[rs], delta = _regDelta[rs] + (((w >> 30) & 1) != 0 ? -imm : imm);
                    _regGroup[rd] = g; _regDelta[rd] = delta;
                    continue;
                }
            }
            uint rm = (w >> 16) & 31;
            if ((w & 0xFFE0FFE0) == 0xAA0003E0 && rm != 31 && rd != 31 && _regGroup[rm] >= 0) // MOV Xd, Xm
            {
                _regGroup[rd] = _regGroup[rm]; _regDelta[rd] = _regDelta[rm];
                continue;
            }
            ClearWritten(w);
        }
        // A group of one access is no group; and in the others only the accesses that check change the host's flags
        for (int i = 0; i < _count; i++)
        {
            int g = _groupOf[i];
            if (g < 0) continue;
            if (_groups[g].Count < 2) _groupOf[i] = -1;
            else if (_groups[g].First != i) _fc[i] &= ~Fc.Clob;
        }

        void ClearWritten(uint word)
        {
            uint written = Writes(word);
            if (written == uint.MaxValue) { Array.Fill(_regGroup, -1); return; }
            for (; written != 0; written &= written - 1) _regGroup[System.Numerics.BitOperations.TrailingZeroCount(written)] = -1;
        }
    }

    /// <summary>
    /// For the arm64 back end, which finds a block's groups as this one does: the groups of a block's words, by
    /// instruction its group (or -1) and its base register less the group's base.
    /// </summary>
    internal void FindGroups(ReadOnlySpan<uint> words, int[] groupOf, int[] groupRel)
    {
        words.CopyTo(_insn);
        _count = words.Length;
        FindGroups();
        Array.Copy(_groupOf, groupOf, _count);
        Array.Copy(_groupRel, groupRel, _count);
    }

    /// <summary>A group found last: the bytes it spans, its first instruction, and whether it stores.</summary>
    internal (int Lo, int Hi, int First, bool Stores) GroupAt(int g) => (_groups[g].Lo, _groups[g].Hi, _groups[g].First, _groups[g].FirstStore >= 0);

    /// <summary>The access of an instruction that is of a group.</summary>
    private void GroupedAccess(uint w, ulong pc)
    {
        int i = _index, g = _groupOf[i];
        ref Group group = ref _groups[g];
        GroupAccess(w, out int rn, out int offset, out _, out _, out int writeBack);
        int slot = CpuEngine.SGroup + 8 * g;
        if (group.First == i)
        {
            // The whole range in one page of the TLB: its last byte's page is the entry of its first byte's. For
            // stores if the group has one.
            GroupAccess(w, out _, out _, out _, out bool store, out _);
            bool stores = group.FirstStore >= 0;
            int rel = _groupRel[i], tlb = stores ? CpuEngine.STlbW : CpuEngine.STlbR;
            int b = Src(rn, RAX);
            a.Lea(true, RDX, b, group.Hi - rel - 1);
            a.Lea(true, RAX, b, group.Lo - rel);
            TlbIndex();
            a.AluI(AND, true, RDX, -4096);
            a.AluRMIdx(CMP, true, RDX, R13, RCX, 0, tlb);
            byte* miss = a.Jcc(CcNE);
            a.MovRMIdx(true, RCX, R13, RCX, 0, tlb + 8);
            a.MovMR(true, R13, slot, RCX);
            int refund = _segmentEnd + 1 - _index;
            int info = (stores ? 1 : 0) | (group.Hi - group.Lo) << 1 | CpuEngine.MissOfGroup | (stores && !store ? CpuEngine.MissOfOthers : 0) | refund << 16;
            _groupMisses.Add(((nint)miss, info, pc, (nint)_insnStart, refund));
        }
        else if (_rcxWas != g) a.MovRM(true, RCX, R13, slot);

        // The access itself: the guest address plus what RCX holds
        int bas = Src(rn, RAX);
        uint cls = (w >> 28) & 3;
        int rt = (int)w & 31;
        bool vec = ((w >> 26) & 1) != 0, load = ((w >> 22) & 1) != 0;
        if (cls == 2)
        {
            int opc = (int)(w >> 30), rt2 = (int)(w >> 10) & 31;
            if (vec)
            {
                int scale = 2 + opc;
                if (load) { VLoad(scale, rt, bas, RCX, offset, RDX); VLoad(scale, rt2, bas, RCX, offset + (1 << scale), RDX); }
                else { VStore(scale, rt, bas, RCX, offset, RDX); VStore(scale, rt2, bas, RCX, offset + (1 << scale), RDX); }
            }
            else
            {
                bool signed = opc == 1;
                int size = opc == 2 ? 3 : 2, bytes = 1 << size;
                if (!load)
                {
                    a.Store(size, SrcZ(rt, RDX), bas, RCX, offset);
                    a.Store(size, SrcZ(rt2, RDX), bas, RCX, offset + bytes);
                }
                else
                {
                    // The register that is the base last, should it be one of the two
                    int first = rt == rn ? rt2 : rt, second = rt == rn ? rt : rt2;
                    int d = DstZ(first, RDX);
                    a.Load(size, signed, true, d, bas, RCX, first == rt ? offset : offset + bytes);
                    CommitZ(first, d);
                    d = DstZ(second, RDX);
                    a.Load(size, signed, true, d, bas, RCX, second == rt ? offset : offset + bytes);
                    CommitZ(second, d);
                }
            }
        }
        else
        {
            int size = (int)(w >> 30), opc = (int)(w >> 22) & 3;
            if (vec)
            {
                int scale = (opc & 2) != 0 ? 4 : size;
                if ((opc & 1) != 0) VLoad(scale, rt, bas, RCX, offset, RDX); else VStore(scale, rt, bas, RCX, offset, RDX);
            }
            else if (opc == 0) a.Store(size, SrcZ(rt, RDX), bas, RCX, offset);
            else
            {
                int d = DstZ(rt, RDX);
                a.Load(size, opc >= 2, opc == 2, d, bas, RCX, offset);
                CommitZ(rt, d);
            }
        }
        WriteBack(rn, writeBack != 0 ? writeBack : null);
        _rcxGroup = g;
    }

    /// <summary>The cold ends of the block's group checks.</summary>
    private void EmitGroupMisses()
    {
        foreach (var (jcc, info, pc, resume, refund) in _groupMisses)
        {
            // RAX = the guest address of the range's first byte, RDX = the page of its last. In one page: the
            // TLB may take the page, and the check is made again. Else the block goes on in its plain form: by
            // this jump, once that form is made. (The engine makes the call a jump there when a load's check for
            // the group's stores keeps failing: CpuEngine.MissOfOthers.)
            Patch32((byte*)jcc, a.P);
            a.MovRR(true, RCX, RAX);
            a.AluI(AND, true, RCX, -4096);
            a.Alu(CMP, true, RCX, RDX);
            byte* straddles = a.Jcc8(CcNE);
            CpuEngine.MissSite* site = ToTlbMiss();
            site->Info = info;
            site->Resume = checked((int)((byte*)resume - ((byte*)site + 8)));
            site->Pc = pc;
            a.Here8(straddles);
            a.Lea(true, _rb, _rb, refund); // what the stretch was charged for this instruction and those behind it
            byte* patch = a.Jmp();
            Patch32(patch, a.P);
            a.MovRI(RAX, (ulong)_e.PlainSites.Count);
            _e.PlainSites.Add(new CpuEngine.PlainSite { PatchAt = (nint)patch, Pc = pc });
            a.JmpTo(_m.ExitPlainCommon);
        }
    }
}
