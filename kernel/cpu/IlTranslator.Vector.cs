// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;

namespace Nunkernel.GuestCpu;

// AdvSIMD integer arithmetic as the runtime's portable vectors (System.Runtime.Intrinsics.Vector128): the JIT makes
// each a host instruction or a few, SSE and AVX on x64 and the same AdvSIMD on arm64. The registers are read from
// the register file and written back to it whole, the upper half zero for a 64-bit vector. Permutations are byte
// shuffles of the two sources by tables made when the block is (Vector128.Shuffle: an index out of range gives
// zero, as TBL's does). Across the lanes, halves are folded onto each other by such shuffles: a method of C# over
// the lanes made a loop of UMAXV nineteen times as slow. What saturates or shifts by a register is in
// IlTranslator.Saturating.cs (and SQADD and its kin in IlTranslator.Simd.cs), what is FP in IlTranslator.Fp.cs.
internal sealed unsafe partial class IlTranslator
{
    private static readonly Type[] s_lane = [typeof(byte), typeof(ushort), typeof(uint), typeof(ulong)];
    private static readonly Type[] s_slane = [typeof(sbyte), typeof(short), typeof(int), typeof(long)];
    private static readonly Dictionary<(string, Type, int), MethodInfo> s_vops = [];

    private static Type V(Type lane)
    {
        int i = Array.IndexOf(s_lane, lane), j = i < 0 ? Array.IndexOf(s_slane, lane) : -1;
        return i >= 0 ? s_vlane[i] : j >= 0 ? s_vslane[j] : typeof(Vector128<>).MakeGenericType(lane);
    }

    private static readonly Type[] s_vlane = [.. s_lane.Select(t => typeof(Vector128<>).MakeGenericType(t))];
    private static readonly Type[] s_vslane = [.. s_slane.Select(t => typeof(Vector128<>).MakeGenericType(t))];

    /// <summary>Vector128's method of the name for vectors of the lane type and so many of them as arguments.</summary>
    private static MethodInfo VOp(string name, Type lane, int arity)
    {
        lock (s_vops)
        {
            if (s_vops.TryGetValue((name, lane, arity), out MethodInfo? m)) return m;
            m = typeof(Vector128).GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(x => x.Name == name && x.IsGenericMethodDefinition
                    && x.GetGenericArguments().Length == 1 && x.GetParameters() is var ps && ps.Length == arity
                    && ps.All(p => p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(Vector128<>)))?.MakeGenericMethod(lane)
                ?? typeof(Vector128).GetMethod(name, [.. Enumerable.Repeat(V(lane), arity)])
                ?? throw new MissingMethodException($"Vector128.{name} of {lane.Name}");
            s_vops[(name, lane, arity)] = m;
            return m;
        }
    }

    /// <summary>A method found by reflection once (a lookup is microseconds, and blocks ask for the same ones).</summary>
    private static MethodInfo Cached(string name, Type a, Type? b, Func<MethodInfo> find)
    {
        lock (s_found)
        {
            if (!s_found.TryGetValue((name, a, b), out MethodInfo? m)) s_found[(name, a, b)] = m = find();
            return m;
        }
    }

    private static readonly Dictionary<(string, Type, Type?), MethodInfo> s_found = [];

    private static MethodInfo VShift(string name, Type lane) => Cached(name, lane, typeof(int), () => typeof(Vector128).GetMethod(name, [V(lane), typeof(int)])!);

    private static readonly MethodInfo s_shuffle = typeof(Vector128).GetMethod(nameof(Vector128.Shuffle), [typeof(Vector128<byte>), typeof(Vector128<byte>)])!;
    private static readonly MethodInfo s_create = typeof(Vector128).GetMethod(nameof(Vector128.Create), [typeof(ulong), typeof(ulong)])!;

    private static MethodInfo VAs(Type from, Type to)
        => Cached(nameof(Vector128.As), from, to, () => typeof(Vector128).GetMethods().First(m => m.Name == nameof(Vector128.As) && m.GetGenericArguments().Length == 2).MakeGenericMethod(from, to));

    private void LdV(int n, Type lane) { RAddr(Vreg(n)); il.Emit(OpCodes.Ldobj, V(lane)); }

    /// <summary>Pushes a constant vector of the lane type, from its 16 bytes.</summary>
    private void VConst(ReadOnlySpan<byte> bytes, Type lane)
    {
        I8(BitConverter.ToInt64(bytes)); E(OpCodes.Conv_U8);
        I8(BitConverter.ToInt64(bytes[8..])); E(OpCodes.Conv_U8);
        Call(s_create);
        if (lane != typeof(ulong)) Call(VAs(typeof(ulong), lane));
    }

