// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Reflection;
using System.Reflection.Emit;

namespace Nunkernel.GuestCpu;

// AdvSIMD's shifts by a register (SSHL, USHL and their rounded and saturating kin), its saturating shifts by an
// immediate (narrowing too), SQXTN, UQXTN, SQXTUN, SQABS, SQNEG, SQDMULH, SQRDMULH, SUQADD and USQADD, of vectors
// and scalars: a lane at a time, as A64 has them, in integers wide enough (Int128) that nothing is lost before the
// result is cut or saturated; QC where one saturates. They have no portable vector form (a shift by each lane's
// own count, a saturation), so a helper makes each instruction.
internal sealed unsafe partial class IlTranslator
{
    // The operations of LaneInt
    private const int IoSshl = 0, IoUshl = 1, IoSrshl = 2, IoUrshl = 3, IoSqshl = 4, IoUqshl = 5, IoSqrshl = 6, IoUqrshl = 7,
        IoSqshlImm = 8, IoUqshlImm = 9, IoSqshluImm = 10,
        IoSqshrn = 11, IoUqshrn = 12, IoSqrshrn = 13, IoUqrshrn = 14, IoSqshrun = 15, IoSqrshrun = 16,
        IoSqxtn = 17, IoUqxtn = 18, IoSqxtun = 19,
        IoSqabs = 20, IoSqneg = 21, IoSqdmulh = 22, IoSqrdmulh = 23, IoSuqadd = 24, IoUsqadd = 25;
    // how: the operation (bits 0 to 5), the element's size (6, 7: of the result), Q (8: for the narrowing ones the
    // upper half, the lower kept), a scalar (9); m: a register, or the shift of an immediate form
    private const int IntQ = 1 << 8, IntScalar = 1 << 9;

