// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Nunkernel.GuestCpu;

/// <summary>
/// A minimal x64 encoder that writes straight into the code cache. Every method that changes the host's arithmetic
/// flags sets <see cref="FlagsDirty"/>, which is how the translator knows whether the guest's NZCV is still in them.
/// </summary>
internal unsafe sealed class Asm
{
    public const int RAX = 0, RCX = 1, RDX = 2, RBX = 3, RSP = 4, RBP = 5, RSI = 6, RDI = 7,
        R8 = 8, R9 = 9, R10 = 10, R11 = 11, R12 = 12, R13 = 13, R14 = 14, R15 = 15;

    // ALU group numbers (the /n of 81 and 83, and the opcode row).
    public const int ADD = 0, OR = 1, ADC = 2, SBB = 3, AND = 4, SUB = 5, XOR = 6, CMP = 7;

    // Shift group numbers (the /n of C1 and D3).
    public const int ROL = 0, ROR = 1, SHL = 4, SHR = 5, SAR = 7;

    // Condition codes.
    public const int CcO = 0, CcNO = 1, CcB = 2, CcAE = 3, CcE = 4, CcNE = 5, CcBE = 6, CcA = 7,
        CcS = 8, CcNS = 9, CcP = 10, CcNP = 11, CcL = 12, CcGE = 13, CcLE = 14, CcG = 15;

    public byte* P;
    public bool FlagsDirty;
    /// <summary>
    /// How many instructions were written (padding apart): the translator takes the difference over a stretch of a
    /// block's own code, for the count that generated code can keep of the host instructions it runs
    /// (<see cref="CpuEngineOptions.CountHostInstructions"/>).
    /// </summary>
    public long Written;

    private void B(int b) => *P++ = (byte)b;
    private void D(int v) { *(int*)P = v; P += 4; }
    private void Q(long v) { *(long*)P = v; P += 8; }

    private void Rex(bool w, int reg, int idx, int rm, bool force = false)
    {
        Written++;
        int rex = 0x40 | (w ? 8 : 0) | ((reg >> 3) & 1) << 2 | ((idx >> 3) & 1) << 1 | ((rm >> 3) & 1);
        if (rex != 0x40 || force) B(rex);
    }

    private void ModRR(int reg, int rm) => B(0xC0 | (reg & 7) << 3 | (rm & 7));

    /// <summary>[bas + disp]</summary>
    private void ModMem(int reg, int bas, int disp)
    {
        int r = (reg & 7) << 3, b = bas & 7;
        if (disp == 0 && b != 5) { B(r | b); if (b == 4) B(0x24); }
        else if (disp is >= -128 and <= 127) { B(0x40 | r | b); if (b == 4) B(0x24); B(disp); }
        else { B(0x80 | r | b); if (b == 4) B(0x24); D(disp); }
    }

    /// <summary>[bas + idx * 2^scale + disp]; idx is never RSP.</summary>
    private void ModMemIdx(int reg, int bas, int idx, int scale, int disp)
    {
        int r = (reg & 7) << 3, b = bas & 7, sib = scale << 6 | (idx & 7) << 3 | b;
        if (disp == 0 && b != 5) { B(r | 4); B(sib); }
        else if (disp is >= -128 and <= 127) { B(0x40 | r | 4); B(sib); B(disp); }
        else { B(0x80 | r | 4); B(sib); D(disp); }
    }

    // ---- moves (no flags) ----

    public void MovRR(bool w, int dst, int src)
    {
        if (w && dst == src) return;
        Rex(w, src, 0, dst); B(0x89); ModRR(src, dst);
    }

    public void MovRI(int dst, ulong imm)
    {
        if (imm <= uint.MaxValue) { Rex(false, 0, 0, dst); B(0xB8 | (dst & 7)); D((int)(uint)imm); }
        else if ((long)imm == (int)(long)imm) { Rex(true, 0, 0, dst); B(0xC7); ModRR(0, dst); D((int)(long)imm); }
        else { Rex(true, 0, 0, dst); B(0xB8 | (dst & 7)); Q((long)imm); }
    }

