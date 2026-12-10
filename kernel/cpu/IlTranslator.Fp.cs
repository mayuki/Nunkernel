// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;

namespace Nunkernel.GuestCpu;

// FP arithmetic beyond FADD, FSUB, FMUL, FDIV and the fused ones (IlTranslator.Simd.cs): the scalar one-source and
// two-source instructions (FABS, FNEG, FSQRT, FCVT between singles and doubles, FRINT*, FMAX, FMIN, FMAXNM, FMINNM,
// FNMUL), FCSEL and FCCMP, and of vectors the lane-wise arithmetic, compares, conversions and roundings, by an
// element too, pairwise and across the lanes, with their scalar forms. As there, an operation is made only where
// the flags it raises can be had exactly (no NaN, no overflow, no underflow, no invalid operation, inexact by an
// exact test) and FPCR is the default; the rest is the interpreter's. A vector's lanes are made all or none: where
// one cannot be, the whole instruction is the interpreter's (nothing written; the IXC of lanes before it raised,
// which the interpreter raises for them too). FABS and FNEG raise nothing and are the sign bit alone.
internal sealed unsafe partial class IlTranslator
{
    // The operations of LaneFp
    private const int FoMul = 0, FoDiv = 1, FoAdd = 2, FoSub = 3, FoAbd = 4, FoMax = 5, FoMin = 6, FoMla = 7, FoMls = 8, FoNmul = 9,
        FoCmEq = 10, FoCmGe = 11, FoCmGt = 12, FoAcGe = 13, FoAcGt = 14,
        FoSqrt = 16, FoRint = 17, FoCvtS = 18, FoCvtU = 19, FoScvtf = 20, FoUcvtf = 21,
        FoCmEq0 = 22, FoCmGe0 = 23, FoCmGt0 = 24, FoCmLe0 = 25, FoCmLt0 = 26, FoWiden = 27, FoNarrow = 28;
    // how: the operation (bits 0 to 5), doubles (6), Q (7), a scalar (8), pairwise (9), by an element (10) of an index
    // (11, 12), a rounding (13 to 15: RoundN, RoundP, RoundM, RoundZ, RoundA, RoundX, RoundI), the upper half (16),
    // across the lanes (17)
    private const int FpDbl = 1 << 6, FpQ = 1 << 7, FpScalar = 1 << 8, FpPairwise = 1 << 9, FpByElement = 1 << 10, FpUpper = 1 << 16, FpAcross = 1 << 17;
    private const int RoundN = 0, RoundP = 1, RoundM = 2, RoundZ = 3, RoundA = 4, RoundX = 5, RoundI = 6;

