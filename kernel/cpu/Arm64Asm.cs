// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;

namespace Nunkernel.GuestCpu;

/// <summary>
/// The AArch64 instructions that the arm64 back end writes itself (<see cref="Arm64Translator"/>, the engine's ways
/// in and out): most of what runs there is the guest's own words, copied.
/// </summary>
internal unsafe sealed class Arm64Asm
{
    // What the host's registers are while generated code runs. X16, X17, X24 and X30 are free between two guest
    // instructions; X18 is the platform's and is never written; SP is the host's own stack. The others hold guest
    // registers (CpuEngine.RegisterMap).
    public const int S0 = 16, S1 = 17, S2 = 24, S3 = 30, Lr = 30;
    public const int Budget = 25, TlbW = 26, TlbR = 27, State = 28, Zr = 31, Sp = 31;

    public const int Eq = 0, Ne = 1, Hi = 8;

    public byte* P;
    /// <summary>How many instructions were written, wherever (for <see cref="CpuEngineOptions.CountHostInstructions"/>).</summary>
    public long Written;
    /// <summary>How many BL and RET were written: the calls and returns of the host's own.</summary>
    public int Calls, Returns;
    /// <summary>What the instructions being written are for (a number of the translator's), and how many were written for each.</summary>
    public int Kind;
    public readonly long[] WrittenOf = new long[8];

    public void Emit(uint w)
    {
        *(uint*)P = w;
        P += 4;
        Written++;
        WrittenOf[Kind]++;
    }

    /// <summary>A word that is not an instruction: a block's own data.</summary>
    public void Data(uint w)
    {
        *(uint*)P = w;
        P += 4;
    }

    private static uint Sf(bool sf) => sf ? 0x80000000u : 0;

    // ---- moves and constants ----

    public void MovRR(bool sf, int d, int m) => Emit(Sf(sf) | 0x2A0003E0 | (uint)m << 16 | (uint)d);
    public void MovFromSp(int d) => Emit(0x910003E0 | (uint)d);
    public void MovToSp(int n) => Emit(0x9100001F | (uint)n << 5);

    /// <summary>A constant, in as few instructions as MOVZ, MOVN and MOVK make it of.</summary>
    public void MovI(int d, ulong value)
    {
        int zeros = 0, ones = 0;
        for (int i = 0; i < 4; i++)
        {
            uint chunk = (uint)(value >> 16 * i) & 0xFFFF;
            if (chunk == 0) zeros++; else if (chunk == 0xFFFF) ones++;
        }
        bool inverted = ones > zeros;
        uint skip = inverted ? 0xFFFFu : 0;
        bool first = true;
        for (int i = 0; i < 4; i++)
        {
            uint chunk = (uint)(value >> 16 * i) & 0xFFFF;
            if (chunk == skip) continue;
            if (first) Emit((inverted ? 0x92800000u : 0xD2800000u) | (uint)i << 21 | (inverted ? ~chunk & 0xFFFF : chunk) << 5 | (uint)d);
            else Emit(0xF2800000 | (uint)i << 21 | chunk << 5 | (uint)d);
            first = false;
        }
        if (first) Emit((inverted ? 0x92800000u : 0xD2800000u) | (uint)d); // 0, or all ones
    }

    // ---- arithmetic ----

    /// <summary>ADD or SUB of an immediate of twelve bits, or of twelve bits shifted by twelve. (Register 31 is SP here.)</summary>
    public void AddI12(bool sf, int d, int n, uint imm12, bool shifted = false, bool sub = false)
        => Emit(Sf(sf) | (sub ? 0x51000000u : 0x11000000u) | (shifted ? 1u << 22 : 0) | imm12 << 10 | (uint)n << 5 | (uint)d);