    /// <summary>mov r16, imm16: the upper 48 bits stay.</summary>
    public void MovR16I(int dst, int imm) { B(0x66); Rex(false, 0, 0, dst); B(0xB8 | (dst & 7)); B(imm); B(imm >> 8); }

    public void MovRM(bool w, int dst, int bas, int disp) { Rex(w, dst, 0, bas); B(0x8B); ModMem(dst, bas, disp); }
    /// <summary>mov r32, [bas + idx * 2^scale + disp]</summary>
    public void MovRMIdx32(int dst, int bas, int idx, int scale, int disp) { Rex(false, dst, idx, bas); B(0x8B); ModMemIdx(dst, bas, idx, scale, disp); }
    public void MovRMIdx(bool w, int dst, int bas, int idx, int scale, int disp) { Rex(w, dst, idx, bas); B(0x8B); ModMemIdx(dst, bas, idx, scale, disp); }
    public void MovMR(bool w, int bas, int disp, int src) { Rex(w, src, 0, bas); B(0x89); ModMem(src, bas, disp); }
    public void MovMI32(bool w, int bas, int disp, int imm) { Rex(w, 0, 0, bas); B(0xC7); ModMem(0, bas, disp); D(imm); }

    /// <summary>lea dst, [rip + disp]: the address that many bytes behind this instruction.</summary>
    public void LeaRip(int dst, int disp) { Rex(true, dst, 0, 0); B(0x8D); B((dst & 7) << 3 | 5); D(disp); }
    public void Lea(bool w, int dst, int bas, int disp) { Rex(w, dst, 0, bas); B(0x8D); ModMem(dst, bas, disp); }
    public void LeaIdx(bool w, int dst, int bas, int idx, int scale, int disp) { Rex(w, dst, idx, bas); B(0x8D); ModMemIdx(dst, bas, idx, scale, disp); }

    /// <summary>lea dst, [idx * 2^scale + disp]</summary>
    public void LeaScaled(bool w, int dst, int idx, int scale, int disp) { Rex(w, dst, idx, 0); B(0x8D); B((dst & 7) << 3 | 4); B(scale << 6 | (idx & 7) << 3 | 5); D(disp); }

    /// <summary>A load of 1 &lt;&lt; size bytes from [bas + idx + disp] (idx &lt; 0: no index), extended as asked.</summary>
    public void Load(int size, bool signed, bool to64, int dst, int bas, int idx, int disp)
    {
        bool w = size == 3 || (signed && to64);
        if (idx >= 0) Rex(w, dst, idx, bas); else Rex(w, dst, 0, bas);
        switch (size)
        {
            case 0: B(0x0F); B(signed ? 0xBE : 0xB6); break;
            case 1: B(0x0F); B(signed ? 0xBF : 0xB7); break;
            case 2: B(signed ? 0x63 : 0x8B); break;
            default: B(0x8B); break;
        }
        if (idx >= 0) ModMemIdx(dst, bas, idx, 0, disp); else ModMem(dst, bas, disp);
    }

    /// <summary>A store of the low 1 &lt;&lt; size bytes of src to [bas + idx + disp].</summary>
    public void Store(int size, int src, int bas, int idx, int disp)
    {
        if (size == 1) B(0x66);
        int x = idx >= 0 ? idx : 0;
        Rex(size == 3, src, x, bas, force: size == 0 && src >= 4);
        B(size == 0 ? 0x88 : 0x89);
        if (idx >= 0) ModMemIdx(src, bas, idx, 0, disp); else ModMem(src, bas, disp);
    }