    private static readonly MethodInfo s_laneFp = typeof(IlTranslator).GetMethod(nameof(LaneFp), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>The lane-wise operation of how on Vn and Vm (and Vd, for FMLA and FMLS) into Vd; false: not made, nothing written.</summary>
    private static bool LaneFp(byte* regs, int d, int n, int m, int how)
    {
        int op = how & 63, mode = (how >> 13) & 7, index = (how >> 11) & 3;
        bool dbl = (how & FpDbl) != 0, q = (how & FpQ) != 0, scalar = (how & FpScalar) != 0, pairwise = (how & FpPairwise) != 0;
        bool byElement = (how & FpByElement) != 0, upper = (how & FpUpper) != 0, across = (how & FpAcross) != 0;
        byte* vn = regs + RV + 16 * n, vm = regs + RV + 16 * m, vd = regs + RV + 16 * d;
        Span<ulong> r = stackalloc ulong[4];
        if (op is FoWiden or FoNarrow)
        {
            // FCVTL (from singles, the lower half or, 2, the upper) and FCVTN (into the lower half, the upper zero,
            // or, 2, into the upper, the lower kept), and FCVT of a scalar
            int count = scalar ? 1 : 2;
            for (int i = 0; i < count; i++)
            {
                if (op == FoWiden)
                {
                    float f = ((float*)vn)[(upper ? 2 : 0) + i];
                    if (float.IsNaN(f)) return false;
                    r[i] = BitConverter.DoubleToUInt64Bits(f);
                }
                else
                {
                    double x = ((double*)vn)[i];
                    if (double.IsNaN(x)) return false;
                    float f = (float)x;
                    if (float.IsInfinity(f) && !double.IsInfinity(x)) return false;
                    if (f == 0 ? x != 0 : !double.IsInfinity(x) && MathF.Abs(f) < SingleMinNormal) return false;
                    if (f != x) *(uint*)(regs + RFpsr) |= FpsrIxc;
                    r[i] = BitConverter.SingleToUInt32Bits(f);
                }
            }
            if (op == FoWiden) { new Span<byte>(vd, 16).Clear(); for (int i = 0; i < count; i++) ((ulong*)vd)[i] = r[i]; }
            else
            {
                if (upper) new Span<byte>(vd + 8, 8).Clear(); else new Span<byte>(vd, 16).Clear();
                for (int i = 0; i < count; i++) ((uint*)vd)[(upper ? 2 : 0) + i] = (uint)r[i];
            }
            return true;
        }
        int lanes = scalar || across ? 1 : (q ? 16 : 8) >> (dbl ? 3 : 2);
        if (across)
        {
            // FMAXV, FMINV, FMAXNMV, FMINNMV of four singles, as pairs of pairs
            if (!One(op, 0, false, Lane(vn, 0), Lane(vn, 1), 0, regs, out ulong lo) || !One(op, 0, false, Lane(vn, 2), Lane(vn, 3), 0, regs, out ulong hi)
                || !One(op, 0, false, lo, hi, 0, regs, out r[0])) return false;
        }
        else
            for (int i = 0; i < lanes; i++)
            {
                ulong a, b;
                if (pairwise && scalar) { a = Lane(vn, 0); b = Lane(vn, 1); }
                else if (pairwise)
                {
                    int half = lanes / 2;
                    byte* v = i < half ? vn : vm;
                    int k = 2 * (i < half ? i : i - half);
                    a = Lane(v, k); b = Lane(v, k + 1);
                }
                else { a = Lane(vn, i); b = Lane(vm, byElement ? index : i); }
                if (!One(op, mode, dbl, a, b, Lane(vd, i), regs, out r[i])) return false;
            }
        new Span<byte>(vd, 16).Clear();
        for (int i = 0; i < lanes; i++)
            if (dbl) ((ulong*)vd)[i] = r[i]; else ((uint*)vd)[i] = (uint)r[i];
        return true;

        ulong Lane(byte* v, int i) => dbl ? ((ulong*)v)[i] : ((uint*)v)[i];
    }

    /// <summary>One lane of <see cref="LaneFp"/>: a and b the operands, c the accumulator; false: not made.</summary>
    private static bool One(int op, int mode, bool dbl, ulong a, ulong b, ulong c, byte* regs, out ulong r)
    {
        r = 0;
        ulong sign = dbl ? 1UL << 63 : 1UL << 31, ones = dbl ? ulong.MaxValue : 0xFFFFFFFFUL;
        int how = dbl ? 4 : 0;
        switch (op)
        {
            case FoMul or FoDiv or FoAdd or FoSub:
                r = Arith(a, b, op | how, regs);
                return r != NotMade;
            case FoAbd or FoNmul:
                r = Arith(a, b, (op == FoAbd ? FoSub : FoMul) | how, regs);
                if (r == NotMade) return false;
                r = op == FoAbd ? r & ~sign : r ^ sign;
                return true;
            case FoMla or FoMls:
                r = Fused(a, b, c, (op == FoMls ? 1 : 0) | how, regs);
                return r != NotMade;
            case FoScvtf or FoUcvtf:
                {
                    // From an integer of the element's width, rounded to nearest
                    ulong v = dbl ? a : op == FoScvtf ? (ulong)(long)(int)(uint)a : (uint)a;
                    r = IntToFpBits(v, op == FoUcvtf, dbl, out bool inexact);
                    if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
                    return true;
                }
        }
        double x = dbl ? BitConverter.UInt64BitsToDouble(a) : BitConverter.UInt32BitsToSingle((uint)a);
        double y = dbl ? BitConverter.UInt64BitsToDouble(b) : BitConverter.UInt32BitsToSingle((uint)b);
        if (double.IsNaN(x)) return false;
        switch (op)
        {
            case FoMax or FoMin:
                // (FMAXNM and FMINNM too: they differ for a NaN alone, which is not made; +0 is the larger zero)
                if (double.IsNaN(y)) return false;
                r = Bits(op == FoMax ? Math.Max(x, y) : Math.Min(x, y), dbl);
                return true;
            case FoCmEq or FoCmGe or FoCmGt or FoAcGe or FoAcGt:
                if (double.IsNaN(y)) return false;
                r = op switch
                {
                    FoCmEq => x == y, FoCmGe => x >= y, FoCmGt => x > y, FoAcGe => Math.Abs(x) >= Math.Abs(y), _ => Math.Abs(x) > Math.Abs(y),
                } ? ones : 0;
                return true;
            case FoCmEq0 or FoCmGe0 or FoCmGt0 or FoCmLe0 or FoCmLt0:
                r = op switch { FoCmEq0 => x == 0, FoCmGe0 => x >= 0, FoCmGt0 => x > 0, FoCmLe0 => x <= 0, _ => x < 0 } ? ones : 0;
                return true;
            case FoSqrt:
                {
                    if (x == 0 || double.IsPositiveInfinity(x)) { r = a; return true; }
                    // (far enough from tiny that the square's remainder is exact as a fused multiply-add gives it)
                    if (x < 0 || x < (dbl ? SafeDouble : SafeSingle)) return false;
                    bool inexact;
                    if (dbl) { double s = Math.Sqrt(x); inexact = Math.FusedMultiplyAdd(s, s, -x) != 0; r = BitConverter.DoubleToUInt64Bits(s); }
                    else { float fx = (float)x, s = MathF.Sqrt(fx); inexact = MathF.FusedMultiplyAdd(s, s, -fx) != 0; r = BitConverter.SingleToUInt32Bits(s); }
                    if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
                    return true;
                }
            case FoRint:
                {
                    // To an integral value: FRINTX raises IXC where that is another value, the others raise nothing
                    if (double.IsInfinity(x)) { r = a; return true; }
                    double t = RoundBy(x, mode);
                    if (mode == RoundX && t != x) *(uint*)(regs + RFpsr) |= FpsrIxc;
                    r = Bits(t, dbl);
                    return true;
                }
            case FoCvtS or FoCvtU:
                {
                    // To an integer of the element's width (the range's end and IOC, out of it: not made)
                    if (double.IsInfinity(x)) return false;
                    double t = RoundBy(x, mode);
                    bool unsigned = op == FoCvtU;
                    double low = unsigned ? 0 : dbl ? -9223372036854775808.0 : -2147483648.0;
                    double high = unsigned ? (dbl ? 18446744073709551616.0 : 4294967296.0) : (dbl ? 9223372036854775808.0 : 2147483648.0);
                    if (t < low || t >= high) return false;
                    if (t != x) *(uint*)(regs + RFpsr) |= FpsrIxc;
                    r = (unsigned ? (ulong)t : (ulong)(long)t) & ones;
                    return true;
                }
        }
        return false;

        static ulong Bits(double v, bool dbl) => dbl ? BitConverter.DoubleToUInt64Bits(v) : BitConverter.SingleToUInt32Bits((float)v);
    }

    /// <summary>x to an integral value by the rounding (RoundN and RoundX, RoundI with FPCR's default: to nearest, ties to even).</summary>
    private static double RoundBy(double x, int mode)
    {
        switch (mode)
        {
            case RoundP: return Math.Ceiling(x);
            case RoundM: return Math.Floor(x);
            case RoundZ: return Math.Truncate(x);
            case RoundA:
                {
                    // Ties away from zero (the difference from the truncation is exact)
                    double t = Math.Truncate(x);
                    return Math.Abs(x - t) >= 0.5 ? t + Math.CopySign(1.0, x) : t;
                }
            default: return Math.Round(x, MidpointRounding.ToEven);
        }
    }

    /// <summary>The lane-wise operation, by the helper: to the interpreter where it is not made, or FPCR is not the default.</summary>
    private void EmitLaneFp(int d, int n, int m, int how)
    {
        Label back = HandBack();
        RAddr(RFpcr); E(OpCodes.Ldind_U4); I4(CpuEngine.FpcrMask); E(OpCodes.And); E(OpCodes.Brtrue, back);
        E(OpCodes.Ldarg_0); I4(d); I4(n); I4(m); I4(how);
        Call(s_laneFp);
        E(OpCodes.Brfalse, back);
    }

    /// <summary>FABS (clear) or FNEG (flip) of the sign bit of every element of Vn: nothing raised, NaNs too.</summary>
    private void SignBits(int d, int n, bool dbl, bool q, bool scalar, bool negate)
    {
        ulong sign = dbl ? 1UL << 63 : 0x8000000080000000UL;
        if (scalar)
        {
            LdElem(n, dbl ? 3 : 2, 0); I8(dbl ? long.MinValue : 0x80000000L);
            if (negate) E(OpCodes.Xor); else { E(OpCodes.Not); E(OpCodes.And); }
            St(T1);
            StVec(d, T1, null);
            return;
        }
        RAddr(Vreg(d));
        LdV(n, typeof(ulong)); VConst(Elements(3, sign), typeof(ulong));
        Call(VOp(negate ? nameof(Vector128.Xor) : nameof(Vector128.AndNot), typeof(ulong), 2));
        StV(d, typeof(ulong), q);
    }

    // ---- scalar: one source, two sources, FCSEL, FCCMP ----

    private bool FpOneSource(uint w, bool emit)
    {
        bool dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 15) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int mode = opcode switch { 8 => RoundN, 9 => RoundP, 10 => RoundM, 11 => RoundZ, 12 => RoundA, 14 => RoundX, 15 => RoundI, _ => -1 };
        bool cvt = opcode == (dbl ? 4 : 5); // FCVT: a double to a single, a single to a double
        if (opcode is not (1 or 2 or 3) && mode < 0 && !cvt) return false;
        if (!emit) return true;
        if (opcode is 1 or 2) { SignBits(rd, rn, dbl, false, true, opcode == 2); return true; }
        if (cvt) { EmitLaneFp(rd, rn, rn, (dbl ? FoNarrow : FoWiden) | FpScalar); return true; }
        EmitLaneFp(rd, rn, rn, (opcode == 3 ? FoSqrt : FoRint) | (dbl ? FpDbl : 0) | FpScalar | (Math.Max(mode, 0) << 13));
        return true;
    }