    private static readonly MethodInfo s_laneInt = typeof(IlTranslator).GetMethod(nameof(LaneInt), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static void LaneInt(byte* regs, int d, int n, int m, int how)
    {
        int op = how & 63, size = (how >> 6) & 3, esize = 8 << size;
        bool q = (how & IntQ) != 0, scalar = (how & IntScalar) != 0;
        bool narrow = op is >= IoSqshrn and <= IoSqxtun;
        byte* vn = regs + RV + 16 * n, vm = regs + RV + 16 * m, vd = regs + RV + 16 * d;
        int lanes = scalar ? 1 : narrow ? 8 >> size : (q ? 16 : 8) >> size;
        Span<ulong> r = stackalloc ulong[16];
        bool sat = false;
        for (int i = 0; i < lanes; i++)
        {
            switch (op)
            {
                case <= IoUqrshl:
                    {
                        bool unsigned = (op & 1) != 0, rounding = (op & 2) != 0, saturating = (op & 4) != 0;
                        int shift = (sbyte)Get(vm, i, size);
                        Int128 e = unsigned ? Get(vn, i, size) : Signed(Get(vn, i, size), size), v;
                        if (shift >= 0)
                        {
                            if (!saturating) { r[i] = shift >= esize ? 0 : (ulong)(e << shift) & Mask(size); continue; }
                            // Saturates where the value shifted does not fit: any but zero from a shift by the width on
                            v = e == 0 ? 0 : shift >= esize ? (e < 0 ? Int128.MinValue : Int128.MaxValue) : e << shift;
                        }
                        else
                        {
                            int s = -shift;
                            // (by more than the value has bits: zero, or the sign; rounded, zero)
                            if (s > 65) v = rounding || e >= 0 ? 0 : -1;
                            else v = (e + (rounding ? (Int128)1 << (s - 1) : 0)) >> s;
                        }
                        r[i] = saturating ? Sat(v, esize, unsigned, ref sat) : (ulong)v & Mask(size);
                        break;
                    }
                case IoSqshlImm or IoUqshlImm or IoSqshluImm:
                    {
                        // (m: the shift, below the width)
                        Int128 e = op == IoUqshlImm ? Get(vn, i, size) : Signed(Get(vn, i, size), size);
                        r[i] = Sat(e << m, esize, op != IoSqshlImm, ref sat);
                        break;
                    }
                case <= IoSqrshrun:
                    {
                        // From elements of twice the width, shifted right by m (1 to the width), rounded or not
                        bool srcUnsigned = op is IoUqshrn or IoUqrshrn, rounding = op is IoSqrshrn or IoUqrshrn or IoSqrshrun;
                        bool dstUnsigned = op is IoUqshrn or IoUqrshrn or IoSqshrun or IoSqrshrun;
                        Int128 e = srcUnsigned ? Get(vn, i, size + 1) : Signed(Get(vn, i, size + 1), size + 1);
                        r[i] = Sat((e + (rounding ? (Int128)1 << (m - 1) : 0)) >> m, esize, dstUnsigned, ref sat);
                        break;
                    }
                case IoSqxtn or IoUqxtn or IoSqxtun:
                    {
                        Int128 e = op == IoUqxtn ? Get(vn, i, size + 1) : Signed(Get(vn, i, size + 1), size + 1);
                        r[i] = Sat(e, esize, op != IoSqxtn, ref sat);
                        break;
                    }
                case IoSqabs or IoSqneg:
                    {
                        Int128 e = Signed(Get(vn, i, size), size);
                        r[i] = Sat(op == IoSqabs ? Int128.Abs(e) : -e, esize, false, ref sat);
                        break;
                    }
                case IoSqdmulh or IoSqrdmulh:
                    {
                        Int128 p = 2 * Signed(Get(vn, i, size), size) * Signed(Get(vm, i, size), size);
                        if (op == IoSqrdmulh) p += (Int128)1 << (esize - 1);
                        r[i] = Sat(p >> esize, esize, false, ref sat);
                        break;
                    }
                default:
                    {
                        // SUQADD: Vd signed plus Vn unsigned, saturated as signed; USQADD: Vd unsigned plus Vn signed, as unsigned
                        bool toUnsigned = op == IoUsqadd;
                        Int128 acc = toUnsigned ? Get(vd, i, size) : Signed(Get(vd, i, size), size);
                        Int128 add = toUnsigned ? Signed(Get(vn, i, size), size) : Get(vn, i, size);
                        r[i] = Sat(acc + add, esize, toUnsigned, ref sat);
                        break;
                    }
            }
        }
        if (narrow && q) new Span<byte>(vd + 8, 8).Clear(); else new Span<byte>(vd, 16).Clear();
        int at = narrow && q ? 8 >> size : 0;
        for (int i = 0; i < lanes; i++)
            switch (size)
            {
                case 0: vd[at + i] = (byte)r[i]; break;
                case 1: ((ushort*)vd)[at + i] = (ushort)r[i]; break;
                case 2: ((uint*)vd)[at + i] = (uint)r[i]; break;
                default: ((ulong*)vd)[at + i] = r[i]; break;
            }
        if (sat) *(uint*)(regs + RFpsr) |= CpuEngine.FpsrQc;

        static ulong Get(byte* v, int i, int sz) => sz switch { 0 => v[i], 1 => ((ushort*)v)[i], 2 => ((uint*)v)[i], _ => ((ulong*)v)[i] };
        static Int128 Signed(ulong v, int sz) => sz switch { 0 => (sbyte)v, 1 => (short)v, 2 => (int)v, _ => (long)v };
        static ulong Mask(int sz) => sz == 3 ? ulong.MaxValue : (1UL << (8 << sz)) - 1;
        static ulong Sat(Int128 v, int bits, bool unsigned, ref bool sat)
        {
            Int128 lo = unsigned ? 0 : -((Int128)1 << (bits - 1)), hi = unsigned ? ((Int128)1 << bits) - 1 : ((Int128)1 << (bits - 1)) - 1;
            if (v < lo) { sat = true; v = lo; } else if (v > hi) { sat = true; v = hi; }
            return (ulong)v & (bits == 64 ? ulong.MaxValue : (1UL << bits) - 1);
        }
    }

    private void EmitLaneInt(int d, int n, int m, int how)
    {
        E(OpCodes.Ldarg_0); I4(d); I4(n); I4(m); I4(how);
        Call(s_laneInt);
    }

    /// <summary>SSHL, USHL, SRSHL, URSHL, SQSHL, UQSHL, SQRSHL, UQRSHL (by a register), SQDMULH, SQRDMULH.</summary>
    private bool IntShift3Same(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 11) & 31, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int op;
        if (opcode is >= 0b01000 and <= 0b01011)
        {
            // (the opcode's bit 0: saturating, bit 1: rounded)
            op = (u ? 1 : 0) | ((opcode & 2) != 0 ? 2 : 0) | ((opcode & 1) != 0 ? 4 : 0);
            // (SSHL, USHL, SRSHL, URSHL of a scalar: of a D register only)
            if (scalar ? (opcode & 1) == 0 && size != 3 : size == 3 && !q) return false;
        }
        else if (opcode == 0b10110)
        {
            op = u ? IoSqrdmulh : IoSqdmulh;
            if (size is not (1 or 2)) return false;
        }
        else return false;
        if (!emit) return true;
        EmitLaneInt(rd, rn, rm, op | size << 6 | (q && !scalar ? IntQ : 0) | (scalar ? IntScalar : 0));
        return true;
    }