    /// <summary>d = n + imm, for an imm of up to 24 bits either way, in one or two instructions; nothing when it is 0 and d is n.</summary>
    public void AddI(int d, int n, long imm)
    {
        bool sub = imm < 0;
        ulong value = (ulong)Math.Abs(imm);
        if (value >> 24 != 0) throw new ArgumentOutOfRangeException(nameof(imm));
        uint low = (uint)value & 0xFFF, high = (uint)(value >> 12);
        if (high != 0)
        {
            AddI12(true, d, n, high, shifted: true, sub);
            n = d;
        }
        if (low != 0 || (high == 0 && d != n)) AddI12(true, d, n, low, sub: sub);
    }

    /// <summary>d = n + (m &lt;&lt; shift). (Register 31 is the zero register here.)</summary>
    public void AddRR(bool sf, int d, int n, int m, int shift = 0)
        => Emit(Sf(sf) | 0x0B000000 | (uint)m << 16 | (uint)shift << 10 | (uint)n << 5 | (uint)d);

    /// <summary>d = n + extend(m) &lt;&lt; shift, with the extension as a load's register offset names it (2 UXTW, 3 LSL, 6 SXTW, 7 SXTX).</summary>
    public void AddExtended(int d, int n, int m, int option, int shift)
        => Emit(0x8B200000 | (uint)m << 16 | (uint)option << 13 | (uint)shift << 10 | (uint)n << 5 | (uint)d);

    public void SubRR(bool sf, int d, int n, int m) => Emit(Sf(sf) | 0x4B000000 | (uint)m << 16 | (uint)n << 5 | (uint)d);
    /// <summary>d = SP - m.</summary>
    public void SubFromSp(int d, int m) => Emit(0xCB2063E0 | (uint)m << 16 | (uint)d);
    /// <summary>d = n if the condition holds, else m.</summary>
    public void Csel(int d, int n, int m, int cond) => Emit(0x9A800000 | (uint)m << 16 | (uint)cond << 12 | (uint)n << 5 | (uint)d);
    public void EorRR(bool sf, int d, int n, int m) => Emit(Sf(sf) | 0x4A000000 | (uint)m << 16 | (uint)n << 5 | (uint)d);
    public void OrrRR(bool sf, int d, int n, int m) => Emit(Sf(sf) | 0x2A000000 | (uint)m << 16 | (uint)n << 5 | (uint)d);
    public void AndRR(bool sf, int d, int n, int m) => Emit(Sf(sf) | 0x0A000000 | (uint)m << 16 | (uint)n << 5 | (uint)d);
    public void CmpRR(bool sf, int n, int m) => Emit(Sf(sf) | 0x6B00001F | (uint)m << 16 | (uint)n << 5);

    /// <summary>d = n &amp; mask, for a mask that is an immediate of the logical instructions.</summary>
    public void AndI(bool sf, int d, int n, ulong mask)
    {
        if (!TryLogical(mask, sf, out uint fields)) throw new ArgumentException($"{mask:x} is no logical immediate");
        Emit(Sf(sf) | 0x12000000 | fields | (uint)n << 5 | (uint)d);
    }

    public void LsrI(bool sf, int d, int n, int shift)
        => Emit(sf ? 0xD340FC00 | (uint)shift << 16 | (uint)n << 5 | (uint)d : 0x53007C00 | (uint)shift << 16 | (uint)n << 5 | (uint)d);

    /// <summary>d = the width bits of n from bit lsb on.</summary>
    public void Ubfx(int d, int n, int lsb, int width)
        => Emit(0xD3400000 | (uint)lsb << 16 | (uint)(lsb + width - 1) << 10 | (uint)n << 5 | (uint)d);

    /// <summary>The N, immr and imms fields of a logical immediate, in their places in the instruction.</summary>
    public static bool TryLogical(ulong value, bool sf, out uint fields)
    {
        fields = 0;
        if (!sf)
        {
            value &= 0xFFFFFFFF;
            value |= value << 32;
        }
        if (value is 0 or ulong.MaxValue) return false;
        int size = 64;
        while (size > 2)
        {
            int half = size / 2;
            ulong low = (1UL << half) - 1;
            if ((value & low) != (value >> half & low)) break;
            size = half;
        }
        ulong all = size == 64 ? ulong.MaxValue : (1UL << size) - 1, element = value & all;
        int ones = BitOperations.PopCount(element);
        ulong run = (1UL << ones) - 1;
        for (int r = 0; r < size; r++)
        {
            // (the element is the run of ones, rotated right by immr)
            ulong rotated = r == 0 ? element : (element << r | element >> (size - r)) & all;
            if (rotated != run) continue;
            uint n = size == 64 ? 1u : 0, imms = (uint)(~(size - 1) << 1 & 0x3F) | (uint)(ones - 1);
            fields = n << 22 | (uint)r << 16 | imms << 10;
            return true;
        }
        return false;
    }

