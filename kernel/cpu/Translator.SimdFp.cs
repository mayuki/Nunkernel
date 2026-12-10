// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Nunkernel.GuestCpu.Asm;

namespace Nunkernel.GuestCpu;

// AdvSIMD floating point: four singles or two doubles, or two singles in a register's lower half, as the host's
// vectors. The rules are those of scalar FP (Translator.Fp.cs): FPCR must be zero, and a result with a NaN in it, or
// with the smallest normal number, is the interpreter's to make. A lower half is loaded with zeros above it, which
// the operations leave zero and raise nothing for (a divisor gets ones there).
internal unsafe sealed partial class Translator
{
    private const int X4 = 4, X5 = 5;

    /// <summary>The value in both halves of a register, or in all four quarters.</summary>
    private static ulong Each(ulong v, bool dbl) => dbl ? v : v << 32 | v;

    /// <summary>x = V[n], or its lower half with zeros above.</summary>
    private void LdQ(int x, int n, bool q) { if (q) Ld(x, n); else LdLow(x, n, true); }

    /// <summary>The host's flags from a register: Z when no bit of it is set.</summary>
    private void Test(int x) { a.V(P66, M38, 0x17, x, 0, x); a.FlagsDirty = true; }

    /// <summary>op dst, src, a constant in every element.</summary>
    private void OpEach(int pp, int map, int op, int dst, int src, ulong value, bool dbl) => OpC(pp, map, op, dst, src, Each(value, dbl), Each(value, dbl));

    private static ulong AbsMask(bool dbl) => dbl ? 0x7FFFFFFFFFFFFFFFUL : 0x7FFFFFFFUL;
    private static ulong SignMask(bool dbl) => dbl ? 1UL << 63 : 1UL << 31;

    /// <summary>
    /// A register holds a result of four singles or two doubles, not stored yet. As <see cref="NanCheck"/>: a NaN
    /// among them, or the smallest normal number, hands the instruction back. XMM1 is used.
    /// </summary>
    private void NanCheckVector(bool dbl, ulong pc, int x = X0)
    {
        ulong least = Each(dbl ? 0x0010000000000000UL : 0x00800000UL, dbl);
        OpEach(P66, M0F, 0xDB, X1, x, AbsMask(dbl), dbl);
        a.VMI(dbl ? P66 : P0, M0F, 0xC2, X1, X1, R13, -1, _e.Constant(least, least), 0x08); // equal, or not ordered
        Test(X1);
        HandBackIf(CcNE, pc);
    }

    /// <summary>
    /// XMM0 = its elements rounded to whole numbers, halves away from zero (FRINTA), which the host has no mode
    /// for: the value cut off, and one more (with the value's sign) where what was cut is a half or more. Both
    /// steps are exact, so nothing is raised. Elements too large to have a fraction (and infinities, and NaNs) stay
    /// as they are, and take no part: of an infinity nothing can be cut off. XMM1.. XMM4 are used.
    /// </summary>
    private void RoundAway(bool dbl)
    {
        int pp = dbl ? P66 : P0;
        ulong whole = dbl ? 0x4330000000000000UL : 0x4B000000UL; // 2^52, 2^23: from here on every number is whole
        OpEach(P66, M0F, 0xDB, X1, X0, AbsMask(dbl), dbl);
        a.VMI(pp, M0F, 0xC2, X1, X1, R13, -1, _e.Constant(Each(whole, dbl), Each(whole, dbl)), 0x15); // not less (quietly)
        a.V(P66, M0F, 0xDF, X2, X1, X0);                              // the others, and zero in place of these
        a.VI(P66, M3A, dbl ? 0x09 : 0x08, X3, 0, X2, 0x0B);           // cut off, nothing raised
        a.V(pp, M0F, 0x5C, X2, X2, X3);                               // what was cut
        OpEach(P66, M0F, 0xDB, X2, X2, AbsMask(dbl), dbl);
        a.VMI(pp, M0F, 0xC2, X2, X2, R13, -1, _e.Constant(Each(dbl ? 0x3FE0000000000000UL : 0x3F000000UL, dbl), Each(dbl ? 0x3FE0000000000000UL : 0x3F000000UL, dbl)), 0x1D);
        OpEach(P66, M0F, 0xDB, X2, X2, dbl ? 0x3FF0000000000000UL : 0x3F800000UL, dbl); // one, or zero
        OpEach(P66, M0F, 0xDB, X4, X0, SignMask(dbl), dbl);
        a.V(P66, M0F, 0xEB, X2, X2, X4);                              // with the value's sign (a zero too: -0 stays -0)
        a.V(pp, M0F, 0x58, X3, X3, X2);
        a.VI(P66, M3A, 0x4C, X0, X3, X0, X1 << 4);
    }

