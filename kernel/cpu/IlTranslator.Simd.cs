// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Nunkernel.GuestCpu;

// FP and SIMD registers: what moves data between them and to and from the general ones, FP compares and the
// conversions between integers and FP values. They live in the register file (V0..V31 from RV); NZCV and FPSR as
// ever. The arithmetic of FP and vectors is the interpreter's here.
internal sealed unsafe partial class IlTranslator
{
    private const int FpcrFz = 1 << 24, FpcrRMode = 3 << 22, FpsrIoc = 1, FpsrIxc = 1 << 4;

    private bool Vector(uint w, bool emit)
    {
        if ((w & 0x7F20FC00) == 0x1E200000) return FpInteger(w, emit);
        if ((w & 0xFFBFFC00) == 0x1E204000)
        {
            // FMOV (register), S or D: the rest of the register zero
            if (!emit) return true;
            bool d = ((w >> 22) & 1) != 0;
            int rn = (int)(w >> 5) & 31, rd = (int)w & 31;
            LdElem(rn, d ? 3 : 2, 0); St(T1);
            StVec(rd, T1, null);
            return true;
        }
        if ((w & 0xFFA01FE0) == 0x1E201000)
        {
            // FMOV (scalar, immediate)
            if (!emit) return true;
            bool d = ((w >> 22) & 1) != 0;
            int imm8 = (int)(w >> 13) & 0xFF, rd = (int)w & 31;
            I8((long)FpImm(imm8, d)); St(T1);
            StVec(rd, T1, null);
            return true;
        }
        if ((w & 0xFFA0FC07) == 0x1E202000) return Fcmp(w, emit);
        if ((w & 0xFFA00C00) == 0x1E200800 && ((w >> 12) & 15) <= 3) return FpArith(w, emit);
        if ((w & 0xFFA00C00) == 0x1E200800) return FpTwoSource(w, emit);
        if ((w & 0xFFA07C00) == 0x1E204000) return FpOneSource(w, emit);
        if ((w & 0xFFA00C00) == 0x1E200C00) return Fcsel(w, emit);
        if ((w & 0xFFA00C00) == 0x1E200400) return Fccmp(w, emit);
        if ((w & 0xFF800000) == 0x1F000000) return FpFused(w, emit);
        if ((w & 0x9F20DC00) == 0x0E200C00 || (w & 0xDF20DC00) == 0x5E200C00) return SaturatingAddSub(w, emit);
        if ((w & 0x9FE08400) == 0x0E000400) return Copy(w, emit);
        if ((w & 0xFFE0FC00) == 0x5E000400 && ((w >> 16) & 15) != 0)
        {
            // DUP (element) of a scalar (MOV Bd, Vn.B[i] and its kin): the element, the rest of the register zero
            if (!emit) return true;
            int imm5 = (int)(w >> 16) & 31, size = System.Numerics.BitOperations.TrailingZeroCount(imm5);
            LdElem((int)(w >> 5) & 31, size, imm5 >> (size + 1)); St(T1);
            StVec((int)w & 31, T1, null);
            return true;
        }
        if (Crypto(w, emit)) return true;
        if ((w & 0x9FF80C00) == 0x0F000400) return ModifiedImmediate(w, emit);
        if ((w & 0x9F20FC00) == 0x0E201C00) return VectorLogic(w, emit);
        return AdvSimd(w, emit);
    }

    // ---- the register file's FP and SIMD registers ----

    /// <summary>Pushes an element of Vn (of 1 &lt;&lt; size bytes, the index-th) zero-extended to 64 bits.</summary>
    private void LdElem(int n, int size, int index)
    {
        RAddr(Vreg(n) + (index << size));
        E(size switch { 0 => OpCodes.Ldind_U1, 1 => OpCodes.Ldind_U2, 2 => OpCodes.Ldind_U4, _ => OpCodes.Ldind_I8 });
        if (size < 3) E(OpCodes.Conv_U8);
    }

    /// <summary>An element of Vd from the 64-bit local, the rest of the register as it is.</summary>
    private void StElem(int d, int size, int index, LocalBuilder value)
    {
        RAddr(Vreg(d) + (index << size)); Ld(value);
        if (size < 3) E(OpCodes.Conv_U4);
        E(size switch { 0 => OpCodes.Stind_I1, 1 => OpCodes.Stind_I2, 2 => OpCodes.Stind_I4, _ => OpCodes.Stind_I8 });
    }