    public void Movzx8(int dst, int src) { Rex(false, dst, 0, src, force: src >= 4); B(0x0F); B(0xB6); ModRR(dst, src); }
    public void Movzx16(int dst, int src) { Rex(false, dst, 0, src); B(0x0F); B(0xB7); ModRR(dst, src); }
    public void Movsx8(bool w, int dst, int src) { Rex(w, dst, 0, src, force: src >= 4); B(0x0F); B(0xBE); ModRR(dst, src); }
    public void Movsx16(bool w, int dst, int src) { Rex(w, dst, 0, src); B(0x0F); B(0xBF); ModRR(dst, src); }
    public void Movsxd(int dst, int src) { Rex(true, dst, 0, src); B(0x63); ModRR(dst, src); }

    public void Cmov(int cc, bool w, int dst, int src) { Rex(w, dst, 0, src); B(0x0F); B(0x40 | cc); ModRR(dst, src); }
    public void Setcc(int cc, int dst) { Rex(false, 0, 0, dst, force: dst >= 4); B(0x0F); B(0x90 | cc); ModRR(0, dst); }
    public void Not(bool w, int r) { Rex(w, 0, 0, r); B(0xF7); ModRR(2, r); }
    public void Bswap(bool w, int r) { Rex(w, 0, 0, r); B(0x0F); B(0xC8 | (r & 7)); }

    // ---- flags as a value ----

    public void Lahf() { Written++; B(0x9F); }
    public void Sahf() { Written++; B(0x9E); FlagsDirty = true; }
    public void SetoAl() { Written++; B(0x0F); B(0x90); B(0xC0); }
    public void Cmc() { Written++; B(0xF5); }
    public void Stc() { Written++; B(0xF9); }
    public void AddAl(int imm) { Written++; B(0x04); B(imm); FlagsDirty = true; }
    public void MovM16R(int bas, int disp, int src) { B(0x66); Rex(false, src, 0, bas); B(0x89); ModMem(src, bas, disp); }
    public void Movzx16M(int dst, int bas, int disp) { Rex(false, dst, 0, bas); B(0x0F); B(0xB7); ModMem(dst, bas, disp); }

    // ---- arithmetic (flags) ----

    public void Alu(int op, bool w, int dst, int src) { Rex(w, src, 0, dst); B(0x01 | op << 3); ModRR(src, dst); FlagsDirty = true; }
    public void AluRM(int op, bool w, int dst, int bas, int disp) { Rex(w, dst, 0, bas); B(0x03 | op << 3); ModMem(dst, bas, disp); FlagsDirty = true; }
    public void AluRMIdx(int op, bool w, int dst, int bas, int idx, int scale, int disp) { Rex(w, dst, idx, bas); B(0x03 | op << 3); ModMemIdx(dst, bas, idx, scale, disp); FlagsDirty = true; }

    public void AluI(int op, bool w, int dst, int imm)
    {
        Rex(w, 0, 0, dst);
        if (imm is >= -128 and <= 127) { B(0x83); ModRR(op, dst); B(imm); } else { B(0x81); ModRR(op, dst); D(imm); }
        FlagsDirty = true;
    }

    public void AluMI(int op, bool w, int bas, int disp, int imm)
    {
        Rex(w, 0, 0, bas);
        if (imm is >= -128 and <= 127) { B(0x83); ModMem(op, bas, disp); B(imm); } else { B(0x81); ModMem(op, bas, disp); D(imm); }
        FlagsDirty = true;
    }

    /// <summary>cmp dword [bas + disp], imm32; returns the address of the immediate, to patch.</summary>
    public byte* CmpMI32(int bas, int disp, int imm)
    {
        Rex(false, 0, 0, bas); B(0x81); ModMem(CMP, bas, disp); D(imm);
        FlagsDirty = true;
        return P - 4;
    }