    /// <summary>The FP instructions of three registers.</summary>
    private Fc VectorFp3(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, second = ((w >> 23) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int rm = (int)(w >> 16) & 31, opcode = (int)(w >> 11) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (dbl && !q) return Fc.Unknown;
        int pp = dbl ? P66 : P0;
        int kind = (u ? 0x40 : 0) | (second ? 0x20 : 0) | opcode;
        switch (kind)
        {
            case 0x1A or 0x3A or 0x5B or 0x5F or 0x7A:
                {
                    // FADD, FSUB, FMUL, FDIV; FABD: the difference without its sign
                    if (!emit) return Fc.Clob;
                    int op = kind switch { 0x1A => 0x58, 0x5B => 0x59, 0x5F => 0x5E, _ => 0x5C };
                    GuardFpcr(pc);
                    LdQ(X0, rn, q);
                    if (q) Op(pp, M0F, op, X0, X0, rm);
                    else
                    {
                        LdLow(X2, rm, true);
                        if (kind == 0x5F) OpC(P66, M0F, 0xEB, X2, X2, 0, 0x3F8000003F800000UL); // (no 0 / 0 above)
                        a.V(pp, M0F, op, X0, X0, X2);
                    }
                    NanCheckVector(dbl, pc);
                    if (kind == 0x7A) OpEach(P66, M0F, 0xDB, X0, X0, AbsMask(dbl), dbl);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x5A:
                // FADDP: the sums of neighbours, the first operand's and then the second's
                if (!emit) return Fc.Clob;
                GuardFpcr(pc);
                LdQ(X0, rn, q); LdQ(X2, rm, q);
                a.V(dbl ? P66 : PF2, M0F, 0x7C, X0, X0, X2);
                if (!q) a.VI(P66, M0F, 0x70, X0, 0, X0, 0x08);
                NanCheckVector(dbl, pc);
                StQ(rd, X0, q);
                return Fc.Clob;
            case 0x1E or 0x3E or 0x18 or 0x38:
                {
                    // FMAX, FMIN, and FMAXNM, FMINNM, which differ from them where there is a NaN: then it is the
                    // interpreter's. The host's own gives its second operand for two zeros, so both orders, and
                    // the signs combined.
                    if (!emit) return Fc.Clob;
                    bool max = !second;
                    GuardFpcr(pc);
                    LdQ(X0, rn, q); LdQ(X1, rm, q);
                    a.VI(pp, M0F, 0xC2, X2, X0, X1, 0x03);
                    Test(X2);
                    HandBackIf(CcNE, pc);
                    a.V(pp, M0F, max ? 0x5F : 0x5D, X2, X0, X1);
                    a.V(pp, M0F, max ? 0x5F : 0x5D, X3, X1, X0);
                    a.V(P66, M0F, max ? 0xDB : 0xEB, X0, X2, X3);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x19 or 0x39:
                {
                    // FMLA, FMLS: fused, as the host's are
                    if (!_fma) return Fc.Unknown;
                    if (!emit) return Fc.Clob;
                    GuardFpcr(pc);
                    LdQ(X0, rd, q); LdQ(X2, rn, q);
                    if (q) Op(P66, M38, second ? 0xBC : 0xB8, X0, X2, rm, w: dbl);
                    else { LdLow(X3, rm, true); a.V(P66, M38, second ? 0xBC : 0xB8, X0, X2, X3, w: dbl); }
                    NanCheckVector(dbl, pc);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x1C or 0x5C or 0x7C or 0x5D or 0x7D:
                {
                    // FCMEQ; FCMGE, FCMGT; FACGE, FACGT: those two without the signs. False for a NaN, which all but
                    // FCMEQ call invalid, as the host's signalling comparisons do.
                    if (!emit) return Fc.None;
                    GuardFpcr(pc);
                    LdQ(X0, rn, q); LdQ(X1, rm, q);
                    if (opcode == 0x1D)
                    {
                        OpEach(P66, M0F, 0xDB, X0, X0, AbsMask(dbl), dbl);
                        OpEach(P66, M0F, 0xDB, X1, X1, AbsMask(dbl), dbl);
                    }
                    a.VI(pp, M0F, 0xC2, X0, X0, X1, kind == 0x1C ? 0x00 : second ? 0x0E : 0x0D);
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            default: return Fc.Unknown;
        }
    }

    /// <summary>The FP instructions of two registers: signs, roots, rounding, comparisons with zero, conversions.</summary>
    private Fc VectorFp2(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, second = ((w >> 23) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int pp = dbl ? P66 : P0;
        int kind = (u ? 0x40 : 0) | (second ? 0x20 : 0) | opcode;
        if (kind is 0x16 or 0x17)
        {
            // FCVTN, FCVTN2: two doubles as singles, into the lower half or the upper; FCVTL, FCVTL2: two singles of
            // a half as doubles
            if (!dbl) return Fc.Unknown; // (half precision)
            if (!emit) return Fc.Clob;
            GuardFpcr(pc);
            if (kind == 0x17)
            {
                a.VM(P0, M0F, 0x5A, X0, 0, R14, -1, Vr(rn) + (q ? 8 : 0));
                NanCheckVector(true, pc);
                St(rd, X0);
                return Fc.Clob;
            }
            Ld(X0, rn);
            a.V(P66, M0F, 0x5A, X0, 0, X0);
            NanCheckVector(false, pc);
            if (q) { LdLow(X1, rd, true); a.V(P66, M0F, 0x6C, X0, X1, X0); }
            St(rd, X0);
            return Fc.Clob;
        }
        if (dbl && !q) return Fc.Unknown;
        switch (kind)
        {
            case 0x2F or 0x6F:
                // FABS, FNEG
                if (!emit) return Fc.None;
                LdQ(X0, rn, q);
                if (u) OpEach(P66, M0F, 0xEF, X0, X0, SignMask(dbl), dbl); else OpEach(P66, M0F, 0xDB, X0, X0, AbsMask(dbl), dbl);
                StQ(rd, X0, q);
                return Fc.None;
            case 0x7F:
                if (!emit) return Fc.Clob;
                GuardFpcr(pc);
                LdQ(X0, rn, q);
                a.V(pp, M0F, 0x51, X0, 0, X0);
                NanCheckVector(dbl, pc);
                St(rd, X0);
                return Fc.Clob;
            case 0x18 or 0x38 or 0x19 or 0x39 or 0x58 or 0x59 or 0x79:
                {
                    // FRINTN, FRINTP, FRINTM, FRINTZ: a direction, and no inexact; FRINTA: see RoundAway; FRINTX and
                    // FRINTI: the mode's (nearest), with inexact and without
                    if (!emit) return Fc.Clob;
                    GuardFpcr(pc);
                    LdQ(X0, rn, q);
                    if (kind == 0x58) RoundAway(dbl);
                    else a.VI(P66, M3A, dbl ? 0x09 : 0x08, X0, 0, X0, kind switch { 0x18 => 0x8, 0x38 => 0xA, 0x19 => 0x9, 0x39 => 0xB, 0x59 => 0x4, _ => 0xC });
                    NanCheckVector(dbl, pc);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x2C or 0x2D or 0x2E or 0x6C or 0x6D:
                // Comparisons with zero: FCMGT, FCMEQ, FCMLT; FCMGE, FCMLE
                if (!emit) return Fc.None;
                GuardFpcr(pc);
                LdQ(X0, rn, q);
                Zero(X1);
                a.VI(pp, M0F, 0xC2, X0, X0, X1, kind switch { 0x2C => 0x0E, 0x2D => 0x00, 0x2E => 0x01, 0x6C => 0x0D, _ => 0x02 });
                StQ(rd, X0, q);
                return Fc.None;
            case 0x1D or 0x5D:
                {
                    // SCVTF, UCVTF
                    if (dbl)
                    {
                        if (u) return Fc.Unknown;
                        if (!emit) return Fc.None;
                        GuardFpcr(pc);
                        Zero(X0);
                        a.VM(PF2, M0F, 0x2A, X1, X0, R14, -1, Vr(rn) + 8, w: true);
                        a.VM(PF2, M0F, 0x2A, X0, X0, R14, -1, Vr(rn), w: true);
                        a.V(P66, M0F, 0x6C, X0, X0, X1);
                        St(rd, X0);
                        return Fc.None;
                    }
                    if (!emit) return Fc.None;
                    GuardFpcr(pc);
                    LdQ(X0, rn, q);
                    if (!u) { a.V(P0, M0F, 0x5B, X0, 0, X0); St(rd, X0); return Fc.None; }
                    // Unsigned: the host converts signed numbers only. Less 2^31 each is one, and exact as a double;
                    // 2^31 added there is exact too, and the double to a single rounds once, as A64 does.
                    ulong half = 0x41E0000000000000UL;
                    OpEach(P66, M0F, 0xEF, X0, X0, 0x80000000UL, false);
                    a.V(PF3, M0F, 0xE6, X1, 0, X0);
                    OpC(P66, M0F, 0x58, X1, X1, half, half);
                    a.V(P66, M0F, 0x5A, X1, 0, X1);
                    if (q)
                    {
                        a.VI(P66, M0F, 0x70, X0, 0, X0, 0xEE);
                        a.V(PF3, M0F, 0xE6, X2, 0, X0);
                        OpC(P66, M0F, 0x58, X2, X2, half, half);
                        a.V(P66, M0F, 0x5A, X2, 0, X2);
                        a.V(P66, M0F, 0x6C, X1, X1, X2);
                    }
                    St(rd, X1);
                    return Fc.None;
                }
            case 0x1A or 0x3A or 0x1B or 0x3B or 0x5A or 0x7A or 0x5B or 0x7B:
                {
                    // FCVT{N,P,M,Z}{S,U}
                    int rmode = (opcode == 0x1B ? 2 : 0) + (second ? 1 : 0); // 0 nearest, 1 up, 2 down, 3 toward zero
                    if (!emit) return Fc.Clob;
                    GuardFpcr(pc);
                    if (dbl)
                    {
                        // Two doubles: each as a scalar
                        LdLow(X0, rn, true);
                        FpToInteger(rmode, u, true, true);
                        a.MovRR(true, RDX, RAX);
                        LdLow(X0, rn, true, 8);
                        FpToInteger(rmode, u, true, true);
                        FromGpr(X0, RDX, true); FromGpr(X1, RAX, true);
                        a.V(P66, M0F, 0x6C, X0, X0, X1);
                        St(rd, X0);
                        return Fc.Clob;
                    }
                    LdQ(X0, rn, q);
                    SinglesToIntegers(rmode, u, pc);
                    St(rd, X0);
                    return Fc.Clob;
                }
            default: return Fc.Unknown;
        }
    }

    /// <summary>XMM0 = its singles as integers of 32 bits, rounded as rmode says (0 nearest, 1 up, 2 down, 3 toward zero). XMM1 and XMM2 are used.</summary>
    private void SinglesToIntegers(int rmode, bool unsigned, ulong pc)
    {
        if (unsigned)
        {
            // Unsigned, by the signed conversion: where every element rounds to something from zero to below 2^31.
            // Compared first, quietly: the host would call the others (or their fractions) what A64 does not.
            ulong least = rmode switch { 0 => 0xBF000000UL, 2 => 0, _ => 0xBF800000UL }; // -0.5; 0; -1
            a.VMI(P0, M0F, 0xC2, X1, X0, R13, -1, _e.Constant(Each(least, false), Each(least, false)), rmode is 0 or 2 ? 0x19 : 0x1A); // not at least; not above
            a.VMI(P0, M0F, 0xC2, X2, X0, R13, -1, _e.Constant(Each(0x4F000000UL, false), Each(0x4F000000UL, false)), 0x15);            // not below 2^31
            a.V(P66, M0F, 0xEB, X1, X1, X2);
            Test(X1);
            HandBackIf(CcNE, pc);
        }
        if (rmode is 1 or 2) a.VI(P66, M3A, 0x08, X0, 0, X0, rmode == 1 ? 2 : 1);
        a.V(rmode == 0 ? P66 : PF3, M0F, 0x5B, X0, 0, X0);
        if (unsigned) return;
        // What the integer cannot hold comes out as its smallest value (and invalid, as in A64): its real result is
        // the interpreter's
        OpEach(P66, M0F, 0x76, X1, X0, 0x80000000UL, false);
        Test(X1);
        HandBackIf(CcNE, pc);
    }

    /// <summary>FMUL, FMLA and FMLS by one element of a register, of vectors and of scalars.</summary>
    private Fc FpByElement(uint w, ulong pc, bool emit)
    {
        bool scalar = ((w >> 28) & 1) != 0, q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, dbl = ((w >> 22) & 1) != 0;
        int opcode = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int h = (int)(w >> 11) & 1, l = (int)(w >> 21) & 1, rm = (int)(w >> 16) & 31;
        if (((w >> 23) & 1) == 0 || u || opcode is not (1 or 5 or 9) || (dbl && l != 0)) return Fc.Unknown; // (half precision, FMULX)
        if ((opcode != 9 && !_fma) || (dbl && !q && !scalar)) return Fc.Unknown;
        if (!emit) return Fc.Clob;
        int element = Vr(rm) + (dbl ? h * 8 : (h << 1 | l) * 4), pp = dbl ? P66 : P0;
        GuardFpcr(pc);
        if (scalar)
        {
            if (opcode == 9) { LdLow(X0, rn, dbl); a.VM(dbl ? PF2 : PF3, M0F, 0x59, X0, X0, R14, -1, element); }
            else { LdLow(X0, rd, dbl); LdLow(X2, rn, dbl); a.VM(P66, M38, opcode == 1 ? 0xB9 : 0xBD, X0, X2, R14, -1, element, w: dbl); }
            NanCheck(dbl, pc);
            St(rd, X0);
            return Fc.Clob;
        }
        if (dbl) a.VM(PF2, M0F, 0x12, X2, 0, R14, -1, element); else a.VM(P66, M38, 0x18, X2, 0, R14, -1, element);
        if (!q) Low64(X2);
        if (opcode == 9) { LdQ(X0, rn, q); a.V(pp, M0F, 0x59, X0, X0, X2); }
        else { LdQ(X0, rd, q); LdQ(X3, rn, q); a.V(P66, M38, opcode == 1 ? 0xB8 : 0xBC, X0, X3, X2, w: dbl); }
        NanCheckVector(dbl, pc);
        St(rd, X0);
        return Fc.Clob;
    }
}
