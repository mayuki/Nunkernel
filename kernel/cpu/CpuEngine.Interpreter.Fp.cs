// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Nunkernel.GuestCpu;

// The interpreter's scalar floating point (CpuEngine.Interpreter.Rare.cs): the instructions' fields here, their
// arithmetic in SoftFloat, on the bits of the numbers with FPCR and FPSR from the register file. Halves are
// numbers only to FCVT (ARMv8.0: no arithmetic of halves).
public sealed unsafe partial class CpuEngine
{
    private Left RareVector(ulong* x, uint w, ref uint f)
    {
        // Scalar floating point: bit 31 is the width of the integer in a conversion and clear otherwise; bit 29 clear
        if ((w & 0x7F000000) == 0x1E000000) return ScalarFp(x, w, ref f);
        if ((w & 0xFF000000) == 0x1F000000) return FpFused(x, w);
        return Simd(x, w);
    }

    /// <summary>V[d] = the low bits of a result, the rest of the register zero.</summary>
    private static void SetScalar(ulong* x, int d, ulong value)
    {
        ulong* v = V(x, d);
        v[0] = value;
        v[1] = 0;
    }

    private Left ScalarFp(ulong* x, uint w, ref uint f)
    {
        byte* regs = (byte*)x;
        uint fpcr = *(uint*)(regs + KFpcr);
        ref uint fpsr = ref *(uint*)(regs + KFpsr);
        bool sf = (int)w < 0;
        int type = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int n = type == 0 ? 32 : 64;
        ulong mask = type == 0 ? uint.MaxValue : ulong.MaxValue;
        if ((w & 1 << 21) == 0)
        {
            // To and from fixed point: SCVTF, UCVTF, FCVTZS, FCVTZU with a count of fraction bits
            int scale = (int)(w >> 10) & 63, bits = sf ? 64 : 32, fraction = 64 - scale;
            uint how = (w >> 16) & 31;
            if (type > 1 || (!sf && scale < 32)) return Left.Illegal;
            switch (how)
            {
                case 0b00010 or 0b00011:
                    SetScalar(x, rd, SoftFloat.FromFixed(rn == 31 ? 0 : x[rn], bits, fraction, how == 3, n, fpcr, ref fpsr));
                    return Left.Done;
                case 0b11000 or 0b11001:
                    {
                        ulong r = SoftFloat.ToFixed(V(x, rn)[0] & mask, n, bits, fraction, how == 0b11001, SoftFloat.Zero, fpcr, ref fpsr);
                        if (rd != 31) x[rd] = r;
                        return Left.Done;
                    }
                default:
                    return Left.Illegal;
            }
        }
        switch ((w >> 10) & 3)
        {
            case 1:
                {
                    // FCCMP, FCCMPE: the flags of the comparison where the condition holds, or the four given
                    if (sf || type > 1) return Left.Illegal;
                    if (!Holds((w >> 12) & 15, f)) f = w & 15;
                    else if (fpcr == 0) f = (uint)IlTranslator.Compare(V(x, rn)[0] & mask, V(x, rm)[0] & mask, type | ((w & 1 << 4) != 0 ? 2 : 0), regs);
                    else f = SoftFloat.Compare(V(x, rn)[0] & mask, V(x, rm)[0] & mask, (w & 1 << 4) != 0, n, fpcr, ref fpsr);
                    return Left.Done;
                }
            case 2:
                {
                    // FMUL, FDIV, FADD, FSUB, FMAX, FMIN, FMAXNM, FMINNM, FNMUL
                    int opcode = (int)(w >> 12) & 15;
                    if (sf || type > 1 || opcode > 8) return Left.Illegal;
                    if (opcode < 4 && fpcr == 0)
                    {
                        // (by the host's arithmetic where that is exact in the result and in FPSR: Host, below)
                        ulong made = IlTranslator.Arith(V(x, rn)[0] & mask, V(x, rm)[0] & mask, opcode | type << 2, regs);
                        if (made != IlTranslator.NotMade)
                        {
                            SetScalar(x, rd, made);
                            return Left.Done;
                        }
                    }
                    SetScalar(x, rd, FpTwo(opcode, V(x, rn)[0] & mask, V(x, rm)[0] & mask, n, fpcr, ref fpsr));
                    return Left.Done;
                }
            case 3:
                // FCSEL
                if (sf || type > 1) return Left.Illegal;
                SetScalar(x, rd, V(x, Holds((w >> 12) & 15, f) ? rn : rm)[0] & mask);
                return Left.Done;
        }
        if ((w & 1 << 12) != 0)
        {
            // FMOV of an immediate
            if (sf || type > 1 || (w & 0x3E0) != 0) return Left.Illegal;
            SetScalar(x, rd, IlTranslator.FpImm((int)(w >> 13) & 0xFF, type == 1));
            return Left.Done;
        }
        if ((w & 1 << 13) != 0)
        {
            // FCMP, FCMPE, with a register or with zero
            if (sf || type > 1 || (w & 0xC007) != 0) return Left.Illegal;
            if (fpcr == 0) f = (uint)IlTranslator.Compare(V(x, rn)[0] & mask, (w & 1 << 3) != 0 ? 0 : V(x, rm)[0] & mask, type | ((w & 1 << 4) != 0 ? 2 : 0), regs);
            else f = SoftFloat.Compare(V(x, rn)[0] & mask, (w & 1 << 3) != 0 ? 0 : V(x, rm)[0] & mask, (w & 1 << 4) != 0, n, fpcr, ref fpsr);
            return Left.Done;
        }
        if ((w & 1 << 14) != 0)
        {
            // One source: FMOV, FABS, FNEG, FSQRT, FCVT, FRINT
            int opcode = (int)(w >> 15) & 63;
            if (sf) return Left.Illegal;
            ulong a = V(x, rn)[0];
            if (opcode is 4 or 5 or 7)
            {
                // FCVT: to a single, a double or a half, from another of them
                int from = type switch { 0 => 32, 1 => 64, 3 => 16, _ => 0 }, to = opcode == 4 ? 32 : opcode == 5 ? 64 : 16;
                if (from == 0 || from == to) return Left.Illegal;
                a &= from == 64 ? ulong.MaxValue : (1UL << from) - 1;
                SetScalar(x, rd, SoftFloat.Convert(a, from, to, SoftFloat.Mode(fpcr), fpcr, ref fpsr));
                return Left.Done;
            }
            if (type > 1) return Left.Illegal;
            a &= mask;
            ulong sign = 1UL << (n - 1), r;
            switch (opcode)
            {
                case 0: r = a; break;
                case 1: r = a & ~sign; break;
                case 2: r = a ^ sign; break;
                case 3: r = SoftFloat.Sqrt(a, n, fpcr, ref fpsr); break;
                case 8: r = SoftFloat.RoundToIntegral(a, SoftFloat.Nearest, false, n, fpcr, ref fpsr); break;
                case 9: r = SoftFloat.RoundToIntegral(a, SoftFloat.Up, false, n, fpcr, ref fpsr); break;
                case 10: r = SoftFloat.RoundToIntegral(a, SoftFloat.Down, false, n, fpcr, ref fpsr); break;
                case 11: r = SoftFloat.RoundToIntegral(a, SoftFloat.Zero, false, n, fpcr, ref fpsr); break;
                case 12: r = SoftFloat.RoundToIntegral(a, SoftFloat.Away, false, n, fpcr, ref fpsr); break;
                case 14: r = SoftFloat.RoundToIntegral(a, SoftFloat.Mode(fpcr), true, n, fpcr, ref fpsr); break;
                case 15: r = SoftFloat.RoundToIntegral(a, SoftFloat.Mode(fpcr), false, n, fpcr, ref fpsr); break;
                default: return Left.Illegal;
            }
            SetScalar(x, rd, r);
            return Left.Done;
        }
        {
            // To and from integers: FCVT by every rounding, SCVTF, UCVTF, and FMOV of the bits
            if ((w & 1 << 15) != 0) return Left.Illegal;
            int how = (int)(w >> 16) & 31, bits = sf ? 64 : 32;
            if ((how & 7) >= 6)
            {
                // FMOV: W and S, X and D, X and the upper half of V
                bool toVector = (how & 1) != 0;
                if (how >> 3 == 1 && sf && type == 2)
                {
                    if (toVector) V(x, rd)[1] = rn == 31 ? 0 : x[rn];
                    else if (rd != 31) x[rd] = V(x, rn)[1];
                    return Left.Done;
                }
                if (how >> 3 != 0 || type != (sf ? 1 : 0)) return Left.Illegal;
                if (toVector) SetScalar(x, rd, (rn == 31 ? 0 : x[rn]) & mask);
                else if (rd != 31) x[rd] = V(x, rn)[0] & mask;
                return Left.Done;
            }
            if (type > 1) return Left.Illegal;
            if ((how & 7) is 2 or 3)
            {
                if (how >> 3 != 0) return Left.Illegal;
                if (fpcr == 0)
                {
                    ulong from = rn == 31 ? 0 : x[rn];
                    bool unsigned = (how & 1) != 0;
                    if (!sf) from = unsigned ? (uint)from : (ulong)(long)(int)from;
                    SetScalar(x, rd, IlTranslator.IntToFp(from, type | (unsigned ? 2 : 0), regs));
                    return Left.Done;
                }
                SetScalar(x, rd, SoftFloat.FromFixed(rn == 31 ? 0 : x[rn], bits, 0, (how & 1) != 0, n, fpcr, ref fpsr));
                return Left.Done;
            }
            int rounding;
            switch (how)
            {
                case 0b00000 or 0b00001: rounding = SoftFloat.Nearest; break;
                case 0b00100 or 0b00101: rounding = SoftFloat.Away; break;
                case 0b01000 or 0b01001: rounding = SoftFloat.Up; break;
                case 0b10000 or 0b10001: rounding = SoftFloat.Down; break;
                case 0b11000 or 0b11001: rounding = SoftFloat.Zero; break;
                default: return Left.Illegal;
            }
            ulong r = fpcr == 0
                ? IlTranslator.ToInteger(V(x, rn)[0] & mask, type | ((how & 1) != 0 ? 2 : 0) | (sf ? 4 : 0) | (rounding == SoftFloat.Nearest ? 0 : rounding == SoftFloat.Up ? 1 : rounding == SoftFloat.Down ? 2 : rounding == SoftFloat.Zero ? 3 : 4) << 3, regs)
                : SoftFloat.ToFixed(V(x, rn)[0] & mask, n, bits, 0, (how & 1) != 0, rounding, fpcr, ref fpsr);
            if (rd != 31) x[rd] = r;
            return Left.Done;
        }
    }