    private bool FpTwoSource(uint w, bool emit)
    {
        int opcode = (int)(w >> 12) & 15;
        // FMAX, FMIN, FMAXNM, FMINNM, FNMUL
        if (opcode is < 4 or > 8) return false;
        if (!emit) return true;
        bool dbl = ((w >> 22) & 1) != 0;
        int op = opcode switch { 4 or 6 => FoMax, 5 or 7 => FoMin, _ => FoNmul };
        EmitLaneFp((int)w & 31, (int)(w >> 5) & 31, (int)(w >> 16) & 31, op | (dbl ? FpDbl : 0) | FpScalar);
        return true;
    }

    /// <summary>FCSEL: Fn where the condition holds, else Fm (the rest of the register zero).</summary>
    private bool Fcsel(uint w, bool emit)
    {
        if (!emit) return true;
        bool dbl = ((w >> 22) & 1) != 0;
        int rm = (int)(w >> 16) & 31, cond = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        Label take = il.DefineLabel(), done = il.DefineLabel();
        Cond(cond, take);
        LdElem(rm, dbl ? 3 : 2, 0); St(T1); E(OpCodes.Br, done);
        il.MarkLabel(take);
        LdElem(rn, dbl ? 3 : 2, 0); St(T1);
        il.MarkLabel(done);
        StVec(rd, T1, null);
        return true;
    }

