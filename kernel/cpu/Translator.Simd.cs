// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using static Nunkernel.GuestCpu.Asm;

namespace Nunkernel.GuestCpu;

// AdvSIMD, the part that the guests at hand run: integer vectors as the host's (AVX2, 128 bits). An instruction is
// decoded once, for its class and for its code: with emit false nothing is written.
internal unsafe sealed partial class Translator
{
    private static ulong Rep(ulong v, int bits)
    {
        ulong r = 0;
        for (int at = 0; at < 64; at += bits) r |= (bits == 64 ? v : v & ((1UL << bits) - 1)) << at;
        return r;
    }

    // The host's opcodes by element size (b, h, s, d); the high byte is the map (0: 0F), 0: none.
    private static readonly int[] s_add = [0xFC, 0xFD, 0xFE, 0xD4], s_sub = [0xF8, 0xF9, 0xFA, 0xFB];
    private static readonly int[] s_cmpeq = [0x74, 0x75, 0x76, 0x229], s_cmpgt = [0x64, 0x65, 0x66, 0x237];
    private static readonly int[] s_umax = [0xDE, 0x23E, 0x23F, 0], s_umin = [0xDA, 0x23A, 0x23B, 0];
    private static readonly int[] s_smax = [0x23C, 0xEE, 0x23D, 0], s_smin = [0x238, 0xEA, 0x239, 0];
    private static readonly int[] s_unpckl = [0x60, 0x61, 0x62, 0x6C], s_unpckh = [0x68, 0x69, 0x6A, 0x6D];
    private static readonly int[] s_broadcast = [0x278, 0x279, 0x258, 0x259];

    /// <summary>op dst, src, V[n] with an opcode of the tables above.</summary>
    private void Tab(int code, int dst, int src, int n) => Op(P66, code >> 8 == 0 ? M0F : M38, code & 0xFF, dst, src, n);
    private void TabR(int code, int dst, int src, int rm) => a.V(P66, code >> 8 == 0 ? M0F : M38, code & 0xFF, dst, src, rm);

    /// <summary>A shift of every element by an immediate: kind 2 logical right, 4 arithmetic right, 6 left; size 1..3.</summary>
    private void ShiftImm(int kind, int size, int dst, int src, int by) => a.VI(P66, M0F, 0x70 + size, kind, dst, src, by);

    /// <summary>The lower half of each element of twice the width, alone in the element (size: the narrow one, 0..1).</summary>
    private void LowHalves(int size, int x)
    {
        ShiftImm(6, size + 1, x, x, 8 << size);
        ShiftImm(2, size + 1, x, x, 8 << size);
    }

    private Fc Vector(uint w, ulong pc, int i, bool emit)
    {
        if (!_avx2) return Fc.Unknown;
        if ((w & 0x5F000000) == 0x1E000000 || (w & 0xFF000000) == 0x1F000000) return ScalarFp(w, pc, i, emit);
        if ((w & 0xFFE08C00) == 0x5E000000 || (w & 0xFFFFCC00) == 0x5E280800 || (w & 0xFFFFCC00) == 0x4E284800) return Crypto(w, emit);
        if ((w & 0xDF000000) is 0x5E000000 or 0x5F000000) return SimdScalar(w, pc, emit);
        if ((w & 0xFF000000) == 0xCE000000) return Sha512(w, emit);
        if ((w & 0x80000000) != 0 || ((w >> 28) & 1) != 0) return Fc.Unknown;

        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;

        if ((w & 0x9F000400) == 0x0F000400)
            return ((w >> 23) & 1) != 0 ? Fc.Unknown : ((w >> 19) & 15) == 0 ? ModifiedImmediate(w, emit) : ShiftImmediate(w, pc, emit);
        if ((w & 0x9F000400) == 0x0F000000) return ByElement(w, pc, emit);
        if ((w & 0x1F000000) != 0x0E000000) return Fc.Unknown;
        if ((w & 0x00200400) == 0x00200400) return ThreeSame(w, pc, emit);
        if ((w & 0x00200C00) == 0x00200000) return ThreeDifferent(w, emit);
        if ((w & 0x003E0C00) == 0x00200800)
        {
            Fc two = TwoRegister(w, emit);
            return two != Fc.Unknown ? two : VectorFp2(w, pc, emit);
        }
        if ((w & 0x003E0C00) == 0x00300800) return AcrossLanes(w, pc, emit);
        if ((w & 0x00E08400) == 0x00000400) return Copy(w, emit);

        if ((w & 0x00208C00) == 0x00000800 && !u)
        {
            // UZP1, TRN1, ZIP1, UZP2, TRN2, ZIP2
            uint opcode = (w >> 12) & 7;
            if ((size == 3 && !q) || (opcode & 3) == 0) return Fc.Unknown;
            switch (opcode)
            {
                case 3 or 7:
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    Tab(opcode == 7 && q ? s_unpckh[size] : s_unpckl[size], X0, X0, rm);
                    if (opcode == 7 && !q) a.VI(P66, M0F, 0x73, 3, X0, X0, 8);
                    StQ(rd, X0, q);
                    return Fc.None;
                case 1 or 5:
                    {
                        if (!emit) return Fc.None;
                        bool odd = opcode == 5;
                        Ld(X0, rn); Ld(X1, rm);
                        if (size == 3) { a.V(P66, M0F, odd ? 0x6D : 0x6C, X0, X0, X1); St(rd, X0); return Fc.None; }
                        if (size == 2)
                        {
                            if (q) a.VI(P0, M0F, 0xC6, X0, X0, X1, odd ? 0xDD : 0x88);
                            else { a.V(P66, M0F, 0x62, X0, X0, X1); if (odd) a.VI(P66, M0F, 0x73, 3, X0, X0, 8); } // n0 m0 n1 m1
                            StQ(rd, X0, q);
                            return Fc.None;
                        }
                        // Bytes and words: the wanted half of every pair alone in its pair, then packed
                        foreach (int x in (ReadOnlySpan<int>)[X0, X1])
                        {
                            if (odd) ShiftImm(2, size + 1, x, x, 8 << size); else LowHalves(size, x);
                        }
                        Pack(size, signed: false, q);
                        St(rd, X0);
                        return Fc.None;
                    }
                default:
                    {
                        // TRN1, TRN2: the even (odd) elements of both, those of the second above those of the first
                        if (!emit) return Fc.None;
                        bool odd = opcode == 6;
                        Ld(X0, rn); Ld(X1, rm);
                        if (size == 3) { a.V(P66, M0F, odd ? 0x6D : 0x6C, X0, X0, X1); St(rd, X0); return Fc.None; }
                        if (odd) ShiftImm(2, size + 1, X0, X0, 8 << size); else LowHalves(size, X0);
                        if (odd) ShiftImm(2, size + 1, X1, X1, 8 << size);
                        ShiftImm(6, size + 1, X1, X1, 8 << size);
                        a.V(P66, M0F, 0xEB, X0, X0, X1);
                        StQ(rd, X0, q);
                        return Fc.None;
                    }
            }
        }
        if ((w & 0x00208400) == 0x00000000 && u)
        {
            // EXT: bytes from the pair of registers
            int imm = (int)(w >> 11) & 15;
            if (size != 0 || (!q && imm >= 8)) return Fc.Unknown;
            if (!emit) return Fc.None;
            if (q) { Ld(X0, rm); a.VMI(P66, M3A, 0x0F, X0, X0, R14, -1, Vr(rn), imm); St(rd, X0); return Fc.None; }
            LdLow(X0, rn, true); LdLow(X1, rm, true);
            a.V(P66, M0F, 0x6C, X0, X0, X1);
            if (imm != 0) a.VI(P66, M0F, 0x73, 3, X0, X0, imm);
            StQ(rd, X0, false);
            return Fc.None;
        }
        if ((w & 0x00208C00) == 0x00000000 && !u)
        {
            // TBL with one table register to four: the host's shuffle gives zero for an index with its top bit set,
            // and a saturating add puts that bit on every index past the table. Each further register's part is the
            // same with 16 more taken from the indices first (which also puts the bit on those of the registers before).
            if (size != 0 || ((w >> 12) & 1) != 0) return Fc.Unknown; // (TBX)
            if (!emit) return Fc.None;
            int tables = (int)((w >> 13) & 3) + 1;
            Ld(X1, rm);
            for (int t = 0; t < tables; t++)
            {
                if (t != 0) OpC(P66, M0F, 0xF8, X1, X1, Rep(0x10, 8), Rep(0x10, 8));
                OpC(P66, M0F, 0xDC, X2, X1, Rep(0x70, 8), Rep(0x70, 8));
                Ld(t == 0 ? X0 : X3, (rn + t) & 31);
                a.V(P66, M38, 0x00, t == 0 ? X0 : X3, t == 0 ? X0 : X3, X2);
                if (t != 0) a.V(P66, M0F, 0xEB, X0, X0, X3);
            }
            StQ(rd, X0, q);
            return Fc.None;
        }
        return Fc.Unknown;
    }

    /// <summary>
    /// XMM0 and XMM1 hold elements of twice the size's width whose values fit the narrow one: the narrow elements
    /// of XMM0, then those of XMM1 (q), or the lower four or two of each in the lower half (not q), into XMM0.
    /// </summary>
    private void Pack(int size, bool signed, bool q)
    {
        int op = size == 0 ? (signed ? 0x63 : 0x67) : signed ? 0x6B : 0x22B;
        if (q) { TabR(op, X0, X0, X1); return; }
        a.V(P66, M0F, 0x6C, X0, X0, X1);
        Zero(X1);
        TabR(op, X0, X0, X1);
    }