    /// <summary>SQSHLU, SQSHL and UQSHL by an immediate, and SQSHRUN, SQRSHRUN, SQSHRN, UQSHRN, SQRSHRN, UQRSHRN.</summary>
    private bool IntShiftImmediate(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0;
        int immh = (int)(w >> 19) & 15, immhb = (int)(w >> 16) & 127, opcode = (int)(w >> 11) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (immh == 0) return false;
        int size = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)immh), esize = 8 << size;
        int op = (opcode, u) switch
        {
            (0b01100, true) => IoSqshluImm, (0b01110, false) => IoSqshlImm, (0b01110, true) => IoUqshlImm,
            (0b10000, true) => IoSqshrun, (0b10001, true) => IoSqrshrun,
            (0b10010, false) => IoSqshrn, (0b10010, true) => IoUqshrn, (0b10011, false) => IoSqrshrn, (0b10011, true) => IoUqrshrn,
            _ => -1,
        };
        if (op < 0) return false;
        bool narrow = op >= IoSqshrn;
        if (narrow ? size == 3 : !scalar && size == 3 && !q) return false;
        if (!emit) return true;
        // The shift: left by immh:immb less the width; right (narrowing, from twice the width) by twice the width less it
        int shift = narrow ? 2 * esize - immhb : immhb - esize;
        EmitLaneInt(rd, rn, shift, op | size << 6 | (q && !scalar ? IntQ : 0) | (scalar ? IntScalar : 0));
        return true;
    }

    /// <summary>SUQADD, USQADD, SQABS, SQNEG, SQXTUN, SQXTN, UQXTN.</summary>
    private bool IntSat2Misc(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int op = (opcode, u) switch
        {
            (0b00011, false) => IoSuqadd, (0b00011, true) => IoUsqadd, (0b00111, false) => IoSqabs, (0b00111, true) => IoSqneg,
            (0b10010, true) => IoSqxtun, (0b10100, false) => IoSqxtn, (0b10100, true) => IoUqxtn,
            _ => -1,
        };
        if (op < 0) return false;
        bool narrow = op >= IoSqxtn && op <= IoSqxtun;
        if (narrow ? size == 3 : !scalar && size == 3 && !q) return false;
        if (!emit) return true;
        EmitLaneInt(rd, rn, 0, op | size << 6 | (q && !scalar ? IntQ : 0) | (scalar ? IntScalar : 0));
        return true;
    }
}
