// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics.X86;

namespace Nunkernel.GuestCpu;

// Data processing: what each instruction computes, as IL on the registers' locals. A method here first checks that
// it has a translation for the word and returns false where it has none; with emit false it stops there.
internal sealed unsafe partial class IlTranslator
{
    // Methods the JIT expands in place (no call is left of them)
    private static readonly MethodInfo s_lzc64 = typeof(BitOperations).GetMethod(nameof(BitOperations.LeadingZeroCount), [typeof(ulong)])!;
    private static readonly MethodInfo s_lzc32 = typeof(BitOperations).GetMethod(nameof(BitOperations.LeadingZeroCount), [typeof(uint)])!;
    private static readonly MethodInfo s_tzc64 = typeof(BitOperations).GetMethod(nameof(BitOperations.TrailingZeroCount), [typeof(ulong)])!;
    private static readonly MethodInfo s_tzc32 = typeof(BitOperations).GetMethod(nameof(BitOperations.TrailingZeroCount), [typeof(uint)])!;
    private static readonly MethodInfo s_ror64 = typeof(BitOperations).GetMethod(nameof(BitOperations.RotateRight), [typeof(ulong), typeof(int)])!;
    private static readonly MethodInfo s_ror32 = typeof(BitOperations).GetMethod(nameof(BitOperations.RotateRight), [typeof(uint), typeof(int)])!;
    private static readonly MethodInfo s_bswap64 = typeof(BinaryPrimitives).GetMethod(nameof(BinaryPrimitives.ReverseEndianness), [typeof(ulong)])!;
    private static readonly MethodInfo s_bswap32 = typeof(BinaryPrimitives).GetMethod(nameof(BinaryPrimitives.ReverseEndianness), [typeof(uint)])!;
    private static readonly MethodInfo s_bswap16 = typeof(BinaryPrimitives).GetMethod(nameof(BinaryPrimitives.ReverseEndianness), [typeof(ushort)])!;
    private static readonly MethodInfo s_mulHigh = typeof(Bmi2.X64).GetMethod(nameof(Bmi2.X64.MultiplyNoFlags), [typeof(ulong), typeof(ulong)])!;
    private static readonly MethodInfo s_umulh = typeof(IlTranslator).GetMethod(nameof(UMulHigh), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_smulh = typeof(IlTranslator).GetMethod(nameof(SMulHigh), BindingFlags.NonPublic | BindingFlags.Static)!;

    // Math.BigMul's high half: on arm64 its UMULH and SMULH
    private static ulong UMulHigh(ulong a, ulong b) => Math.BigMul(a, b, out _);
    private static long SMulHigh(long a, long b) => Math.BigMul(a, b, out _);

    private void Call(MethodInfo m) => il.Emit(OpCodes.Call, m);

    private static ulong Ones(int n) => n >= 64 ? ulong.MaxValue : (1UL << n) - 1;

    // ---- immediate ----

    private bool Adr(uint w, bool emit)
    {
        if (!emit) return true;
        int rd = (int)w & 31;
        long imm = Sext(((w >> 5) & 0x7FFFF) << 2 | ((w >> 29) & 3), 21);
        ulong value = (w >> 31) == 0 ? _pc + (ulong)imm : (_pc & ~0xFFFUL) + (ulong)(imm << 12);
        I8((long)value); StX(rd);
        return true;
    }

    /// <summary>ADDS, SUBS (and CMP, CMN): the operands kept for NZCV, the result into rd (31: none).</summary>
    private void AddSubFlags(bool sf, bool sub, int rd, Action pushA, Action pushB)
    {
        pushA(); St(Fa);
        pushB(); St(Fb);
        if (sub)
        {
            if (rd != 31) { Ld(Fa); Ld(Fb); E(OpCodes.Sub); StR(rd, sf); }
            _fk = FK.Sub;
        }
        else
        {
            Ld(Fa); Ld(Fb); E(OpCodes.Add); St(Fr);
            if (rd != 31) { Ld(Fr); StR(rd, sf); }
            _fk = FK.Add;
        }
        _f64 = sf;
    }

    private bool AddSubImm(uint w, bool emit)
    {
        if (!emit) return true;
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        long imm = (long)((w >> 10) & 0xFFF) << (((w >> 22) & 1) != 0 ? 12 : 0);
        int rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (!s)
        {
            LdX(rn, sp: true); I8(imm); E(sub ? OpCodes.Sub : OpCodes.Add); StR(rd, sf, sp: true);
            return true;
        }
        AddSubFlags(sf, sub, rd, () => LdX(rn, sp: true), () => I8(imm));
        return true;
    }

    private bool LogicalImm(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0;
        if (!Translator.BitMask((int)(w >> 22) & 1, (int)(w >> 10) & 63, (int)(w >> 16) & 63, sf, out ulong mask)) return false;
        if (!emit) return true;
        int opc = (int)(w >> 29) & 3, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (opc == 1 && rn == 31) { I8((long)mask); StX(rd, sp: true); return true; } // MOV (bitmask immediate)
        LdX(rn); I8((long)mask);
        E(opc switch { 1 => OpCodes.Or, 2 => OpCodes.Xor, _ => OpCodes.And });
        if (opc == 3)
        {
            St(Fr); _fk = FK.Logic; _f64 = sf;
            if (rd != 31) { Ld(Fr); StX(rd); }
            return true;
        }
        StR(rd, sf, sp: true);
        return true;
    }

    private bool MoveWide(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0;
        int opc = (int)(w >> 29) & 3, hw = (int)(w >> 21) & 3, rd = (int)w & 31;
        if (opc == 1 || (!sf && hw >= 2)) return false;
        if (!emit) return true;
        int pos = hw * 16;
        ulong imm = (ulong)((w >> 5) & 0xFFFF) << pos;
        if (rd == 31) return true;
        if (opc == 3)
        {
            // MOVK
            LdX(rd); I8((long)~(0xFFFFUL << pos)); E(OpCodes.And); I8((long)imm); E(OpCodes.Or); StR(rd, sf);
            return true;
        }
        ulong value = opc == 0 ? ~imm : imm;
        if (!sf) value &= 0xFFFFFFFF;
        I8((long)value); StX(rd);
        return true;
    }

    private bool Bitfield(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0;
        int opc = (int)(w >> 29) & 3, immr = (int)(w >> 16) & 63, imms = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (opc == 3 || ((w >> 22) & 1) != (w >> 31) || (!sf && ((immr | imms) & 0x20) != 0)) return false;
        if (!emit) return true;
        if (rd == 31) return true;
        int size = sf ? 64 : 32;
        if (opc == 1)
        {
            // BFM (BFI, BFXIL): the field into rd, the rest of rd kept
            ulong m;
            Use(rn); Use(rd);
            LdX(rd);
            if (imms >= immr)
            {
                m = Ones(imms - immr + 1);
                I8((long)~m); E(OpCodes.And);
                LdX(rn); if (immr != 0) { I4(immr); E(OpCodes.Shr_Un); }
                I8((long)m); E(OpCodes.And);
            }
            else
            {
                int lsb = size - immr;
                m = Ones(imms + 1) << lsb;
                I8((long)~m); E(OpCodes.And);
                LdX(rn); I8((long)Ones(imms + 1)); E(OpCodes.And); I4(lsb); E(OpCodes.Shl);
            }
            E(OpCodes.Or);
            StR(rd, sf);
            return true;
        }
        bool signed = opc == 0;
        if (immr == 0 && imms is 7 or 15 || immr == 0 && imms == 31 && sf)
        {
            // SXTB, SXTH, SXTW, UXTB, UXTH (and the 32-bit UBFX of all of it)
            LdX(rn);
            E(imms switch
            {
                7 => signed ? OpCodes.Conv_I1 : OpCodes.Conv_U1,
                15 => signed ? OpCodes.Conv_I2 : OpCodes.Conv_U2,
                _ => signed ? OpCodes.Conv_I4 : OpCodes.Conv_U4,
            });
            E(signed ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
            StR(rd, sf);
            return true;
        }
        int left = size - 1 - imms, right = imms >= immr ? size - 1 - imms + immr : immr - 1 - imms;
        if (sf) LdX(rn); else LdW(rn);
        if (left != 0) { I4(left); E(OpCodes.Shl); }
        if (right != 0) { I4(right); E(signed ? OpCodes.Shr : OpCodes.Shr_Un); }
        StR(rd, sf);
        return true;
    }

    private bool Extr(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0;
        int rm = (int)(w >> 16) & 31, lsb = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if ((w & 0x60200000) != 0 || ((w >> 22) & 1) != (w >> 31) || (!sf && lsb >= 32)) return false;
        if (!emit) return true;
        if (rd == 31) return true;
        if (lsb == 0) { LdX(rm); StR(rd, sf); return true; }
        if (sf)
        {
            if (rn == rm) { LdX(rn); I4(lsb); Call(s_ror64); StX(rd); return true; }
            LdX(rm); I4(lsb); E(OpCodes.Shr_Un); LdX(rn); I4(64 - lsb); E(OpCodes.Shl); E(OpCodes.Or); StX(rd);
            return true;
        }
        if (rn == rm) { LdW(rn); I4(lsb); Call(s_ror32); StR(rd, false); return true; }
        LdW(rm); I4(lsb); E(OpCodes.Shr_Un); LdW(rn); I4(32 - lsb); E(OpCodes.Shl); E(OpCodes.Or); StR(rd, false);
        return true;
    }

    // ---- register ----

    /// <summary>Pushes Rm (31: zero) shifted by an amount (LSL, LSR, ASR, ROR): 64 bits, or 32 for a 32-bit instruction.</summary>
    private void Shifted(int rm, int type, int amount, bool sf)
    {
        if (sf) LdX(rm); else LdW(rm);
        if (amount == 0) return;
        I4(amount);
        switch (type)
        {
            case 0: E(OpCodes.Shl); break;
            case 1: E(OpCodes.Shr_Un); break;
            case 2: E(OpCodes.Shr); break;
            default: Call(sf ? s_ror64 : s_ror32); break;
        }
    }

    private bool LogicalShifted(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0, inv = ((w >> 21) & 1) != 0;
        int opc = (int)(w >> 29) & 3, type = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, imm6 = (int)(w >> 10) & 63;
        int rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (!sf && imm6 >= 32) return false;
        if (!emit) return true;
        if (rd == 31 && opc != 3) return true;
        if (opc == 1 && rn == 31 && !inv)
        {
            // MOV and its shifted forms
            Shifted(rm, type, imm6, sf);
            StR(rd, sf);
            return true;
        }
        if (sf) LdX(rn); else LdW(rn);
        Shifted(rm, type, imm6, sf);
        if (inv) E(OpCodes.Not);
        E(opc switch { 1 => OpCodes.Or, 2 => OpCodes.Xor, _ => OpCodes.And });
        if (opc == 3)
        {
            if (!sf) E(OpCodes.Conv_U8);
            St(Fr); _fk = FK.Logic; _f64 = sf;
            if (rd != 31) { Ld(Fr); StX(rd); }
            return true;
        }
        StR(rd, sf);
        return true;
    }

    private bool AddSubShifted(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int type = (int)(w >> 22) & 3, rm = (int)(w >> 16) & 31, imm6 = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (type == 3 || (!sf && imm6 >= 32)) return false;
        if (!emit) return true;
        if (!s)
        {
            if (rd == 31) return true;
            if (sf) LdX(rn); else LdW(rn);
            Shifted(rm, type, imm6, sf);
            E(sub ? OpCodes.Sub : OpCodes.Add);
            StR(rd, sf);
            return true;
        }
        AddSubFlags(sf, sub, rd, () => LdX(rn), () => { Shifted(rm, type, imm6, sf); if (!sf) E(OpCodes.Conv_U8); });
        return true;
    }

    /// <summary>Pushes Rm extended (UXTB to SXTX) and shifted left, as 64 bits.</summary>
    private void Extended(int rm, int option, int shift)
    {
        LdX(rm);
        switch (option)
        {
            case 0: E(OpCodes.Conv_U1); E(OpCodes.Conv_U8); break;
            case 1: E(OpCodes.Conv_U2); E(OpCodes.Conv_U8); break;
            case 2: E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); break;
            case 4: E(OpCodes.Conv_I1); E(OpCodes.Conv_I8); break;
            case 5: E(OpCodes.Conv_I2); E(OpCodes.Conv_I8); break;
            case 6: E(OpCodes.Conv_I4); E(OpCodes.Conv_I8); break;
        }
        if (shift != 0) { I4(shift); E(OpCodes.Shl); }
    }

    private bool AddSubExtended(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int rm = (int)(w >> 16) & 31, option = (int)(w >> 13) & 7, imm3 = (int)(w >> 10) & 7, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (((w >> 22) & 3) != 0 || imm3 > 4) return false;
        if (!emit) return true;
        if (!s)
        {
            LdX(rn, sp: true); Extended(rm, option, imm3); E(sub ? OpCodes.Sub : OpCodes.Add); StR(rd, sf, sp: true);
            return true;
        }
        AddSubFlags(sf, sub, rd, () => LdX(rn, sp: true), () => Extended(rm, option, imm3));
        return true;
    }

    private bool AdcSbc(uint w, bool emit)
    {
        if (((w >> 10) & 63) != 0) return false;
        if (!emit) return true;
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, s = ((w >> 29) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        Use0(rn); Use0(rm);
        Cond(2, null); E(OpCodes.Conv_U8); St(T0); // C
        if (!s)
        {
            LdX(rn); LdX(rm); if (sub) E(OpCodes.Not); E(OpCodes.Add); Ld(T0); E(OpCodes.Add); StR(rd, sf);
            return true;
        }
        bool f = sf;
        LdX(rn); St(Fa);
        LdX(rm); if (sub) E(OpCodes.Not); St(Fb);
        Ld(Fa); Ld(Fb); E(OpCodes.Add); Ld(T0); E(OpCodes.Add); St(Fr);
        LdF(Fr, f); SignBit(f); I4(3); E(OpCodes.Shl);
        LdF(Fr, f); Zero(f); E(OpCodes.Ceq); I4(2); E(OpCodes.Shl); E(OpCodes.Or);
        // C: the sum wrapped, below a, or at a with a carry in
        LdF(Fr, f); LdF(Fa, f); E(OpCodes.Clt_Un);
        LdF(Fr, f); LdF(Fa, f); E(OpCodes.Ceq); Ld(T0); E(OpCodes.Conv_I4); E(OpCodes.And); E(OpCodes.Or);
        I4(1); E(OpCodes.Shl); E(OpCodes.Or);
        LdF(Fa, f); LdF(Fr, f); E(OpCodes.Xor); LdF(Fb, f); LdF(Fr, f); E(OpCodes.Xor); E(OpCodes.And); SignBit(f); E(OpCodes.Or);
        St(Fv); _fk = FK.Value;
        if (rd != 31) { Ld(Fr); StR(rd, sf); }
        return true;
    }

    /// <summary>Loads the register into its local now (where the code goes on by more than one way, before the first of them).</summary>
    private void Use0(int g) { if (g != 31) Use(g); }

    private bool Ccmp(uint w, bool emit)
    {
        if (!emit) return true;
        bool sf = (w >> 31) != 0, sub = ((w >> 30) & 1) != 0, isImm = ((w >> 11) & 1) != 0;
        int rm = (int)(w >> 16) & 31, cond = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, nzcv = (int)w & 15;
        Use0(rn); if (!isImm) Use0(rm);
        Label hold = il.DefineLabel(), end = il.DefineLabel();
        Cond(cond, hold);
        I4(nzcv); St(Fv); E(OpCodes.Br, end);
        il.MarkLabel(hold);
        LdX(rn); St(Fa);
        if (isImm) I8(rm); else LdX(rm);
        St(Fb);
        if (!sub) { Ld(Fa); Ld(Fb); E(OpCodes.Add); St(Fr); }
        PushNzcv(sub ? FK.Sub : FK.Add, sf); St(Fv);
        il.MarkLabel(end);
        _fk = FK.Value;
        return true;
    }

    private bool Csel(uint w, bool emit)
    {
        if (!emit) return true;
        bool sf = (w >> 31) != 0;
        int kind = (int)((w >> 30) & 1) << 1 | (int)((w >> 10) & 1); // 0 sel, 1 inc, 2 inv, 3 neg
        int rm = (int)(w >> 16) & 31, cond = (int)(w >> 12) & 15, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return true;
        if (cond >= 14) { LdX(rn); StR(rd, sf); return true; }
        if (rn == 31 && rm == 31 && kind == 1)
        {
            // CSET
            Cond(cond ^ 1, null); E(OpCodes.Conv_U8); StX(rd);
            return true;
        }
        Use0(rn); Use0(rm);
        LdX(rm);
        switch (kind)
        {
            case 1: I8(1); E(OpCodes.Add); break;
            case 2: E(OpCodes.Not); break;
            case 3: E(OpCodes.Neg); break;
        }
        St(T2);
        Label skip = il.DefineLabel();
        Cond(cond ^ 1, skip);
        LdX(rn); St(T2);
        il.MarkLabel(skip);
        Ld(T2); StR(rd, sf);
        return true;
    }

    private bool Dp1(uint w, bool emit)
    {
        if (!emit) return true;
        bool sf = (w >> 31) != 0;
        int opcode = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return true;
        switch (opcode)
        {
            case 0:
                // RBIT, and with a CLZ of its result into the same register after it, the count of trailing zeros
                if (_index + 1 < _count && _insn[_index + 1] == ((w & 0x80000000) | 0x5AC01000 | (uint)rd << 5 | (uint)rd))
                {
                    if (sf) { LdX(rn); Call(s_tzc64); } else { LdW(rn); Call(s_tzc32); }
                    E(OpCodes.Conv_U8); StX(rd);
                    _fused = true;
                    return true;
                }
                LdX(rn);
                if (!sf) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
                Call(s_bswap64);
                Swap(4, 0x0F0F0F0F0F0F0F0F);
                Swap(2, 0x3333333333333333);
                Swap(1, 0x5555555555555555);
                if (!sf) { I4(32); E(OpCodes.Shr_Un); }
                StX(rd);
                return true;
            case 1:
                LdX(rn); Swap(8, 0x00FF00FF00FF00FF); StR(rd, sf);
                return true;
            case 2 when sf:
                LdX(rn); Call(s_bswap64); I4(32); Call(s_ror64); StX(rd);
                return true;
            case 2 or 3:
                if (sf) { LdX(rn); Call(s_bswap64); StX(rd); }
                else { LdW(rn); Call(s_bswap32); StR(rd, false); }
                return true;
            case 4:
                if (sf) { LdX(rn); Call(s_lzc64); } else { LdW(rn); Call(s_lzc32); }
                E(OpCodes.Conv_U8); StX(rd);
                return true;
            default:
                // CLS: the leading bits that equal the sign, less the sign itself
                if (sf) { LdX(rn); St(T1); Ld(T1); Ld(T1); I4(1); E(OpCodes.Shr); E(OpCodes.Xor); Call(s_lzc64); }
                else { LdW(rn); St(Ti); Ld(Ti); Ld(Ti); I4(1); E(OpCodes.Shr); E(OpCodes.Xor); Call(s_lzc32); }
                I4(1); E(OpCodes.Sub); E(OpCodes.Conv_U8); StX(rd);
                return true;
        }

        // The 64 bits on the stack: the groups of `by` bits change places with their neighbours
        void Swap(int by, ulong mask)
        {
            St(T1);
            Ld(T1); I4(by); E(OpCodes.Shr_Un); I8((long)mask); E(OpCodes.And);
            Ld(T1); I8((long)mask); E(OpCodes.And); I4(by); E(OpCodes.Shl);
            E(OpCodes.Or);
        }
    }

    private bool Dp2(uint w, bool emit)
    {
        if (IsCrc32(w)) return Crc32(w, emit);
        if (!emit) return true;
        bool sf = (w >> 31) != 0;
        int rm = (int)(w >> 16) & 31, opcode = (int)(w >> 10) & 63, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return true;
        if (opcode is 2 or 3)
        {
            // UDIV, SDIV: by zero 0, the most negative by -1 itself
            bool signed = opcode == 3;
            Use0(rn); Use0(rm);
            Label zero = il.DefineLabel(), end = il.DefineLabel();
            if (sf)
            {
                LdX(rm); St(T1);
                Ld(T1); E(OpCodes.Brfalse, zero);
                if (signed)
                {
                    Label divide = il.DefineLabel();
                    Ld(T1); I8(-1); E(OpCodes.Bne_Un, divide);
                    LdX(rn); E(OpCodes.Neg); St(T2); E(OpCodes.Br, end);
                    il.MarkLabel(divide);
                }
                LdX(rn); Ld(T1); E(signed ? OpCodes.Div : OpCodes.Div_Un); St(T2); E(OpCodes.Br, end);
            }
            else
            {
                // 32 bits: as 64, where nothing overflows
                LdX(rm); E(signed ? OpCodes.Conv_I4 : OpCodes.Conv_U4); E(signed ? OpCodes.Conv_I8 : OpCodes.Conv_U8); St(T1);
                Ld(T1); E(OpCodes.Brfalse, zero);
                LdX(rn); E(signed ? OpCodes.Conv_I4 : OpCodes.Conv_U4); E(signed ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
                Ld(T1); E(signed ? OpCodes.Div : OpCodes.Div_Un); St(T2); E(OpCodes.Br, end);
            }
            il.MarkLabel(zero);
            I8(0); St(T2);
            il.MarkLabel(end);
            Ld(T2); StR(rd, sf);
            return true;
        }
        // LSLV, LSRV, ASRV, RORV: by the amount modulo the width (which the host's shifts take as it is)
        if (sf) LdX(rn); else LdW(rn);
        LdX(rm); E(OpCodes.Conv_I4); I4(sf ? 63 : 31); E(OpCodes.And);
        switch (opcode)
        {
            case 8: E(OpCodes.Shl); break;
            case 9: E(OpCodes.Shr_Un); break;
            case 10: E(OpCodes.Shr); break;
            default: Call(sf ? s_ror64 : s_ror32); break;
        }
        StR(rd, sf);
        return true;
    }

    private bool Dp3(uint w, bool emit)
    {
        int op31 = (int)(w >> 21) & 7;
        if (!emit) return true;
        bool sf = (w >> 31) != 0, neg = ((w >> 15) & 1) != 0;
        int rm = (int)(w >> 16) & 31, ra = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        if (rd == 31) return true;
        if (op31 is 2 or 6 && !Bmi2.X64.IsSupported)
        {
            // Another host than x64 (arm64: UMULH and SMULH are its own)
            LdX(rn); LdX(rm); Call(op31 == 2 ? s_smulh : s_umulh); StX(rd);
            return true;
        }
        switch (op31)
        {
            case 2:
                // SMULH: the unsigned high half, less each operand where the other is negative
                LdX(rn); LdX(rm); Call(s_mulHigh);
                LdX(rn); I4(63); E(OpCodes.Shr); LdX(rm); E(OpCodes.And); E(OpCodes.Sub);
                LdX(rm); I4(63); E(OpCodes.Shr); LdX(rn); E(OpCodes.And); E(OpCodes.Sub);
                StX(rd);
                return true;
            case 6:
                LdX(rn); LdX(rm); Call(s_mulHigh); StX(rd);
                return true;
        }
        LdX(ra);
        LdX(rn);
        if (op31 == 1) { E(OpCodes.Conv_I4); E(OpCodes.Conv_I8); } else if (op31 == 5) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
        LdX(rm);
        if (op31 == 1) { E(OpCodes.Conv_I4); E(OpCodes.Conv_I8); } else if (op31 == 5) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
        E(OpCodes.Mul);
        E(neg ? OpCodes.Sub : OpCodes.Add);
        StR(rd, sf);
        return true;
    }
}