    /// <summary>Vd = the two 64-bit halves in the locals (high null: zero).</summary>
    private void StVec(int d, LocalBuilder low, LocalBuilder? high)
    {
        RAddr(Vreg(d)); Ld(low); E(OpCodes.Stind_I8);
        RAddr(Vreg(d) + 8); if (high is null) I8(0); else Ld(high); E(OpCodes.Stind_I8);
    }

    private static ulong Replicate(ulong value, int size) => size switch
    {
        0 => (value & 0xFF) * 0x0101010101010101,
        1 => (value & 0xFFFF) * 0x0001000100010001,
        2 => (value & 0xFFFFFFFF) * 0x0000000100000001,
        _ => value,
    };

    /// <summary>The 64 bits on the stack, the element of 1 &lt;&lt; size bytes at its bottom repeated through them.</summary>
    private void ReplicateTop(int size)
    {
        if (size == 3) return;
        I8(size switch { 0 => 0xFF, 1 => 0xFFFF, _ => 0xFFFFFFFF }); E(OpCodes.And);
        I8(size switch { 0 => 0x0101010101010101, 1 => 0x0001000100010001, _ => 0x0000000100000001 }); E(OpCodes.Mul);
    }

    /// <summary>VFPExpandImm: an FP immediate of FMOV as the bits of a single or a double.</summary>
    internal static ulong FpImm(int imm8, bool dbl)
    {
        ulong sign = (ulong)(imm8 >> 7) & 1, b6 = (ulong)(imm8 >> 6) & 1, low = (ulong)imm8 & 0x3F;
        if (dbl) return sign << 63 | (b6 ^ 1) << 62 | (b6 != 0 ? 0xFFUL : 0) << 54 | low << 48;
        return sign << 31 | (b6 ^ 1) << 30 | (b6 != 0 ? 0x1FUL : 0) << 25 | low << 19;
    }

    // ---- between general and FP registers ----