    /// <summary>
    /// XMM0 holds elements of twice the size's width: narrowed with saturation, which the host's packing does, to the
    /// signed range or, of signed values, to the unsigned one; unsigned values are capped first. Where the narrow
    /// value widened again is not what it was, it saturated (FPSR.QC). Into V[rd]'s lower half, or (q) its upper.
    /// </summary>
    private void NarrowSaturating(int size, bool signedResult, bool unsignedSource, bool q, int rd)
    {
        if (unsignedSource)
        {
            ulong cap = Rep((1UL << (8 << size)) - 1, 16 << size);
            OpC(P66, M38, size == 0 ? 0x3A : 0x3B, X1, X0, cap, cap);
            TabR(size == 0 ? 0x67 : 0x22B, X1, X1, X1);
        }
        else TabR(size == 0 ? (signedResult ? 0x63 : 0x67) : signedResult ? 0x6B : 0x22B, X1, X0, X0);
        a.V(P66, M38, (signedResult ? 0x20 : 0x30) + (size == 0 ? 0 : 3), X2, 0, X1);
        TabR(s_cmpeq[size + 1], X2, X2, X0);
        a.V(P66, M0F, 0xD7, RAX, 0, X2);
        a.AluI(CMP, false, RAX, 0xFFFF);
        byte* exact = a.Jcc8(CcE);
        a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrQc);
        a.Here8(exact);
        Low64(X1);
        if (q) { LdLow(X2, rd, true); a.V(P66, M0F, 0x6C, X1, X2, X1); }
        St(rd, X1);
    }

    /// <summary>
    /// XMM0 = the upper halves of twice the products of its words and XMM1's (SQDMULH), or of that rounded
    /// (SQRDMULH, which is the host's own). -32768 by -32768 alone is past the range, and comes out as 0x8000,
    /// which nothing else gives: there the result is the largest value, and FPSR.QC is set.
    /// </summary>
    private void DoublingHigh(bool rounding)
    {
        if (rounding) a.V(P66, M38, 0x0B, X2, X0, X1);
        else
        {
            a.V(P66, M0F, 0xE5, X2, X0, X1);
            a.V(P66, M0F, 0xD5, X3, X0, X1);
            ShiftImm(6, 1, X2, X2, 1);
            ShiftImm(2, 1, X3, X3, 15);
            a.V(P66, M0F, 0xEB, X2, X2, X3);
        }
        OpC(P66, M0F, 0x75, X3, X2, Rep(0x8000, 16), Rep(0x8000, 16));
        a.V(P66, M0F, 0xEF, X0, X2, X3);
        Test(X3);
        byte* inside = a.Jcc8(CcE);
        a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrQc);
        a.Here8(inside);
    }

    private Fc ModifiedImmediate(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, op = ((w >> 29) & 1) != 0;
        int cmode = (int)(w >> 12) & 15, rd = (int)w & 31;
        uint imm8 = ((w >> 16) & 7) << 5 | ((w >> 5) & 31);
        if (((w >> 11) & 1) != 0) return Fc.Unknown;
        ulong imm;
        int kind = 0; // 0 move, 1 ORR, 2 BIC
        switch (cmode >> 1)
        {
            case <= 3: imm = Rep((ulong)imm8 << (8 * (cmode >> 1)), 32); break;
            case 4 or 5: imm = Rep((ulong)imm8 << (8 * (cmode >> 1 & 1)), 16); break;
            case 6: imm = Rep((cmode & 1) == 0 ? (ulong)imm8 << 8 | 0xFF : (ulong)imm8 << 16 | 0xFFFF, 32); break;
            default:
                if ((cmode & 1) == 0)
                {
                    if (!op) imm = Rep(imm8, 8);
                    else { imm = 0; for (int b = 0; b < 8; b++) if ((imm8 >> b & 1) != 0) imm |= 0xFFUL << (8 * b); }
                }
                else if (!op) imm = Rep(FpImm(imm8, false), 32);
                else { if (!q) return Fc.Unknown; imm = FpImm(imm8, true); }
                break;
        }
        if (cmode < 12)
        {
            if ((cmode & 1) != 0) kind = op ? 2 : 1;
            else if (op) imm = ~imm; // MVNI
        }
        else if (cmode < 14 && op) imm = ~imm;
        if (!emit) return Fc.None;

        if (imm == 0) Zero(X0);
        else if (imm == ulong.MaxValue && q) Ones(X0);
        else
        {
            a.MovRI(RAX, imm);
            FromGpr(X0, RAX, true);
            if (q) a.V(P66, M0F, 0x6C, X0, X0, X0);
        }
        if (kind == 1) Op(P66, M0F, 0xEB, X0, X0, rd);
        else if (kind == 2) Op(P66, M0F, 0xDF, X0, X0, rd);
        StQ(rd, X0, q || kind == 0);
        return Fc.None;
    }

    private Fc Copy(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, op = ((w >> 29) & 1) != 0;
        int imm5 = (int)(w >> 16) & 31, imm4 = (int)(w >> 11) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if ((imm5 & 15) == 0) return Fc.Unknown;
        int size = BitOperations.TrailingZeroCount(imm5), index = imm5 >> (size + 1), at = index << size;
        if (op)
        {
            // INS from an element
            if (!q) return Fc.Unknown;
            if (!emit) return Fc.None;
            a.Load(size, false, false, RCX, R14, -1, Vr(rn) + ((imm4 >> size) << size));
            a.Store(size, RCX, R14, -1, Vr(rd) + at);
            return Fc.None;
        }
        switch (imm4)
        {
            case 0:
                // DUP of an element
                if (size == 3 && !q) return Fc.Unknown;
                if (!emit) return Fc.None;
                a.VM(P66, M38, s_broadcast[size] & 0xFF, X0, 0, R14, -1, Vr(rn) + at);
                StQ(rd, X0, q);
                return Fc.None;
            case 1:
                // DUP of a general register
                if (size == 3 && !q) return Fc.Unknown;
                if (!emit) return Fc.None;
                FromGpr(X0, SrcZ(rn, RAX), size == 3);
                a.V(P66, M38, s_broadcast[size] & 0xFF, X0, 0, X0);
                StQ(rd, X0, q);
                return Fc.None;
            case 3:
                // INS from a general register
                if (!q) return Fc.Unknown;
                if (!emit) return Fc.None;
                a.Store(size, SrcZ(rn, RCX), R14, -1, Vr(rd) + at);
                return Fc.None;
            case 5 or 7:
                {
                    // SMOV, UMOV
                    bool signed = imm4 == 5;
                    if (signed ? size > (q ? 2 : 1) : q ? size != 3 : size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    if (rd == 31) return Fc.None;
                    int d = Dst(rd, RAX);
                    a.Load(size, signed, q, d, R14, -1, Vr(rn) + at);
                    Commit(rd, d);
                    return Fc.None;
                }
            default: return Fc.Unknown;
        }
    }

    private Fc ThreeSame(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, opcode = (int)(w >> 11) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        switch (opcode)
        {
            case 0x03:
                if (!emit) return Fc.None;
                switch ((u ? 4 : 0) | size)
                {
                    case 0: Ld(X0, rn); Op(P66, M0F, 0xDB, X0, X0, rm); break;                            // AND
                    case 1: Ld(X0, rm); Op(P66, M0F, 0xDF, X0, X0, rn); break;                            // BIC
                    case 2: Ld(X0, rn); if (rm != rn) Op(P66, M0F, 0xEB, X0, X0, rm); break;              // ORR, MOV
                    case 3: Ld(X0, rm); Ones(X1); a.V(P66, M0F, 0xEF, X0, X0, X1); Op(P66, M0F, 0xEB, X0, X0, rn); break; // ORN
                    case 4: Ld(X0, rn); Op(P66, M0F, 0xEF, X0, X0, rm); break;                            // EOR
                    case 5:                                                                              // BSL
                        Ld(X0, rn); Op(P66, M0F, 0xEF, X0, X0, rm); Op(P66, M0F, 0xDB, X0, X0, rd); Op(P66, M0F, 0xEF, X0, X0, rm);
                        break;
                    case 6:                                                                              // BIT
                        Ld(X0, rd); Op(P66, M0F, 0xEF, X1, X0, rn); Op(P66, M0F, 0xDB, X1, X1, rm); a.V(P66, M0F, 0xEF, X0, X0, X1);
                        break;
                    default:                                                                             // BIF
                        Ld(X0, rd); Op(P66, M0F, 0xEF, X1, X0, rn); Ld(X2, rm); a.V(P66, M0F, 0xDF, X1, X2, X1); a.V(P66, M0F, 0xEF, X0, X0, X1);
                        break;
                }
                StQ(rd, X0, q);
                return Fc.None;
            case 0x10:
                if (size == 3 && !q) return Fc.Unknown;
                if (!emit) return Fc.None;
                Ld(X0, rn);
                Tab((u ? s_sub : s_add)[size], X0, X0, rm);
                StQ(rd, X0, q);
                return Fc.None;
            case 0x11:
                if (size == 3 && !q) return Fc.Unknown;
                if (!emit) return Fc.None;
                Ld(X0, rn);
                if (u) Tab(s_cmpeq[size], X0, X0, rm);
                else
                {
                    // CMTST: some bit in both
                    Op(P66, M0F, 0xDB, X0, X0, rm);
                    Zero(X1);
                    TabR(s_cmpeq[size], X0, X0, X1);
                    Ones(X1);
                    a.V(P66, M0F, 0xEF, X0, X0, X1);
                }
                StQ(rd, X0, q);
                return Fc.None;
            case 0x06 or 0x07:
                {
                    // CMGT, CMHI; CMGE, CMHS. Unsigned: by the signed compare of both with their top bits turned
                    if (size == 3 && !q) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    bool orEqual = opcode == 7;
                    int first = orEqual ? rm : rn, second = orEqual ? rn : rm; // n >= m is not m > n
                    Ld(X0, first);
                    if (u)
                    {
                        ulong top = Rep(1UL << ((8 << size) - 1), 8 << size);
                        OpC(P66, M0F, 0xEF, X0, X0, top, top);
                        Ld(X1, second);
                        OpC(P66, M0F, 0xEF, X1, X1, top, top);
                        TabR(s_cmpgt[size], X0, X0, X1);
                    }
                    else Tab(s_cmpgt[size], X0, X0, second);
                    if (orEqual) { Ones(X1); a.V(P66, M0F, 0xEF, X0, X0, X1); }
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x0C or 0x0D:
                {
                    if (size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    Tab((opcode == 0x0C ? (u ? s_umax : s_smax) : u ? s_umin : s_smin)[size], X0, X0, rm);
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x08:
                {
                    // SSHL, USHL: left by the signed byte at the bottom of the other operand's element, right
                    // when that is negative. The host shifts 32 and 64-bit elements by variable counts and gives
                    // zero (or the sign) for a count past the width, as A64 does.
                    if (size == 3 && (!q || !u)) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    if (size >= 2)
                    {
                        Ld(X1, rm);
                        if (size == 2) { ShiftImm(6, 2, X1, X1, 24); ShiftImm(4, 2, X1, X1, 24); }
                        else
                        {
                            ShiftImm(6, 3, X1, X1, 56); ShiftImm(2, 3, X1, X1, 56);
                            OpC(P66, M0F, 0xEF, X1, X1, 0x80, 0x80); OpC(P66, M0F, 0xFB, X1, X1, 0x80, 0x80);
                        }
                        Ld(X0, rn);
                        VariableShift(size == 3, u);
                        StQ(rd, X0, q);
                        return Fc.None;
                    }
                    // Bytes and words: as 32-bit elements, four at a time
                    int per = size == 0 ? 4 : 8, groups = (q ? 16 : 8) / per, extend = size == 0 ? 0x21 : 0x23;
                    for (int g = 0; g < groups; g++)
                    {
                        a.VM(P66, M38, u ? extend + 0x10 : extend, X0, 0, R14, -1, Vr(rn) + g * per);
                        a.VM(P66, M38, extend, X1, 0, R14, -1, Vr(rm) + g * per);
                        if (size == 1) { ShiftImm(6, 2, X1, X1, 24); ShiftImm(4, 2, X1, X1, 24); }
                        VariableShift(false, u);
                        ulong keep = size == 0 ? 0x000000FF000000FFUL : 0x0000FFFF0000FFFFUL;
                        OpC(P66, M0F, 0xDB, 4 + g, X0, keep, keep);
                    }
                    // XMM4.. hold the groups: to words, to bytes
                    Zero(X1);
                    a.V(P66, M38, 0x2B, X0, 4, groups > 1 ? 5 : X1);
                    if (size == 0)
                    {
                        if (groups == 4) a.V(P66, M38, 0x2B, X2, 6, 7); else Zero(X2);
                        a.V(P66, M0F, 0x67, X0, X0, X2);
                    }
                    St(rd, X0);
                    return Fc.None;
                }
            case 0x13:
                // MUL of words and of doublewords
                if (u || size is 0 or 3) return Fc.Unknown;
                if (!emit) return Fc.None;
                Ld(X0, rn);
                Tab(size == 1 ? 0xD5 : 0x240, X0, X0, rm);
                StQ(rd, X0, q);
                return Fc.None;
            case 0x17 or 0x14 or 0x15:
                {
                    // ADDP, and the pairwise maxima and minima
                    bool add = opcode == 0x17;
                    if (add ? u || (size == 3 && !q) : size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rn); Ld(X1, rm);
                    if (size == 3)
                    {
                        a.V(P66, M0F, 0x6C, X2, X0, X1);
                        a.V(P66, M0F, 0x6D, X0, X0, X1);
                        a.V(P66, M0F, 0xD4, X0, X0, X2);
                        St(rd, X0);
                        return Fc.None;
                    }
                    if (size == 2)
                    {
                        // The even elements of both, and the odd ones
                        a.VI(P0, M0F, 0xC6, X2, X0, X1, 0x88);
                        a.VI(P0, M0F, 0xC6, X0, X0, X1, 0xDD);
                        TabR(add ? s_add[2] : (opcode == 0x14 ? (u ? s_umax : s_smax) : u ? s_umin : s_smin)[2], X0, X0, X2);
                        if (!q) a.VI(P66, M0F, 0x70, X0, 0, X0, 0x08);
                        StQ(rd, X0, q);
                        return Fc.None;
                    }
                    // Bytes and words: each pair's two as elements of twice the width, the operation there, packed
                    bool signed = !add && !u;
                    foreach (int x in (ReadOnlySpan<int>)[X0, X1])
                    {
                        int odd = x + 2;
                        ShiftImm(signed ? 4 : 2, size + 1, odd, x, 8 << size);
                        if (signed) { ShiftImm(6, size + 1, x, x, 8 << size); ShiftImm(4, size + 1, x, x, 8 << size); }
                        else LowHalves(size, x);
                        // (the host's operations of the wide element: its signed and unsigned ones exist where the narrow ones do not)
                        int wide = add ? s_add[size + 1] : (opcode == 0x14 ? (u ? s_umax : s_smax) : u ? s_umin : s_smin)[size + 1];
                        TabR(wide, x, x, odd);
                        if (add) LowHalves(size, x);
                    }
                    Pack(size, signed, q);
                    St(rd, X0);
                    return Fc.None;
                }
            case 0x16 when size == 1:
                // SQDMULH, SQRDMULH of words
                if (!emit) return Fc.Clob;
                LdQ(X0, rn, q); LdQ(X1, rm, q);
                DoublingHigh(rounding: u);
                St(rd, X0);
                return Fc.Clob;
            case 0x12:
                // MLA, MLS of words and doublewords
                if (size is 0 or 3) return Fc.Unknown;
                if (!emit) return Fc.None;
                Ld(X0, rn);
                Tab(size == 1 ? 0xD5 : 0x240, X0, X0, rm);
                if (u) { Ld(X1, rd); TabR(s_sub[size], X0, X1, X0); } else Tab(s_add[size], X0, X0, rd);
                StQ(rd, X0, q);
                return Fc.None;
            case 0x0E or 0x0F:
                // SABD, UABD: the larger less the smaller; SABA, UABA: that, added to the register
                if (size == 3) return Fc.Unknown;
                if (!emit) return Fc.None;
                Ld(X0, rn);
                Tab((u ? s_umax : s_smax)[size], X1, X0, rm);
                Tab((u ? s_umin : s_smin)[size], X0, X0, rm);
                TabR(s_sub[size], X0, X1, X0);
                if (opcode == 0x0F) Tab(s_add[size], X0, X0, rd);
                StQ(rd, X0, q);
                return Fc.None;
            case 0x00 or 0x02:
                {
                    // SHADD, UHADD: half the sum; SRHADD, URHADD: rounded up. Of 32 bits: what both have plus (or
                    // what either has less) half of what one has. Bytes and words: the host has the unsigned rounded
                    // one, which is one more than the other where one operand is odd; signed ones moved into the
                    // unsigned range and back.
                    if (size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    bool round = opcode == 2;
                    Ld(X0, rn); Ld(X1, rm);
                    if (size == 2)
                    {
                        a.V(P66, M0F, 0xEF, X2, X0, X1);
                        ShiftImm(u ? 2 : 4, 2, X2, X2, 1);
                        a.V(P66, M0F, round ? 0xEB : 0xDB, X0, X0, X1);
                        TabR((round ? s_sub : s_add)[2], X0, X0, X2);
                        StQ(rd, X0, q);
                        return Fc.None;
                    }
                    int bits = 8 << size;
                    ulong bias = Rep(1UL << (bits - 1), bits), one = Rep(1, bits);
                    if (!u) { OpC(P66, M0F, 0xEF, X0, X0, bias, bias); OpC(P66, M0F, 0xEF, X1, X1, bias, bias); }
                    a.V(P66, M0F, size == 0 ? 0xE0 : 0xE3, X2, X0, X1);
                    if (!round)
                    {
                        a.V(P66, M0F, 0xEF, X0, X0, X1);
                        OpC(P66, M0F, 0xDB, X0, X0, one, one);
                        TabR(s_sub[size], X2, X2, X0);
                    }
                    if (!u) OpC(P66, M0F, 0xEF, X2, X2, bias, bias);
                    StQ(rd, X2, q);
                    return Fc.None;
                }
            case 0x01 or 0x05 when size == 2 && !u:
                {
                    // SQADD, SQSUB of 32 bits. The plain result left the range where the operands' signs are the
                    // same (for a difference: not the same) and the result's is not the first one's; then it is the
                    // end of the range on the first operand's side.
                    if (!emit) return Fc.Clob;
                    bool minus = opcode == 5;
                    LdQ(X0, rn, q); LdQ(X1, rm, q);
                    TabR((minus ? s_sub : s_add)[2], X2, X0, X1);
                    a.V(P66, M0F, 0xEF, X3, X0, X2);
                    a.V(P66, M0F, 0xEF, X1, minus ? X0 : X2, X1);
                    a.V(P66, M0F, 0xDB, X3, X3, X1);
                    ShiftImm(4, 2, X3, X3, 31);
                    ShiftImm(4, 2, X0, X0, 31);
                    OpC(P66, M0F, 0xEF, X0, X0, Rep(0x7FFFFFFF, 32), Rep(0x7FFFFFFF, 32));
                    a.VI(P66, M3A, 0x4C, X0, X2, X0, X3 << 4);
                    Test(X3);
                    byte* inside = a.Jcc8(CcE);
                    a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrQc);
                    a.Here8(inside);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x01 or 0x05:
                {
                    // SQADD, UQADD, SQSUB, UQSUB of bytes and words: the host saturates as A64 does; where the
                    // result is not the plain sum or difference, it did (FPSR.QC)
                    if (size > 1) return Fc.Unknown;
                    if (!emit) return Fc.Clob;
                    bool sub = opcode == 5;
                    Ld(X0, rn);
                    Tab((sub ? (u ? 0xD8 : 0xE8) : u ? 0xDC : 0xEC) + size, X1, X0, rm);
                    Tab((sub ? s_sub : s_add)[size], X2, X0, rm);
                    TabR(s_cmpeq[size], X2, X2, X1);
                    a.V(P66, M0F, 0xD7, RAX, 0, X2);
                    if (q) a.AluI(CMP, false, RAX, 0xFFFF); else { a.Movzx8(RAX, RAX); a.AluI(CMP, false, RAX, 0xFF); }
                    byte* exact = a.Jcc8(CcE);
                    a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrQc);
                    a.Here8(exact);
                    StQ(rd, X1, q);
                    return Fc.Clob;
                }
            default: return opcode >= 0x18 ? VectorFp3(w, pc, emit) : Fc.Unknown;
        }
    }

    /// <summary>
    /// XMM0 = XMM0 shifted by the signed counts in XMM1, element by element (32 or 64 bits): left, or right for a
    /// negative count, where unsigned says which right.
    /// </summary>
    private void VariableShift(bool wide, bool unsigned)
    {
        Zero(X2);
        a.V(P66, M0F, wide ? 0xFB : 0xFA, X2, X2, X1);                 // the counts negated
        a.V(P66, M38, 0x47, X3, X0, X1, w: wide);                      // left
        a.V(P66, M38, unsigned ? 0x45 : 0x46, X0, X0, X2, w: wide);    // right
        // The right one where the count is negative
        if (wide) { Zero(X2); a.V(P66, M38, 0x37, X2, X2, X1); } else ShiftImm(4, 2, X2, X1, 31);
        a.VI(P66, M3A, 0x4C, X0, X3, X0, X2 << 4);
    }

    /// <summary>
    /// Multiplications by one element of a register (MUL, MLA, MLS, and the widening ones with and without a sum):
    /// the element in every place first, and then as for two vectors.
    /// </summary>
    private Fc ByElement(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (opcode is 1 or 5 or 9) return FpByElement(w, pc, emit);
        int h = (int)(w >> 11) & 1, l = (int)(w >> 21) & 1, m = (int)(w >> 20) & 1, rm = (int)(w >> 16) & 15, index;
        if (size == 1) index = h << 2 | l << 1 | m;
        else if (size == 2) { index = h << 1 | l; rm |= m << 4; }
        else return Fc.Unknown;
        bool wide = opcode is 2 or 6 or 10;
        if (opcode is 12 or 13 && !u && size == 1)
        {
            // SQDMULH, SQRDMULH of words by one
            if (!emit) return Fc.Clob;
            a.VM(P66, M38, s_broadcast[1] & 0xFF, X1, 0, R14, -1, Vr(rm) + (index << 1));
            LdQ(X0, rn, q);
            DoublingHigh(rounding: opcode == 13);
            St(rd, X0);
            return Fc.Clob;
        }
        if (!wide && !(opcode == 8 && !u) && !(opcode is 0 or 4 && u)) return Fc.Unknown; // (the other saturating ones, and FP)
        if (!emit) return Fc.None;
        a.VM(P66, M38, s_broadcast[size] & 0xFF, X1, 0, R14, -1, Vr(rm) + (index << size));
        if (wide)
        {
            // SMLAL, UMLAL (2); SMLSL, UMLSL (6); SMULL, UMULL (10). The host's 32 by 32 looks at the lower halves only.
            int extend = (u ? 0x30 : 0x20) + (size == 1 ? 3 : 5);
            a.VM(P66, M38, extend, X0, 0, R14, -1, Vr(rn) + (q ? 8 : 0));
            if (size == 1) a.V(P66, M38, extend, X1, 0, X1);
            TabR(size == 1 ? 0x240 : u ? 0xF4 : 0x228, X0, X0, X1);
            if (opcode == 2) Tab(s_add[size + 1], X0, X0, rd);
            else if (opcode == 6) { Ld(X1, rd); TabR(s_sub[size + 1], X0, X1, X0); }
            St(rd, X0);
            return Fc.None;
        }
        Ld(X0, rn);
        TabR(size == 1 ? 0xD5 : 0x240, X0, X0, X1);
        if (opcode == 0) Tab(s_add[size], X0, X0, rd);
        else if (opcode == 4) { Ld(X1, rd); TabR(s_sub[size], X0, X1, X0); }
        StQ(rd, X0, q);
        return Fc.None;
    }

    /// <summary>The instructions whose result's elements are twice (or half) as wide as their operands'.</summary>
    private Fc ThreeDifferent(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, opcode = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (size == 3)
        {
            // PMULL, PMULL2 of 64 bits: the host's carry-less multiplication
            if (opcode != 14 || u || !_clmul) return Fc.Unknown;
            if (!emit) return Fc.None;
            Ld(X0, rn);
            a.VMI(P66, M3A, 0x44, X0, X0, R14, -1, Vr(rm), q ? 0x11 : 0x00);
            St(rd, X0);
            return Fc.None;
        }
        int half = q ? 8 : 0, bits = 8 << size;
        int extend = (u ? 0x30 : 0x20) + (size == 0 ? 0 : size == 1 ? 3 : 5);
        switch (opcode)
        {
            case 0 or 2 or 12 or 8 or 10:
                // ADDL, SUBL, MULL: both operands widened; MLAL, MLSL: the product to, or from, what the register has
                if (!emit) return Fc.None;
                a.VM(P66, M38, extend, X0, 0, R14, -1, Vr(rn) + half);
                a.VM(P66, M38, extend, X1, 0, R14, -1, Vr(rm) + half);
                TabR(opcode == 0 ? s_add[size + 1] : opcode == 2 ? s_sub[size + 1] : size == 0 ? 0xD5 : size == 1 ? 0x240 : u ? 0xF4 : 0x228, X0, X0, X1);
                if (opcode == 8) Tab(s_add[size + 1], X0, X0, rd);
                else if (opcode == 10) { Ld(X1, rd); TabR(s_sub[size + 1], X0, X1, X0); }
                St(rd, X0);
                return Fc.None;
            case 1 or 3:
                // ADDW, SUBW: the second operand widened
                if (!emit) return Fc.None;
                a.VM(P66, M38, extend, X1, 0, R14, -1, Vr(rm) + half);
                Ld(X0, rn);
                TabR((opcode == 1 ? s_add : s_sub)[size + 1], X0, X0, X1);
                St(rd, X0);
                return Fc.None;
            case 4 or 6:
                {
                    // ADDHN, SUBHN, and with rounding: the upper halves of the sums or differences
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    Tab((opcode == 4 ? s_add : s_sub)[size + 1], X0, X0, rm);
                    if (u)
                    {
                        ulong round = Rep(1UL << (bits - 1), 2 * bits);
                        int add = s_add[size + 1];
                        OpC(P66, M0F, add, X0, X0, round, round);
                    }
                    ShiftImm(2, size + 1, X0, X0, bits);
                    if (size == 2) a.VI(P66, M0F, 0x70, X0, 0, X0, 0x08);
                    else { Zero(X1); TabR(size == 0 ? 0x67 : 0x22B, X0, X0, X1); }
                    Low64(X0);
                    if (q) { LdLow(X1, rd, true); a.V(P66, M0F, 0x6C, X0, X1, X0); }
                    St(rd, X0);
                    return Fc.None;
                }
            default: return Fc.Unknown;
        }
    }

    private Fc TwoRegister(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        switch (opcode)
        {
            case 0x05:
                if (size != 0) return Fc.Unknown; // (RBIT with U)
                if (!emit) return Fc.None;
                if (u) { Ones(X0); Op(P66, M0F, 0xEF, X0, X0, rn); } // NOT
                else
                {
                    // CNT: the bits of each byte, by its two halves in a table
                    ulong nibble = Rep(0x0F, 8);
                    Ld(X0, rn);
                    ShiftImm(2, 1, X1, X0, 4);
                    OpC(P66, M0F, 0xDB, X0, X0, nibble, nibble);
                    OpC(P66, M0F, 0xDB, X1, X1, nibble, nibble);
                    a.VM(PF3, M0F, 0x6F, X2, 0, R13, -1, _e.Constant(0x0302020102010100, 0x0403030203020201));
                    a.V(P66, M38, 0x00, X0, X2, X0);
                    a.V(P66, M38, 0x00, X1, X2, X1);
                    a.V(P66, M0F, 0xFC, X0, X0, X1);
                }
                StQ(rd, X0, q);
                return Fc.None;
            case 0x08 or 0x09 or 0x0A:
                {
                    // Compares with zero: CMGT, CMGE; CMEQ, CMLE; CMLT
                    if ((size == 3 && !q) || (opcode == 0x0A && u)) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    bool invert = false;
                    if (opcode == 0x09 && !u) { Zero(X0); Tab(s_cmpeq[size], X0, X0, rn); }
                    else if (opcode == 0x0A || (opcode == 0x08 && u))
                    {
                        // below zero, or its opposite
                        Zero(X0);
                        Tab(s_cmpgt[size], X0, X0, rn);
                        invert = opcode == 0x08;
                    }
                    else
                    {
                        // above zero, or its opposite
                        Ld(X0, rn);
                        Zero(X1);
                        TabR(s_cmpgt[size], X0, X0, X1);
                        invert = opcode == 0x09;
                    }
                    if (invert) { Ones(X1); a.V(P66, M0F, 0xEF, X0, X0, X1); }
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x13 when u:
                // SHLL, SHLL2: widened, and shifted left by the narrow width
                if (size == 3) return Fc.Unknown;
                if (!emit) return Fc.None;
                a.VM(P66, M38, 0x30 + (size == 0 ? 0 : size == 1 ? 3 : 5), X0, 0, R14, -1, Vr(rn) + (q ? 8 : 0));
                ShiftImm(6, size + 1, X0, X0, 8 << size);
                St(rd, X0);
                return Fc.None;
            case 0x02 or 0x06:
                {
                    // SADDLP, UADDLP: neighbours summed into elements of twice the width; SADALP, UADALP: added to
                    // the register. The host multiplies neighbours and sums them: by ones.
                    if (size == 3 || (size == 2 && !u)) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    if (size == 0)
                    {
                        ulong ones = Rep(1, 8);
                        if (u) OpC(P66, M38, 0x04, X0, X0, ones, ones);
                        else { a.VM(PF3, M0F, 0x6F, X1, 0, R13, -1, _e.Constant(ones, ones)); a.V(P66, M38, 0x04, X0, X1, X0); }
                    }
                    else if (size == 1 && !u) OpC(P66, M0F, 0xF5, X0, X0, Rep(1, 16), Rep(1, 16));
                    else
                    {
                        ShiftImm(2, size + 1, X1, X0, 8 << size);
                        LowHalves(size, X0);
                        TabR(s_add[size + 1], X0, X0, X1);
                    }
                    if (opcode == 6) Tab(s_add[size + 1], X0, X0, rd);
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x0B:
                if (size == 3 && (!q || !u)) return Fc.Unknown;
                if (!emit) return Fc.None;
                if (u) { Zero(X0); Tab(s_sub[size], X0, X0, rn); }                  // NEG
                else Op(P66, M38, 0x1C + size, X0, 0, rn);                          // ABS
                StQ(rd, X0, q);
                return Fc.None;
            case 0x00 or 0x01:
                {
                    // REV64, REV32, REV16: the bytes of each element, the other way round within every group
                    int group = opcode == 1 ? 1 : u ? 2 : 3; // log2 of the group's bytes
                    if (opcode == 1 && u || size >= group) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    ulong low = 0, high = 0;
                    for (int b = 0; b < 16; b++)
                    {
                        int inGroup = b & ((1 << group) - 1), element = inGroup >> size, within = inGroup & ((1 << size) - 1);
                        int from = (b & ~((1 << group) - 1)) | (((1 << (group - size)) - 1 - element) << size) | within;
                        if (b < 8) low |= (ulong)from << (8 * b); else high |= (ulong)from << (8 * (b - 8));
                    }
                    Ld(X0, rn);
                    OpC(P66, M38, 0x00, X0, X0, low, high);
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x12 or 0x14 when u || opcode == 0x14:
                // SQXTUN; SQXTN, UQXTN
                if (size >= 2) return Fc.Unknown;
                if (!emit) return Fc.Clob;
                Ld(X0, rn);
                NarrowSaturating(size, signedResult: opcode == 0x14 && !u, unsignedSource: opcode == 0x14 && u, q, rd);
                return Fc.Clob;
            case 0x12:
                {
                    // XTN, XTN2: the lower half of every element
                    if (u || size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    ulong low = 0;
                    for (int b = 0; b < 8; b++) low |= (ulong)((b >> size << (size + 1)) | (b & ((1 << size) - 1))) << (8 * b);
                    Ld(X0, rn);
                    OpC(P66, M38, 0x00, X0, X0, low, Rep(0x80, 8));
                    if (q) { LdLow(X1, rd, true); a.V(P66, M0F, 0x6C, X0, X1, X0); }
                    St(rd, X0);
                    return Fc.None;
                }
            default: return Fc.Unknown;
        }
    }

    private Fc AcrossLanes(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        switch (opcode)
        {
            case 0x0F or 0x0C when u && q && (size & 1) == 0:
                {
                    // FMAXV, FMINV of four singles, and FMAXNMV, FMINNMV, which differ from them where there is a
                    // NaN: then it is the interpreter's. The halves against each other, then the two that are left;
                    // both orders each time, for the zeros' signs (as FMAX of vectors).
                    if (!emit) return Fc.Clob;
                    bool max = size < 2;
                    GuardFpcr(pc);
                    Ld(X0, rn);
                    a.VI(P0, M0F, 0xC2, X2, X0, X0, 0x03);
                    Test(X2);
                    HandBackIf(CcNE, pc);
                    for (int step = 0; step < 2; step++)
                    {
                        a.VI(P66, M0F, 0x70, X1, 0, X0, step == 0 ? 0x4E : 0xB1);
                        a.V(P0, M0F, max ? 0x5F : 0x5D, X2, X0, X1);
                        a.V(P0, M0F, max ? 0x5F : 0x5D, X3, X1, X0);
                        a.V(P66, M0F, max ? 0xDB : 0xEB, X0, X2, X3);
                    }
                    Zero(X1);
                    a.V(PF3, M0F, 0x10, X0, X1, X0);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x1B or 0x03 when size == 0 && (opcode == 0x1B ? !u : u):
                // ADDV and UADDLV of bytes: the host sums the bytes of each half
                if (!emit) return Fc.None;
                if (q) Ld(X0, rn); else LdLow(X0, rn, true);
                Zero(X1);
                a.V(P66, M0F, 0xF6, X0, X0, X1);
                if (q) { a.VI(P66, M0F, 0x70, X1, 0, X0, 0xEE); a.V(P66, M0F, 0xD4, X0, X0, X1); }
                if (opcode == 0x1B) OpC(P66, M0F, 0xDB, X0, X0, 0xFF, 0); else Low64(X0);
                St(rd, X0);
                return Fc.None;
            case 0x0A or 0x1A or 0x1B:
                {
                    // SMAXV, UMAXV, SMINV, UMINV, ADDV: halves against halves until one element is left
                    if (size == 3 || (size == 2 && !q) || (opcode == 0x1B && u)) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    int op = opcode == 0x1B ? s_add[size] : (opcode == 0x0A ? (u ? s_umax : s_smax) : u ? s_umin : s_smin)[size];
                    Ld(X0, rn);
                    for (int bytes = q ? 8 : 4; bytes >= 1 << size; bytes >>= 1)
                    {
                        a.VI(P66, M0F, 0x73, 3, X1, X0, bytes);
                        TabR(op, X0, X0, X1);
                    }
                    ulong mask = size == 2 ? uint.MaxValue : (1UL << (8 << size)) - 1;
                    OpC(P66, M0F, 0xDB, X0, X0, mask, 0);
                    St(rd, X0);
                    return Fc.None;
                }
            default: return Fc.Unknown;
        }
    }

    private Fc ShiftImmediate(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int immhb = (int)(w >> 16) & 0x7F, opcode = (int)(w >> 11) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int size = 31 - BitOperations.LeadingZeroCount((uint)immhb >> 3), bits = 8 << size;
        int right = 2 * bits - immhb, left = immhb - bits;
        // X0 = X0 shifted right in every element, by a count below the width (unsigned: the width too). X1 is used.
        void Right(bool signed, int by)
        {
            if (by == 0) return;
            if (!signed)
            {
                if (by == bits) Zero(X0);
                else if (size == 0)
                {
                    ulong keep = Rep(0xFFu >> by, 8);
                    ShiftImm(2, 1, X0, X0, by);
                    OpC(P66, M0F, 0xDB, X0, X0, keep, keep);
                }
                else ShiftImm(2, size, X0, X0, by);
            }
            else if (size == 0)
            {
                // (x >> n, unsigned, with the bits that came in cleared; then the sign: (t ^ m) - m, m the sign's place)
                ulong keep = Rep(0xFFu >> by, 8), sign = Rep(0x80u >> by, 8);
                ShiftImm(2, 1, X0, X0, by);
                OpC(P66, M0F, 0xDB, X0, X0, keep, keep);
                OpC(P66, M0F, 0xEF, X0, X0, sign, sign);
                OpC(P66, M0F, 0xF8, X0, X0, sign, sign);
            }
            else if (size == 3)
            {
                Zero(X1);
                a.V(P66, M38, 0x37, X1, X1, X0);         // all ones where negative
                ShiftImm(2, 3, X0, X0, by);
                ShiftImm(6, 3, X1, X1, 64 - by);
                a.V(P66, M0F, 0xEB, X0, X0, X1);
            }
            else ShiftImm(4, size, X0, X0, by);
        }

        switch (opcode)
        {
            case 0x00 or 0x02 or 0x04 or 0x06:
                {
                    // SSHR, USHR; SSRA, USRA: added to what the register has; SRSHR, URSHR, SRSRA, URSRA: rounded,
                    // which is the bit that the shift drops last, added: shifted by one less, that bit taken, by one more
                    if (size == 3 && !q) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    if (opcode >= 4)
                    {
                        ulong one = Rep(1, bits);
                        Right(!u, right - 1);
                        OpC(P66, M0F, 0xDB, X2, X0, one, one);
                        Right(!u, 1);
                        TabR(s_add[size], X0, X0, X2);
                    }
                    else Right(!u, u ? right : Math.Min(right, bits - 1));
                    if ((opcode & 2) != 0) Tab(s_add[size], X0, X0, rd);
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x08 or 0x0A when u:
                {
                    // SRI, SLI: the shifted bits into the register, whose other bits stay
                    if (size == 3 && !q) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    bool toLeft = opcode == 0x0A;
                    int by = toLeft ? left : right, stay = bits - by; // (the register's lowest bits stay, or its highest)
                    Ld(X0, rn);
                    if (!toLeft) Right(false, by);
                    else if (size == 0)
                    {
                        ulong keep = Rep((0xFFu << by) & 0xFF, 8);
                        ShiftImm(6, 1, X0, X0, by);
                        OpC(P66, M0F, 0xDB, X0, X0, keep, keep);
                    }
                    else ShiftImm(6, size, X0, X0, by);
                    if (stay != bits)
                    {
                        Ld(X1, rd);
                        if (size == 0)
                        {
                            ulong keep = toLeft ? Rep(0xFFu >> stay, 8) : Rep((0xFFu << stay) & 0xFF, 8);
                            OpC(P66, M0F, 0xDB, X1, X1, keep, keep);
                        }
                        else
                        {
                            ShiftImm(toLeft ? 6 : 2, size, X1, X1, stay);
                            ShiftImm(toLeft ? 2 : 6, size, X1, X1, stay);
                        }
                        a.V(P66, M0F, 0xEB, X0, X0, X1);
                    }
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x0A:
                {
                    // SHL
                    if (u || (size == 3 && !q)) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    if (size == 0)
                    {
                        ulong keep = Rep((0xFFu << left) & 0xFF, 8);
                        ShiftImm(6, 1, X0, X0, left);
                        OpC(P66, M0F, 0xDB, X0, X0, keep, keep);
                    }
                    else ShiftImm(6, size, X0, X0, left);
                    StQ(rd, X0, q);
                    return Fc.None;
                }
            case 0x12 or 0x13:
            case 0x10 or 0x11 when u:
                {
                    // SQSHRN, UQSHRN; SQSHRUN (a signed value to the unsigned range); and those rounded: shifted in
                    // the elements of twice the width, then narrowed with saturation
                    if (size >= 2) return Fc.Unknown;
                    if (!emit) return Fc.Clob;
                    bool toUnsigned = opcode < 0x12, unsignedSource = opcode >= 0x12 && u;
                    int kind = unsignedSource ? 2 : 4;
                    Ld(X0, rn);
                    if ((opcode & 1) != 0)
                    {
                        ulong one = Rep(1, 2 * bits);
                        ShiftImm(kind, size + 1, X0, X0, right - 1);
                        OpC(P66, M0F, 0xDB, X2, X0, one, one);
                        ShiftImm(kind, size + 1, X0, X0, 1);
                        TabR(s_add[size + 1], X0, X0, X2);
                    }
                    else ShiftImm(kind, size + 1, X0, X0, right);
                    NarrowSaturating(size, signedResult: !toUnsigned && !unsignedSource, unsignedSource, q, rd);
                    return Fc.Clob;
                }
            case 0x1C when size == 2 && !u:
                {
                    // SCVTF of 32 bits with a binary point: converted (rounded once), and scaled, which is exact
                    if (!emit) return Fc.Clob;
                    GuardFpcr(pc);
                    LdQ(X0, rn, q);
                    a.V(P0, M0F, 0x5B, X0, 0, X0);
                    a.MovRI(RAX, (ulong)(127 - right) << 23);
                    FromGpr(X1, RAX, false);
                    a.V(P66, M38, 0x18, X1, 0, X1);
                    a.V(P0, M0F, 0x59, X0, X0, X1);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x1F when size == 2:
                {
                    // FCVTZS, FCVTZU of singles with a binary point: scaled up, which is exact, and converted as
                    // without one. A value of 2^31 or more is past the integer as it is (and scaled, it could be
                    // past the format): the interpreter's.
                    if (!emit) return Fc.Clob;
                    GuardFpcr(pc);
                    LdQ(X0, rn, q);
                    OpEach(P66, M0F, 0xDB, X1, X0, 0x7FFFFFFFUL, false);
                    a.VMI(P0, M0F, 0xC2, X1, X1, R13, -1, _e.Constant(Each(0x4F000000UL, false), Each(0x4F000000UL, false)), 0x15);
                    Test(X1);
                    HandBackIf(CcNE, pc);
                    a.MovRI(RAX, (ulong)(127 + right) << 23);
                    FromGpr(X1, RAX, false);
                    a.V(P66, M38, 0x18, X1, 0, X1);
                    a.V(P0, M0F, 0x59, X0, X0, X1);
                    SinglesToIntegers(3, u, pc);
                    St(rd, X0);
                    return Fc.Clob;
                }
            case 0x10 or 0x11:
                {
                    // SHRN, SHRN2: the elements of twice the size's width, shifted, their lower halves; RSHRN: rounded (as above)
                    if (u || size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rn);
                    if (opcode == 0x11)
                    {
                        ulong one = Rep(1, 2 * bits);
                        ShiftImm(2, size + 1, X0, X0, right - 1);
                        OpC(P66, M0F, 0xDB, X2, X0, one, one);
                        ShiftImm(2, size + 1, X0, X0, 1);
                        TabR(s_add[size + 1], X0, X0, X2);
                    }
                    else ShiftImm(2, size + 1, X0, X0, right);
                    if (size == 2) a.VI(P66, M0F, 0x70, X0, 0, X0, 0x08);
                    else
                    {
                        LowHalves(size, X0);
                        Zero(X1);
                        TabR(size == 0 ? 0x67 : 0x22B, X0, X0, X1);
                    }
                    Low64(X0);
                    if (q) { LdLow(X1, rd, true); a.V(P66, M0F, 0x6C, X0, X1, X0); }
                    St(rd, X0);
                    return Fc.None;
                }
            case 0x14:
                {
                    // SSHLL, USHLL (SXTL, UXTL) and the forms of the upper half
                    if (size == 3) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    a.VM(P66, M38, (u ? 0x30 : 0x20) + (size == 0 ? 0 : size == 1 ? 3 : 5), X0, 0, R14, -1, Vr(rn) + (q ? 8 : 0));
                    if (left != 0) ShiftImm(6, size + 1, X0, X0, left);
                    St(rd, X0);
                    return Fc.None;
                }
            default: return Fc.Unknown;
        }
    }

    /// <summary>
    /// AES and SHA by the host's own instructions for them. The two architectures cut the algorithms differently:
    /// A64's AESE is the host's last round on the state with the key already in, SHA-256's four rounds are the
    /// host's two taken twice on the state in the host's order of words, SHA-1's rounds are the host's without the
    /// constant that the host adds and A64's caller has added already.
    /// </summary>
    private Fc Crypto(uint w, bool emit)
    {
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31, opcode = (int)(w >> 12) & 7;
        if ((w & 0xFFFFCC00) == 0x4E284800)
        {
            if (!_aes) return Fc.Unknown;
            if (!emit) return Fc.None;
            opcode &= 3;
            if (opcode < 2)
            {
                // AESE, AESD: the last round of the state with the key in it, and no key after
                Ld(X0, rd);
                Op(P66, M0F, 0xEF, X0, X0, rn);
                Zero(X1);
                a.V(P66, M38, opcode == 0 ? 0xDD : 0xDF, X0, X0, X1);
            }
            else if (opcode == 2)
            {
                // AESMC: the columns mixed, which the host has only inside a round: the round's other steps undone first
                Ld(X0, rn);
                Zero(X1);
                a.V(P66, M38, 0xDF, X0, X0, X1);
                a.V(P66, M38, 0xDC, X0, X0, X1);
            }
            else Op(P66, M38, 0xDB, X0, 0, rn); // AESIMC
            St(rd, X0);
            return Fc.None;
        }
        if ((w & 0xFFFFCC00) == 0x5E280800)
        {
            switch (opcode & 3)
            {
                case 0:
                    // SHA1H: a rotation
                    if (!emit) return Fc.Clob;
                    a.MovRM(false, RAX, R14, Vr(rn));
                    a.Shift(ROL, false, RAX, 30);
                    FromGpr(X0, RAX, false);
                    St(rd, X0);
                    return Fc.Clob;
                case 1:
                    // SHA1SU1: T = Vd ^ (Vn >> 32); each word rotated by one, the last also with T's first by two
                    if (!emit) return Fc.None;
                    Ld(X0, rd); Ld(X1, rn);
                    a.VI(P66, M0F, 0x73, 3, X1, X1, 4);
                    a.V(P66, M0F, 0xEF, X0, X0, X1);
                    ShiftImm(6, 2, X1, X0, 1); ShiftImm(2, 2, X2, X0, 31);
                    a.V(P66, M0F, 0xEB, X1, X1, X2);
                    ShiftImm(6, 2, X2, X0, 2); ShiftImm(2, 2, X3, X0, 30);
                    a.V(P66, M0F, 0xEB, X2, X2, X3);
                    a.VI(P66, M0F, 0x73, 7, X2, X2, 12);
                    a.V(P66, M0F, 0xEF, X1, X1, X2);
                    St(rd, X1);
                    return Fc.None;
                case 2:
                    // SHA256SU0
                    if (!_sha) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    Ld(X0, rd); Ld(X1, rn);
                    a.Sse38(0xCC, X0, X1);
                    St(rd, X0);
                    return Fc.None;
                default: return Fc.Unknown;
            }
        }
        switch (opcode)
        {
            case 0 or 1 or 2:
                {
                    // SHA1C, SHA1P, SHA1M: four rounds on a, b, c, d (the host has a in the top word), with e and
                    // the first word of the schedule in the top word of the other operand
                    if (!_sha) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    ulong k = opcode switch { 0 => 0x5A827999, 1 => 0x6ED9EBA1, _ => 0x8F1BBCDC };
                    Ld(X1, rd);
                    a.VI(P66, M0F, 0x70, X1, 0, X1, 0x1B);
                    Ld(X2, rm);
                    OpC(P66, M0F, 0xFA, X2, X2, k << 32 | k, k << 32 | k);
                    a.VI(P66, M0F, 0x70, X2, 0, X2, 0x1B);
                    LdLow(X3, rn, false);
                    a.VI(P66, M0F, 0x73, 7, X3, X3, 12);
                    a.V(P66, M0F, 0xFE, X2, X2, X3);
                    a.Sse3A(0xCC, X1, X2, opcode);
                    a.VI(P66, M0F, 0x70, X0, 0, X1, 0x1B);
                    St(rd, X0);
                    return Fc.None;
                }
            case 3:
                // SHA1SU0: (the upper half of Vd, the lower of Vn) ^ Vd ^ Vm
                if (!emit) return Fc.None;
                Ld(X0, rd); Ld(X1, rn);
                a.VI(P66, M3A, 0x0F, X1, X1, X0, 8);
                a.V(P66, M0F, 0xEF, X1, X1, X0);
                Op(P66, M0F, 0xEF, X1, X1, rm);
                St(rd, X1);
                return Fc.None;
            case 4 or 5:
                {
                    // SHA256H, SHA256H2: a..d and e..h (one of them Vd, the other Vn) as the host's two registers
                    // (f e b a and h g d c from the bottom), four rounds, and the half that is asked for back
                    if (!_sha) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    bool first = opcode == 4;
                    Ld(X1, first ? rd : rn); Ld(X2, first ? rn : rd);
                    a.VI(P66, M0F, 0x70, X1, 0, X1, 0x1B);
                    a.VI(P66, M0F, 0x70, X2, 0, X2, 0x1B);
                    a.V(P66, M0F, 0x6D, X3, X2, X1);
                    a.V(P66, M0F, 0x6C, 4, X2, X1);
                    Ld(X0, rm);
                    a.Sse38(0xCB, 4, X3);
                    a.VI(P66, M0F, 0x70, X0, 0, X0, 0x0E);
                    a.Sse38(0xCB, X3, 4);
                    a.V(P66, M0F, first ? 0x6D : 0x6C, X0, 4, X3);
                    a.VI(P66, M0F, 0x70, X0, 0, X0, 0x1B);
                    St(rd, X0);
                    return Fc.None;
                }
            case 6:
                // SHA256SU1: the host's second schedule step, on Vd plus the words of Vn and Vm that come next
                if (!_sha) return Fc.Unknown;
                if (!emit) return Fc.None;
                Ld(X1, rm);
                a.VMI(P66, M3A, 0x0F, X2, X1, R14, -1, Vr(rn), 4);
                Op(P66, M0F, 0xFE, X0, X2, rd);
                a.Sse38(0xCD, X0, X1);
                St(rd, X0);
                return Fc.None;
            default: return Fc.Unknown;
        }
    }

    /// <summary>RCX = RAX turned right by each of three amounts, the three combined. RDX is used.</summary>
    private void Sigma(int first, int second, int third)
    {
        a.Rorx(RCX, RAX, first);
        a.Rorx(RDX, RAX, second);
        a.Alu(XOR, true, RCX, RDX);
        a.Rorx(RDX, RAX, third);
        a.Alu(XOR, true, RCX, RDX);
    }

    /// <summary>
    /// SHA-512 and SHA-3. The host at hand has instructions for neither. SHA-512's two rounds are the rotations and
    /// sums themselves in the general scratch registers, on the operands where they are in the register file (the
    /// second round works on what the first made); the schedule's two steps and SHA-3's four are the same on both
    /// halves of a register, so they are shifts of vectors.
    /// </summary>
    private Fc Sha512(uint w, bool emit)
    {
        int rm = (int)(w >> 16) & 31, ra = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        void Xor(int dst, int x, int y) => a.V(P66, M0F, 0xEF, dst, x, y);
        // X0 = X0 turned right in each half; X1 is used
        void Turn(int by)
        {
            if (by == 0) return;
            ShiftImm(2, 3, X1, X0, by); ShiftImm(6, 3, X0, X0, 64 - by);
            Xor(X0, X0, X1);
        }

        if ((w & 0xFFE08000) == 0xCE000000)
        {
            // EOR3
            if (!emit) return Fc.None;
            Ld(X0, rn);
            Op(P66, M0F, 0xEF, X0, X0, rm);
            Op(P66, M0F, 0xEF, X0, X0, ra);
            St(rd, X0);
            return Fc.None;
        }
        if ((w & 0xFFE08000) == 0xCE200000)
        {
            // BCAX: Vn ^ (Vm & ~Va)
            if (!emit) return Fc.None;
            Ld(X0, ra);
            Op(P66, M0F, 0xDF, X0, X0, rm);
            Op(P66, M0F, 0xEF, X0, X0, rn);
            St(rd, X0);
            return Fc.None;
        }
        if ((w & 0xFFE00000) == 0xCE800000)
        {
            // XAR: Vn ^ Vm, each half turned right
            if (!emit) return Fc.None;
            Ld(X0, rn);
            Op(P66, M0F, 0xEF, X0, X0, rm);
            Turn((int)(w >> 10) & 63);
            St(rd, X0);
            return Fc.None;
        }
        if ((w & 0xFFFFFC00) == 0xCEC08000)
        {
            // SHA512SU0: to each half of Vd, the small sigma of the half that follows it (the last one's is Vn's first)
            if (!emit) return Fc.None;
            Ld(X1, rn);
            a.VMI(P66, M3A, 0x0F, X2, X1, R14, -1, Vr(rd), 8);
            ShiftImm(2, 3, X3, X2, 7);
            a.V(P66, M0F, 0x6F, X0, 0, X2); Turn(1); Xor(X3, X3, X0);
            a.V(P66, M0F, 0x6F, X0, 0, X2); Turn(8); Xor(X3, X3, X0);
            Op(P66, M0F, 0xD4, X3, X3, rd);
            St(rd, X3);
            return Fc.None;
        }
        if ((w & 0xFFE0F000) != 0xCE608000) return Fc.Unknown; // (SM3, SM4)
        int x = Vr(rn), y = Vr(rm), d = Vr(rd);
        switch ((w >> 10) & 3)
        {
            case 0:
                // SHA512H: two rounds' new e-side sums. In the first the round works on Vm's upper half (with Vn's two
                // as the others), in the second on that sum plus Vm's lower half (with Vm's upper and Vn's lower).
                if (!_bmi2) return Fc.Unknown;
                if (!emit) return Fc.Clob;
                a.MovRM(true, RAX, R14, y + 8);
                Sigma(14, 18, 41);
                a.MovRM(true, RDX, R14, x);
                a.Alu(AND, true, RDX, RAX);
                a.VM(P0, M38, 0xF2, RAX, RAX, R14, -1, x + 8, w: true); // andn: what the others have where this has no bit
                a.Alu(XOR, true, RAX, RDX);
                a.Alu(ADD, true, RAX, RCX);
                a.AluRM(ADD, true, RAX, R14, d + 8);
                FromGpr(X0, RAX, true);
                a.AluRM(ADD, true, RAX, R14, y);
                Sigma(14, 18, 41);
                a.MovRM(true, RDX, R14, y + 8);
                a.Alu(AND, true, RDX, RAX);
                a.VM(P0, M38, 0xF2, RAX, RAX, R14, -1, x, w: true);
                a.Alu(XOR, true, RAX, RDX);
                a.Alu(ADD, true, RAX, RCX);
                a.AluRM(ADD, true, RAX, R14, d);
                break;
            case 1:
                // SHA512H2: the a-side sums, with the majority of three (two of them Vm's halves) in place of the choice
                if (!_bmi2) return Fc.Unknown;
                if (!emit) return Fc.Clob;
                a.MovRM(true, RAX, R14, y);
                Sigma(28, 34, 39);
                a.MovRM(true, RDX, R14, y + 8);
                a.Alu(XOR, true, RDX, RAX);
                a.AluRM(AND, true, RDX, R14, x);
                a.AluRM(AND, true, RAX, R14, y + 8);
                a.Alu(XOR, true, RAX, RDX);
                a.Alu(ADD, true, RAX, RCX);
                a.AluRM(ADD, true, RAX, R14, d + 8);
                FromGpr(X0, RAX, true);
                Sigma(28, 34, 39);
                a.MovRM(true, RDX, R14, y);
                a.AluRM(XOR, true, RDX, R14, y + 8);
                a.Alu(AND, true, RAX, RDX);
                a.MovRM(true, RDX, R14, y);
                a.AluRM(AND, true, RDX, R14, y + 8);
                a.Alu(XOR, true, RAX, RDX);
                a.Alu(ADD, true, RAX, RCX);
                a.AluRM(ADD, true, RAX, R14, d);
                break;
            case 2:
                // SHA512SU1: to each half of Vd, the other small sigma of Vn's, and Vm's
                if (!emit) return Fc.None;
                Ld(X2, rn);
                ShiftImm(2, 3, X3, X2, 6);
                a.V(P66, M0F, 0x6F, X0, 0, X2); Turn(19); Xor(X3, X3, X0);
                a.V(P66, M0F, 0x6F, X0, 0, X2); Turn(61); Xor(X3, X3, X0);
                Op(P66, M0F, 0xD4, X3, X3, rd);
                Op(P66, M0F, 0xD4, X3, X3, rm);
                St(rd, X3);
                return Fc.None;
            default:
                // RAX1: Vn ^ (Vm with each half turned left by one)
                if (!emit) return Fc.None;
                Ld(X0, rm);
                Turn(63);
                Op(P66, M0F, 0xEF, X0, X0, rn);
                St(rd, X0);
                return Fc.None;
        }
        // (the upper half was made first and waits in X0: the operands may be the destination)
        a.MovMR(true, R14, d, RAX);
        a.VM(P66, M0F, 0xD6, X0, 0, R14, -1, d + 8);
        return Fc.Clob;
    }

    /// <summary>AdvSIMD on one element: what compilers make of 64-bit integers in FP registers, and the like.</summary>
    private Fc SimdScalar(uint w, ulong pc, bool emit)
    {
        bool u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if ((w & 0xDF000400) == 0x5F000000) return FpByElement(w, pc, emit);
        if ((w & 0xFFBFFC00) == 0x7E30D800)
        {
            // FADDP of a register's two lowest elements
            bool dbl = (size & 1) != 0;
            if (!emit) return Fc.Clob;
            GuardFpcr(pc);
            LdLow(X0, rn, dbl);
            a.VM(dbl ? PF2 : PF3, M0F, 0x58, X0, X0, R14, -1, Vr(rn) + (dbl ? 8 : 4));
            NanCheck(dbl, pc);
            St(rd, X0);
            return Fc.Clob;
        }
        if ((w & 0xFFE0FC00) == 0x5E000400)
        {
            // MOV of an element to a scalar
            int imm5 = (int)(w >> 16) & 31;
            if ((imm5 & 15) == 0) return Fc.Unknown;
            if (!emit) return Fc.None;
            int es = BitOperations.TrailingZeroCount(imm5);
            a.Load(es, false, false, RAX, R14, -1, Vr(rn) + (imm5 >> (es + 1) << es));
            FromGpr(X0, RAX, true);
            St(rd, X0);
            return Fc.None;
        }
        if ((w & 0xDF200400) == 0x5E200400)
        {
            int opcode = (int)(w >> 11) & 31;
            switch (opcode)
            {
                case 0x10 when size == 3:
                    if (!emit) return Fc.Clob;
                    a.MovRM(true, RAX, R14, Vr(rn));
                    a.AluRM(u ? SUB : ADD, true, RAX, R14, Vr(rm));
                    break;
                case 0x11 or 0x06 or 0x07 when size == 3:
                    {
                        // CMTST, CMEQ; CMGT, CMHI; CMGE, CMHS of 64 bits: all ones or zero
                        if (!emit) return Fc.Clob;
                        a.MovRM(true, RCX, R14, Vr(rn));
                        a.MovRI(RAX, 0);
                        if (opcode == 0x11 && !u) { a.MovRM(true, RDX, R14, Vr(rm)); a.Test(true, RCX, RDX); }
                        else a.AluRM(CMP, true, RCX, R14, Vr(rm));
                        a.Setcc(opcode == 0x11 ? (u ? CcE : CcNE) : opcode == 0x06 ? (u ? CcA : CcG) : u ? CcAE : CcGE, RAX);
                        a.Neg(true, RAX);
                        break;
                    }
                case 0x1A when u && size >= 2:
                    {
                        // FABD: the difference without its sign
                        if (!emit) return Fc.Clob;
                        bool dbl = size == 3;
                        GuardFpcr(pc);
                        LdLow(X0, rn, dbl);
                        Op(dbl ? PF2 : PF3, M0F, 0x5C, X0, X0, rm);
                        NanCheck(dbl, pc);
                        OpC(P66, M0F, 0xDB, X0, X0, dbl ? 0x7FFFFFFFFFFFFFFFUL : 0x7FFFFFFFUL, 0);
                        St(rd, X0);
                        return Fc.Clob;
                    }
                case 0x01 or 0x05 when u:
                    {
                        // UQADD, UQSUB: past the range the result is the range's end, and FPSR.QC is set
                        if (!emit) return Fc.Clob;
                        ulong limit = opcode == 5 ? 0 : size == 3 ? ulong.MaxValue : (1UL << (8 << size)) - 1;
                        a.Load(size, false, false, RAX, R14, -1, Vr(rn));
                        a.Load(size, false, false, RCX, R14, -1, Vr(rm));
                        a.Alu(opcode == 1 ? ADD : SUB, true, RAX, RCX);
                        byte* inRange;
                        if (size == 3 || opcode == 5) inRange = a.Jcc8(CcAE);
                        else
                        {
                            a.MovRI(RCX, limit);
                            a.Alu(CMP, true, RAX, RCX);
                            inRange = a.Jcc8(CcBE);
                        }
                        a.MovRI(RAX, limit);
                        a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrQc);
                        a.Here8(inRange);
                        break;
                    }
                default: return Fc.Unknown;
            }
            FromGpr(X0, RAX, true);
            St(rd, X0);
            return Fc.Clob;
        }
        if ((w & 0xDF3E0C00) == 0x5E200800)
        {
            int opcode = (int)(w >> 12) & 31;
            switch (opcode)
            {
                case 0x08 or 0x09 or 0x0A when size == 3 && !(opcode == 0x0A && u):
                    // Compares of 64 bits with zero: CMGT, CMGE; CMEQ, CMLE; CMLT
                    if (!emit) return Fc.Clob;
                    a.MovRM(true, RCX, R14, Vr(rn));
                    a.MovRI(RAX, 0);
                    a.AluI(CMP, true, RCX, 0);
                    a.Setcc(opcode == 0x08 ? (u ? CcGE : CcG) : opcode == 0x09 ? (u ? CcLE : CcE) : CcL, RAX);
                    a.Neg(true, RAX);
                    break;
                case 0x0B when size == 3:
                    // ABS, NEG of 64 bits
                    if (!emit) return Fc.Clob;
                    a.MovRM(true, RAX, R14, Vr(rn));
                    if (u) a.Neg(true, RAX);
                    else
                    {
                        a.MovRR(true, RCX, RAX);
                        a.Shift(SAR, true, RCX, 63);
                        a.Alu(XOR, true, RAX, RCX);
                        a.Alu(SUB, true, RAX, RCX);
                    }
                    break;
                case 0x1D when size < 2:
                    {
                        // SCVTF, UCVTF of the integer in the register
                        if (!emit) return Fc.Clob;
                        bool dbl = size == 1;
                        GuardFpcr(pc);
                        a.MovRM(dbl, RAX, R14, Vr(rn));
                        IntegerToFp(RAX, dbl, u, dbl, pc);
                        St(rd, X0);
                        return Fc.Clob;
                    }
                case 0x1A or 0x1B:
                    {
                        // FCVT{N,P,M,Z}{S,U} to an integer in the register
                        if (!emit) return Fc.Clob;
                        bool dbl = (size & 1) != 0;
                        GuardFpcr(pc);
                        LdLow(X0, rn, dbl);
                        FpToInteger((opcode == 0x1B ? 2 : 0) + (size >> 1), u, dbl, dbl);
                        break;
                    }
                default: return Fc.Unknown;
            }
            FromGpr(X0, RAX, true);
            St(rd, X0);
            return Fc.Clob;
        }
        if ((w & 0xFF3E0C00) == 0x5E300800 && size == 3 && ((w >> 12) & 31) == 0x1B)
        {
            // ADDP of the two halves
            if (!emit) return Fc.Clob;
            a.MovRM(true, RAX, R14, Vr(rn));
            a.AluRM(ADD, true, RAX, R14, Vr(rn) + 8);
            FromGpr(X0, RAX, true);
            St(rd, X0);
            return Fc.Clob;
        }
        if ((w & 0xDF800400) == 0x5F000400 && ((w >> 22) & 1) != 0)
        {
            // Shifts of 64 bits by an immediate: SSHR, USHR, SHL
            int immhb = (int)(w >> 16) & 0x7F, opcode = (int)(w >> 11) & 31;
            if (opcode != 0 && (opcode != 0x0A || u)) return Fc.Unknown;
            if (!emit) return Fc.Clob;
            a.MovRM(true, RAX, R14, Vr(rn));
            if (opcode == 0x0A) a.Shift(SHL, true, RAX, immhb - 64);
            else if (u) { if (immhb == 64) a.MovRI(RAX, 0); else a.Shift(SHR, true, RAX, 128 - immhb); }
            else a.Shift(SAR, true, RAX, Math.Min(128 - immhb, 63));
            FromGpr(X0, RAX, true);
            St(rd, X0);
            return Fc.Clob;
        }
        return Fc.Unknown;
    }
}
