// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nunkernel.GuestCpu;

// The interpreter's instructions from their words, one a call: integer code, branches, loads and stores decoded
// as they are run, and the rest of the instruction set behind them (CpuEngine.Interpreter.Rare.cs). It is what the
// interpreter's loop (CpuEngine.Interpreter.cs) falls back on: for the forms of instructions it keeps no decoded
// form of, for an access the TLB has no entry for (which this fills, or finds to be a fault), and for bytes that
// lie in two pages. What it does to the registers and to memory is what says what an instruction is: the loop's
// own forms are these again, with their fields taken apart ahead.
public sealed unsafe partial class CpuEngine
{
    /// <summary>How an instruction went (<see cref="One"/>).</summary>
    private enum Way
    {
        /// <summary>It has retired, and the next is the one behind it.</summary>
        Next,
        /// <summary>It has retired, and the next is where it branched to.</summary>
        Taken,
        /// <summary>An SVC has retired; the next is the one behind it.</summary>
        Syscall,
        /// <summary>It has not run: <see cref="_left"/> says why.</summary>
        Stop,
    }

    /// <summary>
    /// Runs the instruction w, which is at the pc in where. Where it retires, where is the pc of the next and flags
    /// (N 8, Z 4, C 2, V 1) are as it leaves them; else nothing has changed.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Way One(ulong* x, uint w, ref ulong where, ref uint flags)
    {
        byte* state = _state;
        ulong pc = where;
        uint f = flags;
        int rd = (int)w & 31, rn = (int)(w >> 5) & 31, rm = (int)(w >> 16) & 31;
        bool sf = (int)w < 0;
        switch ((w >> 25) & 15)
        {
            case 8 or 9:
                switch ((w >> 23) & 7)
                {
                    case 0 or 1:
                        {
                            // ADR, ADRP
                            long imm = (long)((int)(w << 8) >> 13) << 2 | ((w >> 29) & 3);
                            if (rd != 31) x[rd] = sf ? (pc & ~0xFFFUL) + (ulong)(imm << 12) : pc + (ulong)imm;
                            break;
                        }
                    case 2:
                        {
                            // ADD, ADDS, SUB, SUBS of an immediate (Xn and, without flags, Xd: 31 is SP)
                            ulong imm = (w >> 10) & 0xFFF, a = x[rn];
                            if ((w & 1 << 22) != 0) imm <<= 12;
                            bool sub = (w & 1 << 30) != 0;
                            if ((w & 1 << 29) == 0)
                            {
                                ulong r = sub ? a - imm : a + imm;
                                x[rd] = sf ? r : (uint)r;
                            }
                            else
                            {
                                ulong r = sf ? Add64(a, sub ? ~imm : imm, sub ? 1u : 0, out f) : Add32((uint)a, sub ? ~(uint)imm : (uint)imm, sub ? 1u : 0, out f);
                                if (rd != 31) x[rd] = r;
                            }
                            break;
                        }
                    case 4:
                        {
                            // AND, ORR, EOR (Xd: 31 is SP) and ANDS of an immediate
                            if (!LogicalImmediate(w, out ulong imm)) goto rare;
                            ulong a = rn == 31 ? 0 : x[rn];
                            uint opc = (w >> 29) & 3;
                            ulong r = opc == 1 ? a | imm : opc == 2 ? a ^ imm : a & imm;
                            if (!sf) r = (uint)r;
                            if (opc != 3) x[rd] = r;
                            else
                            {
                                f = Nz(r, sf);
                                if (rd != 31) x[rd] = r;
                            }
                            break;
                        }
                    case 5:
                        {
                            // MOVN, MOVZ, MOVK
                            uint opc = (w >> 29) & 3;
                            int shift = (int)((w >> 21) & 3) * 16;
                            if (opc == 1 || (!sf && shift > 16)) goto rare;
                            ulong imm = (ulong)((w >> 5) & 0xFFFF) << shift;
                            ulong r = opc == 0 ? ~imm : opc == 2 ? imm : ((rd == 31 ? 0 : x[rd]) & ~(0xFFFFUL << shift)) | imm;
                            if (rd != 31) x[rd] = sf ? r : (uint)r;
                            break;
                        }
                    case 6:
                        {
                            // SBFM, BFM, UBFM: a field of Xn at the bottom of Xd, or the bottom of Xn as a field of Xd
                            uint opc = (w >> 29) & 3;
                            int immr = (int)(w >> 16) & 63, imms = (int)(w >> 10) & 63, size = sf ? 64 : 32;
                            if (opc == 3 || ((w >> 22) & 1) != (sf ? 1u : 0) || immr >= size || imms >= size) goto rare;
                            ulong src = rn == 31 ? 0 : x[rn];
                            int width, at;
                            if (imms >= immr) { width = imms - immr + 1; at = 0; src >>= immr; }
                            else { width = imms + 1; at = size - immr; }
                            ulong field = (src & Ones(width)) << at, r;
                            if (opc == 2) r = field;
                            else if (opc == 0) r = (field >> (at + width - 1) & 1) != 0 ? field | ~Ones(at + width) : field;
                            else r = ((rd == 31 ? 0 : x[rd]) & ~(Ones(width) << at)) | field;
                            if (rd != 31) x[rd] = sf ? r : (uint)r;
                            break;
                        }
                    case 7:
                        {
                            // EXTR
                            int lsb = (int)(w >> 10) & 63;
                            if ((w & 0x60200000) != 0 || ((w >> 22) & 1) != (sf ? 1u : 0) || (!sf && lsb >= 32)) goto rare;
                            ulong high = rn == 31 ? 0 : x[rn], low = rm == 31 ? 0 : x[rm], r;
                            if (sf) r = lsb == 0 ? low : low >> lsb | high << (64 - lsb);
                            else r = lsb == 0 ? (uint)low : (uint)low >> lsb | (uint)high << (32 - lsb);
                            if (rd != 31) x[rd] = r;
                            break;
                        }
                    default:
                        goto rare;
                }
                break;

            case 10 or 11:
                if ((w & 0x7C000000) == 0x14000000)
                {
                    // B, BL
                    if (sf) x[30] = pc + 4;
                    pc += (ulong)(long)((int)(w << 6) >> 4);
                    goto taken;
                }
                if ((w & 0x7E000000) == 0x34000000)
                {
                    // CBZ, CBNZ
                    ulong v = rd == 31 ? 0 : x[rd];
                    if (!sf) v = (uint)v;
                    if ((v == 0) == ((w & 1 << 24) == 0)) goto taken19;
                    break;
                }
                if ((w & 0x7E000000) == 0x36000000)
                {
                    // TBZ, TBNZ
                    ulong v = rd == 31 ? 0 : x[rd];
                    int bit = (int)(w >> 31 << 5 | ((w >> 19) & 31));
                    if (((v >> bit) & 1) == ((w >> 24) & 1))
                    {
                        pc += (ulong)((long)((int)(w << 13) >> 18) << 2);
                        goto taken;
                    }
                    break;
                }
                if ((w & 0xFF000010) == 0x54000000)
                {
                    // B.cond
                    if (Holds(w & 15, f)) goto taken19;
                    break;
                }
                if ((w & 0xFF9FFC1F) == 0xD61F0000)
                {
                    // BR, BLR, RET
                    uint opc = (w >> 21) & 3;
                    if (opc == 3) goto rare;
                    ulong target = rn == 31 ? 0 : x[rn];
                    if (opc == 1) x[30] = pc + 4;
                    pc = target;
                    goto taken;
                }
                if ((w & 0xFFE0001F) == 0xD4000001)
                {
                    // SVC: retired, pc behind it
                    if (!Opt.SvcExits) { _left = Left.NotOwn; return Way.Stop; }
                    where = pc + 4;
                    flags = f;
                    return Way.Syscall;
                }
                if ((w & 0xFFFFF01F) == 0xD503201F) break; // hints
                if ((w & 0xFFFFF01F) == 0xD503301F)
                {
                    // DSB, DMB, ISB: nothing for one CPU
                    if ((w >> 5 & 7) is not (4 or 5 or 6)) goto rare;
                    if (Opt.Peers is not null) Interlocked.MemoryBarrier();
                    break;
                }
                if ((w & 0xFFDFFFE0) == 0xD51BD040)
                {
                    // MRS, MSR of TPIDR_EL0
                    ulong* tpidr = (ulong*)((byte*)x + OffTpidr + RegsBias);
                    if ((w & 1 << 21) == 0) *tpidr = rd == 31 ? 0 : x[rd];
                    else if (rd != 31) x[rd] = *tpidr;
                    break;
                }
                goto rare;

            taken19:
                pc += (ulong)((long)((int)(w << 8) >> 13) << 2);
                goto taken;

            case 4 or 6 or 12 or 14:
                {
                    uint cls = (w >> 28) & 3;
                    bool vec = (w & 1 << 26) != 0;
                    int size = (int)(w >> 30);
                    if (cls == 0) goto rare; // exclusives, acquire and release, compare and swap; structures
                    if (cls == 1)
                    {
                        // LDR and LDRSW of a literal; PRFM
                        if ((w & 1 << 24) != 0) goto rare;
                        if (size == 3) { if (vec) goto rare; break; }
                        ulong at = pc + (ulong)((long)((int)(w << 8) >> 13) << 2);
                        int scale = vec ? 2 + size : size == 1 ? 3 : 2;
                        byte* h = HostOf(state, at, 1 << scale, false);
                        if (h == null) goto missed;
                        if (vec) LoadVector(x, rd, h, scale);
                        else if (rd != 31) x[rd] = size == 2 ? (ulong)(long)*(int*)h : LoadBytes(h, scale);
                        break;
                    }
                    if (cls == 2)
                    {
                        // LDP, STP, LDPSW, and the pairs of V registers; the no-allocate forms as the others
                        int mode = (int)(w >> 23) & 3, rt2 = (int)(w >> 10) & 31;
                        bool load = (w & 1 << 22) != 0;
                        if (size == 3 || (!vec && size == 1 && (!load || mode == 0))) goto rare;
                        int scale = vec ? 2 + size : size == 2 ? 3 : 2, bytes = 1 << scale;
                        long disp = (long)((int)(w << 10) >> 25) << scale;
                        ulong ea = x[rn] + (ulong)(mode == 1 ? 0 : disp);
                        // (both halves found before anything is loaded or stored)
                        byte* h, h2;
                        if ((ea & 0xFFF) + (ulong)(2 * bytes) <= 0x1000)
                        {
                            h = HostOf(state, ea, 2 * bytes, !load);
                            if (h == null) goto missed;
                            h2 = h + bytes;
                        }
                        else
                        {
                            h = HostOf(state, ea, bytes, !load);
                            if (h == null) goto missed;
                            h2 = HostOf(state, ea + (ulong)bytes, bytes, !load);
                            if (h2 == null) goto missed;
                        }
                        if (vec)
                        {
                            if (load) { LoadVector(x, rd, h, scale); LoadVector(x, rt2, h2, scale); }
                            else { StoreVector(x, rd, h, scale); StoreVector(x, rt2, h2, scale); }
                        }
                        else if (load)
                        {
                            ulong first = size == 1 ? (ulong)(long)*(int*)h : LoadBytes(h, scale);
                            ulong second = size == 1 ? (ulong)(long)*(int*)h2 : LoadBytes(h2, scale);
                            if (rt2 != 31) x[rt2] = second;
                            if (rd != 31) x[rd] = first;
                        }
                        else
                        {
                            StoreBytes(h, scale, rd == 31 ? 0 : x[rd]);
                            StoreBytes(h2, scale, rt2 == 31 ? 0 : x[rt2]);
                        }
                        if (mode is 1 or 3) x[rn] += (ulong)disp;
                        break;
                    }
                    {
                        // The loads and stores of one register: at an unsigned offset, at a register's, at an
                        // immediate's with or without write-back (the unprivileged ones as LDUR and STUR)
                        uint opc = (w >> 22) & 3;
                        bool indexed = (w & 1 << 24) == 0 && (w & 1 << 21) == 0;
                        int mode = (int)(w >> 10) & 3;
                        if ((w & 1 << 24) == 0 && (w & 1 << 21) != 0 && (mode != 2 || (w & 1 << 14) == 0)) goto rare; // atomics; with authentication
                        bool load;
                        int scale = size;
                        if (vec)
                        {
                            if ((opc & 2) != 0) { if (size != 0) goto rare; scale = 4; }
                            if (indexed && mode == 2) goto rare;
                            load = (opc & 1) != 0;
                        }
                        else
                        {
                            if (opc == 2 && size == 3)
                            {
                                // PRFM: nothing (it has no forms with write-back)
                                if (indexed && mode != 0) goto rare;
                                break;
                            }
                            if (opc == 3 && size >= 2) goto rare;
                            load = opc != 0;
                        }
                        ulong ea = x[rn];
                        long writeBack = 0;
                        if ((w & 1 << 24) != 0) ea += (ulong)((w >> 10) & 0xFFF) << scale;
                        else if (!indexed)
                        {
                            // UXTW, LSL, SXTW, SXTX, scaled by the access or not
                            ulong index = rm == 31 ? 0 : x[rm];
                            uint option = (w >> 13) & 7;
                            if (option == 2) index = (uint)index;
                            else if (option == 6) index = (ulong)(long)(int)index;
                            ea += index << ((w & 1 << 12) != 0 ? scale : 0);
                        }
                        else
                        {
                            long imm = (int)(w << 11) >> 23;
                            if (mode != 1) ea += (ulong)imm;
                            if (mode is 1 or 3) writeBack = imm;
                        }
                        byte* h = HostOf(state, ea, 1 << scale, !load);
                        if (h == null) goto missed;
                        if (vec)
                        {
                            if (load) LoadVector(x, rd, h, scale); else StoreVector(x, rd, h, scale);
                        }
                        else if (!load) StoreBytes(h, scale, rd == 31 ? 0 : x[rd]);
                        else
                        {
                            ulong v = opc == 1 ? LoadBytes(h, scale)
                                : scale == 0 ? (ulong)(long)*(sbyte*)h : scale == 1 ? (ulong)(long)*(short*)h : (ulong)(long)*(int*)h;
                            if (opc == 3) v = (uint)v;
                            if (rd != 31) x[rd] = v;
                        }
                        if (indexed && mode is 1 or 3) x[rn] += (ulong)writeBack;
                        break;
                    }
                }

            case 5 or 13:
                if ((w & 1 << 28) == 0)
                {
                    uint type = (w >> 22) & 3;
                    int imm6 = (int)(w >> 10) & 63;
                    bool sub = (w & 1 << 30) != 0, sets = (w & 1 << 29) != 0;
                    if ((w & 1 << 24) == 0)
                    {
                        // AND, BIC, ORR, ORN, EOR, EON, ANDS, BICS of a shifted register
                        if (!sf && imm6 >= 32) goto rare;
                        ulong a = rn == 31 ? 0 : x[rn], b = Shifted(rm == 31 ? 0 : x[rm], type, imm6, sf);
                        if ((w & 1 << 21) != 0) b = ~b;
                        uint opc = (w >> 29) & 3;
                        ulong r = opc == 1 ? a | b : opc == 2 ? a ^ b : a & b;
                        if (!sf) r = (uint)r;
                        if (opc == 3) f = Nz(r, sf);
                        if (rd != 31) x[rd] = r;
                        break;
                    }
                    ulong left0, right;
                    if ((w & 1 << 21) == 0)
                    {
                        // ADD, ADDS, SUB, SUBS of a shifted register
                        if (type == 3 || (!sf && imm6 >= 32)) goto rare;
                        left0 = rn == 31 ? 0 : x[rn];
                        right = Shifted(rm == 31 ? 0 : x[rm], type, imm6, sf);
                    }
                    else
                    {
                        // and of an extended one (Xn and, without flags, Xd: 31 is SP)
                        int by = (int)(w >> 10) & 7;
                        if (type != 0 || by > 4) goto rare;
                        left0 = x[rn];
                        right = rm == 31 ? 0 : x[rm];
                        right = ((w >> 13) & 7) switch
                        {
                            0 => (byte)right, 1 => (ushort)right, 2 => (uint)right, 4 => (ulong)(long)(sbyte)right,
                            5 => (ulong)(long)(short)right, 6 => (ulong)(long)(int)right, _ => right,
                        } << by;
                    }
                    ulong sum;
                    if (!sets) sum = sub ? left0 - right : left0 + right;
                    else sum = sf ? Add64(left0, sub ? ~right : right, sub ? 1u : 0, out f) : Add32((uint)left0, sub ? ~(uint)right : (uint)right, sub ? 1u : 0, out f);
                    if (!sf) sum = (uint)sum;
                    if ((w & 1 << 21) != 0 && !sets) x[rd] = sum;
                    else if (rd != 31) x[rd] = sum;
                    break;
                }
                switch ((w >> 21) & 15)
                {
                    case 0:
                        {
                            // ADC, ADCS, SBC, SBCS
                            if ((w & 0xFC00) != 0) goto rare;
                            ulong a = rn == 31 ? 0 : x[rn], b = rm == 31 ? 0 : x[rm];
                            if ((w & 1 << 30) != 0) b = ~b;
                            uint carry = f >> 1 & 1;
                            ulong r;
                            if ((w & 1 << 29) != 0) r = sf ? Add64(a, b, carry, out f) : Add32((uint)a, (uint)b, carry, out f);
                            else r = a + b + carry;
                            if (rd != 31) x[rd] = sf ? r : (uint)r;
                            break;
                        }
                    case 2:
                        {
                            // CCMN, CCMP, of a register or an immediate
                            if ((w & 0x20000410) != 0x20000000) goto rare;
                            if (!Holds((w >> 12) & 15, f)) { f = w & 15; break; }
                            ulong a = rn == 31 ? 0 : x[rn], b = (w & 1 << 11) != 0 ? (ulong)rm : rm == 31 ? 0 : x[rm];
                            bool sub = (w & 1 << 30) != 0;
                            if (sf) Add64(a, sub ? ~b : b, sub ? 1u : 0, out f);
                            else Add32((uint)a, sub ? ~(uint)b : (uint)b, sub ? 1u : 0, out f);
                            break;
                        }
                    case 4:
                        {
                            // CSEL, CSINC, CSINV, CSNEG
                            if ((w & 0x20000800) != 0) goto rare;
                            ulong r;
                            if (Holds((w >> 12) & 15, f)) r = rn == 31 ? 0 : x[rn];
                            else
                            {
                                r = rm == 31 ? 0 : x[rm];
                                bool inverts = (w & 1 << 30) != 0, more = (w & 1 << 10) != 0;
                                r = !inverts ? more ? r + 1 : r : more ? 0 - r : ~r;
                            }
                            if (rd != 31) x[rd] = sf ? r : (uint)r;
                            break;
                        }
                    case 6:
                        {
                            if ((w & 1 << 29) != 0) goto rare;
                            uint opcode = (w >> 10) & 63;
                            ulong a = rn == 31 ? 0 : x[rn], r;
                            if ((w & 1 << 30) != 0)
                            {
                                // RBIT, REV16, REV, REV32, CLZ, CLS
                                if (rm != 0) goto rare;
                                if (!sf) a = (uint)a;
                                switch (opcode)
                                {
                                    case 0: r = sf ? ReverseBits(a) : ReverseBits(a << 32); break;
                                    case 1: r = (a & 0xFF00FF00FF00FF00) >> 8 | (a & 0x00FF00FF00FF00FF) << 8; break;
                                    case 2: r = sf ? (ulong)BinaryPrimitives.ReverseEndianness((uint)(a >> 32)) << 32 | BinaryPrimitives.ReverseEndianness((uint)a) : BinaryPrimitives.ReverseEndianness((uint)a); break;
                                    case 3: if (!sf) goto rare; r = BinaryPrimitives.ReverseEndianness(a); break;
                                    case 4: r = sf ? (ulong)BitOperations.LeadingZeroCount(a) : (ulong)BitOperations.LeadingZeroCount((uint)a); break;
                                    case 5: r = sf ? (ulong)BitOperations.LeadingZeroCount(a ^ (ulong)((long)a >> 1)) - 1 : (ulong)BitOperations.LeadingZeroCount((uint)a ^ (uint)((int)a >> 1)) - 1; break;
                                    default: goto rare;
                                }
                            }
                            else
                            {
                                // UDIV, SDIV, LSLV, LSRV, ASRV, RORV
                                ulong b = rm == 31 ? 0 : x[rm];
                                if (!sf) { a = (uint)a; b = (uint)b; }
                                switch (opcode)
                                {
                                    case 2: r = b == 0 ? 0 : a / b; break;
                                    case 3:
                                        if (sf) r = b == 0 ? 0 : b == ulong.MaxValue ? 0 - a : (ulong)((long)a / (long)b);
                                        else r = b == 0 ? 0 : b == uint.MaxValue ? 0 - a : (ulong)((int)a / (int)b);
                                        break;
                                    case 8 or 9 or 10 or 11: r = Shifted(a, opcode - 8, (int)b & (sf ? 63 : 31), sf); break;
                                    default: goto rare;
                                }
                            }
                            if (rd != 31) x[rd] = sf ? r : (uint)r;
                            break;
                        }
                    case >= 8:
                        {
                            // MADD, MSUB, SMADDL, SMSUBL, UMADDL, UMSUBL, SMULH, UMULH
                            if ((w & 0x60000000) != 0) goto rare;
                            uint kind = (w >> 21) & 7;
                            int ra = (int)(w >> 10) & 31;
                            bool minus = (w & 1 << 15) != 0;
                            ulong a = rn == 31 ? 0 : x[rn], b = rm == 31 ? 0 : x[rm], add = ra == 31 ? 0 : x[ra], r;
                            if (kind == 0) r = a * b;
                            else if (!sf) goto rare;
                            else if (kind == 1) r = (ulong)((long)(int)a * (int)b);
                            else if (kind == 5) r = (ulong)(uint)a * (uint)b;
                            else if (kind is 2 or 6)
                            {
                                if (minus) goto rare;
                                if (rd != 31) x[rd] = kind == 2 ? (ulong)Math.BigMul((long)a, (long)b, out _) : Math.BigMul(a, b, out _);
                                break;
                            }
                            else goto rare;
                            r = minus ? add - r : add + r;
                            if (rd != 31) x[rd] = sf ? r : (uint)r;
                            break;
                        }
                    default:
                        goto rare;
                }
                break;

            default:
                goto rare;
        }
        flags = f;
        where = pc + 4;
        return Way.Next;
    missed:
        // (bytes in two pages are found the long way; a fault is the instruction's end)
        if (_left != Left.NotOwn) return Way.Stop;
    rare:
        {
            // The rest of the instruction set: it changes nothing unless it retires
            Left how = Rare(x, w, pc, ref f);
            if (how != Left.Done) { _left = how; return Way.Stop; }
            flags = f;
            where = pc + 4;
            return Way.Next;
        }
    taken:
        flags = f;
        where = pc;
        return Way.Taken;
    }
}