    public void Test(bool w, int a, int b) { Rex(w, b, 0, a); B(0x85); ModRR(b, a); FlagsDirty = true; }
    /// <summary>test [bas + disp], reg</summary>
    public void TestMR(bool w, int bas, int disp, int reg) { Rex(w, reg, 0, bas); B(0x85); ModMem(reg, bas, disp); FlagsDirty = true; }
    /// <summary>test [bas + disp], imm32 (sign-extended to 64 bits with w)</summary>
    public void TestMI(bool w, int bas, int disp, int imm) { Rex(w, 0, 0, bas); B(0xF7); ModMem(0, bas, disp); D(imm); FlagsDirty = true; }
    /// <summary>op [bas + disp], reg</summary>
    public void AluMR(int op, bool w, int bas, int disp, int src) { Rex(w, src, 0, bas); B(0x01 | op << 3); ModMem(src, bas, disp); FlagsDirty = true; }
    public void TestI(bool w, int a, int imm) { Rex(w, 0, 0, a); B(0xF7); ModRR(0, a); D(imm); FlagsDirty = true; }
    public void Bt(bool w, int r, int bit) { Rex(w, 0, 0, r); B(0x0F); B(0xBA); ModRR(4, r); B(bit); FlagsDirty = true; }
    public void Shift(int kind, bool w, int r, int imm) { if (imm == 0) return; Rex(w, 0, 0, r); B(0xC1); ModRR(kind, r); B(imm); FlagsDirty = true; }
    public void ShiftCl(int kind, bool w, int r) { Rex(w, 0, 0, r); B(0xD3); ModRR(kind, r); FlagsDirty = true; }
    public void Neg(bool w, int r) { Rex(w, 0, 0, r); B(0xF7); ModRR(3, r); FlagsDirty = true; }
    public void Imul(bool w, int dst, int src) { Rex(w, dst, 0, src); B(0x0F); B(0xAF); ModRR(dst, src); FlagsDirty = true; }

    /// <summary>F7 /kind: 4 mul, 5 imul, 6 div, 7 idiv (RDX:RAX).</summary>
    public void MulDiv(int kind, bool w, int src) { Rex(w, 0, 0, src); B(0xF7); ModRR(kind, src); FlagsDirty = true; }
    public void Cqo(bool w) { Written++; if (w) B(0x48); B(0x99); }
    public void Lzcnt(bool w, int dst, int src) { B(0xF3); Rex(w, dst, 0, src); B(0x0F); B(0xBD); ModRR(dst, src); FlagsDirty = true; }

    // ---- control ----

    /// <summary>jcc rel32; returns the address of the displacement, to patch.</summary>
    public byte* Jcc(int cc) { Written++; B(0x0F); B(0x80 | cc); byte* at = P; D(0); return at; }
    public byte* Jmp() { Written++; B(0xE9); byte* at = P; D(0); return at; }
    public byte* Jcc8(int cc) { Written++; B(0x70 | cc); byte* at = P; B(0); return at; }
    public byte* Jmp8() { Written++; B(0xEB); byte* at = P; B(0); return at; }
    public void JmpTo(byte* target) { Written++; B(0xE9); D(checked((int)(target - (P + 4)))); }
    public void JccTo(int cc, byte* target) { Written++; B(0x0F); B(0x80 | cc); D(checked((int)(target - (P + 4)))); }
    public void JmpReg(int r) { Rex(false, 0, 0, r); B(0xFF); ModRR(4, r); }
    public void JmpMemIdx(int bas, int idx, int scale, int disp) { Rex(false, 0, idx, bas); B(0xFF); ModMemIdx(4, bas, idx, scale, disp); }
    public void Push(int r) { Rex(false, 0, 0, r); B(0x50 | (r & 7)); }
    public void Pop(int r) { Rex(false, 0, 0, r); B(0x58 | (r & 7)); }
    /// <summary>How many calls and returns of the host's were written: where the host checks returns, generated code may have none.</summary>
    public int Calls, Returns;
    public void Ret() { Written++; B(0xC3); Returns++; }
    public void RetImm(int bytes) { Written++; B(0xC2); B(bytes); B(bytes >> 8); Returns++; }
    public void PushImm(int imm) { Written++; B(0x68); D(imm); }
    public byte* Call() { Written++; B(0xE8); byte* at = P; D(0); Calls++; return at; }
    public void CallTo(byte* target) { Written++; B(0xE8); D(checked((int)(target - (P + 4)))); Calls++; }
    public void Int3() => B(0xCC);