    /// <summary>FCCMP, FCCMPE: NZCV the compare's where the condition holds, else the immediate.</summary>
    private bool Fccmp(uint w, bool emit)
    {
        if (!emit) return true;
        bool dbl = ((w >> 22) & 1) != 0, signaling = ((w >> 4) & 1) != 0;
        int rm = (int)(w >> 16) & 31, cond = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, nzcv = (int)w & 15;
        // (with FZ a denormal compares as zero and raises IDC: the interpreter's)
        Label flush = HandBack();
        RAddr(RFpcr); E(OpCodes.Ldind_U4); I4(FpcrFz); E(OpCodes.And); E(OpCodes.Brtrue, flush);
        Label take = il.DefineLabel(), done = il.DefineLabel();
        Cond(cond, take);
        I4(nzcv); St(Fv); E(OpCodes.Br, done);
        il.MarkLabel(take);
        LdElem(rn, dbl ? 3 : 2, 0); LdElem(rm, dbl ? 3 : 2, 0);
        I4((dbl ? 1 : 0) | (signaling ? 2 : 0));
        E(OpCodes.Ldarg_0);
        Call(s_compare);
        St(Fv);
        il.MarkLabel(done);
        _fk = FK.Value;
        return true;
    }

    // ---- vectors and their scalar forms ----

