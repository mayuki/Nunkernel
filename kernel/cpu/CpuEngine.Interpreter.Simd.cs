// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;

using System.Runtime.Intrinsics;

namespace Nunkernel.GuestCpu;

// The interpreter's AdvSIMD (CpuEngine.Interpreter.Rare.cs): every class of the instruction set's vector and scalar
// forms, lane by lane on copies of the registers, as the Arm ARM's pseudocode has each; floating-point lanes by
// SoftFloat, the cryptographic extensions by the helper that blocks made as CIL call. ARMv8.0: no arithmetic of
// halves, none of the later extensions' instructions (SQRDMLAH, the dot products, the complex numbers).
public sealed unsafe partial class CpuEngine
{
    /// <summary>A vector register's 128 bits, copied: an instruction reads its sources before it writes.</summary>
    private struct Vec
    {
        public ulong Lo, Hi;
    }

    private static ulong El(byte* v, int size, int i) => size switch { 0 => v[i], 1 => ((ushort*)v)[i], 2 => ((uint*)v)[i], _ => ((ulong*)v)[i] };

    private static void SetEl(byte* v, int size, int i, ulong value)
    {
        switch (size)
        {
            case 0: v[i] = (byte)value; break;
            case 1: ((ushort*)v)[i] = (ushort)value; break;
            case 2: ((uint*)v)[i] = (uint)value; break;
            default: ((ulong*)v)[i] = value; break;
        }
    }

    private static ulong MaskOf(int size) => size >= 3 ? ulong.MaxValue : (1UL << (8 << size)) - 1;

    /// <summary>An element as an integer: signed, or not.</summary>
    private static Int128 Wide(ulong v, int size, bool unsigned)
        => unsigned ? (Int128)(UInt128)v : size switch { 0 => (sbyte)v, 1 => (short)v, 2 => (int)v, _ => (long)v };

    /// <summary>The integer within the element's range, signed or not; sat: it was outside.</summary>
    private static ulong Sat(Int128 v, int bits, bool unsigned, ref bool sat)
    {
        Int128 most = unsigned ? (Int128.One << bits) - 1 : (Int128.One << (bits - 1)) - 1, least = unsigned ? 0 : -(Int128.One << (bits - 1));
        if (v > most) { sat = true; v = most; }
        else if (v < least) { sat = true; v = least; }
        return (ulong)v & (bits == 64 ? ulong.MaxValue : (1UL << bits) - 1);
    }

    /// <summary>
    /// A shift by a register's signed byte (SSHL, USHL and their rounding and saturating kin): to the left, or by a
    /// negative count to the right.
    /// </summary>
    private static ulong ShiftBy(ulong a, int shift, int size, bool unsigned, bool rounding, bool saturating, ref bool sat)
    {
        int bits = 8 << size;
        Int128 v = Wide(a, size, unsigned), r;
        if (shift >= 0)
        {
            if (shift >= bits)
            {
                // (every bit leaves the element)
                if (!saturating || v == 0) return 0;
                sat = true;
                return unsigned ? MaskOf(size) : v > 0 ? MaskOf(size) >> 1 : 1UL << (bits - 1);
            }
            r = v << shift;
        }
        else
        {
            int down = -shift;
            if (down > bits) r = rounding || v >= 0 ? 0 : -1;
            else r = (v + (rounding ? Int128.One << (down - 1) : 0)) >> down;
        }
        return saturating ? Sat(r, bits, unsigned, ref sat) : (ulong)r & MaskOf(size);
    }

    /// <summary>The product of two polynomials over two elements: its low 128 bits.</summary>
    private static UInt128 PolynomialProduct(ulong a, ulong b)
    {
        UInt128 r = 0;
        for (int i = 0; i < 64; i++)
            if ((b >> i & 1) != 0) r ^= (UInt128)a << i;
        return r;
    }

    private static int LowestSetBit(int v) => v == 0 ? 32 : BitOperations.TrailingZeroCount(v);

