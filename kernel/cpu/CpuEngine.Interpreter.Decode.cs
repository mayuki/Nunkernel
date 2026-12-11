// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nunkernel.GuestCpu;

// The decoded form of the instructions the interpreter's loop runs itself (CpuEngine.Interpreter.cs): which of
// its forms an instruction is, its registers, and its immediate as the form wants it. Taking the fields out of a
// word and finding the form by them was most of what an instruction cost to interpret.
//
// A decoded instruction says nothing but what its word says: not where it is, nor what this CPU has (the
// instructions that an ISA option leaves out are none of the loop's forms). So it is kept beside the word it was
// made from, and is good wherever that word is met. The loop compares the two at every instruction, which is the
// whole of what keeps the decoded form true: code that the guest writes, or the kernel, or another CPU, needs no
// announcement, and no page of code has to be watched for it.
//
// The ops are kept by the page of guest memory the code is in and the instruction's place in it, in a table of
// CpuEngineOptions.DecodedPages pages that is not looked up by anything but that: two pages of code that share a
// place in the table take each other's ops where their words differ, and decode again. A page's ops are memory
// of the host's from the first time code of the page is interpreted (16 bytes an instruction: four times the
// code). The table is small, 8 MiB at most where the interpreter is all of the engine and 1 MiB where it stands
// behind blocks: with eight and sixteen times as much, Node.js's script (4,000 pages of code and more) ran no faster.
public sealed unsafe partial class CpuEngine
{
    /// <summary>
    /// An instruction, decoded: registers are in A (Rd, Rt), B (Rn) and C (Rm, Rt2) unless its form says otherwise.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct Op
    {
        [FieldOffset(0)] public uint Word;   // what it was decoded from
        [FieldOffset(4)] public byte Kind;   // (0: nothing decoded, which a word of 0 is too: no instruction)
        [FieldOffset(5)] public byte A;
        [FieldOffset(6)] public byte B;
        [FieldOffset(7)] public byte C;
        [FieldOffset(6)] public ushort Mask; // (B.cond: the values of NZCV it is taken for, a bit each)
        [FieldOffset(8)] public long Imm;
    }