    // ---- more of the integer set ----

    /// <summary>test al, imm8</summary>
    public void TestAl(int imm) { Written++; B(0xA8); B(imm); FlagsDirty = true; }
    /// <summary>cmp [bas], reg at 1 &lt;&lt; size bytes: the flags of memory minus register.</summary>
    public void CmpMR(int size, int bas, int reg)
    {
        if (size == 1) B(0x66);
        Rex(size == 3, reg, 0, bas, force: size == 0 && reg >= 4);
        B(size == 0 ? 0x38 : 0x39);
        ModMem(reg, bas, 0);
        FlagsDirty = true;
    }
    public void CmpRM(bool w, int reg, int bas, int disp) { Rex(w, reg, 0, bas); B(0x3B); ModMem(reg, bas, disp); FlagsDirty = true; }
    public void Tzcnt(bool w, int dst, int src) { B(0xF3); Rex(w, dst, 0, src); B(0x0F); B(0xBC); ModRR(dst, src); FlagsDirty = true; }
    public void Popcnt(bool w, int dst, int src) { B(0xF3); Rex(w, dst, 0, src); B(0x0F); B(0xB8); ModRR(dst, src); FlagsDirty = true; }
    public void Sar1(bool w, int r) { Rex(w, 0, 0, r); B(0xD1); ModRR(SAR, r); FlagsDirty = true; }
    public void Rol16(int r, int imm) { B(0x66); Rex(false, 0, 0, r); B(0xC1); ModRR(ROL, r); B(imm); FlagsDirty = true; }
    public void MovMI64(int bas, int disp, int imm) => MovMI32(true, bas, disp, imm);
    /// <summary>jrcxz rel8: a jump that reads no flags.</summary>
    public byte* Jrcxz() { Written++; B(0xE3); byte* at = P; B(0); return at; }
    public void CmovRM(int cc, bool w, int dst, int bas, int disp) { Rex(w, dst, 0, bas); B(0x0F); B(0x40 | cc); ModMem(dst, bas, disp); }
    /// <summary>cmp a, b at 1 &lt;&lt; size bytes.</summary>
    public void CmpRR(int size, int a, int b)
    {
        if (size == 1) B(0x66);
        Rex(size == 3, b, 0, a, force: size == 0 && (a >= 4 || b >= 4));
        B(size == 0 ? 0x38 : 0x39);
        ModRR(b, a);
        FlagsDirty = true;
    }

    // ---- what several CPUs need: one instruction is the whole read and write ----

    private void Locked(int size, int op, int bas, int disp, int reg)
    {
        if (size == 1) B(0x66);
        Rex(size == 3, reg, 0, bas, force: size == 0 && reg >= 4);
        if (op >= 0x100) B(0x0F);
        B((op & 0xFF) | (size == 0 ? 0 : 1));
        ModMem(reg, bas, disp);
    }

    /// <summary>lock cmpxchg [bas], src at 1 &lt;&lt; size bytes: if what is there is A's (AL, AX, EAX, RAX), src is stored and ZF set; else A gets what is there.</summary>
    public void LockCmpxchg(int size, int bas, int src) { B(0xF0); Locked(size, 0x1B0, bas, 0, src); FlagsDirty = true; }
    /// <summary>lock xadd [bas], reg: reg gets what was there, which reg is added to.</summary>
    public void LockXadd(int size, int bas, int reg) { B(0xF0); Locked(size, 0x1C0, bas, 0, reg); FlagsDirty = true; }
    /// <summary>xchg [bas + disp], reg: locked by itself, a full barrier, and no flags.</summary>
    public void Xchg(int size, int bas, int disp, int reg) => Locked(size, 0x86, bas, disp, reg);

    /// <summary>rorx dst, src, imm8 (BMI2): src turned right into dst, in one instruction and without the flags.</summary>
    public void Rorx(int dst, int src, int imm) => VI(PF2, M3A, 0xF0, dst, 0, src, imm, w: true);