    /// <summary>
    /// The vector instructions of three registers of one kind whose lanes the host's vectors compute as they are:
    /// ADD, SUB, MUL, the logical ones and the selects, the compares, the maxima and minima. False: not one of
    /// them, and nothing done (the lanes one by one, below, are what they are tested against).
    /// </summary>
    private static bool ThreeSameWhole(ulong* x, uint w)
    {
        bool q = (w & 1 << 30) != 0, u = (w & 1 << 29) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 11) & 31;
        Vector128<ulong> n = Vector128.Load(V(x, (int)(w >> 5) & 31)), m = Vector128.Load(V(x, (int)(w >> 16) & 31)), r;
        if (opcode == 0b00011)
        {
            // AND, BIC, ORR, ORN; EOR, BSL, BIT, BIF
            Vector128<ulong> d = Vector128.Load(V(x, (int)w & 31));
            r = ((u ? 4 : 0) + size) switch
            {
                0 => n & m, 1 => n & ~m, 2 => n | m, 3 => n | ~m,
                4 => n ^ m, 5 => m ^ ((m ^ n) & d), 6 => d ^ ((d ^ n) & m), _ => d ^ ((d ^ n) & ~m),
            };
        }
        else
        {
            // (lanes of 64 bits are of the whole register only, and not of every instruction)
            if (size == 3 && (!q || opcode is not (0b10000 or 0b10001 or 0b00110 or 0b00111))) return false;
            switch (opcode)
            {
                case 0b10000: // ADD, SUB
                    r = size switch
                    {
                        0 => (u ? n.AsByte() - m.AsByte() : n.AsByte() + m.AsByte()).AsUInt64(),
                        1 => (u ? n.AsUInt16() - m.AsUInt16() : n.AsUInt16() + m.AsUInt16()).AsUInt64(),
                        2 => (u ? n.AsUInt32() - m.AsUInt32() : n.AsUInt32() + m.AsUInt32()).AsUInt64(),
                        _ => u ? n - m : n + m,
                    };
                    break;
                case 0b10001: // CMTST, CMEQ
                    if (u)
                        r = size switch
                        {
                            0 => Vector128.Equals(n.AsByte(), m.AsByte()).AsUInt64(), 1 => Vector128.Equals(n.AsUInt16(), m.AsUInt16()).AsUInt64(),
                            2 => Vector128.Equals(n.AsUInt32(), m.AsUInt32()).AsUInt64(), _ => Vector128.Equals(n, m),
                        };
                    else
                    {
                        Vector128<ulong> both = n & m;
                        r = ~(size switch
                        {
                            0 => Vector128.Equals(both.AsByte(), Vector128<byte>.Zero).AsUInt64(), 1 => Vector128.Equals(both.AsUInt16(), Vector128<ushort>.Zero).AsUInt64(),
                            2 => Vector128.Equals(both.AsUInt32(), Vector128<uint>.Zero).AsUInt64(), _ => Vector128.Equals(both, Vector128<ulong>.Zero),
                        });
                    }
                    break;
                case 0b00110: // CMGT, CMHI
                    r = ((u ? 4 : 0) + size) switch
                    {
                        0 => Vector128.GreaterThan(n.AsSByte(), m.AsSByte()).AsUInt64(), 1 => Vector128.GreaterThan(n.AsInt16(), m.AsInt16()).AsUInt64(),
                        2 => Vector128.GreaterThan(n.AsInt32(), m.AsInt32()).AsUInt64(), 3 => Vector128.GreaterThan(n.AsInt64(), m.AsInt64()).AsUInt64(),
                        4 => Vector128.GreaterThan(n.AsByte(), m.AsByte()).AsUInt64(), 5 => Vector128.GreaterThan(n.AsUInt16(), m.AsUInt16()).AsUInt64(),
                        6 => Vector128.GreaterThan(n.AsUInt32(), m.AsUInt32()).AsUInt64(), _ => Vector128.GreaterThan(n, m),
                    };
                    break;
                case 0b00111: // CMGE, CMHS
                    r = ((u ? 4 : 0) + size) switch
                    {
                        0 => Vector128.GreaterThanOrEqual(n.AsSByte(), m.AsSByte()).AsUInt64(), 1 => Vector128.GreaterThanOrEqual(n.AsInt16(), m.AsInt16()).AsUInt64(),
                        2 => Vector128.GreaterThanOrEqual(n.AsInt32(), m.AsInt32()).AsUInt64(), 3 => Vector128.GreaterThanOrEqual(n.AsInt64(), m.AsInt64()).AsUInt64(),
                        4 => Vector128.GreaterThanOrEqual(n.AsByte(), m.AsByte()).AsUInt64(), 5 => Vector128.GreaterThanOrEqual(n.AsUInt16(), m.AsUInt16()).AsUInt64(),
                        6 => Vector128.GreaterThanOrEqual(n.AsUInt32(), m.AsUInt32()).AsUInt64(), _ => Vector128.GreaterThanOrEqual(n, m),
                    };
                    break;
                case 0b10011: // MUL (PMUL is not here)
                    if (u) return false;
                    r = size switch
                    {
                        0 => (n.AsByte() * m.AsByte()).AsUInt64(), 1 => (n.AsUInt16() * m.AsUInt16()).AsUInt64(), _ => (n.AsUInt32() * m.AsUInt32()).AsUInt64(),
                    };
                    break;
                case 0b01100: // SMAX, UMAX
                    r = ((u ? 4 : 0) + size) switch
                    {
                        0 => Vector128.Max(n.AsSByte(), m.AsSByte()).AsUInt64(), 1 => Vector128.Max(n.AsInt16(), m.AsInt16()).AsUInt64(), 2 => Vector128.Max(n.AsInt32(), m.AsInt32()).AsUInt64(),
                        4 => Vector128.Max(n.AsByte(), m.AsByte()).AsUInt64(), 5 => Vector128.Max(n.AsUInt16(), m.AsUInt16()).AsUInt64(), _ => Vector128.Max(n.AsUInt32(), m.AsUInt32()).AsUInt64(),
                    };
                    break;
                case 0b01101: // SMIN, UMIN
                    r = ((u ? 4 : 0) + size) switch
                    {
                        0 => Vector128.Min(n.AsSByte(), m.AsSByte()).AsUInt64(), 1 => Vector128.Min(n.AsInt16(), m.AsInt16()).AsUInt64(), 2 => Vector128.Min(n.AsInt32(), m.AsInt32()).AsUInt64(),
                        4 => Vector128.Min(n.AsByte(), m.AsByte()).AsUInt64(), 5 => Vector128.Min(n.AsUInt16(), m.AsUInt16()).AsUInt64(), _ => Vector128.Min(n.AsUInt32(), m.AsUInt32()).AsUInt64(),
                    };
                    break;
                default:
                    return false;
            }
        }
        if (!q) r = r.WithUpper(Vector64<ulong>.Zero);
        r.Store(V(x, (int)w & 31));
        return true;
    }

    private Left Simd(ulong* x, uint w)
    {
        byte* regs = (byte*)x;
        // (the lanes' integer arithmetic that is met most, by the host's vectors)
        if ((w & 0x9F200400) == 0x0E200400 && ThreeSameWhole(x, w)) return Left.Done;
        // AES, SHA-1, SHA-256, SHA-512, SHA-3's four, PMULL and PMUL
        if (IlTranslator.CryptoRun(regs, w)) return Left.Done;
        bool scalar;
        if ((w & 0x9E000000) == 0x0E000000) scalar = false;      // 0 Q U 0111x
        else if ((w & 0xDE000000) == 0x5E000000) scalar = true;  // 01 U 1111x
        else return Left.Illegal;
        bool q = (w & 1 << 30) != 0, u = (w & 1 << 29) != 0;
        int size = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        uint fpcr = *(uint*)(regs + KFpcr);
        ref uint fpsr = ref *(uint*)(regs + KFpsr);
        Vec n = *(Vec*)V(x, rn), m = *(Vec*)V(x, rm), d = *(Vec*)V(x, rd), r = default;
        byte* pn = (byte*)&n, pm = (byte*)&m, pd = (byte*)&d, pr = (byte*)&r;
        bool sat = false;
        Left left;
        if ((w & 1 << 24) == 0)
        {
            if ((w & 1 << 21) == 0)
            {
                if ((w & 1 << 10) != 0) left = (w & 0x00E08000) == 0 ? Copy(x, w, scalar, pn, pd, pr) : Left.Illegal; // (the rest: halves, SQRDMLAH and its kin)
                else if (scalar || (w & 1 << 15) != 0) return Left.Illegal;
                else if (u) left = Extract(w, q, pn, pm, pr);
                else if ((w & 1 << 11) == 0) left = Table(x, w, q, pm, pd, pr);
                else left = Permute(w, q, size, pn, pm, pr);
            }
            else if ((w & 1 << 10) != 0) left = ThreeSame(w, scalar, q, u, size, pn, pm, pd, pr, fpcr, ref fpsr, ref sat);
            else if ((w & 1 << 11) == 0) left = ThreeDifferent(w, scalar, q, u, size, pn, pm, pd, pr, ref sat);
            else if ((w & 0x001E0000) == 0x00000000) left = TwoRegisters(w, scalar, q, u, size, pn, pd, pr, fpcr, ref fpsr, ref sat);
            else if ((w & 0x001E0000) == 0x00100000) left = scalar ? Pairwise(w, u, size, pn, pr, fpcr, ref fpsr) : AcrossLanes(w, q, u, size, pn, pr, fpcr, ref fpsr);
            else return Left.Illegal;
        }
        else if ((w & 1 << 10) == 0) left = ByElement(x, w, scalar, q, u, size, pn, pm, pd, pr, fpcr, ref fpsr, ref sat);
        else if ((w & 1 << 23) != 0) return Left.Illegal;
        else if ((w & 0x00780000) == 0) left = scalar ? Left.Illegal : Immediate(w, q, pd, pr);
        else left = ShiftByImmediate(w, scalar, q, u, pn, pd, pr, fpcr, ref fpsr, ref sat);
        if (left != Left.Done) return left;
        if (sat) fpsr |= FpsrQc;
        // (integer results into general registers were written where they were made: UMOV, SMOV)
        if (_toGeneral) _toGeneral = false;
        else *(Vec*)V(x, rd) = r;
        return Left.Done;
    }

    private bool _toGeneral;

    // ---- copies between elements and registers ----

    private Left Copy(ulong* x, uint w, bool scalar, byte* pn, byte* pd, byte* pr)
    {
        bool q = (w & 1 << 30) != 0, op = (w & 1 << 29) != 0;
        int imm5 = (int)(w >> 16) & 31, imm4 = (int)(w >> 11) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int size = LowestSetBit(imm5);
        if (size > 3) return Left.Illegal;
        int index = imm5 >> (size + 1);
        if (scalar)
        {
            // MOV of an element to a scalar register
            if (op || imm4 != 0) return Left.Illegal;
            SetEl(pr, size, 0, El(pn, size, index));
            return Left.Done;
        }
        if (op)
        {
            // INS of an element
            if (!q) return Left.Illegal;
            *(Vec*)pr = *(Vec*)pd;
            SetEl(pr, size, index, El(pn, size, imm4 >> size));
            return Left.Done;
        }
        int elements = (q ? 16 : 8) >> size;
        ulong general = rn == 31 ? 0 : x[rn];
        switch (imm4)
        {
            case 0:
                // DUP of an element
                if (size == 3 && !q) return Left.Illegal;
                for (int e = 0; e < elements; e++) SetEl(pr, size, e, El(pn, size, index));
                return Left.Done;
            case 1:
                // DUP of a general register
                if (size == 3 && !q) return Left.Illegal;
                for (int e = 0; e < elements; e++) SetEl(pr, size, e, general);
                return Left.Done;
            case 3:
                // INS of a general register
                if (!q) return Left.Illegal;
                *(Vec*)pr = *(Vec*)pd;
                SetEl(pr, size, index, general);
                return Left.Done;
            case 5:
                {
                    // SMOV: to W of bytes and halves, to X of words too
                    if (size > (q ? 2 : 1)) return Left.Illegal;
                    ulong v = (ulong)(long)Wide(El(pn, size, index), size, false);
                    if (rd != 31) x[rd] = q ? v : (uint)v;
                    _toGeneral = true;
                    return Left.Done;
                }
            case 7:
                // UMOV: to W of bytes, halves and words, to X of a doubleword
                if (q ? size != 3 : size == 3) return Left.Illegal;
                if (rd != 31) x[rd] = El(pn, size, index);
                _toGeneral = true;
                return Left.Done;
            default:
                return Left.Illegal;
        }
    }

    private static Left Extract(uint w, bool q, byte* pn, byte* pm, byte* pr)
    {
        // EXT: bytes from the two registers, the second above the first, from a position on
        int at = (int)(w >> 11) & 15, bytes = q ? 16 : 8;
        if ((w & 0x00C00000) != 0 || (!q && at >= 8)) return Left.Illegal;
        for (int i = 0; i < bytes; i++) pr[i] = at + i < bytes ? pn[at + i] : pm[at + i - bytes];
        return Left.Done;
    }

    private static Left Table(ulong* x, uint w, bool q, byte* pm, byte* pd, byte* pr)
    {
        // TBL, TBX: bytes of one to four registers by the indices in Vm; out of the table zero, or what Vd had
        if ((w & 0x00C00000) != 0) return Left.Illegal;
        int length = ((int)(w >> 13) & 3) + 1, rn = (int)(w >> 5) & 31, bytes = q ? 16 : 8;
        bool keep = (w & 1 << 12) != 0;
        byte* table = stackalloc byte[64];
        for (int i = 0; i < length; i++) *(Vec*)(table + 16 * i) = *(Vec*)V(x, (rn + i) & 31);
        for (int i = 0; i < bytes; i++) pr[i] = pm[i] < 16 * length ? table[pm[i]] : keep ? pd[i] : (byte)0;
        return Left.Done;
    }

    private static Left Permute(uint w, bool q, int size, byte* pn, byte* pm, byte* pr)
    {
        // UZP1, TRN1, ZIP1, UZP2, TRN2, ZIP2
        int opcode = (int)(w >> 12) & 7, part = opcode >> 2, elements = (q ? 16 : 8) >> size, pairs = elements / 2;
        if ((size == 3 && !q) || (opcode & 3) == 0) return Left.Illegal;
        for (int p = 0; p < pairs; p++)
        {
            switch (opcode & 3)
            {
                case 1:
                    SetEl(pr, size, p, El(pn, size, 2 * p + part));
                    SetEl(pr, size, pairs + p, El(pm, size, 2 * p + part));
                    break;
                case 2:
                    SetEl(pr, size, 2 * p, El(pn, size, 2 * p + part));
                    SetEl(pr, size, 2 * p + 1, El(pm, size, 2 * p + part));
                    break;
                default:
                    SetEl(pr, size, 2 * p, El(pn, size, part * pairs + p));
                    SetEl(pr, size, 2 * p + 1, El(pm, size, part * pairs + p));
                    break;
            }
        }
        return Left.Done;
    }

    private static Left Immediate(uint w, bool q, byte* pd, byte* pr)
    {
        // MOVI, MVNI, ORR, BIC and FMOV of an immediate into every element
        if ((w & 1 << 11) != 0) return Left.Illegal;
        bool op = (w & 1 << 29) != 0;
        int cmode = (int)(w >> 12) & 15;
        ulong imm8 = (w >> 16 & 7) << 5 | (w >> 5 & 31), imm;
        switch (cmode >> 1)
        {
            case 0 or 1 or 2 or 3: imm = imm8 << 8 * (cmode >> 1); imm |= imm << 32; break;
            case 4 or 5: imm = imm8 << 8 * (cmode >> 1 & 1); imm |= imm << 16; imm |= imm << 32; break;
            case 6: imm = (cmode & 1) == 0 ? imm8 << 8 | 0xFF : imm8 << 16 | 0xFFFF; imm |= imm << 32; break;
            default:
                if ((cmode & 1) == 0)
                {
                    if (!op) imm = imm8 * 0x0101010101010101;
                    else
                    {
                        imm = 0;
                        for (int i = 0; i < 8; i++)
                            if ((imm8 >> i & 1) != 0) imm |= 0xFFUL << 8 * i;
                    }
                }
                else if (!op)
                {
                    imm = IlTranslator.FpImm((int)imm8, false);
                    imm |= imm << 32;
                }
                else
                {
                    if (!q) return Left.Illegal;
                    imm = IlTranslator.FpImm((int)imm8, true);
                }
                break;
        }
        ulong lo = ((ulong*)pd)[0], hi = ((ulong*)pd)[1];
        // (cmode with op: MOVI, or MVNI, ORR, BIC by the two; the last two rows are MOVI whatever op is)
        if (cmode >= 14) { lo = hi = imm; }
        else if (cmode < 12 && (cmode & 1) != 0)
        {
            if (op) { lo &= ~imm; hi &= ~imm; }
            else { lo |= imm; hi |= imm; }
        }
        else lo = hi = op ? ~imm : imm;
        ((ulong*)pr)[0] = lo;
        ((ulong*)pr)[1] = q ? hi : 0;
        return Left.Done;
    }

    // ---- three registers of one arrangement ----

    private static Left ThreeSame(uint w, bool scalar, bool q, bool u, int size, byte* pn, byte* pm, byte* pd, byte* pr, uint fpcr, ref uint fpsr, ref bool sat)
    {
        int opcode = (int)(w >> 11) & 31;
        if (opcode >= 24) return ThreeSameFp(w, scalar, q, u, opcode, pn, pm, pd, pr, fpcr, ref fpsr);
        if (opcode == 3)
        {
            // AND, BIC, ORR, ORN; EOR, BSL, BIT, BIF
            if (scalar) return Left.Illegal;
            for (int i = 0; i < (q ? 2 : 1); i++)
            {
                ulong a = ((ulong*)pn)[i], b = ((ulong*)pm)[i], c = ((ulong*)pd)[i];
                ((ulong*)pr)[i] = ((u ? 4 : 0) + size) switch
                {
                    0 => a & b, 1 => a & ~b, 2 => a | b, 3 => a | ~b,
                    4 => a ^ b, 5 => b ^ ((b ^ a) & c), 6 => c ^ ((c ^ a) & b), _ => c ^ ((c ^ a) & ~b),
                };
            }
            return Left.Done;
        }
        // What has elements of 64 bits, and of the scalar forms which have others too
        bool with64 = opcode is 1 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 16 or 17 or 23;
        if (size == 3 && (!with64 || (!q && !scalar))) return Left.Illegal;
        if (scalar && !(opcode is 1 or 5 or 9 or 11 || (size == 3 && with64 && opcode != 23) || (opcode == 22 && size is 1 or 2))) return Left.Illegal;
        if (opcode == 22 && size is 0 or 3) return Left.Illegal;
        if (opcode == 19 && u && size != 0) return Left.Illegal;
        if (opcode == 23 && u) return Left.Illegal;
        int elements = scalar ? 1 : (q ? 16 : 8) >> size;
        if (opcode is 20 or 21 or 23)
        {
            // SMAXP, UMAXP, SMINP, UMINP, ADDP: of neighbours, the first register's below the second's
            for (int e = 0; e < elements; e++)
            {
                byte* from = e < elements / 2 ? pn : pm;
                int at = 2 * (e < elements / 2 ? e : e - elements / 2);
                if (!Lane(opcode == 23 ? 16 : opcode - 8, opcode != 23 && u, size, El(from, size, at), El(from, size, at + 1), 0, out ulong v, ref sat)) return Left.Illegal;
                SetEl(pr, size, e, v);
            }
            return Left.Done;
        }
        for (int e = 0; e < elements; e++)
        {
            if (!Lane(opcode, u, size, El(pn, size, e), El(pm, size, e), El(pd, size, e), out ulong v, ref sat)) return Left.Illegal;
            SetEl(pr, size, e, v);
        }
        return Left.Done;
    }

    /// <summary>One lane of the integer instructions of three registers, by their opcode; false: none.</summary>
    private static bool Lane(int opcode, bool u, int size, ulong a, ulong b, ulong d, out ulong r, ref bool sat)
    {
        int bits = 8 << size;
        ulong mask = MaskOf(size);
        Int128 wa = Wide(a, size, u), wb = Wide(b, size, u);
        switch (opcode)
        {
            case 0: r = (ulong)((wa + wb) >> 1); break;                         // SHADD, UHADD
            case 1: r = Sat(wa + wb, bits, u, ref sat); break;                  // SQADD, UQADD
            case 2: r = (ulong)((wa + wb + 1) >> 1); break;                     // SRHADD, URHADD
            case 4: r = (ulong)((wa - wb) >> 1); break;                         // SHSUB, UHSUB
            case 5: r = Sat(wa - wb, bits, u, ref sat); break;                  // SQSUB, UQSUB
            case 6: r = wa > wb ? mask : 0; break;                              // CMGT, CMHI
            case 7: r = wa >= wb ? mask : 0; break;                             // CMGE, CMHS
            case 8 or 9 or 10 or 11:                                            // SSHL, SQSHL, SRSHL, SQRSHL and the unsigned ones
                r = ShiftBy(a, (sbyte)b, size, u, (opcode & 2) != 0, (opcode & 1) != 0, ref sat);
                break;
            case 12: r = (ulong)(wa > wb ? wa : wb); break;                     // SMAX, UMAX
            case 13: r = (ulong)(wa < wb ? wa : wb); break;                     // SMIN, UMIN
            case 14: r = (ulong)Int128.Abs(wa - wb); break;                     // SABD, UABD
            case 15: r = d + (ulong)Int128.Abs(wa - wb); break;                 // SABA, UABA
            case 16: r = u ? a - b : a + b; break;                              // ADD, SUB
            case 17: r = (u ? a == b : (a & b) != 0) ? mask : 0; break;         // CMTST, CMEQ
            case 18: r = u ? d - a * b : d + a * b; break;                      // MLA, MLS
            case 19: r = u ? (ulong)PolynomialProduct(a, b) : a * b; break;     // MUL, PMUL
            case 22:
                {
                    // SQDMULH, SQRDMULH: the high half of twice the product, rounded or not
                    Int128 product = 2 * Wide(a, size, false) * Wide(b, size, false);
                    if (u) product += Int128.One << (bits - 1);
                    r = Sat(product >> bits, bits, false, ref sat);
                    break;
                }
            default:
                r = 0;
                return false;
        }
        r &= mask;
        return true;
    }

    /// <summary>
    /// A lane's product, quotient, sum or difference (op 0 to 3) as the host computes it, where blocks made as CIL
    /// take that: FPCR the default, the result and what it raises in FPSR exact (IlTranslator.Arith). False: not so,
    /// and the lane is the soft-float's.
    /// </summary>
    private static bool HostLane(int op, bool dbl, ulong a, ulong b, ref uint fpsr, out ulong r)
    {
        fixed (uint* raised = &fpsr) r = IlTranslator.Arith(a, b, op | (dbl ? 4 : 0), (byte*)raised - KFpsr);
        return r != IlTranslator.NotMade;
    }

    private static Left ThreeSameFp(uint w, bool scalar, bool q, bool u, int opcode, byte* pn, byte* pm, byte* pd, byte* pr, uint fpcr, ref uint fpsr)
    {
        bool second = (w & 1 << 23) != 0, dbl = (w & 1 << 22) != 0;
        int size = dbl ? 3 : 2, n = dbl ? 64 : 32;
        if (dbl && !q && !scalar) return Left.Illegal;
        // (the instruction: its opcode's low three bits, U and bit 23)
        int which = (opcode & 7) | (u ? 8 : 0) | (second ? 16 : 0);
        if (scalar && which is not (0b00011 or 0b00100 or 0b00111 or 0b10111 or 0b01100 or 0b11100 or 0b01101 or 0b11101 or 0b11010)) return Left.Illegal;
        int elements = scalar ? 1 : (q ? 16 : 8) >> size;
        bool pairwise = which is 0b01000 or 0b01010 or 0b01110 or 0b11000 or 0b11110;
        ulong ones = MaskOf(size), sign = 1UL << (n - 1);
        for (int e = 0; e < elements; e++)
        {
            ulong a, b, c = El(pd, size, e), r;
            if (pairwise)
            {
                byte* from = e < elements / 2 ? pn : pm;
                int at = 2 * (e < elements / 2 ? e : e - elements / 2);
                a = El(from, size, at);
                b = El(from, size, at + 1);
            }
            else
            {
                a = El(pn, size, e);
                b = El(pm, size, e);
            }
            // (FADD, FSUB, FMUL and FDIV by the host's arithmetic where that is exact: HostLane)
            int host = fpcr != 0 ? -1 : which switch { 0b00010 or 0b01010 => 2, 0b10010 => 3, 0b01011 => 0, 0b01111 => 1, _ => -1 };
            if (host >= 0 && HostLane(host, dbl, a, b, ref fpsr, out r))
            {
                SetEl(pr, size, e, r);
                continue;
            }
            switch (which)
            {
                case 0b00000 or 0b01000: r = SoftFloat.MinMax(a, b, false, true, n, fpcr, ref fpsr); break;   // FMAXNM, FMAXNMP
                case 0b10000 or 0b11000: r = SoftFloat.MinMax(a, b, true, true, n, fpcr, ref fpsr); break;    // FMINNM, FMINNMP
                case 0b00001: r = SoftFloat.MulAdd(c, a, b, n, fpcr, ref fpsr); break;                         // FMLA
                case 0b10001: r = SoftFloat.MulAdd(c, a ^ sign, b, n, fpcr, ref fpsr); break;                  // FMLS
                case 0b00010 or 0b01010: r = SoftFloat.Add(a, b, n, fpcr, ref fpsr); break;                    // FADD, FADDP
                case 0b10010: r = SoftFloat.Sub(a, b, n, fpcr, ref fpsr); break;                               // FSUB
                case 0b11010: r = SoftFloat.Sub(a, b, n, fpcr, ref fpsr) & ~sign; break;                       // FABD
                case 0b00011: r = SoftFloat.Mul(a, b, n, fpcr, ref fpsr, extended: true); break;               // FMULX
                case 0b01011: r = SoftFloat.Mul(a, b, n, fpcr, ref fpsr); break;                               // FMUL
                case 0b00100: r = SoftFloat.Holds(a, b, 0, n, fpcr, ref fpsr) ? ones : 0; break;               // FCMEQ
                case 0b01100: r = SoftFloat.Holds(a, b, 1, n, fpcr, ref fpsr) ? ones : 0; break;               // FCMGE
                case 0b11100: r = SoftFloat.Holds(a, b, 2, n, fpcr, ref fpsr) ? ones : 0; break;               // FCMGT
                case 0b01101: r = SoftFloat.Holds(a, b, 3, n, fpcr, ref fpsr) ? ones : 0; break;               // FACGE
                case 0b11101: r = SoftFloat.Holds(a, b, 4, n, fpcr, ref fpsr) ? ones : 0; break;               // FACGT
                case 0b00110 or 0b01110: r = SoftFloat.MinMax(a, b, false, false, n, fpcr, ref fpsr); break;  // FMAX, FMAXP
                case 0b10110 or 0b11110: r = SoftFloat.MinMax(a, b, true, false, n, fpcr, ref fpsr); break;   // FMIN, FMINP
                case 0b00111: r = SoftFloat.Step(a, b, false, n, fpcr, ref fpsr); break;                       // FRECPS
                case 0b10111: r = SoftFloat.Step(a, b, true, n, fpcr, ref fpsr); break;                        // FRSQRTS
                case 0b01111: r = SoftFloat.Div(a, b, n, fpcr, ref fpsr); break;                               // FDIV
                default: return Left.Illegal;
            }
            SetEl(pr, size, e, r);
        }
        return Left.Done;
    }

    // ---- three registers, the result or a source of twice the width ----

    private static Left ThreeDifferent(uint w, bool scalar, bool q, bool u, int size, byte* pn, byte* pm, byte* pd, byte* pr, ref bool sat)
    {
        int opcode = (int)(w >> 12) & 15;
        if (size == 3) return Left.Illegal; // (PMULL of 64 bits is the cryptographic helper's)
        if (scalar && (u || opcode is not (9 or 11 or 13) || size == 0)) return Left.Illegal;
        if (opcode is 9 or 11 or 13 && (u || size == 0)) return Left.Illegal;
        if (opcode >= 14) return Left.Illegal; // (PMULL of bytes too)
        int bits = 8 << size, elements = scalar ? 1 : 8 >> size, part = !scalar && q ? elements : 0, big = size + 1;
        ulong mask2 = MaskOf(big);
        for (int e = 0; e < elements; e++)
        {
            Int128 b = Wide(El(pm, size, part + e), size, u), a, wide;
            ulong accumulated = El(pd, big, e), r;
            bool narrow = false;
            switch (opcode)
            {
                case 0: a = Wide(El(pn, size, part + e), size, u); wide = a + b; break;                                  // SADDL, UADDL
                case 1: wide = Wide(El(pn, big, e), big, u) + b; break;                                                  // SADDW, UADDW
                case 2: a = Wide(El(pn, size, part + e), size, u); wide = a - b; break;                                  // SSUBL, USUBL
                case 3: wide = Wide(El(pn, big, e), big, u) - b; break;                                                  // SSUBW, USUBW
                case 4 or 6:
                    {
                        // ADDHN, RADDHN, SUBHN, RSUBHN: the high half of a sum or a difference of wide elements
                        ulong x2 = El(pn, big, e), y2 = El(pm, big, e), v = opcode == 4 ? x2 + y2 : x2 - y2;
                        if (u) v += 1UL << (bits - 1);
                        wide = (Int128)(UInt128)((v & mask2) >> bits);
                        narrow = true;
                        break;
                    }
                case 5: a = Wide(El(pn, size, part + e), size, u); wide = (Int128)(UInt128)accumulated + Int128.Abs(a - b); break; // SABAL, UABAL
                case 7: a = Wide(El(pn, size, part + e), size, u); wide = Int128.Abs(a - b); break;                      // SABDL, UABDL
                case 8: a = Wide(El(pn, size, part + e), size, u); wide = (Int128)(UInt128)accumulated + a * b; break;   // SMLAL, UMLAL
                case 10: a = Wide(El(pn, size, part + e), size, u); wide = (Int128)(UInt128)accumulated - a * b; break;  // SMLSL, UMLSL
                case 12: a = Wide(El(pn, size, part + e), size, u); wide = a * b; break;                                 // SMULL, UMULL
                default:
                    {
                        // SQDMLAL, SQDMLSL, SQDMULL: twice the product, within the wide element, added or taken away within it
                        a = Wide(El(pn, size, part + e), size, false);
                        ulong product = Sat(2 * a * b, 2 * bits, false, ref sat);
                        if (opcode == 13) r = product;
                        else
                        {
                            Int128 was = Wide(accumulated, big, false), by = Wide(product, big, false);
                            r = Sat(opcode == 9 ? was + by : was - by, 2 * bits, false, ref sat);
                        }
                        SetEl(pr, big, e, r);
                        continue;
                    }
            }
            if (narrow)
            {
                // (into the lower half, or with Q into the upper one beside what the lower one had)
                if (q) { ((ulong*)pr)[0] = ((ulong*)pd)[0]; }
                SetEl(pr, size, (q ? elements : 0) + e, (ulong)wide);
            }
            else SetEl(pr, big, e, (ulong)wide & mask2);
        }
        return Left.Done;
    }

    // ---- two registers ----

    private static Left TwoRegisters(uint w, bool scalar, bool q, bool u, int size, byte* pn, byte* pd, byte* pr, uint fpcr, ref uint fpsr, ref bool sat)
    {
        int opcode = (int)(w >> 12) & 31;
        int bits = 8 << size, elements = scalar ? 1 : (q ? 16 : 8) >> size;
        ulong mask = MaskOf(size);
        if (opcode >= 22 || (opcode >= 12 && opcode <= 15 && size >= 2)) return TwoRegistersFp(w, scalar, q, u, opcode, pn, pd, pr, fpcr, ref fpsr);
        if (scalar && !(opcode is 3 or 7 or 20 || (opcode == 18 && u) || (size == 3 && opcode is 8 or 9 or 10 or 11))) return Left.Illegal;
        if (size == 3 && !q && !scalar) return Left.Illegal;
        switch (opcode)
        {
            case 0 or 1:
                {
                    // REV64, REV32, REV16: the elements of each container turned over
                    int container = opcode == 1 ? 1 : u ? 2 : 3;
                    if ((opcode == 1 && u) || size >= container) return Left.Illegal;
                    int per = 1 << (container - size);
                    for (int e = 0; e < elements; e++) SetEl(pr, size, e, El(pn, size, (e & ~(per - 1)) + per - 1 - (e & (per - 1))));
                    return Left.Done;
                }
            case 2 or 6:
                // SADDLP, UADDLP, SADALP, UADALP: neighbours added into an element of twice the width
                if (size == 3) return Left.Illegal;
                for (int e = 0; e < elements / 2; e++)
                {
                    Int128 sum = Wide(El(pn, size, 2 * e), size, u) + Wide(El(pn, size, 2 * e + 1), size, u);
                    SetEl(pr, size + 1, e, (ulong)sum + (opcode == 6 ? El(pd, size + 1, e) : 0));
                }
                return Left.Done;
            case 3:
                // SUQADD, USQADD: the other kind of number added, within the register's own kind
                for (int e = 0; e < elements; e++)
                    SetEl(pr, size, e, Sat(Wide(El(pd, size, e), size, u) + Wide(El(pn, size, e), size, !u), bits, u, ref sat));
                return Left.Done;
            case 4:
                // CLS, CLZ
                if (size == 3) return Left.Illegal;
                for (int e = 0; e < elements; e++)
                {
                    ulong v = El(pn, size, e);
                    if (!u) v = (v ^ (ulong)((long)(v << (64 - bits)) >> (64 - bits) >> 1)) & mask;
                    SetEl(pr, size, e, (ulong)(BitOperations.LeadingZeroCount(v) - (64 - bits) - (u ? 0 : 1)));
                }
                return Left.Done;
            case 5:
                // CNT; NOT, RBIT: of bytes
                if (u ? size > 1 : size != 0) return Left.Illegal;
                for (int e = 0; e < (q ? 16 : 8); e++)
                    pr[e] = !u ? (byte)BitOperations.PopCount(pn[e]) : size == 0 ? (byte)~pn[e] : (byte)(ReverseBits(pn[e]) >> 56);
                return Left.Done;
            case 7:
                // SQABS, SQNEG
                for (int e = 0; e < elements; e++)
                {
                    Int128 v = Wide(El(pn, size, e), size, false);
                    SetEl(pr, size, e, Sat(u || v < 0 ? -v : v, bits, false, ref sat));
                }
                return Left.Done;
            case 8 or 9 or 10 or 11:
                // CMGT, CMGE, CMEQ, CMLE, CMLT with zero; ABS, NEG
                if (opcode == 10 && u) return Left.Illegal;
                for (int e = 0; e < elements; e++)
                {
                    long v = (long)Wide(El(pn, size, e), size, false);
                    ulong r = opcode switch
                    {
                        8 => (u ? v >= 0 : v > 0) ? mask : 0,
                        9 => (u ? v <= 0 : v == 0) ? mask : 0,
                        10 => v < 0 ? mask : 0,
                        _ => (ulong)(u || v < 0 ? -v : v) & mask,
                    };
                    SetEl(pr, size, e, r);
                }
                return Left.Done;
            case 18 or 20:
                {
                    // XTN, SQXTUN, SQXTN, UQXTN: the lower half of each element, or the element within the half's range
                    if (size == 3 || (opcode == 18 && !u && scalar)) return Left.Illegal;
                    int count = scalar ? 1 : 8 >> size;
                    if (q && !scalar) ((ulong*)pr)[0] = ((ulong*)pd)[0];
                    for (int e = 0; e < count; e++)
                    {
                        ulong v = El(pn, size + 1, e), r;
                        if (opcode == 18) r = u ? Sat(Wide(v, size + 1, false), bits, true, ref sat) : v & mask;
                        else r = Sat(Wide(v, size + 1, u), bits, u, ref sat);
                        SetEl(pr, size, (q && !scalar ? count : 0) + e, r);
                    }
                    return Left.Done;
                }
            case 19:
                // SHLL: each element of a half into one of twice the width, at its upper half
                if (!u || size == 3) return Left.Illegal;
                for (int e = 0; e < 8 >> size; e++) SetEl(pr, size + 1, e, El(pn, size, (q ? 8 >> size : 0) + e) << bits);
                return Left.Done;
            default:
                return Left.Illegal;
        }
    }

    private static Left TwoRegistersFp(uint w, bool scalar, bool q, bool u, int opcode, byte* pn, byte* pd, byte* pr, uint fpcr, ref uint fpsr)
    {
        bool second = (w & 1 << 23) != 0, dbl = (w & 1 << 22) != 0;
        int size = dbl ? 3 : 2, n = dbl ? 64 : 32;
        int which = opcode | (u ? 32 : 0) | (second ? 64 : 0);
        // The conversions between formats: FCVTN, FCVTL, FCVTXN (a double to a single by rounding to odd)
        if (opcode is 22 or 23)
        {
            if (second || (opcode == 23 && (u || scalar)) || (opcode == 22 && scalar && !(u && dbl)) || (u && !dbl)) return Left.Illegal;
            int small = dbl ? 2 : 1, count = scalar ? 1 : dbl ? 2 : 4;
            if (opcode == 23)
            {
                for (int e = 0; e < count; e++)
                    SetEl(pr, small + 1, e, SoftFloat.Convert(El(pn, small, (q ? count : 0) + e), 8 << small, 16 << small, SoftFloat.Mode(fpcr), fpcr, ref fpsr));
                return Left.Done;
            }
            if (q && !scalar) ((ulong*)pr)[0] = ((ulong*)pd)[0];
            for (int e = 0; e < count; e++)
                SetEl(pr, small, (q && !scalar ? count : 0) + e,
                    SoftFloat.Convert(El(pn, small + 1, e), 16 << small, 8 << small, u ? SoftFloat.Odd : SoftFloat.Mode(fpcr), fpcr, ref fpsr));
            return Left.Done;
        }
        if (dbl && !q && !scalar) return Left.Illegal;
        // (URECPE and URSQRTE are of words; FRECPX is of a scalar)
        if (which is (64 | 28) or (64 | 32 | 28) && (dbl || scalar)) return Left.Illegal;
        if (which == (64 | 31) && !scalar) return Left.Illegal;
        if (scalar && which is not (26 or 27 or 28 or 29 or (32 | 26) or (32 | 27) or (32 | 28) or (32 | 29)
            or (64 | 12) or (64 | 13) or (64 | 14) or (64 | 26) or (64 | 27) or (64 | 29) or (64 | 31)
            or (64 | 32 | 12) or (64 | 32 | 13) or (64 | 32 | 26) or (64 | 32 | 27) or (64 | 32 | 29))) return Left.Illegal;
        int elements = scalar ? 1 : (q ? 16 : 8) >> size, mode = SoftFloat.Mode(fpcr);
        ulong ones = MaskOf(size), sign = 1UL << (n - 1);
        for (int e = 0; e < elements; e++)
        {
            ulong a = El(pn, size, e), r;
            switch (which)
            {
                case 24: r = SoftFloat.RoundToIntegral(a, SoftFloat.Nearest, false, n, fpcr, ref fpsr); break;          // FRINTN
                case 25: r = SoftFloat.RoundToIntegral(a, SoftFloat.Down, false, n, fpcr, ref fpsr); break;             // FRINTM
                case 26: r = SoftFloat.ToFixed(a, n, n, 0, false, SoftFloat.Nearest, fpcr, ref fpsr); break;            // FCVTNS
                case 27: r = SoftFloat.ToFixed(a, n, n, 0, false, SoftFloat.Down, fpcr, ref fpsr); break;               // FCVTMS
                case 28: r = SoftFloat.ToFixed(a, n, n, 0, false, SoftFloat.Away, fpcr, ref fpsr); break;               // FCVTAS
                case 29: r = SoftFloat.FromFixed(a, n, 0, false, n, fpcr, ref fpsr); break;                             // SCVTF
                case 32 | 24: r = SoftFloat.RoundToIntegral(a, SoftFloat.Away, false, n, fpcr, ref fpsr); break;        // FRINTA
                case 32 | 25: r = SoftFloat.RoundToIntegral(a, mode, true, n, fpcr, ref fpsr); break;                   // FRINTX
                case 32 | 26: r = SoftFloat.ToFixed(a, n, n, 0, true, SoftFloat.Nearest, fpcr, ref fpsr); break;        // FCVTNU
                case 32 | 27: r = SoftFloat.ToFixed(a, n, n, 0, true, SoftFloat.Down, fpcr, ref fpsr); break;           // FCVTMU
                case 32 | 28: r = SoftFloat.ToFixed(a, n, n, 0, true, SoftFloat.Away, fpcr, ref fpsr); break;           // FCVTAU
                case 32 | 29: r = SoftFloat.FromFixed(a, n, 0, true, n, fpcr, ref fpsr); break;                         // UCVTF
                case 64 | 12: r = SoftFloat.Holds(a, 0, 2, n, fpcr, ref fpsr) ? ones : 0; break;                        // FCMGT with zero
                case 64 | 13: r = SoftFloat.Holds(a, 0, 0, n, fpcr, ref fpsr) ? ones : 0; break;                        // FCMEQ
                case 64 | 14: r = SoftFloat.Holds(0, a, 2, n, fpcr, ref fpsr) ? ones : 0; break;                        // FCMLT
                case 64 | 15: r = a & ~sign; break;                                                                     // FABS
                case 64 | 24: r = SoftFloat.RoundToIntegral(a, SoftFloat.Up, false, n, fpcr, ref fpsr); break;          // FRINTP
                case 64 | 25: r = SoftFloat.RoundToIntegral(a, SoftFloat.Zero, false, n, fpcr, ref fpsr); break;        // FRINTZ
                case 64 | 26: r = SoftFloat.ToFixed(a, n, n, 0, false, SoftFloat.Up, fpcr, ref fpsr); break;            // FCVTPS
                case 64 | 27: r = SoftFloat.ToFixed(a, n, n, 0, false, SoftFloat.Zero, fpcr, ref fpsr); break;          // FCVTZS
                case 64 | 28: r = SoftFloat.UnsignedRecipEstimate((uint)a); break;                                      // URECPE
                case 64 | 29: r = SoftFloat.RecipEstimate(a, n, fpcr, ref fpsr); break;                                 // FRECPE
                case 64 | 31: r = SoftFloat.RecipExponent(a, n, fpcr, ref fpsr); break;                                 // FRECPX
                case 64 | 32 | 12: r = SoftFloat.Holds(a, 0, 1, n, fpcr, ref fpsr) ? ones : 0; break;                   // FCMGE with zero
                case 64 | 32 | 13: r = SoftFloat.Holds(0, a, 1, n, fpcr, ref fpsr) ? ones : 0; break;                   // FCMLE
                case 64 | 32 | 15: r = a ^ sign; break;                                                                 // FNEG
                case 64 | 32 | 25: r = SoftFloat.RoundToIntegral(a, mode, false, n, fpcr, ref fpsr); break;             // FRINTI
                case 64 | 32 | 26: r = SoftFloat.ToFixed(a, n, n, 0, true, SoftFloat.Up, fpcr, ref fpsr); break;        // FCVTPU
                case 64 | 32 | 27: r = SoftFloat.ToFixed(a, n, n, 0, true, SoftFloat.Zero, fpcr, ref fpsr); break;      // FCVTZU
                case 64 | 32 | 28: r = SoftFloat.UnsignedRecipSqrtEstimate((uint)a); break;                             // URSQRTE
                case 64 | 32 | 29: r = SoftFloat.RecipSqrtEstimate(a, n, fpcr, ref fpsr); break;                        // FRSQRTE
                case 64 | 32 | 31: r = SoftFloat.Sqrt(a, n, fpcr, ref fpsr); break;                                     // FSQRT
                default: return Left.Illegal;
            }
            SetEl(pr, size, e, r);
        }
        return Left.Done;
    }

    // ---- one result of all the lanes, or of the two of a scalar's pair ----

    private static Left AcrossLanes(uint w, bool q, bool u, int size, byte* pn, byte* pr, uint fpcr, ref uint fpsr)
    {
        int opcode = (int)(w >> 12) & 31;
        if (opcode is 12 or 15)
        {
            // FMAXNMV, FMINNMV, FMAXV, FMINV of four singles: the halves' results, then theirs
            if (!u || !q || (size & 1) != 0) return Left.Illegal;
            bool min = (size & 2) != 0, number = opcode == 12;
            ulong low = SoftFloat.MinMax(El(pn, 2, 0), El(pn, 2, 1), min, number, 32, fpcr, ref fpsr);
            ulong high = SoftFloat.MinMax(El(pn, 2, 2), El(pn, 2, 3), min, number, 32, fpcr, ref fpsr);
            SetEl(pr, 2, 0, SoftFloat.MinMax(low, high, min, number, 32, fpcr, ref fpsr));
            return Left.Done;
        }
        if (size == 3 || (size == 2 && !q)) return Left.Illegal;
        int elements = (q ? 16 : 8) >> size;
        Int128 r = Wide(El(pn, size, 0), size, u);
        for (int e = 1; e < elements; e++)
        {
            Int128 v = Wide(El(pn, size, e), size, u);
            switch (opcode)
            {
                case 3 or 27: r += v; break;                    // SADDLV, UADDLV; ADDV
                case 10: if (v > r) r = v; break;               // SMAXV, UMAXV
                case 26: if (v < r) r = v; break;               // SMINV, UMINV
                default: return Left.Illegal;
            }
        }
        if (opcode == 27 && u) return Left.Illegal;
        SetEl(pr, opcode == 3 ? size + 1 : size, 0, (ulong)r);
        return Left.Done;
    }

    private static Left Pairwise(uint w, bool u, int size, byte* pn, byte* pr, uint fpcr, ref uint fpsr)
    {
        int opcode = (int)(w >> 12) & 31;
        if (opcode == 27)
        {
            // ADDP of the two doublewords
            if (u || size != 3) return Left.Illegal;
            ((ulong*)pr)[0] = ((ulong*)pn)[0] + ((ulong*)pn)[1];
            return Left.Done;
        }
        // FMAXNMP, FADDP, FMAXP, FMINNMP, FMINP of a register's two elements
        if (!u) return Left.Illegal;
        bool second = (size & 2) != 0, dbl = (size & 1) != 0;
        int lane = dbl ? 3 : 2, n = dbl ? 64 : 32;
        ulong a = El(pn, lane, 0), b = El(pn, lane, 1), r;
        switch (opcode)
        {
            case 12: r = SoftFloat.MinMax(a, b, second, true, n, fpcr, ref fpsr); break;
            case 13 when !second: r = SoftFloat.Add(a, b, n, fpcr, ref fpsr); break;
            case 15: r = SoftFloat.MinMax(a, b, second, false, n, fpcr, ref fpsr); break;
            default: return Left.Illegal;
        }
        SetEl(pr, lane, 0, r);
        return Left.Done;
    }

    // ---- shifts by an immediate ----

    private static Left ShiftByImmediate(uint w, bool scalar, bool q, bool u, byte* pn, byte* pd, byte* pr, uint fpcr, ref uint fpsr, ref bool sat)
    {
        int immh = (int)(w >> 19) & 15, opcode = (int)(w >> 11) & 31, amount = (int)(w >> 16) & 127;
        int size = 31 - BitOperations.LeadingZeroCount((uint)immh), bits = 8 << size;
        int right = 2 * bits - amount, leftBy = amount - bits;
        ulong mask = MaskOf(size);
        if (opcode >= 16 && opcode <= 20)
        {
            // Into elements of half the width (SHRN, RSHRN and the saturating ones), or of twice (SSHLL, USHLL)
            if (size == 3) return Left.Illegal;
            int count = scalar ? 1 : 8 >> size;
            if (opcode == 20)
            {
                if (scalar) return Left.Illegal;
                for (int e = 0; e < count; e++)
                    SetEl(pr, size + 1, e, (ulong)(Wide(El(pn, size, (q ? count : 0) + e), size, u) << leftBy));
                return Left.Done;
            }
            if (scalar && opcode <= 17 && !u) return Left.Illegal;
            if (q && !scalar) ((ulong*)pr)[0] = ((ulong*)pd)[0];
            bool rounds = (opcode & 1) != 0;
            for (int e = 0; e < count; e++)
            {
                ulong v = El(pn, size + 1, e), r;
                // (SHRN and RSHRN take the bits as they are; with U these two rows are SQSHRUN and SQRSHRUN)
                bool signedSource = opcode <= 17 || !u;
                Int128 shifted = (Wide(v, size + 1, !signedSource) + (rounds ? Int128.One << (right - 1) : 0)) >> right;
                if (opcode <= 17 && !u) r = (ulong)shifted & mask;
                else r = Sat(shifted, bits, opcode <= 17 || u, ref sat);
                SetEl(pr, size, (q && !scalar ? count : 0) + e, r);
            }
            return Left.Done;
        }
        if (opcode is 28 or 31)
        {
            // SCVTF, UCVTF, FCVTZS, FCVTZU with fraction bits
            if (size < 2 || (size == 3 && !q && !scalar)) return Left.Illegal;
            for (int e = 0; e < (scalar ? 1 : (q ? 16 : 8) >> size); e++)
            {
                ulong v = El(pn, size, e);
                SetEl(pr, size, e, opcode == 28 ? SoftFloat.FromFixed(v, bits, right, u, bits, fpcr, ref fpsr)
                    : SoftFloat.ToFixed(v, bits, bits, right, u, SoftFloat.Zero, fpcr, ref fpsr));
            }
            return Left.Done;
        }
        if (size == 3 && !q && !scalar) return Left.Illegal;
        // (of the scalar forms only the saturating ones have elements below 64 bits)
        if (scalar && size != 3 && opcode is not (12 or 14)) return Left.Illegal;
        int elements = scalar ? 1 : (q ? 16 : 8) >> size;
        for (int e = 0; e < elements; e++)
        {
            ulong v = El(pn, size, e), was = El(pd, size, e), r;
            switch (opcode)
            {
                case 0 or 2 or 4 or 6:
                    {
                        // SSHR, SSRA, SRSHR, SRSRA and the unsigned ones: to the right, rounded or not, added or not
                        Int128 shifted = (Wide(v, size, u) + ((opcode & 4) != 0 ? Int128.One << (right - 1) : 0)) >> right;
                        r = (ulong)shifted + ((opcode & 2) != 0 ? was : 0);
                        break;
                    }
                case 8:
                    {
                        // SRI: to the right, into the bits below what Vd keeps
                        if (!u) return Left.Illegal;
                        ulong keep = right >= 64 ? ulong.MaxValue : ~(mask >> right);
                        r = (was & keep) | (right >= 64 ? 0 : v >> right);
                        break;
                    }
                case 10:
                    // SHL; SLI: to the left, above the bits that Vd keeps
                    r = v << leftBy;
                    if (u) r |= was & ((1UL << leftBy) - 1);
                    break;
                case 12:
                    // SQSHLU: a signed number to the left, within the unsigned range
                    if (!u) return Left.Illegal;
                    r = Sat(Wide(v, size, false) << leftBy, bits, true, ref sat);
                    break;
                case 14:
                    r = Sat(Wide(v, size, u) << leftBy, bits, u, ref sat); // SQSHL, UQSHL
                    break;
                default:
                    return Left.Illegal;
            }
            SetEl(pr, size, e, r & mask);
        }
        return Left.Done;
    }

    // ---- by one element of the second register ----

    private static Left ByElement(ulong* x, uint w, bool scalar, bool q, bool u, int size, byte* pn, byte* pm, byte* pd, byte* pr, uint fpcr, ref uint fpsr, ref bool sat)
    {
        int opcode = (int)(w >> 12) & 15;
        int h = (int)(w >> 11) & 1, l = (int)(w >> 21) & 1, mbit = (int)(w >> 20) & 1;
        if (opcode is 1 or 5 && u) return Left.Illegal;
        int index;
        if (opcode is 1 or 5 or 9)
        {
            // FMLA, FMLS, FMUL, FMULX
            if (size < 2 || (size == 3 && l != 0)) return Left.Illegal;
            bool dbl = size == 3;
            if (dbl && !q && !scalar) return Left.Illegal;
            index = dbl ? h : h << 1 | l;
            int n = dbl ? 64 : 32, elements = scalar ? 1 : (q ? 16 : 8) >> size;
            ulong b = El(pm, size, index), sign = 1UL << (n - 1);
            for (int e = 0; e < elements; e++)
            {
                ulong a = El(pn, size, e), c = El(pd, size, e);
                SetEl(pr, size, e, opcode switch
                {
                    1 => SoftFloat.MulAdd(c, a, b, n, fpcr, ref fpsr),
                    5 => SoftFloat.MulAdd(c, a ^ sign, b, n, fpcr, ref fpsr),
                    _ => SoftFloat.Mul(a, b, n, fpcr, ref fpsr, extended: u),
                });
            }
            return Left.Done;
        }
        if (size is 0 or 3) return Left.Illegal;
        // (the second register's number has five bits where the index leaves M to it: of halves it has four)
        index = size == 1 ? h << 2 | l << 1 | mbit : h << 1 | l;
        Vec other = size == 1 ? *(Vec*)V(x, (int)(w >> 16) & 15) : *(Vec*)pm;
        ulong second = El((byte*)&other, size, index);
        int bits = 8 << size;
        if (opcode is 8 or 12 or 13 || (u && opcode is 0 or 4))
        {
            // MUL, MLA, MLS; SQDMULH, SQRDMULH
            if (u && opcode is 8 or 12 or 13) return Left.Illegal;
            if (scalar && opcode is not (12 or 13)) return Left.Illegal;
            int elements = scalar ? 1 : (q ? 16 : 8) >> size;
            for (int e = 0; e < elements; e++)
            {
                ulong a = El(pn, size, e), c = El(pd, size, e), r;
                if (opcode >= 12) Lane(22, opcode == 13, size, a, second, 0, out r, ref sat);
                else r = opcode == 8 ? a * second : opcode == 0 ? c + a * second : c - a * second;
                SetEl(pr, size, e, r & MaskOf(size));
            }
            return Left.Done;
        }
        {
            // SMLAL, UMLAL, SMLSL, UMLSL, SMULL, UMULL; SQDMLAL, SQDMLSL, SQDMULL
            bool doubling = opcode is 3 or 7 or 11;
            if (!(opcode is 2 or 6 or 10 || doubling) || (doubling && u) || (scalar && !doubling)) return Left.Illegal;
            int elements = scalar ? 1 : 8 >> size, part = !scalar && q ? elements : 0, big = size + 1;
            Int128 b = Wide(second, size, u);
            for (int e = 0; e < elements; e++)
            {
                Int128 a = Wide(El(pn, size, part + e), size, u);
                ulong accumulated = El(pd, big, e), r;
                if (doubling)
                {
                    ulong product = Sat(2 * a * b, 2 * bits, false, ref sat);
                    Int128 was = Wide(accumulated, big, false), by = Wide(product, big, false);
                    r = opcode == 11 ? product : Sat(opcode == 3 ? was + by : was - by, 2 * bits, false, ref sat);
                }
                else r = (ulong)(opcode == 10 ? a * b : opcode == 2 ? (Int128)(UInt128)accumulated + a * b : (Int128)(UInt128)accumulated - a * b) & MaskOf(big);
                SetEl(pr, big, e, r);
            }
            return Left.Done;
        }
    }
}