    /// <summary>The forms of the loop. (Register 31 is as each form's instructions have it: the decoder leaves the other reading to <see cref="Kind.Slow"/>.)</summary>
    private enum Kind : byte
    {
        None,
        /// <summary>Not one of the loop's own: from its word (<see cref="One"/>).</summary>
        Slow,
        Nop,
        // X[A] = Imm; X[A] = X[B], of 64 bits and of 32; MOVK (B: the shift, Imm: the 16 bits in their place)
        MovImm, Mov64, Mov32, Movk64, Movk32,
        // X[A] = pc + Imm; X[A] = pc's page + Imm
        Adr, Adrp,
        // X[A] = X[B] + Imm (SUB: Imm is negative); with flags: Imm is the operand
        AddImm64, AddImm32, AddsImm64, AddsImm32, SubsImm64, SubsImm32, CmnImm64, CmnImm32, CmpImm64, CmpImm32,
        // X[A] = X[B] op Imm (AND of 32 bits is that of 64: the immediate has no more)
        AndImm, OrrImm64, OrrImm32, EorImm64, EorImm32, AndsImm64, AndsImm32, TstImm64, TstImm32,
        // UBFM and SBFM: X[A] = X[B] << C >> Imm; BFM: Imm is the field's mask in X[A], C the rotation of X[B] that brings it there
        Ubfm, Sbfm64, Sbfm32, Bfm64, Bfm32,
        // EXTR: X[A] = X[B]:X[C] from bit Imm on (which is not 0)
        Extr64, Extr32,
        // X[A] = X[B] op (X[C] << Imm); NEG has no X[B]
        Add64, Add32, Sub64, Sub32, Neg64, Neg32,
        // with flags, X[C] as it is
        Adds64, Adds32, Subs64, Subs32, Cmp64, Cmp32,
        // X[A] = X[B] op X[C] extended (Imm: Extended), of 64 bits
        AddExt64, SubExt64, CmpExt64,
        // X[A] = X[B] op X[C] shifted left or right, inverted or not (Imm: Operand)
        And64, And32, Orr64, Orr32, Eor64, Eor32, Ands64, Ands32, Tst64, Tst32,
        // Imm: the values of NZCV the condition holds for, a bit each. CSET: for which X[A] is 1. CCMP: A is the NZCV where it does not hold, C the immediate
        Csel64, Csel32, Csinc64, Csinc32, Cset, CcmpImm64, CcmpImm32, CcmpReg64, CcmpReg32,
        // MADD: Imm is Ra
        Mul64, Mul32, Madd64, Madd32, Umull, Smull, Lslv64, Lslv32, Lsrv64, Lsrv32, Clz64, Clz32,
        // Loads and stores at X[B] + Imm (LdS32: LDRSW; StZ: of the zero register)
        Ld64, Ld32, Ld16, Ld8, LdS32, St64, St32, St16, St8, StZ64, StZ32, StZ16, StZ8,
        // at X[B] + X[C] (Imm: Index)
        LdR64, LdR32, LdR16, LdR8, StR64, StR32, StR16, StR8,
        // with write-back of Imm to X[B], before the access (C is 1) or after it (0)
        LdWb64, LdWb32, LdWb16, LdWb8, StWb64, StWb32, StWb16, StWb8,
        // pairs of X registers (A, C) at X[B] + Imm (StpZ: the zero register twice); with write-back of Imm after the access, and before it
        Ldp64, Stp64, StpZ64, LdpPost64, StpPost64, LdpPre64, StpPre64,
        // V[A] (and V[C]) at X[B] + Imm
        LdV32, LdV64, LdV128, StV32, StV64, StV128, LdpV64, StpV64, LdpV128, StpV128,
        // Branches to pc + Imm (CBZ, TBZ: X[A], and C the bit); BR, BLR and RET to X[B]
        B, Bl, Bcond, Cbz64, Cbz32, Cbnz64, Cbnz32, Tbz, Tbnz, Br, Blr,
        MrsTpidr, MsrTpidr, MrsFpcr,
        // FMOV: X[A] = the low half of V[B], and its low 32 bits; V[A] = X[B], and its low 32 bits
        FmovXD, FmovWS, FmovDX, FmovSW,
        // X[A] = X[C] as Operand has it (MOV of a shifted register, MVN)
        MovOp64, MovOp32,
        // X[A] = X[B] op X[C] as Operand has it (ADD and SUB of a register shifted right); CMP of one shifted; CMN
        AddOp64, AddOp32, SubOp64, SubOp32, CmpOp64, CmpOp32, Cmn64, Cmn32,
        // of 32 bits: X[A] = X[B] op X[C] extended
        AddExt32, SubExt32, CmpExt32,
        // CSEL, CSINC, CSINV, CSNEG with the zero register read as it is: Imm is the condition's 16 bits, and from bit 16 what is done to X[C]
        CselG64, CselG32,
        CcmnImm64, CcmnImm32, CcmnReg64, CcmnReg32,
        Msub64, Msub32, Umaddl, Smaddl, Umulh, Smulh, Asrv64, Asrv32, Udiv64, Udiv32, Sdiv64, Sdiv32,
        Rbit64, Rbit32, Rev64, Rev32,
        // Loads at pc + Imm
        LdLit64, LdLit32, LdLitS32,
        // Loads with a sign, to 64 bits and (W) to 32: at X[B] + Imm, and at X[B] + X[C]
        LdS16, LdS8, LdS16W, LdS8W, LdRS32, LdRS16, LdRS8, LdRS16W, LdRS8W,
        // pairs of W registers at X[B] + Imm
        Ldp32, Stp32,
        // V[A] at X[B] + X[C]
        LdRV32, LdRV64, LdRV128, StRV32, StRV64, StRV128,
        // LDAR and STLR, at X[B]: of a CPU that is the only one (Lap.Shared), at an address that is aligned
        LdAr64, LdAr32, LdAr16, LdAr8, StLr64, StLr32, StLr16, StLr8,
    }

    /// <summary>A register that is read, 31 the zero register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Zr(ulong* x, int r) => r == 31 ? 0 : x[r];

    private Op** _decoded;       // by page of code (its host address) the ops of its instructions, or null: none yet
    private nuint _decodedMask;
    private long _decodedPages;
    private bool _fromWords;     // (CpuEngineOptions.DecodedPages is 0)