    public void Ldmxcsr(int bas, int disp) { Rex(false, 0, 0, bas); B(0x0F); B(0xAE); ModMem(2, bas, disp); }
    public void Stmxcsr(int bas, int disp) { Rex(false, 0, 0, bas); B(0x0F); B(0xAE); ModMem(3, bas, disp); }

    // ---- vectors: VEX-encoded, 128 bits, so three operands and no alignment rule for memory ----

    public const int P0 = 0, P66 = 1, PF3 = 2, PF2 = 3;   // the prefix a legacy encoding would have
    public const int M0F = 1, M38 = 2, M3A = 3;           // the opcode map

    private void Vex(int pp, int map, bool w, int reg, int vvvv, int rm, int idx)
    {
        Written++;
        bool r = reg >= 8, x = idx >= 8, b = rm >= 8;
        if (map == M0F && !w && !x && !b) { B(0xC5); B((r ? 0 : 0x80) | (~vvvv & 15) << 3 | pp); }
        else { B(0xC4); B((r ? 0 : 0x80) | (x ? 0 : 0x40) | (b ? 0 : 0x20) | map); B((w ? 0x80 : 0) | (~vvvv & 15) << 3 | pp); }
    }

    /// <summary>op reg, vvvv, rm (registers); vvvv is 0 where the instruction has two operands.</summary>
    public void V(int pp, int map, int op, int reg, int vvvv, int rm, bool w = false) { Vex(pp, map, w, reg, vvvv, rm, 0); B(op); ModRR(reg, rm); }
    /// <summary>op reg, vvvv, [bas + idx + disp] (idx &lt; 0: none).</summary>
    public void VM(int pp, int map, int op, int reg, int vvvv, int bas, int idx, int disp, bool w = false)
    {
        Vex(pp, map, w, reg, vvvv, bas, idx < 0 ? 0 : idx); B(op);
        if (idx >= 0) ModMemIdx(reg, bas, idx, 0, disp); else ModMem(reg, bas, disp);
    }
    public void VI(int pp, int map, int op, int reg, int vvvv, int rm, int imm, bool w = false) { V(pp, map, op, reg, vvvv, rm, w); B(imm); }
    public void VMI(int pp, int map, int op, int reg, int vvvv, int bas, int idx, int disp, int imm, bool w = false) { VM(pp, map, op, reg, vvvv, bas, idx, disp, w); B(imm); }

    /// <summary>ucomiss/ucomisd and the like set the host's flags.</summary>
    public void VFlags(int pp, int map, int op, int reg, int rm) { V(pp, map, op, reg, 0, rm); FlagsDirty = true; }

    /// <summary>op xmm, xmm of the 0F 38 map without a prefix: the SHA extension, which has no VEX form.</summary>
    public void Sse38(int op, int reg, int rm) { Rex(false, reg, 0, rm); B(0x0F); B(0x38); B(op); ModRR(reg, rm); }
    /// <summary>op xmm, xmm, imm8 of the 0F 3A map without a prefix (SHA1RNDS4).</summary>
    public void Sse3A(int op, int reg, int rm, int imm) { Rex(false, reg, 0, rm); B(0x0F); B(0x3A); B(op); ModRR(reg, rm); B(imm); }

    public void VMFlags(int pp, int map, int op, int reg, int bas, int disp) { VM(pp, map, op, reg, 0, bas, -1, disp); FlagsDirty = true; }

    /// <summary>vzeroupper: the upper halves of the YMM registers cleared, and the CPU told that they are.</summary>
    public void Vzeroupper() { Written++; B(0xC5); B(0xF8); B(0x77); }

    public static void Patch32(byte* at, byte* target) => *(int*)at = checked((int)(target - (at + 4)));
    /// <summary>Where the jump whose displacement is at this address goes.</summary>
    public static byte* Target(byte* at) => at + 4 + *(int*)at;
    public void Here8(byte* at) => *at = checked((byte)(sbyte)(P - (at + 1)));
}