    /// <summary>The scalar instructions of two sources, by their opcode: FMUL, FDIV, FADD, FSUB, FMAX, FMIN, FMAXNM, FMINNM, FNMUL.</summary>
    private static ulong FpTwo(int opcode, ulong a, ulong b, int n, uint fpcr, ref uint fpsr) => opcode switch
    {
        0 => SoftFloat.Mul(a, b, n, fpcr, ref fpsr),
        1 => SoftFloat.Div(a, b, n, fpcr, ref fpsr),
        2 => SoftFloat.Add(a, b, n, fpcr, ref fpsr),
        3 => SoftFloat.Sub(a, b, n, fpcr, ref fpsr),
        4 => SoftFloat.MinMax(a, b, false, false, n, fpcr, ref fpsr),
        5 => SoftFloat.MinMax(a, b, true, false, n, fpcr, ref fpsr),
        6 => SoftFloat.MinMax(a, b, false, true, n, fpcr, ref fpsr),
        7 => SoftFloat.MinMax(a, b, true, true, n, fpcr, ref fpsr),
        _ => SoftFloat.Negated(SoftFloat.Mul(a, b, n, fpcr, ref fpsr), n),
    };

    /// <summary>FMADD, FMSUB, FNMADD, FNMSUB: the product not rounded before it is added.</summary>
    private Left FpFused(ulong* x, uint w)
    {
        byte* regs = (byte*)x;
        int type = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, ra = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (type > 1) return Left.Illegal;
        int n = type == 0 ? 32 : 64;
        ulong mask = type == 0 ? uint.MaxValue : ulong.MaxValue, sign = 1UL << (n - 1);
        bool o1 = (w & 1 << 21) != 0, o0 = (w & 1 << 15) != 0;
        ulong addend = V(x, ra)[0] & mask, a = V(x, rn)[0] & mask, b = V(x, rm)[0] & mask;
        if (o1) addend ^= sign;
        if (o1 != o0) a ^= sign;
        if (*(uint*)(regs + KFpcr) == 0)
        {
            ulong made = IlTranslator.Fused(a, b, addend, type << 2, regs);
            if (made != IlTranslator.NotMade)
            {
                SetScalar(x, rd, made);
                return Left.Done;
            }
        }
        SetScalar(x, rd, SoftFloat.MulAdd(addend, a, b, n, *(uint*)(regs + KFpcr), ref *(uint*)(regs + KFpsr)));
        return Left.Done;
    }
}