    /// <summary>
    /// A vector local of the lane type, the method's k-th of it (what holds one holds it within an instruction).
    /// </summary>
    private LocalBuilder VTemp(Type lane, int k = 0)
    {
        foreach (var (t, i, l) in _vtemps) if (t == lane && i == k) return l;
        LocalBuilder x = il.DeclareLocal(V(lane));
        _vtemps.Add((lane, k, x));
        return x;
    }

    private readonly List<(Type, int, LocalBuilder)> _vtemps = [];

    /// <summary>The 16 bytes of a vector whose every element of the size is the value.</summary>
    private static byte[] Elements(int size, ulong value)
    {
        var t = new byte[16];
        for (int i = 0; i < 16; i++) t[i] = (byte)(value >> (8 * (i & ((1 << size) - 1))));
        return t;
    }

    /// <summary>
    /// Stores the vector of bytes on the stack (Vd's address under it), elements of twice the size cut to their lower
    /// halves: into Vd's lower half, the upper zero (q, the instruction's 2: its upper half, the lower kept).
    /// </summary>
    private void StNarrow(int rd, int size, bool q)
    {
        int e = 1 << size, elements = 8 >> size;
        var t = new byte[16];
        Array.Fill(t, (byte)255);
        for (int j = 0; j < elements; j++)
            for (int x = 0; x < e; x++) t[(q ? 8 : 0) + j * e + x] = (byte)(j * 2 * e + x);
        VConst(t, typeof(byte)); Call(s_shuffle);
        if (q)
        {
            Span<byte> low = stackalloc byte[16];
            low[..8].Fill(255);
            LdV(rd, typeof(byte)); VConst(low, typeof(byte)); Call(VOp(nameof(Vector128.BitwiseAnd), typeof(byte), 2));
            Call(VOp(nameof(Vector128.BitwiseOr), typeof(byte), 2));
        }
        StV(rd, typeof(byte), q);
    }

    private static MethodInfo Widen(Type lane, bool upper)
        => Cached(upper ? nameof(Vector128.WidenUpper) : nameof(Vector128.WidenLower), lane, null, () => typeof(Vector128).GetMethod(upper ? nameof(Vector128.WidenUpper) : nameof(Vector128.WidenLower), [V(lane)])!);

    private void VZero(Type lane) => Call(Cached(nameof(Vector128<byte>.Zero), lane, null, () => V(lane).GetProperty(nameof(Vector128<byte>.Zero))!.GetGetMethod()!));

    /// <summary>Stores the vector on the stack (its address under it) and, for a 64-bit vector, clears the upper half.</summary>
    private void StV(int d, Type lane, bool q)
    {
        il.Emit(OpCodes.Stobj, V(lane));
        if (!q) { RAddr(Vreg(d) + 8); I8(0); E(OpCodes.Stind_I8); }
    }