    // ---- memory ----

    /// <summary>A load of 1 &lt;&lt; size bytes at [n + offset], zero-extended: the scaled form where the offset fits it, else the unscaled one.</summary>
    public void Ldr(int size, int t, int n, int offset) => LoadStore(size, t, n, offset, 1);
    public void Str(int size, int t, int n, int offset) => LoadStore(size, t, n, offset, 0);

    private void LoadStore(int size, int t, int n, int offset, uint opc)
    {
        if (offset >= 0 && (offset & ((1 << size) - 1)) == 0 && offset >> size < 4096)
            Emit((uint)size << 30 | 0x39000000 | opc << 22 | (uint)(offset >> size) << 10 | (uint)n << 5 | (uint)t);
        else if (offset is >= -256 and < 256)
            Emit((uint)size << 30 | 0x38000000 | opc << 22 | ((uint)offset & 0x1FF) << 12 | (uint)n << 5 | (uint)t);
        else throw new ArgumentOutOfRangeException(nameof(offset));
    }

    /// <summary>A load or store of a general register at [n + m].</summary>
    public void LdrRR(int size, int t, int n, int m) => Emit((uint)size << 30 | 0x38606800 | (uint)m << 16 | (uint)n << 5 | (uint)t);
    public void StrRR(int size, int t, int n, int m) => Emit((uint)size << 30 | 0x38206800 | (uint)m << 16 | (uint)n << 5 | (uint)t);