    private bool Fp3Same(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0, a = ((w >> 23) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 11) & 31, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (opcode < 0b11000 || (!scalar && dbl && !q)) return false;
        (int Op, bool Pairwise)? what = (u, opcode, a) switch
        {
            (false, 0b11000, false) or (false, 0b11110, false) => (FoMax, false),   // FMAXNM, FMAX
            (false, 0b11000, true) or (false, 0b11110, true) => (FoMin, false),     // FMINNM, FMIN
            (false, 0b11001, false) => (FoMla, false),
            (false, 0b11001, true) => (FoMls, false),
            (false, 0b11010, false) => (FoAdd, false),
            (false, 0b11010, true) => (FoSub, false),
            (false, 0b11011, false) or (true, 0b11011, false) => (FoMul, false),    // FMULX (for what is made, FMUL), FMUL
            (false, 0b11100, false) => (FoCmEq, false),
            (true, 0b11000, false) or (true, 0b11110, false) => (FoMax, true),      // FMAXNMP, FMAXP
            (true, 0b11000, true) or (true, 0b11110, true) => (FoMin, true),        // FMINNMP, FMINP
            (true, 0b11010, false) => (FoAdd, true),                                // FADDP
            (true, 0b11010, true) => (FoAbd, false),
            (true, 0b11100, false) => (FoCmGe, false),
            (true, 0b11100, true) => (FoCmGt, false),
            (true, 0b11101, false) => (FoAcGe, false),
            (true, 0b11101, true) => (FoAcGt, false),
            (true, 0b11111, false) => (FoDiv, false),
            _ => null,
        };
        if (what is not var (op, pairwise)) return false;
        // The scalar forms: FMULX, the compares, FABD
        if (scalar && (pairwise || op is not (FoMul or FoCmEq or FoCmGe or FoCmGt or FoAcGe or FoAcGt or FoAbd) || (op == FoMul && u))) return false;
        if (!emit) return true;
        EmitLaneFp(rd, rn, rm, op | (dbl ? FpDbl : 0) | (q ? FpQ : 0) | (scalar ? FpScalar : 0) | (pairwise ? FpPairwise : 0));
        return true;
    }