    /// <summary>Pushes the bytes of a and b chosen by a table (a byte: an index in a, 16 + one in b, or 255 for zero).</summary>
    private void Permute(int a, int b, ReadOnlySpan<byte> from)
    {
        Span<byte> ia = stackalloc byte[16], ib = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            ia[i] = from[i] < 16 ? from[i] : (byte)255;
            ib[i] = from[i] is >= 16 and < 32 ? (byte)(from[i] - 16) : (byte)255;
        }
        LdV(a, typeof(byte)); VConst(ia, typeof(byte)); Call(s_shuffle);
        LdV(b, typeof(byte)); VConst(ib, typeof(byte)); Call(s_shuffle);
        Call(VOp(nameof(Vector128.BitwiseOr), typeof(byte), 2));
    }

    /// <summary>The bytes of an element permutation: result element j is element of[j] of a (or, from n on, of b).</summary>
    private static byte[] ByElements(int size, int elements, Func<int, int> of)
    {
        int e = 1 << size;
        var t = new byte[16];
        Array.Fill(t, (byte)255);
        for (int j = 0; j < elements; j++)
        {
            int k = of(j), src = k < elements ? k * e : 16 + (k - elements) * e;
            for (int x = 0; x < e; x++) t[j * e + x] = (byte)(src + x);
        }
        return t;
    }

    private bool AdvSimd(uint w, bool emit)
    {
        // (bit 28: the scalar forms, of the D registers: the vector's, its upper half zero)
        if ((w & 0x9F200400) == 0x0E200400 || (w & 0xDF200400) == 0x5E200400) return ThreeSame(w, emit) || Fp3Same(w, emit) || IntShift3Same(w, emit);
        if ((w & 0x9F3E0C00) == 0x0E200800 || (w & 0xDF3E0C00) == 0x5E200800) return TwoMisc(w, emit) || Fp2Misc(w, emit) || IntSat2Misc(w, emit);
        if ((w & 0x9F3E0C00) == 0x0E300800) return AcrossLanes(w, emit) || FpAcrossLanes(w, emit);
        if (((w & 0x9F800400) == 0x0F000400 || (w & 0xDF800400) == 0x5F000400) && ((w >> 19) & 15) != 0) return ShiftImmediate(w, emit) || IntShiftImmediate(w, emit);
        if ((w & 0x9F200C00) == 0x0E200000) return ThreeDifferent(w, emit);
        if ((w & 0x9F000400) == 0x0F000000) return ByElement(w, emit) || FpByIndex(w, emit);
        if ((w & 0xDF000400) == 0x5F000000) return FpByIndex(w, emit);
        if ((w & 0xFFFFFC00) == 0x5EF1B800)
        {
            // ADDP (scalar): the two elements of Vn's D
            if (!emit) return true;
            int rn = (int)(w >> 5) & 31;
            RAddr(Vreg(rn)); E(OpCodes.Ldind_I8); RAddr(Vreg(rn) + 8); E(OpCodes.Ldind_I8); E(OpCodes.Add); St(T1);
            StVec((int)w & 31, T1, null);
            return true;
        }
        if ((w & 0xDF3E0C00) == 0x5E300800) return FpPairwiseScalar(w, emit);
        if ((w & 0xBF208C00) == 0x0E000800) return Zip(w, emit);
        if ((w & 0xBFE08400) == 0x2E000000) return Ext(w, emit);
        if ((w & 0xBFE09C00) == 0x0E000000 || (w & 0xBFE09C00) == 0x0E001000) return Tbl(w, emit);
        return false;
    }

    // ---- three registers of the same arrangement ----

    private bool ThreeSame(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 11) & 31, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        bool wide = size == 3;
        if (scalar) { if (!wide || opcode is not (0b00110 or 0b00111 or 0b10000 or 0b10001)) return false; q = false; }
        else if (wide && !q) return false;
        switch (opcode)
        {
            case 0b00110 or 0b00111 or 0b10000 or 0b10001: break;                    // CMGT, CMHI, CMGE, CMHS, ADD, SUB, CMTST, CMEQ
            case 0b00000 or 0b00010 or 0b00100 when !wide: break;                    // SHADD, UHADD, SRHADD, URHADD, SHSUB, UHSUB
            case 0b01100 or 0b01101 or 0b01110 or 0b01111 when !wide: break;         // SMAX, UMAX, SMIN, UMIN, SABD, UABD, SABA, UABA
            case 0b10010 when !wide: break;                                          // MLA, MLS
            case 0b10011 when !wide && !u: break;                                    // MUL
            case 0b10100 or 0b10101 when !wide: break;                               // SMAXP, UMAXP, SMINP, UMINP
            case 0b10111 when !u: break;                                             // ADDP
            default: return false;
        }
        if (!emit) return true;
        Type lane = (u ? s_lane : s_slane)[size], ulane = s_lane[size];
        RAddr(Vreg(rd));
        switch (opcode)
        {
            case 0b00000 or 0b00010 or 0b00100:
                {
                    // Halving: (a & b) + ((a ^ b) >> 1); rounded, (a | b) - ((a ^ b) >> 1); less, (a >> 1) - (b >> 1) - (~a & b & 1)
                    MethodInfo shr = VShift(u ? nameof(Vector128.ShiftRightLogical) : nameof(Vector128.ShiftRightArithmetic), lane);
                    if (opcode == 0b00100)
                    {
                        LdV(rn, lane); I4(1); Call(shr); LdV(rm, lane); I4(1); Call(shr); Call(VOp(nameof(Vector128.Subtract), lane, 2));
                        LdV(rn, lane); Call(VOp(nameof(Vector128.OnesComplement), lane, 1)); LdV(rm, lane); Call(VOp(nameof(Vector128.BitwiseAnd), lane, 2));
                        VConst(Elements(size, 1), lane); Call(VOp(nameof(Vector128.BitwiseAnd), lane, 2));
                        Call(VOp(nameof(Vector128.Subtract), lane, 2));
                        break;
                    }
                    LdV(rn, lane); LdV(rm, lane); Call(VOp(opcode == 0b00000 ? nameof(Vector128.BitwiseAnd) : nameof(Vector128.BitwiseOr), lane, 2));
                    LdV(rn, lane); LdV(rm, lane); Call(VOp(nameof(Vector128.Xor), lane, 2)); I4(1); Call(shr);
                    Call(VOp(opcode == 0b00000 ? nameof(Vector128.Add) : nameof(Vector128.Subtract), lane, 2));
                    break;
                }
            case 0b00110 or 0b00111:
                LdV(rn, lane); LdV(rm, lane); Call(VOp(opcode == 0b00110 ? nameof(Vector128.GreaterThan) : nameof(Vector128.GreaterThanOrEqual), lane, 2));
                break;
            case 0b10000:
                LdV(rn, ulane); LdV(rm, ulane); Call(VOp(u ? nameof(Vector128.Subtract) : nameof(Vector128.Add), ulane, 2));
                lane = ulane;
                break;
            case 0b10001:
                LdV(rn, ulane); LdV(rm, ulane);
                if (u) Call(VOp(nameof(Vector128.Equals), ulane, 2));
                else
                {
                    // CMTST: all ones where the two have a bit in common
                    Call(VOp(nameof(Vector128.BitwiseAnd), ulane, 2)); VZero(ulane); Call(VOp(nameof(Vector128.Equals), ulane, 2));
                    Call(VOp(nameof(Vector128.OnesComplement), ulane, 1));
                }
                lane = ulane;
                break;
            case 0b01100 or 0b01101:
                LdV(rn, lane); LdV(rm, lane); Call(VOp(opcode == 0b01100 ? nameof(Vector128.Max) : nameof(Vector128.Min), lane, 2));
                break;
            case 0b01110 or 0b01111:
                // SABD, UABD: the larger less the smaller; SABA, UABA: added to the destination
                if (opcode == 0b01111) LdV(rd, ulane);
                LdV(rn, lane); LdV(rm, lane); Call(VOp(nameof(Vector128.Max), lane, 2));
                LdV(rn, lane); LdV(rm, lane); Call(VOp(nameof(Vector128.Min), lane, 2));
                Call(VOp(nameof(Vector128.Subtract), lane, 2));
                if (lane != ulane) Call(VAs(lane, ulane));
                if (opcode == 0b01111) Call(VOp(nameof(Vector128.Add), ulane, 2));
                lane = ulane;
                break;
            case 0b10010:
                LdV(rd, ulane);
                LdV(rn, ulane); LdV(rm, ulane); Call(VOp(nameof(Vector128.Multiply), ulane, 2));
                Call(VOp(u ? nameof(Vector128.Subtract) : nameof(Vector128.Add), ulane, 2));
                lane = ulane;
                break;
            case 0b10011:
                LdV(rn, ulane); LdV(rm, ulane); Call(VOp(nameof(Vector128.Multiply), ulane, 2));
                lane = ulane;
                break;
            default:
                {
                    // Pairwise: the even elements of n then m against the odd ones
                    int elements = (q ? 16 : 8) >> size;
                    Permute(rn, rm, ByElements(size, elements, j => 2 * j)); if (lane != typeof(byte)) Call(VAs(typeof(byte), lane));
                    Permute(rn, rm, ByElements(size, elements, j => 2 * j + 1)); if (lane != typeof(byte)) Call(VAs(typeof(byte), lane));
                    Call(VOp(opcode switch { 0b10100 => nameof(Vector128.Max), 0b10101 => nameof(Vector128.Min), _ => nameof(Vector128.Add) }, lane, 2));
                    break;
                }
        }
        StV(rd, lane, q);
        return true;
    }

    // ---- two registers, miscellaneous ----

    private bool TwoMisc(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        bool wide = size == 3;
        if (scalar)
        {
            // CMGT, CMGE, CMEQ, CMLE, CMLT #0, ABS, NEG of a D register
            if (!wide || opcode is not (0b01000 or 0b01001 or 0b01010 or 0b01011)) return false;
            q = true;
        }
        switch (opcode)
        {
            case 0b00010 or 0b00110 when !wide: break;                         // SADDLP, UADDLP; SADALP, UADALP
            case 0b00000 when size < (u ? 2 : 3): break;                       // REV64, REV32
            case 0b00001 when !u && size == 0: break;                          // REV16
            case 0b00101 when size == 0: break;                                // CNT, NOT
            case 0b01000 or 0b01001 or 0b01011 when !wide || q: break;         // CMGT, CMGE, CMEQ, CMLE #0; ABS, NEG
            case 0b01010 when !u && (!wide || q): break;                       // CMLT #0
            case 0b10010 when !u && !wide: break;                              // XTN, XTN2
            default: return false;
        }
        if (!emit) return true;
        if (scalar) q = false;
        Type lane = s_slane[size], ulane = s_lane[size];
        int bytes = q ? 16 : 8;
        if (opcode is 0b00010 or 0b00110)
        {
            // Pairs added as elements twice as wide: the lower half of each wide element and its upper half (A: and Vd)
            int esize = 8 << size;
            Type wl = (u ? s_lane : s_slane)[size + 1];
            RAddr(Vreg(rd));
            if (opcode == 0b00110) LdV(rd, wl);
            if (u)
            {
                LdV(rn, wl); VConst(Elements(size + 1, (1UL << esize) - 1), wl); Call(VOp(nameof(Vector128.BitwiseAnd), wl, 2));
                LdV(rn, wl); I4(esize); Call(VShift(nameof(Vector128.ShiftRightLogical), wl));
            }
            else
            {
                LdV(rn, wl); I4(esize); Call(VShift(nameof(Vector128.ShiftLeft), wl)); I4(esize); Call(VShift(nameof(Vector128.ShiftRightArithmetic), wl));
                LdV(rn, wl); I4(esize); Call(VShift(nameof(Vector128.ShiftRightArithmetic), wl));
            }
            Call(VOp(nameof(Vector128.Add), wl, 2));
            if (opcode == 0b00110) Call(VOp(nameof(Vector128.Add), wl, 2));
            StV(rd, wl, q);
            return true;
        }
        if (opcode is 0b00000 or 0b00001)
        {
            // REV64, REV32, REV16: the elements of each container in the other order
            int container = opcode == 0b00001 ? 2 : u ? 4 : 8, e = 1 << size;
            var t = new byte[16];
            Array.Fill(t, (byte)255);
            for (int i = 0; i < bytes; i++)
            {
                int c = i / container * container, k = (i - c) / e, x = (i - c) % e;
                t[i] = (byte)(c + (container / e - 1 - k) * e + x);
            }
            RAddr(Vreg(rd)); LdV(rn, typeof(byte)); VConst(t, typeof(byte)); Call(s_shuffle);
            StV(rd, typeof(byte), q);
            return true;
        }
        if (opcode == 0b10010)
        {
            // XTN: the lower half of each element, into the lower half (XTN2: the upper, the lower kept)
            RAddr(Vreg(rd));
            LdV(rn, typeof(byte));
            StNarrow(rd, size, q);
            return true;
        }
        RAddr(Vreg(rd));
        if (opcode == 0b00101)
        {
            if (u) { LdV(rn, typeof(byte)); Call(VOp(nameof(Vector128.OnesComplement), typeof(byte), 1)); }
            else
            {
                // CNT: the bits of each byte, by halves, quarters and nibbles
                MethodInfo and = VOp(nameof(Vector128.BitwiseAnd), typeof(byte), 2), add = VOp(nameof(Vector128.Add), typeof(byte), 2), shr = VShift(nameof(Vector128.ShiftRightLogical), typeof(byte));
                LocalBuilder x = VTemp(typeof(byte));
                Span<byte> k = stackalloc byte[16];
                LdV(rn, typeof(byte)); St(x);
                k.Fill(0x55); Ld(x); Ld(x); I4(1); Call(shr); VConst(k, typeof(byte)); Call(and); Call(VOp(nameof(Vector128.Subtract), typeof(byte), 2)); St(x);
                k.Fill(0x33); Ld(x); VConst(k, typeof(byte)); Call(and); Ld(x); I4(2); Call(shr); VConst(k, typeof(byte)); Call(and); Call(add); St(x);
                k.Fill(0x0F); Ld(x); Ld(x); I4(4); Call(shr); Call(add); VConst(k, typeof(byte)); Call(and);
            }
            StV(rd, typeof(byte), q);
            return true;
        }
        if (opcode == 0b01011)
        {
            LdV(rn, lane); Call(VOp(u ? nameof(Vector128.Negate) : nameof(Vector128.Abs), lane, 1));
            StV(rd, lane, q);
            return true;
        }
        // Compares with zero
        LdV(rn, lane); VZero(lane);
        Call(VOp((opcode, u) switch
        {
            (0b01000, false) => nameof(Vector128.GreaterThan),
            (0b01000, true) => nameof(Vector128.GreaterThanOrEqual),
            (0b01001, false) => nameof(Vector128.Equals),
            (0b01001, true) => nameof(Vector128.LessThanOrEqual),
            _ => nameof(Vector128.LessThan),
        }, lane, 2));
        StV(rd, lane, q);
        return true;
    }

    // ---- across lanes ----

    private bool AcrossLanes(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (size == 3 || (size == 2 && !q)) return false;
        string? name = opcode switch { 0b11011 when !u => nameof(Vector128.Add), 0b01010 => nameof(Vector128.Max), 0b11010 => nameof(Vector128.Min), _ => null };
        if (name is null) return false;
        if (!emit) return true;
        // ADDV, SMAXV, UMAXV, SMINV, UMINV: halves folded onto each other, each step the elements from s on against
        // those from 0 (only element 0 is wanted: what is past the vector's elements never reaches it)
        Type lane = (u ? s_lane : s_slane)[size];
        int e = 1 << size, lanes = (q ? 16 : 8) >> size;
        MethodInfo f = VOp(name, lane, 2);
        LocalBuilder x = VTemp(lane);
        Span<byte> t = stackalloc byte[16];
        RAddr(Vreg(rd));
        LdV(rn, lane);
        for (int s = lanes / 2; s >= 1; s /= 2)
        {
            for (int i = 0; i < 16; i++) t[i] = i + s * e < 16 ? (byte)(i + s * e) : (byte)255;
            St(x); Ld(x); Ld(x);
            if (lane != typeof(byte)) Call(VAs(lane, typeof(byte)));
            VConst(t, typeof(byte)); Call(s_shuffle);
            if (lane != typeof(byte)) Call(VAs(typeof(byte), lane));
            Call(f);
        }
        t.Clear(); t[..e].Fill(255);
        VConst(t, lane); Call(VOp(nameof(Vector128.BitwiseAnd), lane, 2));
        il.Emit(OpCodes.Stobj, V(lane));
        return true;
    }

    // ---- shifts by an immediate ----

    private bool ShiftImmediate(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0, scalar = ((w >> 28) & 1) != 0;
        int immh = (int)(w >> 19) & 15, immhb = (int)(w >> 16) & 127, opcode = (int)(w >> 11) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int size = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)immh), esize = 8 << size;
        int right = 2 * esize - immhb, left = immhb - esize;
        bool narrowing = opcode is 0b10000 or 0b10001 or 0b10100;
        if (scalar) { if (size != 3 || narrowing) return false; q = true; }
        if (narrowing ? size == 3 : size == 3 && !q) return false;
        switch (opcode)
        {
            case 0b00000 or 0b00010: break;            // SSHR, USHR, SSRA, USRA
            case 0b00100 or 0b00110: break;            // SRSHR, URSHR, SRSRA, URSRA
            case 0b01000 when u: break;                // SRI
            case 0b01010: break;                       // SHL, SLI
            case 0b10000 or 0b10001 when !u: break;    // SHRN, RSHRN, and their 2
            case 0b10100: break;                       // SSHLL, USHLL (SXTL, UXTL), and their 2
            default: return false;
        }
        if (!emit) return true;
        if (scalar) q = false;
        Type lane = (u ? s_lane : s_slane)[size], ulane = s_lane[size];
        if (opcode == 0b10100)
        {
            // The lower (or, 2, upper) half's elements twice as wide, shifted left
            Type from = (u ? s_lane : s_slane)[size], to = (u ? s_lane : s_slane)[size + 1];
            int shift = immhb - esize;
            RAddr(Vreg(rd));
            LdV(rn, from); Call(Widen(from, q));
            if (shift != 0) { I4(shift); Call(VShift(nameof(Vector128.ShiftLeft), to)); }
            il.Emit(OpCodes.Stobj, V(to));
            return true;
        }
        if (opcode is 0b10000 or 0b10001)
        {
            // SHRN: the elements of Vn (twice as wide) shifted right, their lower halves into the lower half (2: upper);
            // RSHRN: rounded, the last bit shifted out added
            Type wideLane = s_lane[size + 1];
            int shift = 2 * esize - immhb;
            RAddr(Vreg(rd));
            LdV(rn, wideLane); I4(shift); Call(VShift(nameof(Vector128.ShiftRightLogical), wideLane));
            if (opcode == 0b10001) RoundingBit(rn, wideLane, size + 1, shift);
            Call(VAs(wideLane, typeof(byte)));
            StNarrow(rd, size, q);
            return true;
        }
        ulong ones = size == 3 ? ulong.MaxValue : (1UL << esize) - 1;
        if (opcode == 0b01000 || (u && opcode == 0b01010))
        {
            // SRI, SLI: Vn shifted, into Vd but for the bits the shift brought in
            bool sri = opcode == 0b01000;
            int by = sri ? right : left;
            ulong kept = sri ? (by >= esize ? ones : ~(ones >> by) & ones) : ~(ones << by) & ones;
            RAddr(Vreg(rd));
            LdV(rd, ulane); VConst(Elements(size, kept), ulane); Call(VOp(nameof(Vector128.BitwiseAnd), ulane, 2));
            if (sri && by >= esize) VZero(ulane);
            else { LdV(rn, ulane); I4(by); Call(VShift(sri ? nameof(Vector128.ShiftRightLogical) : nameof(Vector128.ShiftLeft), ulane)); }
            Call(VOp(nameof(Vector128.BitwiseOr), ulane, 2));
            StV(rd, ulane, q);
            return true;
        }
        RAddr(Vreg(rd));
        if (opcode is 0b00010 or 0b00110) LdV(rd, ulane);
        if (opcode == 0b01010)
        {
            LdV(rn, ulane); I4(left); Call(VShift(nameof(Vector128.ShiftLeft), ulane));
        }
        else if (u && right == esize) VZero(ulane);                           // (by the element's width: nothing is left)
        else if (u) { LdV(rn, ulane); I4(right); Call(VShift(nameof(Vector128.ShiftRightLogical), ulane)); }
        else
        {
            LdV(rn, lane); I4(Math.Min(right, esize - 1)); Call(VShift(nameof(Vector128.ShiftRightArithmetic), lane));
            Call(VAs(lane, ulane));
        }
        if (opcode is 0b00100 or 0b00110) RoundingBit(rn, ulane, size, right);
        if (opcode is 0b00010 or 0b00110) Call(VOp(nameof(Vector128.Add), ulane, 2));
        StV(rd, ulane, q);
        return true;
    }

    /// <summary>Adds to the shifted vector on the stack the last bit that the shift right by so many took from Vn.</summary>
    private void RoundingBit(int rn, Type ulane, int size, int shift)
    {
        LdV(rn, ulane); I4(shift - 1); Call(VShift(nameof(Vector128.ShiftRightLogical), ulane));
        VConst(Elements(size, 1), ulane); Call(VOp(nameof(Vector128.BitwiseAnd), ulane, 2));
        Call(VOp(nameof(Vector128.Add), ulane, 2));
    }

    // ---- three registers, of different arrangements ----

    private bool ThreeDifferent(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 15, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        // xADDL, xADDW, xSUBL, xSUBW, (R)ADDHN, xABAL, (R)SUBHN, xABDL, xMLAL, xMLSL, xMULL
        if (size == 3 || opcode is 0b1001 or 0b1011 or > 0b1100) return false;
        if (!emit) return true;
        Type narrow = (u ? s_lane : s_slane)[size], wl = (u ? s_lane : s_slane)[size + 1], uwl = s_lane[size + 1];
        MethodInfo widen = Widen(narrow, q);
        RAddr(Vreg(rd));
        if (opcode is 0b0100 or 0b0110)
        {
            // The upper half of each sum or difference (R: rounded), into a half of Vd
            int esize = 8 << size;
            LdV(rn, uwl); LdV(rm, uwl); Call(VOp(opcode == 0b0100 ? nameof(Vector128.Add) : nameof(Vector128.Subtract), uwl, 2));
            if (u) { VConst(Elements(size + 1, 1UL << (esize - 1)), uwl); Call(VOp(nameof(Vector128.Add), uwl, 2)); }
            I4(esize); Call(VShift(nameof(Vector128.ShiftRightLogical), uwl)); Call(VAs(uwl, typeof(byte)));
            StNarrow(rd, size, q);
            return true;
        }
        if (opcode is 0b0101 or 0b1000 or 0b1010) LdV(rd, wl);
        if (opcode is 0b0001 or 0b0011) LdV(rn, wl); else { LdV(rn, narrow); Call(widen); }
        LdV(rm, narrow); Call(widen);
        switch (opcode)
        {
            case 0b0000 or 0b0001: Call(VOp(nameof(Vector128.Add), wl, 2)); break;
            case 0b0010 or 0b0011: Call(VOp(nameof(Vector128.Subtract), wl, 2)); break;
            case 0b0101 or 0b0111:
                {
                    LocalBuilder a = VTemp(wl, 0), b = VTemp(wl, 1);
                    St(b); St(a);
                    Ld(a); Ld(b); Call(VOp(nameof(Vector128.Max), wl, 2));
                    Ld(a); Ld(b); Call(VOp(nameof(Vector128.Min), wl, 2));
                    Call(VOp(nameof(Vector128.Subtract), wl, 2));
                    if (opcode == 0b0101) Call(VOp(nameof(Vector128.Add), wl, 2));
                    break;
                }
            default:
                Call(VOp(nameof(Vector128.Multiply), wl, 2));
                if (opcode != 0b1100) Call(VOp(opcode == 0b1000 ? nameof(Vector128.Add) : nameof(Vector128.Subtract), wl, 2));
                break;
        }
        StV(rd, wl, true);
        return true;
    }

    // ---- by an element ----

    private bool ByElement(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, u = ((w >> 29) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int h = (int)(w >> 11) & 1, l = (int)(w >> 21) & 1, m = (int)(w >> 20) & 1;
        if (size is not (1 or 2)) return false;
        int index = size == 1 ? (h << 2) | (l << 1) | m : (h << 1) | l, rm = (int)(w >> 16) & (size == 1 ? 15 : 31);
        bool isLong;
        switch (opcode, u)
        {
            case (0b1000, false) or (0b0000, true) or (0b0100, true): isLong = false; break;   // MUL, MLA, MLS
            case (0b0010, _) or (0b0110, _) or (0b1010, _): isLong = true; break;              // xMLAL, xMLSL, xMULL
            default: return false;
        }
        if (!emit) return true;
        int e = 1 << size;
        var t = new byte[16];
        for (int i = 0; i < 16; i++) t[i] = (byte)(index * e + (i & (e - 1)));
        Type lane = isLong ? (u ? s_lane : s_slane)[size] : s_lane[size], result = isLong ? (u ? s_lane : s_slane)[size + 1] : lane;
        bool accumulates = opcode is 0b0000 or 0b0100 or 0b0010 or 0b0110, subtracts = opcode is 0b0100 or 0b0110;
        RAddr(Vreg(rd));
        if (accumulates) LdV(rd, result);
        LdV(rn, lane); if (isLong) Call(Widen(lane, q));
        LdV(rm, typeof(byte)); VConst(t, typeof(byte)); Call(s_shuffle); Call(VAs(typeof(byte), lane));
        if (isLong) Call(Widen(lane, false));
        Call(VOp(nameof(Vector128.Multiply), result, 2));
        if (accumulates) Call(VOp(subtracts ? nameof(Vector128.Subtract) : nameof(Vector128.Add), result, 2));
        StV(rd, result, q || isLong);
        return true;
    }

    // ---- permutations ----

    private bool Zip(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0;
        int size = (int)(w >> 22) & 3, opcode = (int)(w >> 12) & 7, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if ((size == 3 && !q) || opcode is 0 or 4) return false;
        if (!emit) return true;
        int elements = (q ? 16 : 8) >> size, half = elements / 2;
        Func<int, int> of = opcode switch
        {
            1 => j => 2 * j,                                                     // UZP1
            5 => j => 2 * j + 1,                                                 // UZP2
            2 => j => (j & 1) == 0 ? j : elements + j - 1,                       // TRN1
            6 => j => (j & 1) == 0 ? j + 1 : elements + j,                       // TRN2
            3 => j => (j & 1) == 0 ? j / 2 : elements + j / 2,                   // ZIP1
            _ => j => (j & 1) == 0 ? half + j / 2 : elements + half + j / 2,     // ZIP2
        };
        RAddr(Vreg(rd));
        Permute(rn, rm, ByElements(size, elements, of));
        StV(rd, typeof(byte), q);
        return true;
    }

    private bool Ext(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0;
        int imm4 = (int)(w >> 11) & 15, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (!q && imm4 >= 8) return false;
        if (!emit) return true;
        int bytes = q ? 16 : 8;
        var t = new byte[16];
        Array.Fill(t, (byte)255);
        for (int i = 0; i < bytes; i++)
        {
            int k = imm4 + i;
            t[i] = (byte)(k < bytes ? k : 16 + (k - bytes));
        }
        RAddr(Vreg(rd));
        Permute(rn, rm, t);
        StV(rd, typeof(byte), q);
        return true;
    }

    private bool Tbl(uint w, bool emit)
    {
        if (!emit) return true;
        bool q = ((w >> 30) & 1) != 0, tbx = ((w >> 12) & 1) != 0;
        int regs = (int)((w >> 13) & 3) + 1, rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        MethodInfo or = VOp(nameof(Vector128.BitwiseOr), typeof(byte), 2), sub = VOp(nameof(Vector128.Subtract), typeof(byte), 2);
        Span<byte> k = stackalloc byte[16];
        RAddr(Vreg(rd));
        // Each table register's bytes for the indices that fall in it (Shuffle gives zero for the rest)
        for (int r = 0; r < regs; r++)
        {
            LdV((rn + r) & 31, typeof(byte));
            LdV(rm, typeof(byte));
            if (r != 0) { k.Fill((byte)(16 * r)); VConst(k, typeof(byte)); Call(sub); }
            Call(s_shuffle);
            if (r != 0) Call(or);
        }
        if (tbx)
        {
            // TBX: where the index is past the table, the destination's byte as it was
            LdV(rd, typeof(byte));
            LdV(rm, typeof(byte)); k.Fill((byte)(16 * regs - 1)); VConst(k, typeof(byte)); Call(VOp(nameof(Vector128.GreaterThan), typeof(byte), 2));
            Call(VOp(nameof(Vector128.BitwiseAnd), typeof(byte), 2));
            Call(or);
        }
        StV(rd, typeof(byte), q);
        return true;
    }
}