    /// <summary>The ops of the page of code at source: as they were left by whatever code had them last.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Op* OpsOf(byte* source)
    {
        Op** table = _decoded;
        if (table != null)
        {
            Op* ops = table[((nuint)source >> 12) & _decodedMask];
            if (ops != null) return ops;
        }
        return NewOps(source);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Op* NewOps(byte* source)
    {
        if (_decoded == null)
        {
            // (none: a page of ops all the same, which say of every word that it is run as it is)
            int pages = Opt.DecodedPages;
            if (pages < 0) pages = _alone ? 512 : 64;
            _fromWords = pages == 0;
            if (_fromWords) pages = 1;
            if (pages < 1 || (pages & (pages - 1)) != 0) throw new ArgumentException("the pages of code with a decoded form: a power of two, or none");
            _decoded = (Op**)NativeMemory.AllocZeroed((nuint)pages, (nuint)sizeof(Op*));
            _decodedMask = (nuint)pages - 1;
        }
        Op* ops = (Op*)NativeMemory.AllocZeroed(1024, (nuint)sizeof(Op));
        _decoded[((nuint)source >> 12) & _decodedMask] = ops;
        _decodedPages++;
        return ops;
    }

    private void FreeDecoded()
    {
        if (_decoded == null) return;
        for (nuint i = 0; i <= _decodedMask; i++) NativeMemory.Free(_decoded[i]);
        NativeMemory.Free(_decoded);
        _decoded = null;
    }

    private void FreeOwn()
    {
        FreeDecoded();
        NativeMemory.Free(_reached);
        _reached = null;
    }

    /// <summary>The values of NZCV (N 8, Z 4, C 2, V 1) a condition holds for, a bit each.</summary>
    private static uint CondMask(uint cond)
    {
        if (cond >= 14) return 0xFFFF;
        uint mask = Conditions[(int)(cond >> 1)];
        return (cond & 1) != 0 ? ~mask & 0xFFFF : mask;
    }

    /// <summary>
    /// The second operand of the logical instructions of registers: by Imm shifted left (bits 0 to 5) or right
    /// (8 to 13), and inverted (bit 63). Of 32 bits: of the register's low half, and the result's low half is it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Operand(ulong v, long how) => ((v << (int)how) >> (int)(how >> 8)) ^ (ulong)(how >> 63);

    /// <summary>
    /// The second operand of ADD and SUB of an extended register: its low 64 - l bits (l: bits 0 to 5 of Imm),
    /// with their sign (bit 8) or without, shifted left (bits 16 to 18).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Extended(ulong v, long how)
    {
        v <<= (int)how;
        v = (how & 0x100) != 0 ? (ulong)((long)v >> (int)how) : v >> (int)how;
        return v << (int)(how >> 16);
    }

    /// <summary>
    /// The index of a load or store at a register's offset: all of it, or its low half without sign (bit 8 of
    /// Imm) or with it (bit 9), shifted left (bits 0 to 5).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Index(ulong v, long how)
    {
        if ((how & 0x300) != 0) v = (how & 0x100) != 0 ? (uint)v : (ulong)(long)(int)v;
        return v << (int)how;
    }

    /// <summary>Makes the op of a word: one of the loop's forms where the word is all of what the form runs, else <see cref="Kind.Slow"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Decode(Op* op, uint w)
    {
        Op made = default;
        made.Word = w;
        made.A = (byte)(w & 31);
        made.B = (byte)((w >> 5) & 31);
        made.C = (byte)((w >> 16) & 31);
        made.Kind = (byte)KindOf(&made, w);
        *op = made;
    }

    // (Every test that keeps a word from a form is one of One's, in its order: what that takes for no instruction,
    // or leaves to Rare, is not decoded here either.)
    private static Kind KindOf(Op* op, uint w)
    {
        int rd = (int)w & 31, rn = (int)(w >> 5) & 31, rm = (int)(w >> 16) & 31;
        bool sf = (int)w < 0;
        switch ((w >> 25) & 15)
        {
            case 8 or 9:
                switch ((w >> 23) & 7)
                {
                    case 0 or 1:
                        {
                            // ADR, ADRP
                            long imm = (long)((int)(w << 8) >> 13) << 2 | ((w >> 29) & 3);
                            if (rd == 31) return Kind.Nop;
                            op->Imm = sf ? imm << 12 : imm;
                            return sf ? Kind.Adrp : Kind.Adr;
                        }
                    case 2:
                        {
                            // ADD, ADDS, SUB, SUBS of an immediate (Xn and, without flags, Xd: 31 is SP, which is X[31] here)
                            long imm = (w >> 10) & 0xFFF;
                            if ((w & 1 << 22) != 0) imm <<= 12;
                            bool sub = (w & 1 << 30) != 0;
                            if ((w & 1 << 29) == 0)
                            {
                                op->Imm = sub ? -imm : imm;
                                return sf ? Kind.AddImm64 : Kind.AddImm32;
                            }
                            op->Imm = imm;
                            if (rd == 31) return sub ? sf ? Kind.CmpImm64 : Kind.CmpImm32 : sf ? Kind.CmnImm64 : Kind.CmnImm32;
                            return sub ? sf ? Kind.SubsImm64 : Kind.SubsImm32 : sf ? Kind.AddsImm64 : Kind.AddsImm32;
                        }
                    case 4:
                        {
                            // AND, ORR, EOR (Xd: 31 is SP) and ANDS of an immediate
                            if (!LogicalImmediate(w, out ulong imm)) return Kind.Slow;
                            uint opc = (w >> 29) & 3;
                            op->Imm = (long)imm;
                            if (rn == 31)
                            {
                                // (of the zero register: a constant)
                                if (opc == 3) return Kind.Slow;
                                if (opc == 0) op->Imm = 0;
                                return Kind.MovImm;
                            }
                            if (opc == 3) return rd == 31 ? sf ? Kind.TstImm64 : Kind.TstImm32 : sf ? Kind.AndsImm64 : Kind.AndsImm32;
                            return opc == 0 ? Kind.AndImm : opc == 1 ? sf ? Kind.OrrImm64 : Kind.OrrImm32 : sf ? Kind.EorImm64 : Kind.EorImm32;
                        }
                    case 5:
                        {
                            // MOVN, MOVZ, MOVK
                            uint opc = (w >> 29) & 3;
                            int shift = (int)((w >> 21) & 3) * 16;
                            if (opc == 1 || (!sf && shift > 16)) return Kind.Slow;
                            ulong imm = (ulong)((w >> 5) & 0xFFFF) << shift;
                            if (rd == 31) return Kind.Nop;
                            if (opc == 3)
                            {
                                op->Imm = (long)imm;
                                op->B = (byte)shift;
                                return sf ? Kind.Movk64 : Kind.Movk32;
                            }
                            ulong r = opc == 0 ? ~imm : imm;
                            op->Imm = (long)(sf ? r : (uint)r);
                            return Kind.MovImm;
                        }
                    case 6:
                        {
                            // SBFM, BFM, UBFM
                            uint opc = (w >> 29) & 3;
                            int immr = (int)(w >> 16) & 63, imms = (int)(w >> 10) & 63, size = sf ? 64 : 32;
                            if (opc == 3 || ((w >> 22) & 1) != (sf ? 1u : 0) || immr >= size || imms >= size) return Kind.Slow;
                            if (rd == 31 || rn == 31) return Kind.Slow;
                            if (opc == 1)
                            {
                                // (the field of Xd that changes, and how far Xn turns to be in it)
                                int width, at;
                                if (imms >= immr) { width = imms - immr + 1; at = 0; }
                                else { width = imms + 1; at = size - immr; }
                                op->Imm = (long)(Ones(width) << at);
                                op->C = (byte)immr;
                                return sf ? Kind.Bfm64 : Kind.Bfm32;
                            }
                            // (the field's top bit to bit 63, and from there down to where it ends: with zeros or its sign)
                            op->C = (byte)(63 - imms);
                            op->Imm = 63 - imms + immr - (imms >= immr ? 0 : size);
                            return opc == 2 ? Kind.Ubfm : sf ? Kind.Sbfm64 : Kind.Sbfm32;
                        }
                    case 7:
                        {
                            // EXTR, from a bit that is not the lowest
                            int lsb = (int)(w >> 10) & 63;
                            if ((w & 0x60200000) != 0 || ((w >> 22) & 1) != (sf ? 1u : 0) || (!sf && lsb >= 32)) return Kind.Slow;
                            if (lsb == 0 || rd == 31 || rn == 31 || rm == 31) return Kind.Slow;
                            op->Imm = lsb;
                            return sf ? Kind.Extr64 : Kind.Extr32;
                        }
                    default:
                        return Kind.Slow;
                }

            case 10 or 11:
                if ((w & 0x7C000000) == 0x14000000)
                {
                    // B, BL
                    op->Imm = (long)((int)(w << 6) >> 4);
                    return sf ? Kind.Bl : Kind.B;
                }
                if ((w & 0x7E000000) == 0x34000000)
                {
                    // CBZ, CBNZ
                    op->Imm = (long)((int)(w << 8) >> 13) << 2;
                    bool zero = (w & 1 << 24) == 0;
                    if (rd == 31) return zero ? Kind.B : Kind.Nop;
                    return zero ? sf ? Kind.Cbz64 : Kind.Cbz32 : sf ? Kind.Cbnz64 : Kind.Cbnz32;
                }
                if ((w & 0x7E000000) == 0x36000000)
                {
                    // TBZ, TBNZ
                    op->Imm = (long)((int)(w << 13) >> 18) << 2;
                    bool zero = (w & 1 << 24) == 0;
                    if (rd == 31) return zero ? Kind.B : Kind.Nop;
                    op->C = (byte)(w >> 31 << 5 | ((w >> 19) & 31));
                    return zero ? Kind.Tbz : Kind.Tbnz;
                }
                if ((w & 0xFF000010) == 0x54000000)
                {
                    // B.cond
                    op->Imm = (long)((int)(w << 8) >> 13) << 2;
                    if ((w & 15) >= 14) return Kind.B;
                    op->Mask = (ushort)CondMask(w & 15);
                    return Kind.Bcond;
                }
                if ((w & 0xFF9FFC1F) == 0xD61F0000)
                {
                    // BR, BLR, RET
                    uint opc = (w >> 21) & 3;
                    if (opc == 3 || rn == 31) return Kind.Slow;
                    return opc == 1 ? Kind.Blr : Kind.Br;
                }
                if ((w & 0xFFFFF01F) == 0xD503201F) return Kind.Nop; // hints
                // MRS, MSR of TPIDR_EL0
                if ((w & 0xFFDFFFE0) == 0xD51BD040 && rd != 31) return (w & 1 << 21) != 0 ? Kind.MrsTpidr : Kind.MsrTpidr;
                // MRS of FPCR
                if ((w & 0xFFFFFFE0) == 0xD53B4400 && rd != 31) return Kind.MrsFpcr;
                // (SVC, the barriers, and what is Rare's)
                return Kind.Slow;

            case 4 or 6 or 12 or 14:
                {
                    uint cls = (w >> 28) & 3;
                    bool vec = (w & 1 << 26) != 0;
                    int size = (int)(w >> 30);
                    if (cls == 0)
                    {
                        // LDAR, STLR; the exclusives and the like are One's
                        if (vec) return Kind.Slow;
                        if ((w & 0x3FFFFC00) == 0x08DFFC00 && rd != 31) return (Kind)((int)Kind.LdAr64 + 3 - size);
                        if ((w & 0x3FFFFC00) == 0x089FFC00) return (Kind)((int)Kind.StLr64 + 3 - size);
                        return Kind.Slow;
                    }
                    if (cls == 1)
                    {
                        // LDR and LDRSW of a literal; PRFM
                        if ((w & 1 << 24) != 0 || vec) return Kind.Slow;
                        if (size == 3) return Kind.Nop;
                        if (rd == 31) return Kind.Slow;
                        op->Imm = (long)((int)(w << 8) >> 13) << 2;
                        return size == 0 ? Kind.LdLit32 : size == 1 ? Kind.LdLit64 : Kind.LdLitS32;
                    }
                    if (cls == 2)
                    {
                        // LDP, STP and the pairs of V registers; the no-allocate forms as the others
                        int mode = (int)(w >> 23) & 3, rt2 = (int)(w >> 10) & 31;
                        bool load = (w & 1 << 22) != 0;
                        if (size == 3 || (!vec && size == 1 && (!load || mode == 0))) return Kind.Slow;
                        int scale = vec ? 2 + size : size == 2 ? 3 : 2;
                        op->C = (byte)rt2;
                        op->Imm = (long)((int)(w << 10) >> 25) << scale;
                        // (one register loaded twice, and a base that is loaded or stored as it is written back: as One has them)
                        if (load && rd == rt2) return Kind.Slow;
                        if (vec)
                        {
                            if (mode is 1 or 3 || scale < 3) return Kind.Slow;
                            return scale == 3 ? load ? Kind.LdpV64 : Kind.StpV64 : load ? Kind.LdpV128 : Kind.StpV128;
                        }
                        // (a store's registers are read with 31 as the zero register; a load into it is One's)
                        if (load && (rd == 31 || rt2 == 31)) return Kind.Slow;
                        if (size == 0) return mode is 0 or 2 ? load ? Kind.Ldp32 : Kind.Stp32 : Kind.Slow;
                        if (size != 2) return Kind.Slow;
                        if (!load && rd == 31 && rt2 == 31 && mode is 0 or 2) return Kind.StpZ64;
                        if (mode is 0 or 2) return load ? Kind.Ldp64 : Kind.Stp64;
                        if ((rn == rd && rd != 31) || (rn == rt2 && rt2 != 31)) return Kind.Slow;
                        if (mode == 1) return load ? Kind.LdpPost64 : Kind.StpPost64;
                        return load ? Kind.LdpPre64 : Kind.StpPre64;
                    }
                    {
                        // The loads and stores of one register
                        uint opc = (w >> 22) & 3;
                        bool indexed = (w & 1 << 24) == 0 && (w & 1 << 21) == 0;
                        int mode = (int)(w >> 10) & 3;
                        if ((w & 1 << 24) == 0 && (w & 1 << 21) != 0 && (mode != 2 || (w & 1 << 14) == 0)) return Kind.Slow;
                        if (vec)
                        {
                            int scale = size;
                            if ((opc & 2) != 0) { if (size != 0) return Kind.Slow; scale = 4; }
                            // (of 32 bits and more; at an offset, an immediate's or a register's, without write-back)
                            if (scale < 2) return Kind.Slow;
                            bool loads = (opc & 1) != 0;
                            if ((w & 1 << 24) != 0) op->Imm = (long)((w >> 10) & 0xFFF) << scale;
                            else if (!indexed)
                            {
                                if (rm == 31) return Kind.Slow;
                                uint how = (w >> 13) & 7;
                                op->Imm = ((w & 1 << 12) != 0 ? scale : 0) | (how == 2 ? 0x100 : how == 6 ? 0x200 : 0);
                                return scale == 2 ? loads ? Kind.LdRV32 : Kind.StRV32 : scale == 3 ? loads ? Kind.LdRV64 : Kind.StRV64 : loads ? Kind.LdRV128 : Kind.StRV128;
                            }
                            else if (mode == 0) op->Imm = (int)(w << 11) >> 23;
                            else return Kind.Slow;
                            return scale == 2 ? loads ? Kind.LdV32 : Kind.StV32 : scale == 3 ? loads ? Kind.LdV64 : Kind.StV64 : loads ? Kind.LdV128 : Kind.StV128;
                        }
                        if (opc == 2 && size == 3) return indexed && mode != 0 ? Kind.Slow : Kind.Nop; // PRFM
                        // (no load that is not kept; the loads with a sign without write-back)
                        if (opc == 3 && size >= 2) return Kind.Slow;
                        bool signed = opc >= 2;
                        bool load = opc != 0;
                        if (load && rd == 31) return Kind.Slow;
                        if ((w & 1 << 24) != 0) op->Imm = (long)((w >> 10) & 0xFFF) << size;
                        else if (!indexed)
                        {
                            // UXTW, LSL, SXTW, SXTX, scaled by the access or not
                            if (rm == 31) return Kind.Slow;
                            uint option = (w >> 13) & 7;
                            op->Imm = ((w & 1 << 12) != 0 ? size : 0) | (option == 2 ? 0x100 : option == 6 ? 0x200 : 0);
                            if (signed) return opc == 2 ? (Kind)((int)Kind.LdRS32 + 2 - size) : size == 1 ? Kind.LdRS16W : Kind.LdRS8W;
                            return (Kind)((int)(load ? Kind.LdR64 : Kind.StR64) + 3 - size);
                        }
                        else
                        {
                            op->Imm = (int)(w << 11) >> 23;
                            if (mode is 1 or 3)
                            {
                                // (a base that is loaded or stored as it is written back: as One has it)
                                if ((rn == rd && rd != 31) || signed) return Kind.Slow;
                                op->C = (byte)(mode == 3 ? 1 : 0);
                                return (Kind)((int)(load ? Kind.LdWb64 : Kind.StWb64) + 3 - size);
                            }
                        }
                        if (signed) return opc == 3 ? size == 1 ? Kind.LdS16W : Kind.LdS8W : size == 2 ? Kind.LdS32 : size == 1 ? Kind.LdS16 : Kind.LdS8;
                        return (Kind)((int)(load ? Kind.Ld64 : rd == 31 ? Kind.StZ64 : Kind.St64) + 3 - size);
                    }
                }

            case 5 or 13:
                if ((w & 1 << 28) == 0)
                {
                    uint type = (w >> 22) & 3;
                    int imm6 = (int)(w >> 10) & 63;
                    bool sub = (w & 1 << 30) != 0, sets = (w & 1 << 29) != 0;
                    if ((w & 1 << 24) == 0)
                    {
                        // AND, BIC, ORR, ORN, EOR, EON, ANDS, BICS of a shifted register
                        if (!sf && imm6 >= 32) return Kind.Slow;
                        bool inverts = (w & 1 << 21) != 0;
                        uint opc = (w >> 29) & 3;
                        if (rm == 31)
                        {
                            // (of the zero register: MOV of zero or of all ones, as MOV Xd, XZR is)
                            if (rn != 31 || opc != 1 || rd == 31) return Kind.Slow;
                            op->Imm = !inverts ? 0 : sf ? -1 : 0xFFFFFFFF;
                            return Kind.MovImm;
                        }
                        if (rn == 31)
                        {
                            // MOV of a register, of one shifted, MVN
                            if (opc != 1 || rd == 31) return Kind.Slow;
                            if (!inverts && imm6 == 0)
                            {
                                op->B = (byte)rm;
                                return sf ? Kind.Mov64 : Kind.Mov32;
                            }
                            if (type >= 2) return Kind.Slow;
                            op->Imm = (type == 0 ? imm6 : (long)imm6 << 8) | (inverts ? long.MinValue : 0);
                            return sf ? Kind.MovOp64 : Kind.MovOp32;
                        }
                        if (type >= 2) return Kind.Slow; // ASR, ROR
                        op->Imm = (type == 0 ? imm6 : (long)imm6 << 8) | (inverts ? long.MinValue : 0);
                        if (opc == 3) return rd == 31 ? sf ? Kind.Tst64 : Kind.Tst32 : sf ? Kind.Ands64 : Kind.Ands32;
                        if (rd == 31) return Kind.Slow;
                        return opc == 0 ? sf ? Kind.And64 : Kind.And32 : opc == 1 ? sf ? Kind.Orr64 : Kind.Orr32 : sf ? Kind.Eor64 : Kind.Eor32;
                    }
                    if ((w & 1 << 21) == 0)
                    {
                        // ADD, ADDS, SUB, SUBS of a shifted register: LSL, and with flags no shift
                        if (type == 3 || (!sf && imm6 >= 32)) return Kind.Slow;
                        if (rm == 31) return Kind.Slow;
                        if (type == 1 || (sets && imm6 != 0 && type == 0))
                        {
                            // (shifted right; and CMP of a shifted register)
                            if (rn == 31) return Kind.Slow;
                            op->Imm = type == 0 ? imm6 : (long)imm6 << 8;
                            if (!sets) return rd == 31 ? Kind.Slow : sub ? sf ? Kind.SubOp64 : Kind.SubOp32 : sf ? Kind.AddOp64 : Kind.AddOp32;
                            return sub && rd == 31 ? sf ? Kind.CmpOp64 : Kind.CmpOp32 : Kind.Slow;
                        }
                        if (type != 0) return Kind.Slow;
                        op->Imm = imm6;
                        if (!sets)
                        {
                            if (rd == 31) return Kind.Slow;
                            if (rn == 31) return !sub ? Kind.Slow : sf ? Kind.Neg64 : Kind.Neg32;
                            return sub ? sf ? Kind.Sub64 : Kind.Sub32 : sf ? Kind.Add64 : Kind.Add32;
                        }
                        if (rn == 31 || imm6 != 0) return Kind.Slow;
                        if (rd == 31) return !sub ? sf ? Kind.Cmn64 : Kind.Cmn32 : sf ? Kind.Cmp64 : Kind.Cmp32;
                        return sub ? sf ? Kind.Subs64 : Kind.Subs32 : sf ? Kind.Adds64 : Kind.Adds32;
                    }
                    {
                        // and of an extended one (Xn and, without flags, Xd: 31 is SP), of 64 bits
                        int by = (int)(w >> 10) & 7;
                        if (type != 0 || by > 4) return Kind.Slow;
                        if (rm == 31) return Kind.Slow;
                        uint option = (w >> 13) & 7;
                        int cut = (option & 3) switch { 0 => 56, 1 => 48, 2 => 32, _ => 0 };
                        op->Imm = cut | (option >= 4 ? 0x100 : 0) | by << 16;
                        if (!sets) return sub ? sf ? Kind.SubExt64 : Kind.SubExt32 : sf ? Kind.AddExt64 : Kind.AddExt32;
                        return sub && rd == 31 ? sf ? Kind.CmpExt64 : Kind.CmpExt32 : Kind.Slow;
                    }
                }
                switch ((w >> 21) & 15)
                {
                    case 2:
                        {
                            // CCMP of a register or an immediate
                            if ((w & 0x20000410) != 0x20000000) return Kind.Slow;
                            bool immediate = (w & 1 << 11) != 0;
                            if (rn == 31 || (!immediate && rm == 31)) return Kind.Slow;
                            op->A = (byte)(w & 15);
                            op->Imm = CondMask((w >> 12) & 15);
                            if ((w & 1 << 30) == 0) return immediate ? sf ? Kind.CcmnImm64 : Kind.CcmnImm32 : sf ? Kind.CcmnReg64 : Kind.CcmnReg32;
                            return immediate ? sf ? Kind.CcmpImm64 : Kind.CcmpImm32 : sf ? Kind.CcmpReg64 : Kind.CcmpReg32;
                        }
                    case 4:
                        {
                            // CSEL, CSINC, and CSET
                            if ((w & 0x20000800) != 0) return Kind.Slow;
                            bool inverts = (w & 1 << 30) != 0, more = (w & 1 << 10) != 0;
                            if (rd == 31) return Kind.Slow;
                            uint mask = CondMask((w >> 12) & 15);
                            op->Imm = mask;
                            if (inverts || ((rn == 31) != (rm == 31)))
                            {
                                op->Imm = mask | (inverts ? 0x20000u : 0) | (more ? 0x10000u : 0);
                                return sf ? Kind.CselG64 : Kind.CselG32;
                            }
                            if (rn == 31 && rm == 31 && more)
                            {
                                op->Imm = ~mask & 0xFFFF;
                                return Kind.Cset;
                            }
                            if (rn == 31 || rm == 31) return Kind.Slow;
                            return more ? sf ? Kind.Csinc64 : Kind.Csinc32 : sf ? Kind.Csel64 : Kind.Csel32;
                        }
                    case 6:
                        {
                            if ((w & 1 << 29) != 0) return Kind.Slow;
                            uint opcode = (w >> 10) & 63;
                            if (rd == 31 || rn == 31) return Kind.Slow;
                            if ((w & 1 << 30) != 0)
                            {
                                // CLZ, RBIT, REV
                                if (rm != 0) return Kind.Slow;
                                return opcode switch
                                {
                                    4 => sf ? Kind.Clz64 : Kind.Clz32,
                                    0 => sf ? Kind.Rbit64 : Kind.Rbit32,
                                    2 => sf ? Kind.Slow : Kind.Rev32,
                                    3 => sf ? Kind.Rev64 : Kind.Slow,
                                    _ => Kind.Slow,
                                };
                            }
                            // UDIV, SDIV, LSLV, LSRV, ASRV
                            if (rm == 31) return Kind.Slow;
                            return opcode switch
                            {
                                2 => sf ? Kind.Udiv64 : Kind.Udiv32,
                                3 => sf ? Kind.Sdiv64 : Kind.Sdiv32,
                                8 => sf ? Kind.Lslv64 : Kind.Lslv32,
                                9 => sf ? Kind.Lsrv64 : Kind.Lsrv32,
                                10 => sf ? Kind.Asrv64 : Kind.Asrv32,
                                _ => Kind.Slow,
                            };
                        }
                    case >= 8:
                        {
                            // MADD and MUL, UMULL, SMULL
                            if ((w & 0x60000000) != 0) return Kind.Slow;
                            uint kind = (w >> 21) & 7;
                            int ra = (int)(w >> 10) & 31;
                            bool minus = (w & 1 << 15) != 0;
                            if (rd == 31 || rn == 31 || rm == 31) return Kind.Slow;
                            op->Imm = ra;
                            if (kind == 0)
                            {
                                if (minus) return ra == 31 ? Kind.Slow : sf ? Kind.Msub64 : Kind.Msub32;
                                if (ra == 31) return sf ? Kind.Mul64 : Kind.Mul32;
                                return sf ? Kind.Madd64 : Kind.Madd32;
                            }
                            if (!sf || minus) return Kind.Slow;
                            if (kind is 2 or 6) return kind == 6 ? Kind.Umulh : Kind.Smulh;
                            if (ra == 31) return kind == 5 ? Kind.Umull : kind == 1 ? Kind.Smull : Kind.Slow;
                            return kind == 5 ? Kind.Umaddl : kind == 1 ? Kind.Smaddl : Kind.Slow;
                        }
                    default:
                        return Kind.Slow;
                }

            default:
                {
                    // FMOV between a general register and the low half of a V register, of 64 bits and of 32
                    // (ScalarFp's words for them: nothing of FPCR's is in it, and nothing of FPSR's comes of it)
                    uint form = w & 0xFFFFFC00;
                    if (form == 0x9E660000 && rd != 31) return Kind.FmovXD;
                    if (form == 0x1E260000 && rd != 31) return Kind.FmovWS;
                    if (form == 0x9E670000 && rn != 31) return Kind.FmovDX;
                    if (form == 0x1E270000 && rn != 31) return Kind.FmovSW;
                    return Kind.Slow;
                }
        }
    }
}