    private bool FpInteger(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0;
        int type = (int)(w >> 22) & 3, rmode = (int)(w >> 19) & 3, opcode = (int)(w >> 16) & 7, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rmode == 0 && opcode is 6 or 7 && (sf ? type == 1 : type == 0) || rmode == 1 && opcode is 6 or 7 && sf && type == 2)
        {
            // FMOV: Wd, Sn; Sn, Wd; Xd, Dn; Dn, Xd; Xd, Vn.D[1]; Vd.D[1], Xn
            if (!emit) return true;
            bool upper = type == 2;
            if (opcode == 6) { LdElem(rn, sf ? 3 : 2, upper ? 1 : 0); StX(rd); return true; }
            LdX(rn); if (!sf) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
            St(T1);
            if (upper) StElem(rd, 3, 1, T1); else StVec(rd, T1, null);
            return true;
        }
        if (type > 1) return false;
        bool dbl = type == 1;
        if (rmode == 0 && opcode is 2 or 3)
        {
            // SCVTF, UCVTF: from 32 or 64 bits to either, rounded to nearest once
            bool unsigned = opcode == 3;
            if (!emit) return true;
            Label rounding = HandBack();
            RAddr(RFpcr); E(OpCodes.Ldind_U4); I4(FpcrRMode); E(OpCodes.And); E(OpCodes.Brtrue, rounding);
            LdX(rn);
            if (!sf) { E(unsigned ? OpCodes.Conv_U4 : OpCodes.Conv_I4); E(unsigned ? OpCodes.Conv_U8 : OpCodes.Conv_I8); }
            I4((dbl ? 1 : 0) | (unsigned ? 2 : 0));
            E(OpCodes.Ldarg_0);
            Call(s_intToFp);
            St(T1);
            StVec(rd, T1, null);
            return true;
        }
        if (opcode is 0 or 1 || (rmode == 0 && opcode is 4 or 5))
        {
            // FCVTNS, FCVTPS, FCVTMS, FCVTZS, FCVTAS and their U: by the rounding, at the ends of the range the
            // range's end and IOC, inexact IXC
            if (!emit) return true;
            int mode = rmode switch { 0 => opcode >= 4 ? RoundA : RoundN, 1 => RoundP, 2 => RoundM, _ => RoundZ };
            Label flush = HandBack();
            RAddr(RFpcr); E(OpCodes.Ldind_U4); I4(FpcrFz); E(OpCodes.And); E(OpCodes.Brtrue, flush);
            LdElem(rn, dbl ? 3 : 2, 0);
            I4((dbl ? 1 : 0) | ((opcode & 1) == 1 ? 2 : 0) | (sf ? 4 : 0) | mode << 3);
            E(OpCodes.Ldarg_0);
            Call(s_toInteger);
            StX(rd);
            return true;
        }
        return false;
    }

    private static readonly MethodInfo s_intToFp = typeof(IlTranslator).GetMethod(nameof(IntToFp), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_toInteger = typeof(IlTranslator).GetMethod(nameof(ToInteger), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_compare = typeof(IlTranslator).GetMethod(nameof(Compare), BindingFlags.NonPublic | BindingFlags.Static, [typeof(ulong), typeof(ulong), typeof(int), typeof(byte*)])!;

    /// <summary>SCVTF, UCVTF: the integer (how bit 1: unsigned) to a double (bit 0) or a single, IXC where inexact.</summary>
    internal static ulong IntToFp(ulong value, int how, byte* regs)
    {
        ulong bits = IntToFpBits(value, (how & 2) != 0, (how & 1) != 0, out bool inexact);
        if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
        return bits;
    }

    /// <summary>
    /// An integer of 64 bits to a double or a single, rounded to nearest once: the host's conversion of a signed one
    /// rounds once, and an unsigned one from 2^63 on is half of it (its last bit kept as a sticky one) doubled.
    /// </summary>
    private static ulong IntToFpBits(ulong value, bool unsigned, bool dbl, out bool inexact)
    {
        Int128 exact = unsigned ? value : (long)value;
        bool big = unsigned && value >= 1UL << 63;
        long half = (long)((value >> 1) | (value & 1));
        if (dbl)
        {
            double d = big ? 2.0 * half : (long)value;
            inexact = (Int128)d != exact;
            return BitConverter.DoubleToUInt64Bits(d);
        }
        float f = big ? 2.0f * half : (long)value;
        inexact = (Int128)f != exact;
        return BitConverter.SingleToUInt32Bits(f);
    }

    /// <summary>FCVT*S and FCVT*U; how: bit 0 the source a double, bit 1 unsigned, bit 2 to 64 bits, bits 3 to 5 the rounding.</summary>
    internal static ulong ToInteger(ulong bits, int how, byte* regs)
    {
        double d = (how & 1) != 0 ? BitConverter.UInt64BitsToDouble(bits) : BitConverter.UInt32BitsToSingle((uint)bits);
        bool unsigned = (how & 2) != 0, wide = (how & 4) != 0;
        double low = unsigned ? 0 : wide ? -9223372036854775808.0 : -2147483648.0;
        double high = unsigned ? (wide ? 18446744073709551616.0 : 4294967296.0) : (wide ? 9223372036854775808.0 : 2147483648.0);
        ulong result;
        if (double.IsNaN(d)) { *(uint*)(regs + RFpsr) |= FpsrIoc; return 0; }
        double t = RoundBy(d, (how >> 3) & 7);
        if (t < low || t >= high)
        {
            *(uint*)(regs + RFpsr) |= FpsrIoc;
            result = t < low ? (unsigned ? 0UL : wide ? 0x8000000000000000UL : 0x80000000UL) : unsigned ? (wide ? ulong.MaxValue : 0xFFFFFFFFUL) : (wide ? 0x7FFFFFFFFFFFFFFFUL : 0x7FFFFFFFUL);
            return result;
        }
        if (t != d) *(uint*)(regs + RFpsr) |= FpsrIxc;
        result = unsigned ? (ulong)t : (ulong)(long)t;
        return wide ? result : result & 0xFFFFFFFF;
    }

    /// <summary>FCMP and FCMPE: NZCV (four bits); IOC for a signaling NaN, or for any NaN with how's bit 1 (FCMPE). Bit 0 of how: doubles.</summary>
    internal static int Compare(ulong a, ulong b, int how, byte* regs)
    {
        bool dbl = (how & 1) != 0;
        double x = dbl ? BitConverter.UInt64BitsToDouble(a) : BitConverter.UInt32BitsToSingle((uint)a);
        double y = dbl ? BitConverter.UInt64BitsToDouble(b) : BitConverter.UInt32BitsToSingle((uint)b);
        if (double.IsNaN(x) || double.IsNaN(y))
        {
            if ((how & 2) != 0 || Signaling(a, dbl) || Signaling(b, dbl)) *(uint*)(regs + RFpsr) |= FpsrIoc;
            return 0b0011;
        }
        return x == y ? 0b0110 : x < y ? 0b1000 : 0b0010;

        static bool Signaling(ulong v, bool dbl) => dbl
            ? (v & 0x7FF8000000000000) == 0x7FF0000000000000 && (v & 0x000FFFFFFFFFFFFF) != 0
            : (v & 0x7FC00000) == 0x7F800000 && (v & 0x007FFFFF) != 0;
    }

    private bool Fcmp(uint w, bool emit)
    {
        bool withZero = ((w >> 3) & 1) != 0;
        if (withZero && ((w >> 16) & 31) != 0) return false;
        if (!emit) return true;
        bool dbl = ((w >> 22) & 1) != 0, signaling = ((w >> 4) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31;
        // (with FZ a denormal compares as zero and raises IDC: the interpreter's)
        Label flush = HandBack();
        RAddr(RFpcr); E(OpCodes.Ldind_U4); I4(FpcrFz); E(OpCodes.And); E(OpCodes.Brtrue, flush);
        LdElem(rn, dbl ? 3 : 2, 0);
        if (withZero) I8(0); else LdElem(rm, dbl ? 3 : 2, 0);
        I4((dbl ? 1 : 0) | (signaling ? 2 : 0));
        E(OpCodes.Ldarg_0);
        Call(s_compare);
        St(Fv);
        _fk = FK.Value;
        return true;
    }

    // ---- FP arithmetic, where the host's result and the flags it raises are A64's ----
    //
    // FADD, FSUB, FMUL, FDIV and the fused FMADD and its kin, of singles and doubles, as the host computes them:
    // both are IEEE 754, rounding to nearest. What the host does not say is which flags an operation raised (CIL
    // sees no MXCSR), so the operation is made only where they can be found exactly: finite operands, a result
    // that is a normal number or an exact zero (no overflow, no underflow, no invalid operation), inexact by the
    // error of the operation, which an error-free transformation gives. Anything else is the interpreter's, as
    // is any FPCR but the default.

    internal const ulong NotMade = ulong.MaxValue; // (a NaN: no result of the cases made)
    private const double DoubleMinNormal = 2.2250738585072014e-308;
    private const float SingleMinNormal = 1.1754943508222875e-38f;
    // (a product or a quotient this far above tiny has an error, a remainder, that is not tiny itself: exact as a
    // fused multiply-add gives it)
    private const double SafeDouble = 1.1830521861667747e-271; // 2^-900
    private const float SafeSingle = 7.888609052210118e-31f;   // 2^-100

    private static readonly MethodInfo s_arith = typeof(IlTranslator).GetMethod(nameof(Arith), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_fused = typeof(IlTranslator).GetMethod(nameof(Fused), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_saturating = typeof(IlTranslator).GetMethod(nameof(Saturating), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>The bits of a's and b's sum's rounding error (TwoSum, exact where nothing overflows), as zero or not.</summary>
    private static bool Rounded(double a, double b, double s)
    {
        double bb = s - a;
        return (a - (s - bb)) + (b - bb) != 0;
    }

    private static bool Rounded(float a, float b, float s)
    {
        float bb = s - a;
        return (a - (s - bb)) + (b - bb) != 0;
    }

    /// <summary>FMUL, FDIV, FADD, FSUB (op 0 to 3) of doubles (how bit 2) or singles: the result's bits, IXC raised if inexact; or <see cref="NotMade"/>.</summary>
    internal static ulong Arith(ulong a, ulong b, int how, byte* regs)
    {
        int op = how & 3;
        bool inexact;
        if ((how & 4) != 0)
        {
            double x = BitConverter.UInt64BitsToDouble(a), y = BitConverter.UInt64BitsToDouble(b), r;
            if (!double.IsFinite(x) || !double.IsFinite(y)) return NotMade;
            switch (op)
            {
                case 0:
                    r = x * y;
                    if (r == 0) { if (x != 0 && y != 0) return NotMade; inexact = false; }
                    else { if (Math.Abs(r) < SafeDouble) return NotMade; inexact = Math.FusedMultiplyAdd(x, y, -r) != 0; }
                    break;
                case 1:
                    if (y == 0) return NotMade;
                    r = x / y;
                    if (x == 0) inexact = false;
                    else { if (Math.Abs(r) < SafeDouble || Math.Abs(x) < SafeDouble) return NotMade; inexact = Math.FusedMultiplyAdd(-r, y, x) != 0; }
                    break;
                case 2: r = x + y; inexact = double.IsFinite(r) && Rounded(x, y, r); break;
                default: r = x - y; inexact = double.IsFinite(r) && Rounded(x, -y, r); break;
            }
            if (!double.IsFinite(r) || (r != 0 && Math.Abs(r) < DoubleMinNormal)) return NotMade;
            if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
            return BitConverter.DoubleToUInt64Bits(r);
        }
        {
            float x = BitConverter.UInt32BitsToSingle((uint)a), y = BitConverter.UInt32BitsToSingle((uint)b), r;
            if (!float.IsFinite(x) || !float.IsFinite(y)) return NotMade;
            switch (op)
            {
                case 0:
                    r = x * y;
                    if (r == 0) { if (x != 0 && y != 0) return NotMade; inexact = false; }
                    else { if (MathF.Abs(r) < SafeSingle) return NotMade; inexact = MathF.FusedMultiplyAdd(x, y, -r) != 0; }
                    break;
                case 1:
                    if (y == 0) return NotMade;
                    r = x / y;
                    if (x == 0) inexact = false;
                    else { if (MathF.Abs(r) < SafeSingle || MathF.Abs(x) < SafeSingle) return NotMade; inexact = MathF.FusedMultiplyAdd(-r, y, x) != 0; }
                    break;
                case 2: r = x + y; inexact = float.IsFinite(r) && Rounded(x, y, r); break;
                default: r = x - y; inexact = float.IsFinite(r) && Rounded(x, -y, r); break;
            }
            if (!float.IsFinite(r) || (r != 0 && MathF.Abs(r) < SingleMinNormal)) return NotMade;
            if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
            return BitConverter.SingleToUInt32Bits(r);
        }
    }

    /// <summary>
    /// FMADD, FMSUB, FNMADD, FNMSUB (how bits 0 and 1: o0, o1; bit 2 doubles): a + n * m with the signs that say,
    /// rounded once (the host's fused multiply-add). Inexact where the exact value's error is not zero, which an
    /// error-free transformation of the fused multiply-add gives (Boldo and Muller's ErrFma: the exact value is
    /// the sum of the result and two more numbers) while no product is near tiny; else, or for what
    /// <see cref="Arith"/> leaves, <see cref="NotMade"/>.
    /// </summary>
    internal static ulong Fused(ulong n, ulong m, ulong a, int how, byte* regs)
    {
        bool negProduct = ((how & 1) != 0) != ((how & 2) != 0), negAddend = (how & 2) != 0;
        bool inexact;
        if ((how & 4) != 0)
        {
            double x = BitConverter.UInt64BitsToDouble(n), y = BitConverter.UInt64BitsToDouble(m), c = BitConverter.UInt64BitsToDouble(a);
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(c)) return NotMade;
            if (negProduct) x = -x;
            if (negAddend) c = -c;
            double p = x * y;
            if (!double.IsFinite(p) || (p == 0 ? x != 0 && y != 0 : Math.Abs(p) < SafeDouble)) return NotMade;
            double r = Math.FusedMultiplyAdd(x, y, c);
            if (!double.IsFinite(r) || (r != 0 && Math.Abs(r) < DoubleMinNormal)) return NotMade;
            inexact = p != 0 && FusedError(x, y, c, p, r);
            if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
            return BitConverter.DoubleToUInt64Bits(r);
        }
        {
            float x = BitConverter.UInt32BitsToSingle((uint)n), y = BitConverter.UInt32BitsToSingle((uint)m), c = BitConverter.UInt32BitsToSingle((uint)a);
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(c)) return NotMade;
            if (negProduct) x = -x;
            if (negAddend) c = -c;
            float p = x * y;
            if (!float.IsFinite(p) || (p == 0 ? x != 0 && y != 0 : MathF.Abs(p) < SafeSingle)) return NotMade;
            float r = MathF.FusedMultiplyAdd(x, y, c);
            if (!float.IsFinite(r) || (r != 0 && MathF.Abs(r) < SingleMinNormal)) return NotMade;
            inexact = p != 0 && FusedError(x, y, c, p, r);
            if (inexact) *(uint*)(regs + RFpsr) |= FpsrIxc;
            return BitConverter.SingleToUInt32Bits(r);
        }
    }

    /// <summary>
    /// Whether x * y + c differs from r, its fused multiply-add (p the product rounded): ErrFma's two further terms
    /// not both zero. The product's error is exact while p is far from tiny; the sums' errors are exact always.
    /// </summary>
    private static bool FusedError(double x, double y, double c, double p, double r)
    {
        double u2 = Math.FusedMultiplyAdd(x, y, -p);
        var (a1, a2) = TwoSum(c, u2);
        var (b1, b2) = TwoSum(p, a1);
        double g = (b1 - r) + b2;
        double r2 = g + a2, r3 = a2 - (r2 - g);
        return r2 != 0 || r3 != 0;

        static (double, double) TwoSum(double a, double b)
        {
            double s = a + b, bb = s - a;
            return (s, (a - (s - bb)) + (b - bb));
        }
    }

    private static bool FusedError(float x, float y, float c, float p, float r)
    {
        float u2 = MathF.FusedMultiplyAdd(x, y, -p);
        var (a1, a2) = TwoSum(c, u2);
        var (b1, b2) = TwoSum(p, a1);
        float g = (b1 - r) + b2;
        float r2 = g + a2, r3 = a2 - (r2 - g);
        return r2 != 0 || r3 != 0;

        static (float, float) TwoSum(float a, float b)
        {
            float s = a + b, bb = s - a;
            return (s, (a - (s - bb)) + (b - bb));
        }
    }

    /// <summary>A branch to the interpreter unless FPCR is the default (no flush to zero, no default NaN, rounding to nearest).</summary>
    private void DefaultFpcr()
    {
        RAddr(RFpcr); E(OpCodes.Ldind_U4); I4(CpuEngine.FpcrMask); E(OpCodes.And); E(OpCodes.Brtrue, HandBack());
    }

    private bool FpArith(uint w, bool emit)
    {
        if (!emit) return true;
        bool dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 12) & 15, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        Label back = HandBack();
        DefaultFpcr();
        LdElem(rn, dbl ? 3 : 2, 0); LdElem(rm, dbl ? 3 : 2, 0);
        I4(opcode | (dbl ? 4 : 0)); E(OpCodes.Ldarg_0);
        Call(s_arith); St(T1);
        Ld(T1); I8(-1); E(OpCodes.Beq, back);
        StVec(rd, T1, null);
        return true;
    }

    private bool FpFused(uint w, bool emit)
    {
        if (!emit) return true;
        bool dbl = ((w >> 22) & 1) != 0;
        int o1 = (int)(w >> 21) & 1, o0 = (int)(w >> 15) & 1;
        int rm = (int)(w >> 16) & 31, ra = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        Label back = HandBack();
        DefaultFpcr();
        LdElem(rn, dbl ? 3 : 2, 0); LdElem(rm, dbl ? 3 : 2, 0); LdElem(ra, dbl ? 3 : 2, 0);
        I4(o0 | o1 << 1 | (dbl ? 4 : 0)); E(OpCodes.Ldarg_0);
        Call(s_fused); St(T1);
        Ld(T1); I8(-1); E(OpCodes.Beq, back);
        StVec(rd, T1, null);
        return true;
    }

    // ---- SQADD, UQADD, SQSUB, UQSUB, of vectors and scalars, QC where one saturates ----

    /// <summary>how: the element's size (bits 0, 1), Q (2), unsigned (3), a subtraction (4), a scalar (5).</summary>
    private static void Saturating(byte* regs, int d, int n, int m, int how)
    {
        int size = how & 3, bits = 8 << size;
        bool q = (how & 4) != 0, unsigned = (how & 8) != 0, sub = (how & 16) != 0, scalar = (how & 32) != 0;
        int lanes = scalar ? 1 : (q ? 16 : 8) >> size;
        byte* vn = regs + RV + 16 * n, vm = regs + RV + 16 * m, vd = regs + RV + 16 * d;
        Span<ulong> result = stackalloc ulong[16];
        bool saturated = false;
        for (int i = 0; i < lanes; i++)
        {
            ulong a = Lane(vn, i), b = Lane(vm, i), r;
            if (unsigned)
            {
                if (sub) { r = a >= b ? a - b : 0; saturated |= a < b; }
                else
                {
                    ulong max = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
                    r = a + b; bool over = bits == 64 ? r < a : r > max;
                    if (over) { r = max; saturated = true; }
                }
            }
            else
            {
                Int128 x = Signed(a), y = Signed(b), s = sub ? x - y : x + y;
                Int128 lo = -((Int128)1 << (bits - 1)), hi = ((Int128)1 << (bits - 1)) - 1;
                if (s < lo) { s = lo; saturated = true; } else if (s > hi) { s = hi; saturated = true; }
                r = (ulong)(long)s;
            }
            result[i] = r;
        }
        new Span<byte>(vd, 16).Clear();
        for (int i = 0; i < lanes; i++)
            switch (size)
            {
                case 0: vd[i] = (byte)result[i]; break;
                case 1: ((ushort*)vd)[i] = (ushort)result[i]; break;
                case 2: ((uint*)vd)[i] = (uint)result[i]; break;
                default: ((ulong*)vd)[i] = result[i]; break;
            }
        if (saturated) *(uint*)(regs + RFpsr) |= CpuEngine.FpsrQc;

        ulong Lane(byte* v, int i) => size switch { 0 => v[i], 1 => ((ushort*)v)[i], 2 => ((uint*)v)[i], _ => ((ulong*)v)[i] };
        Int128 Signed(ulong v) => size switch { 0 => (sbyte)v, 1 => (short)v, 2 => (int)v, _ => (long)v };
    }

    private bool SaturatingAddSub(uint w, bool emit)
    {
        bool scalar = ((w >> 28) & 1) != 0, q = ((w >> 30) & 1) != 0;
        int size = (int)(w >> 22) & 3;
        if (!scalar && size == 3 && !q) return false;
        if (!emit) return true;
        bool unsigned = ((w >> 29) & 1) != 0, sub = ((w >> 13) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        E(OpCodes.Ldarg_0); I4(rd); I4(rn); I4(rm);
        I4(size | (q ? 4 : 0) | (unsigned ? 8 : 0) | (sub ? 16 : 0) | (scalar ? 32 : 0));
        Call(s_saturating);
        return true;
    }

    // ---- AdvSIMD copy: DUP, INS, UMOV, SMOV ----

    private bool Copy(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, op = ((w >> 29) & 1) != 0;
        int imm5 = (int)(w >> 16) & 31, imm4 = (int)(w >> 11) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if ((imm5 & 15) == 0) return false;
        int size = System.Numerics.BitOperations.TrailingZeroCount(imm5), index = imm5 >> (size + 1);
        if (op)
        {
            // INS (element)
            if (!q) return false;
            if (!emit) return true;
            LdElem(rn, size, imm4 >> size); St(T1);
            StElem(rd, size, index, T1);
            return true;
        }
        switch (imm4)
        {
            case 0 or 1:
                {
                    // DUP (element), DUP (general)
                    if (size == 3 && !q) return false;
                    if (!emit) return true;
                    if (imm4 == 0) LdElem(rn, size, index); else LdX(rn);
                    ReplicateTop(size); St(T1);
                    StVec(rd, T1, q ? T1 : null);
                    return true;
                }
            case 3:
                // INS (general)
                if (!q) return false;
                if (!emit) return true;
                LdX(rn); St(T1);
                StElem(rd, size, index, T1);
                return true;
            case 5 or 7:
                {
                    // SMOV, UMOV
                    bool signed = imm4 == 5;
                    if (signed ? size == 3 || (!q && size == 2) : q != (size == 3)) return false;
                    if (!emit) return true;
                    LdElem(rn, size, index);
                    if (signed)
                    {
                        E(size switch { 0 => OpCodes.Conv_I1, 1 => OpCodes.Conv_I2, _ => OpCodes.Conv_I4 });
                        if (q) E(OpCodes.Conv_I8); else { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
                    }
                    StX(rd);
                    return true;
                }
        }
        return false;
    }

    // ---- MOVI, MVNI, ORR, BIC (vector, immediate), FMOV (vector, immediate) ----

    private bool ModifiedImmediate(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, op = ((w >> 29) & 1) != 0;
        int cmode = (int)(w >> 12) & 15, rd = (int)w & 31;
        ulong imm8 = (w >> 16 & 7) << 5 | (w >> 5) & 31;
        if (op && cmode == 15 && !q) return false;
        if (!emit) return true;
        ulong imm = cmode switch
        {
            < 8 => Replicate(imm8 << (8 * (cmode >> 1)), 2),
            < 12 => Replicate(imm8 << (8 * ((cmode >> 1) & 1)), 1),
            12 => Replicate(imm8 << 8 | 0xFF, 2),
            13 => Replicate(imm8 << 16 | 0xFFFF, 2),
            14 when !op => Replicate(imm8, 0),
            14 => Bytes(imm8),
            _ => op ? FpImm((int)imm8, true) : Replicate(FpImm((int)imm8, false), 2),
        };
        bool logic = cmode < 12 && (cmode & 1) != 0; // ORR, BIC
        if (!logic)
        {
            // MOVI, MVNI (the inverse, but for the 64-bit form and FMOV)
            if (op && cmode < 14) imm = ~imm;
            I8((long)imm); St(T1);
            StVec(rd, T1, q ? T1 : null);
            return true;
        }
        for (int half = 0; half < 2; half++)
        {
            RAddr(Vreg(rd) + 8 * half);
            if (half == 1 && !q) I8(0);
            else
            {
                RAddr(Vreg(rd) + 8 * half); E(OpCodes.Ldind_I8);
                if (op) { I8((long)~imm); E(OpCodes.And); } else { I8((long)imm); E(OpCodes.Or); }
            }
            E(OpCodes.Stind_I8);
        }
        return true;

        static ulong Bytes(ulong bits)
        {
            ulong r = 0;
            for (int i = 0; i < 8; i++) if ((bits >> i & 1) != 0) r |= 0xFFUL << (8 * i);
            return r;
        }
    }

    // ---- AND, BIC, ORR (and MOV), ORN, EOR, BSL, BIT, BIF (vector) ----

    private bool VectorLogic(uint w, bool emit)
    {
        if (!emit) return true;
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int opc = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        for (int half = 0; half < 2; half++)
        {
            if (half == 1 && !q) { RAddr(Vreg(rd) + 8); I8(0); E(OpCodes.Stind_I8); break; }
            int at = 8 * half;
            void N() { RAddr(Vreg(rn) + at); E(OpCodes.Ldind_I8); }
            void M() { RAddr(Vreg(rm) + at); E(OpCodes.Ldind_I8); }
            void D() { RAddr(Vreg(rd) + at); E(OpCodes.Ldind_I8); }
            N(); St(T0); M(); St(T1);
            if (u && opc != 0) { D(); St(T2); }
            RAddr(Vreg(rd) + at);
            switch ((u ? 4 : 0) | opc)
            {
                case 0: Ld(T0); Ld(T1); E(OpCodes.And); break;
                case 1: Ld(T0); Ld(T1); E(OpCodes.Not); E(OpCodes.And); break;
                case 2: Ld(T0); Ld(T1); E(OpCodes.Or); break;
                case 3: Ld(T0); Ld(T1); E(OpCodes.Not); E(OpCodes.Or); break;
                case 4: Ld(T0); Ld(T1); E(OpCodes.Xor); break;
                case 5: Ld(T2); Ld(T0); E(OpCodes.And); Ld(T2); E(OpCodes.Not); Ld(T1); E(OpCodes.And); E(OpCodes.Or); break; // BSL
                case 6: Ld(T2); Ld(T1); E(OpCodes.Not); E(OpCodes.And); Ld(T0); Ld(T1); E(OpCodes.And); E(OpCodes.Or); break; // BIT
                default: Ld(T2); Ld(T1); E(OpCodes.And); Ld(T0); Ld(T1); E(OpCodes.Not); E(OpCodes.And); E(OpCodes.Or); break; // BIF
            }
            E(OpCodes.Stind_I8);
        }
        return true;
    }
}