    private bool Fp2Misc(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0, a = ((w >> 23) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (!a && opcode is 0b10110 or 0b10111 && !u)
        {
            // FCVTN, FCVTL (and their 2): between doubles and singles (sz: doubles)
            if (scalar || !dbl) return false;
            if (!emit) return true;
            EmitLaneFp(rd, rn, rn, (opcode == 0b10110 ? FoNarrow : FoWiden) | (q ? FpUpper : 0));
            return true;
        }
        if (!scalar && dbl && !q) return false;
        int op = -1, mode = 0;
        bool vectorOnly = false;
        switch (a, opcode, u)
        {
            case (false, 0b11000, false): op = FoRint; mode = RoundN; vectorOnly = true; break;
            case (false, 0b11000, true): op = FoRint; mode = RoundA; vectorOnly = true; break;
            case (false, 0b11001, false): op = FoRint; mode = RoundM; vectorOnly = true; break;
            case (false, 0b11001, true): op = FoRint; mode = RoundX; vectorOnly = true; break;
            case (true, 0b11000, false): op = FoRint; mode = RoundP; vectorOnly = true; break;
            case (true, 0b11001, false): op = FoRint; mode = RoundZ; vectorOnly = true; break;
            case (true, 0b11001, true): op = FoRint; mode = RoundI; vectorOnly = true; break;
            case (false, 0b11010, _): op = u ? FoCvtU : FoCvtS; mode = RoundN; break;
            case (false, 0b11011, _): op = u ? FoCvtU : FoCvtS; mode = RoundM; break;
            case (false, 0b11100, _): op = u ? FoCvtU : FoCvtS; mode = RoundA; break;
            case (true, 0b11010, _): op = u ? FoCvtU : FoCvtS; mode = RoundP; break;
            case (true, 0b11011, _): op = u ? FoCvtU : FoCvtS; mode = RoundZ; break;
            case (false, 0b11101, _): op = u ? FoUcvtf : FoScvtf; break;
            case (true, 0b01100, _): op = u ? FoCmGe0 : FoCmGt0; break;
            case (true, 0b01101, _): op = u ? FoCmLe0 : FoCmEq0; break;
            case (true, 0b01110, false): op = FoCmLt0; break;
            case (true, 0b01111, _): vectorOnly = true; break;                       // FABS, FNEG
            case (true, 0b11111, true): op = FoSqrt; vectorOnly = true; break;
            default: return false;
        }
        if (scalar && vectorOnly) return false;
        if (!emit) return true;
        if (op < 0) { SignBits(rd, rn, dbl, q, false, u); return true; }
        EmitLaneFp(rd, rn, rn, op | (dbl ? FpDbl : 0) | (q ? FpQ : 0) | (scalar ? FpScalar : 0) | (mode << 13));
        return true;
    }

    /// <summary>FMLA, FMLS, FMUL, FMULX by an element (vector and scalar).</summary>
    private bool FpByIndex(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 12) & 15, h = (int)(w >> 11) & 1, l = (int)(w >> 21) & 1, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (((w >> 23) & 1) == 0 || (dbl && l != 0) || (!scalar && dbl && !q)) return false;
        int op = (opcode, u) switch { (0b0001, false) => FoMla, (0b0101, false) => FoMls, (0b1001, _) => FoMul, _ => -1 };
        if (op < 0) return false;
        if (!emit) return true;
        int index = dbl ? h : h << 1 | l;
        EmitLaneFp(rd, rn, rm, op | (dbl ? FpDbl : 0) | (q ? FpQ : 0) | (scalar ? FpScalar : 0) | FpByElement | index << 11);
        return true;
    }

    /// <summary>FADDP, FMAXP, FMINP, FMAXNMP, FMINNMP of a scalar: the two elements of Vn.</summary>
    private bool FpPairwiseScalar(uint w, bool emit)
    {
        bool a = ((w >> 23) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 12) & 31;
        if (((w >> 29) & 1) == 0) return false; // (the half-precision ones)
        int op = (opcode, a) switch { (0b01101, false) => FoAdd, (0b01100, false) or (0b01111, false) => FoMax, (0b01100, true) or (0b01111, true) => FoMin, _ => -1 };
        if (op < 0) return false;
        if (!emit) return true;
        EmitLaneFp((int)w & 31, (int)(w >> 5) & 31, 0, op | (dbl ? FpDbl : 0) | FpScalar | FpPairwise);
        return true;
    }

    /// <summary>FMAXV, FMINV, FMAXNMV, FMINNMV of four singles.</summary>
    private bool FpAcrossLanes(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, a = ((w >> 23) & 1) != 0;
        int opcode = (int)(w >> 12) & 31;
        if (((w >> 29) & 1) == 0 || !q || ((w >> 22) & 1) != 0 || opcode is not (0b01100 or 0b01111)) return false;
        if (!emit) return true;
        EmitLaneFp((int)w & 31, (int)(w >> 5) & 31, 0, (a ? FoMin : FoMax) | FpAcross);
        return true;
    }
}