    public void Ldp(int t, int t2, int n, int offset) => Emit(0xA9400000 | Imm7(offset, 3) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void Stp(int t, int t2, int n, int offset) => Emit(0xA9000000 | Imm7(offset, 3) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void StpPre(int t, int t2, int n, int offset) => Emit(0xA9800000 | Imm7(offset, 3) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void LdpPost(int t, int t2, int n, int offset) => Emit(0xA8C00000 | Imm7(offset, 3) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void LdpD(int t, int t2, int n, int offset) => Emit(0x6D400000 | Imm7(offset, 3) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void StpD(int t, int t2, int n, int offset) => Emit(0x6D000000 | Imm7(offset, 3) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void LdpQ(int t, int t2, int n, int offset) => Emit(0xAD400000 | Imm7(offset, 4) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);
    public void StpQ(int t, int t2, int n, int offset) => Emit(0xAD000000 | Imm7(offset, 4) | (uint)t2 << 10 | (uint)n << 5 | (uint)t);

    private static uint Imm7(int offset, int scale)
    {
        int scaled = offset >> scale;
        if (scaled << scale != offset || scaled is < -64 or > 63) throw new ArgumentOutOfRangeException(nameof(offset));
        return ((uint)scaled & 0x7F) << 15;
    }

    /// <summary>A load of a word near the code (four or eight bytes); the word's place is filled in later (<see cref="Patch"/>).</summary>
    public byte* LdrLiteral(bool sf, int t)
    {
        byte* at = P;
        Emit((sf ? 0x58000000u : 0x18000000u) | (uint)t);
        return at;
    }

    // ---- system registers ----

    public const uint Nzcv = 0x1B4200, Fpcr = 0x1B4400, Fpsr = 0x1B4420;

    public void Mrs(int t, uint register) => Emit(0xD5200000 | register | (uint)t);
    public void Msr(uint register, int t) => Emit(0xD5000000 | register | (uint)t);

    // ---- branches ----

    public void B(byte* target) => Emit(0x14000000 | Imm26(P, target));
    public void Bl(byte* target) { Calls++; Emit(0x94000000 | Imm26(P, target)); }
    public void Br(int n) => Emit(0xD61F0000 | (uint)n << 5);
    public void Ret(int n = Lr) { Returns++; Emit(0xD65F0000 | (uint)n << 5); }
    /// <summary>d = an address near the code, filled in later (<see cref="PatchAdr"/>).</summary>
    public byte* Adr(int d)
    {
        byte* at = P;
        Emit(0x10000000 | (uint)d);
        return at;
    }

    public static void PatchAdr(byte* at, byte* target)
    {
        long delta = target - at;
        if (delta is < -(1L << 20) or >= 1L << 20) throw new InvalidOperationException($"an ADR of {delta} bytes");
        *(uint*)at = *(uint*)at & 0x9F00001F | ((uint)delta & 3) << 29 | ((uint)(delta >> 2) & 0x7FFFF) << 5;
    }
    public void Brk(int number) => Emit(0xD4200000 | (uint)number << 5);

    /// <summary>A branch whose target is filled in later (<see cref="Patch"/>): the word as it is, with an empty target.</summary>
    public byte* Branch(uint word)
    {
        byte* at = P;
        if ((word & 0xFC000000) == WordBl) Calls++;
        Emit(word);
        return at;
    }

    public const uint WordB = 0x14000000, WordBl = 0x94000000;
    public static uint WordBCond(int cond) => 0x54000000 | (uint)cond;
    public static uint WordCbz(bool sf, int t, bool nonzero = false) => Sf(sf) | (nonzero ? 0x35000000u : 0x34000000u) | (uint)t;
    public static uint WordTbz(int t, int bit, bool nonzero = false)
        => (nonzero ? 0x37000000u : 0x36000000u) | (uint)(bit >> 5) << 31 | (uint)(bit & 31) << 19 | (uint)t;

    private static uint Imm26(byte* from, byte* target)
    {
        long delta = target - from;
        if ((delta & 3) != 0 || delta is < -(1L << 27) or >= 1L << 27) throw new InvalidOperationException($"a branch of {delta} bytes");
        return (uint)(delta >> 2) & 0x3FFFFFF;
    }

    /// <summary>
    /// Whether the branch (or the load of a literal) at an address reaches a target: B and BL 128 MiB either way,
    /// B.cond, CBZ, CBNZ and a literal 1 MiB, TBZ and TBNZ 32 KiB.
    /// </summary>
    public static bool Reaches(byte* at, byte* target)
    {
        long delta = target - at;
        uint w = *(uint*)at;
        long reach = (w & 0x7C000000) == 0x14000000 ? 1L << 27 : (w & 0x7E000000) == 0x36000000 ? 1L << 15 : 1L << 20;
        return (delta & 3) == 0 && delta >= -reach && delta < reach;
    }

    /// <summary>Gives the branch (or the load of a literal) at an address its target.</summary>
    public static void Patch(byte* at, byte* target)
    {
        if (!Reaches(at, target)) throw new InvalidOperationException($"a branch of {target - at} bytes from {(nint)at:x} ({*(uint*)at:x8})");
        uint w = *(uint*)at, delta = (uint)((target - at) >> 2);
        if ((w & 0x7C000000) == 0x14000000) w = w & 0xFC000000 | delta & 0x3FFFFFF;          // B, BL
        else if ((w & 0x7E000000) == 0x36000000) w = w & 0xFFF8001F | (delta & 0x3FFF) << 5; // TBZ, TBNZ
        else w = w & 0xFF00001F | (delta & 0x7FFFF) << 5;                                    // B.cond, CBZ, CBNZ, LDR of a literal
        *(uint*)at = w;
    }

    /// <summary>Writes a B to the target over whatever is at an address.</summary>
    public static void WriteB(byte* at, byte* target) => *(uint*)at = 0x14000000 | Imm26(at, target);

    /// <summary>Where the B or BL at an address goes.</summary>
    public static byte* Target(byte* at) => at + ((long)(*(uint*)at & 0x3FFFFFF) << 38 >> 36);
}
