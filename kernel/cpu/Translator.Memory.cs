// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Nunkernel.GuestCpu.Asm;

namespace Nunkernel.GuestCpu;

// System instructions, the atomic and exclusive accesses, and the loads and stores of FP and SIMD registers.
internal unsafe sealed partial class Translator
{
    /// <summary>Loads and stores: what one does to the flags, or that it has no translation.</summary>
    private Fc ClassifyMemory(uint w)
    {
        Fc mem = _soft ? Fc.Clob : Fc.None;
        bool vec = ((w >> 26) & 1) != 0, load = ((w >> 22) & 1) != 0;
        uint cls = (w >> 28) & 3, size = w >> 30;
        if (cls == 0)
        {
            if (vec) return ClassifyStruct(w);
            if (((w >> 24) & 1) != 0) return Fc.Unknown;
            bool o2 = ((w >> 23) & 1) != 0, o1 = ((w >> 21) & 1) != 0, o0 = ((w >> 15) & 1) != 0;
            uint rs = (w >> 16) & 31, rt2 = (w >> 10) & 31;
            if (o2)
            {
                if (o1) return rt2 == 31 ? Fc.Clob : Fc.Unknown;               // CAS
                return o0 && rs == 31 && rt2 == 31 ? Fc.Clob : Fc.Unknown;     // LDAR, STLR
            }
            if (o1) return Fc.Unknown;                                        // LDXP, STXP, CASP
            return rt2 == 31 && (!load || rs == 31) ? Fc.Clob : Fc.Unknown;    // LDXR, STXR
        }
        if (cls == 1)
        {
            if (((w >> 24) & 1) != 0) return Fc.Unknown;
            return vec && size == 3 ? Fc.Unknown : mem;
        }
        if (cls == 2)
        {
            if (size == 3) return Fc.Unknown;
            if (vec) return mem;
            if (size == 1 && (!load || ((w >> 23) & 3) == 0)) return Fc.Unknown; // LDPSW only, and not without allocation
            return mem;
        }
        uint opc = (w >> 22) & 3;
        if (((w >> 24) & 1) == 0 && ((w >> 21) & 1) != 0)
        {
            uint low = (w >> 10) & 3;
            if (low == 0)
            {
                if (vec) return Fc.Unknown;
                if ((w & 0x3FFFFC00) == 0x38BFC000) return Fc.Clob;            // LDAPR
                return ((w >> 15) & 1) == 0 || ((w >> 12) & 7) == 0 ? Fc.Clob : Fc.Unknown; // LD<op>, SWP
            }
            if (low != 2 || ((w >> 14) & 1) == 0) return Fc.Unknown;          // a register offset, or nothing here
        }
        if (vec ? (opc & 2) != 0 && size != 0 : opc == 3 && size >= 2) return Fc.Unknown;
        if (((w >> 24) & 1) == 0 && ((w >> 21) & 1) == 0)
        {
            uint mode = (w >> 10) & 3;
            if (vec && mode == 2) return Fc.Unknown;
            if (!vec && size == 3 && opc == 2 && mode != 0) return Fc.Unknown; // PRFM has no index forms
        }
        return mem;
    }

    // ---- helpers ----

    /// <summary>RAX = Xn or SP, plus a displacement.</summary>
    private void BaseToRax(int rn, int disp = 0)
    {
        int b = Src(rn, RAX);
        if (b != RAX || disp != 0) a.Lea(true, RAX, b, disp);
    }

    /// <summary>RAX = a guest address; gives the host operand (base and index) of the bytes there. See <see cref="Probe"/> for a miss.</summary>
    private (int Bas, int Idx) Access(int bytes, bool write, ulong pc)
    {
        if (!_soft) return (R15, RAX);
        Probe(bytes, write, pc);
        return (RAX, -1);
    }

    /// <summary>As <see cref="Access"/>, with the host address in RAX.</summary>
    private void AccessToRax(int bytes, bool write, ulong pc)
    {
        if (_soft) Probe(bytes, write, pc);
        else a.LeaIdx(true, RAX, R15, RAX, 0, 0);
    }

    /// <summary>The instruction at pc is the interpreter's when the condition holds. Nothing of it may have happened yet.</summary>
    private void HandBackIf(int cc, ulong pc) => HandBackJump(a.Jcc(cc), pc);

    /// <summary>
    /// As <see cref="HandBackIf"/>, for a jump made already. The interpreter reads NZCV from the register file, so
    /// if the flags are in the host's alone here (which the jump then must not have changed), they are stored on the way.
    /// </summary>
    private void HandBackJump(byte* jump, ulong pc)
    {
        bool store = _hostFlags && !a.FlagsDirty && !_memFlags;
        _handBacks.Add(((nint)jump, (_segmentEnd + 1 - _index) << 8 | (store ? 1 : 0), pc));
    }

    /// <summary>RAX = a guest address that must be a multiple of bytes: otherwise the instruction raises an event, which is the interpreter's to make.</summary>
    private void RequireAligned(int bytes, ulong pc)
    {
        if (bytes == 1) return;
        a.TestAl(bytes - 1);
        HandBackIf(CcNE, pc);
    }

    private void SetReg(int g, int h, bool w = true)
    {
        if (g == 31) return;
        if (_map[g] >= 0) a.MovRR(w, _map[g], h);
        else { if (!w) a.MovRR(false, h, h); a.MovMR(true, R14, CpuEngine.Reg(g), h); }
    }

    // ---- system ----

    private void SystemOp(uint w, ulong pc)
    {
        int rt = (int)w & 31;
        if ((w & 0xFFDFFFE0) == 0xD51BD040)
        {
            if (((w >> 21) & 1) != 0)
            {
                if (rt == 31) return;
                int d = Dst(rt, RAX);
                a.MovRM(true, d, R14, CpuEngine.OffTpidr);
                Commit(rt, d);
            }
            else a.MovMR(true, R14, CpuEngine.OffTpidr, SrcZ(rt, RAX));
        }
        else if ((w & 0xFFFFFFE0) == 0xD50B7420)
        {
            // DC ZVA: the 64 bytes around the address, which no page boundary divides
            int t = SrcZ(rt, RAX);
            if (t != RAX) a.MovRR(true, RAX, t);
            a.AluI(AND, true, RAX, -64);
            var (bas, idx) = Access(64, true, pc);
            a.V(P66, M0F, 0xEF, 0, 0, 0);
            for (int i = 0; i < 4; i++) a.VM(PF3, M0F, 0x7F, 0, 0, bas, idx, 16 * i);
        }
        else if ((w & 0xFFFFFFE0) is 0xD50B7A20 or 0xD50B7B20 or 0xD50B7E20)
        {
            // No cache to clean, but the address must be one the guest may read
            if (!_soft) return;
            int t = SrcZ(rt, RAX);
            if (t != RAX) a.MovRR(true, RAX, t);
            Probe(1, false, pc);
        }
        else if ((w & 0xFFFFFFE0) == 0xD53B4400)
        {
            if (rt == 31) return;
            int d = Dst(rt, RAX);
            a.MovRM(false, d, R14, CpuEngine.OffFpcr);
            Commit(rt, d);
        }
        else if ((w & 0xFFFFFFE0) is 0xD53B00E0 or 0xD53B0020)
        {
            // What kwemu's CPU says of itself: DC ZVA of 64 bytes; cache lines of 64 bytes, IC IVAU needed
            if (rt == 31) return;
            int d = Dst(rt, RAX);
            a.MovRI(d, (w & 0xFFFFFFE0) == 0xD53B00E0 ? 4UL : 0x8444C004UL);
            Commit(rt, d);
        }
        else if ((w & 0xFFFFFFE0) == 0xD53B4200)
        {
            // MRS of NZCV: the host's flags are the guest's as after a compare (CF is not C), taken by LAHF and SETO
            EnsureFlags(pc);
            a.Lahf(); a.SetoAl();
            a.MovRR(false, RCX, RAX);
            a.Shift(SHR, false, RCX, 8);
            a.MovRR(false, RDX, RCX);
            a.AluI(AND, false, RDX, 0xC0);   // N and Z
            a.Shift(SHL, false, RDX, 24);
            a.AluI(XOR, false, RCX, 1);      // C
            a.AluI(AND, false, RCX, 1);
            a.Shift(SHL, false, RCX, 29);
            a.Alu(OR, false, RDX, RCX);
            a.AluI(AND, false, RAX, 1);      // V
            a.Shift(SHL, false, RAX, 28);
            a.Alu(OR, false, RDX, RAX);
            SetReg(rt, RDX, w: false);
        }
        else if ((w & 0xFFFFFFE0) == 0xD51B4200)
        {
            // MSR of NZCV: into the stored form (CpuEngine.FlagsFromNzcv), which is where the next reader finds it
            int t = SrcZ(rt, RAX);
            if (t != RAX) a.MovRR(false, RAX, t);
            a.Shift(SHR, false, RAX, 28);
            a.MovRR(false, RCX, RAX);
            a.AluI(AND, false, RCX, 1);      // V, in AL's place
            a.MovRR(false, RDX, RAX);
            a.Shift(SHR, false, RDX, 2);
            a.Shift(SHL, false, RDX, 14);    // N and Z, where AH has SF and ZF
            a.Shift(SHR, false, RAX, 1);
            a.AluI(AND, false, RAX, 1);
            a.AluI(XOR, false, RAX, 1);      // CF is not C
            a.Shift(SHL, false, RAX, 8);
            a.Alu(OR, false, RAX, RDX);
            a.Alu(OR, false, RAX, RCX);
            a.AluI(OR, false, RAX, 0x200);
            a.MovM16R(R13, CpuEngine.SFlags, RAX);
            _hostFlags = false; _memFlags = true;
        }
        else if ((w & 0xFFFFFFE0) == 0xD53B4420)
        {
            // MRS of FPSR: with the flags that generated code has raised since it was entered, which are the host's
            a.Stmxcsr(R13, CpuEngine.SMxcsr);
            a.MovRM(false, RAX, R13, CpuEngine.SMxcsr);
            a.MovRR(false, RCX, RAX);
            a.AluI(AND, false, RCX, 1);
            a.Shift(SHR, false, RAX, 1);
            a.AluI(AND, false, RAX, 0x1E);
            a.Alu(OR, false, RAX, RCX);
            a.AluMR(OR, false, R14, CpuEngine.OffFpsr, RAX);
            if (rt == 31) return;
            int d = Dst(rt, RAX);
            a.MovRM(false, d, R14, CpuEngine.OffFpsr);
            Commit(rt, d);
        }
        else if ((w & 0xFFFFFFE0) == 0xD51B4420)
        {
            // MSR of FPSR: its flags, and none of the host's from before
            int t = SrcZ(rt, RAX);
            if (t != RAX) a.MovRR(false, RAX, t);
            a.AluI(AND, false, RAX, CpuEngine.FpsrMask);
            a.MovMR(false, R14, CpuEngine.OffFpsr, RAX);
            a.Ldmxcsr(R13, CpuEngine.SMxcsrClean);
        }
        else if ((w & 0xFFFFFFE0) == 0xD51B4400)
        {
            // MSR of FPCR. The block's FP instructions look at it again: anything but 0 makes them the interpreter's
            int t = SrcZ(rt, RAX);
            if (t != RAX) a.MovRR(false, RAX, t);
            a.AluI(AND, false, RAX, CpuEngine.FpcrMask);
            a.MovMR(false, R14, CpuEngine.OffFpcr, RAX);
            _fpcrChecked = false;
        }
        else if (_shared && (w & 0xFFFFF01F) == 0xD503301F && (((w >> 5) & 7) == 4 || (((w >> 5) & 7) == 5 && ((w >> 8) & 3) is not (1 or 2))))
        {
            // DSB, and DMB but for the kinds that order loads before what follows, or stores before stores, which x64
            // does by itself: a store may not pass a later load. An exchange with memory is that barrier, and
            // leaves the flags.
            a.Xchg(3, R13, CpuEngine.SBarrier, RAX);
        }
        // else a hint or a barrier: nothing (one CPU)
    }

    // ---- atomics. For one CPU an instruction is atomic because nothing runs between its parts; with several
    // (_shared) it is one locked instruction of the host, or a loop around a compare-and-swap. A store-exclusive
    // then is a compare-and-swap against what its load-exclusive read: it fails when another CPU changed the bytes,
    // but not when they changed and changed back, as in kwemu and QEMU. Loads need nothing more than x64 gives,
    // and the store of STLR is an exchange, so that no later load passes it. ----

    private void Exclusive(uint w, ulong pc)
    {
        int size = (int)(w >> 30), bytes = 1 << size, rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        bool load = ((w >> 22) & 1) != 0;
        if (((w >> 23) & 1) != 0)
        {
            if (((w >> 21) & 1) != 0) { Cas(w, pc); return; }
            // LDAR, STLR
            BaseToRax(rn);
            RequireAligned(bytes, pc);
            if (!load && _shared)
            {
                AccessToRax(bytes, true, pc);
                int t = SrcZ(rt, RCX);
                if (t != RCX) a.MovRR(true, RCX, t);
                a.Xchg(size, RAX, 0, RCX);
                return;
            }
            var (bas, idx) = Access(bytes, !load, pc);
            if (load) { int d = DstZ(rt, RCX); a.Load(size, false, false, d, bas, idx, 0); CommitZ(rt, d); }
            else a.Store(size, SrcZ(rt, RCX), bas, idx, 0);
            return;
        }
        BaseToRax(rn);
        RequireAligned(bytes, pc);
        if (load)
        {
            // LDXR opens the monitor on these bytes. It is open before the access: the interpreter, should it make
            // the access for the engine, has then left the engine's monitor as its own.
            a.MovMR(true, R13, CpuEngine.SExclAddr, RAX);
            a.MovMI32(false, R13, CpuEngine.SExclSize, bytes);
            var (bas, idx) = Access(bytes, false, pc);
            int d = DstZ(rt, RCX);
            a.Load(size, false, false, d, bas, idx, 0);
            if (_shared) a.MovMR(true, R13, CpuEngine.SExclValue, d); // what the store-exclusive must still find
            CommitZ(rt, d);
            return;
        }
        // STXR stores if the monitor is open on exactly these bytes, and closes it either way
        a.CmpRM(true, RAX, R13, CpuEngine.SExclAddr);
        byte* other = a.Jcc(CcNE);
        a.AluMI(CMP, false, R13, CpuEngine.SExclSize, bytes);
        byte* otherSize = a.Jcc(CcNE);
        if (_shared)
        {
            AccessToRax(bytes, true, pc);
            a.MovRR(true, RDX, RAX);
            a.MovRM(true, RAX, R13, CpuEngine.SExclValue);
            a.LockCmpxchg(size, RDX, SrcZ(rt, RCX));
            a.Setcc(CcNE, RCX);
            a.Movzx8(RCX, RCX);
        }
        else
        {
            var (bas, idx) = Access(bytes, true, pc);
            a.Store(size, SrcZ(rt, RCX), bas, idx, 0);
            a.MovRI(RCX, 0);
        }
        byte* done = a.Jmp8();
        Patch32(other, a.P); Patch32(otherSize, a.P);
        a.MovRI(RCX, 1);
        a.Here8(done);
        a.MovMI64(R13, CpuEngine.SExclAddr, -1);
        SetReg(rs, RCX);
    }

    private void Cas(uint w, ulong pc)
    {
        int size = (int)(w >> 30), rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        BaseToRax(rn);
        RequireAligned(1 << size, pc);
        AccessToRax(1 << size, true, pc);
        if (_shared)
        {
            a.MovRR(true, RDX, RAX);
            int expected = SrcZ(rs, RAX);
            if (expected != RAX) a.MovRR(true, RAX, expected);
            a.LockCmpxchg(size, RDX, SrcZ(rt, RCX));
            // What was there, as the access's width of it, also when the compare passed
            if (size == 0) a.Movzx8(RAX, RAX); else if (size == 1) a.Movzx16(RAX, RAX); else if (size == 2) a.MovRR(false, RAX, RAX);
            SetReg(rs, RAX);
            return;
        }
        a.Load(size, false, false, RDX, RAX, -1, 0);
        int s = SrcZ(rs, RCX);
        if (size >= 2) a.Alu(CMP, size == 3, RDX, s);
        else
        {
            if (s != RCX) a.MovRR(false, RCX, s);
            a.Alu(XOR, false, RCX, RDX);
            a.Shift(SHL, false, RCX, size == 0 ? 24 : 16);
        }
        byte* differs = a.Jcc8(CcNE);
        a.Store(size, SrcZ(rt, RCX), RAX, -1, 0);
        a.Here8(differs);
        SetReg(rs, RDX); // what was there, also when the compare passed
    }

    private void AtomicOp(uint w, ulong pc)
    {
        int size = (int)(w >> 30), rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        if ((w & 0x3FFFFC00) == 0x38BFC000)
        {
            // LDAPR: a load-acquire
            BaseToRax(rn);
            RequireAligned(1 << size, pc);
            var (bas, idx) = Access(1 << size, false, pc);
            int d = DstZ(rt, RCX);
            a.Load(size, false, false, d, bas, idx, 0);
            CommitZ(rt, d);
            return;
        }
        int op = ((w >> 15) & 1) != 0 ? 8 : (int)(w >> 12) & 7;
        BaseToRax(rn);
        RequireAligned(1 << size, pc);
        AccessToRax(1 << size, true, pc);
        if (_shared)
        {
            SharedAtomicOp(op, size, rs, rt);
            return;
        }
        a.Load(size, false, false, RDX, RAX, -1, 0);
        int s = SrcZ(rs, RCX);
        if (s != RCX) a.MovRR(true, RCX, s);
        switch (op)
        {
            case 0: a.Alu(ADD, true, RCX, RDX); break;
            case 1: a.Not(true, RCX); a.Alu(AND, true, RCX, RDX); break;
            case 2: a.Alu(XOR, true, RCX, RDX); break;
            case 3: a.Alu(OR, true, RCX, RDX); break;
            case 8: break;
            default:
                // The larger or the smaller of the two at the access's width: what is there, unless the register wins
                a.CmpMR(size, RAX, RCX);
                a.Cmov(op switch { 4 => CcG, 5 => CcL, 6 => CcA, _ => CcB }, true, RCX, RDX);
                break;
        }
        a.Store(size, RCX, RAX, -1, 0);
        SetReg(rt, RDX);
    }

    /// <summary>RAX = the host address of an atomic memory operation's bytes, which other CPUs may access too.</summary>
    private void SharedAtomicOp(int op, int size, int rs, int rt)
    {
        void Operand()
        {
            int s = SrcZ(rs, RCX);
            if (s != RCX) a.MovRR(true, RCX, s);
        }
        void Narrow(int r)
        {
            if (size == 0) a.Movzx8(r, r); else if (size == 1) a.Movzx16(r, r);
        }

        if (op is 0 or 8)
        {
            // LDADD, SWP: the host has the instruction
            Operand();
            if (op == 0) a.LockXadd(size, RAX, RCX); else a.Xchg(size, RAX, 0, RCX);
            Narrow(RCX);
            SetReg(rt, RCX, size == 3);
            return;
        }
        // The others: what is there (RAX), what to store for it (RCX), and again if it is no longer there
        a.MovRR(true, RDX, RAX);
        a.Load(size, false, false, RAX, RDX, -1, 0);
        byte* again = a.P;
        Operand();
        switch (op)
        {
            case 1: a.Not(true, RCX); a.Alu(AND, true, RCX, RAX); break;
            case 2: a.Alu(XOR, true, RCX, RAX); break;
            case 3: a.Alu(OR, true, RCX, RAX); break;
            default:
                // The larger or the smaller of the two at the access's width: what is there, unless the register wins
                a.CmpRR(size, RAX, RCX);
                a.Cmov(op switch { 4 => CcG, 5 => CcL, 6 => CcA, _ => CcB }, true, RCX, RAX);
                break;
        }
        a.LockCmpxchg(size, RDX, RCX);
        byte* retry = a.Jcc8(CcNE);
        *retry = unchecked((byte)checked((sbyte)(again - (retry + 1))));
        SetReg(rt, RAX); // (never more than the access's width: the load and the failed exchanges leave the rest zero)
    }

    // ---- FP and SIMD registers: they live in the register file, and XMM0 carries what moves ----

    /// <summary>V[t] = the 1 &lt;&lt; scale bytes at the operand, the rest of the register zero.</summary>
    private void VLoad(int scale, int t, int bas, int idx, int disp, int scratch = RCX)
    {
        switch (scale)
        {
            case 0 or 1:
                a.Load(scale, false, false, scratch, bas, idx, disp);
                a.V(P66, M0F, 0x6E, 0, 0, scratch);                    // vmovd xmm0, r32
                break;
            case 2: a.VM(P66, M0F, 0x6E, 0, 0, bas, idx, disp); break; // vmovd xmm0, [m]
            case 3: a.VM(PF3, M0F, 0x7E, 0, 0, bas, idx, disp); break; // vmovq xmm0, [m]
            default: a.VM(PF3, M0F, 0x6F, 0, 0, bas, idx, disp); break; // vmovdqu xmm0, [m]
        }
        a.VM(PF3, M0F, 0x7F, 0, 0, R14, -1, CpuEngine.Vreg(t));
    }

    /// <summary>The low 1 &lt;&lt; scale bytes of V[t] to the operand.</summary>
    private void VStore(int scale, int t, int bas, int idx, int disp, int scratch = RCX)
    {
        if (scale <= 3)
        {
            a.MovRM(scale == 3, scratch, R14, CpuEngine.Vreg(t));
            a.Store(scale, scratch, bas, idx, disp);
            return;
        }
        a.VM(PF3, M0F, 0x6F, 0, 0, R14, -1, CpuEngine.Vreg(t));
        a.VM(PF3, M0F, 0x7F, 0, 0, bas, idx, disp);
    }

    /// <summary>
    /// The address of a single-register load or store into RAX. Returns what to add to the base register once the
    /// access is made (pre- and post-index), or null.
    /// </summary>
    private int? SingleAddress(uint w, int scale)
    {
        int rn = (int)(w >> 5) & 31;
        int b = Src(rn, RAX);
        if (((w >> 24) & 1) != 0)
        {
            int disp = (int)((w >> 10) & 0xFFF) << scale;
            if (b != RAX || disp != 0) a.Lea(true, RAX, b, disp);
            return null;
        }
        if (((w >> 21) & 1) != 0)
        {
            int rm = (int)(w >> 16) & 31, option = (int)(w >> 13) & 7, shift = ((w >> 12) & 1) != 0 ? scale : 0;
            int m = SrcZ(rm, RCX);
            if (option == 2) { a.MovRR(false, RCX, m); m = RCX; }
            else if (option == 6) { a.Movsxd(RCX, m); m = RCX; }
            if (shift <= 3) a.LeaIdx(true, RAX, b, m, shift, 0);
            else
            {
                if (m != RCX) a.MovRR(true, RCX, m);
                a.Shift(SHL, true, RCX, shift);
                a.LeaIdx(true, RAX, b, RCX, 0, 0);
            }
            return null;
        }
        int imm = (int)Sext((w >> 12) & 0x1FF, 9), mode = (int)(w >> 10) & 3;
        int acc = mode == 1 ? 0 : imm;
        if (b != RAX || acc != 0) a.Lea(true, RAX, b, acc);
        return mode is 1 or 3 ? imm : null;
    }

    private void WriteBack(int rn, int? by)
    {
        if (by is not int disp) return;
        int b = Src(rn, RAX);
        a.Lea(true, b, b, disp);
        Commit(rn, b);
    }

    private void VecLoadStore(uint w, ulong pc)
    {
        uint cls = (w >> 28) & 3;
        int rt = (int)w & 31, rn = (int)(w >> 5) & 31;
        bool load = ((w >> 22) & 1) != 0;
        if (cls == 1)
        {
            int scale = 2 + (int)(w >> 30);
            a.MovRI(RAX, pc + (ulong)(Sext((w >> 5) & 0x7FFFF, 19) << 2));
            var (bas, idx) = Access(1 << scale, false, pc);
            VLoad(scale, rt, bas, idx, 0);
            return;
        }
        if (cls == 2)
        {
            int scale = 2 + (int)(w >> 30), bytes = 1 << scale, mode = (int)(w >> 23) & 3, rt2 = (int)(w >> 10) & 31;
            int disp = (int)Sext((w >> 15) & 0x7F, 7) << scale;
            BaseToRax(rn, mode == 1 ? 0 : disp);
            if (!_soft)
            {
                One(rt, R15, RAX, 0); One(rt2, R15, RAX, bytes);
                WriteBack(rn, mode is 1 or 3 ? disp : null);
                return;
            }
            byte* miss = Probe(2 * bytes, !load, pc, ownMiss: true);
            One(rt, RAX, -1, 0); One(rt2, RAX, -1, bytes);
            byte* back = a.P;
            WriteBack(rn, mode is 1 or 3 ? disp : null);
            // No entry for both at once (RAX is still the guest address): each is looked up, the second first, so
            // that nothing is loaded or stored before both are there.
            byte* hot = ToCold();
            Patch32(miss, a.P);
            a.MovMR(true, R13, CpuEngine.SScratch, RAX);
            a.Lea(true, RAX, RAX, bytes);
            Probe(bytes, !load, pc);
            a.MovMR(true, R13, CpuEngine.SScratch + 8, RAX);
            a.MovRM(true, RAX, R13, CpuEngine.SScratch);
            Probe(bytes, !load, pc);
            One(rt, RAX, -1, 0);
            a.MovRM(true, RAX, R13, CpuEngine.SScratch + 8);
            One(rt2, RAX, -1, 0);
            a.JmpTo(back);
            ToHot(hot);
            return;

            void One(int t, int bas, int idx, int at)
            {
                if (load) VLoad(scale, t, bas, idx, at); else VStore(scale, t, bas, idx, at);
            }
        }
        {
            int scale = ((w >> 23) & 1) != 0 ? 4 : (int)(w >> 30);
            int? writeBack = SingleAddress(w, scale);
            var (bas, idx) = Access(1 << scale, !load, pc);
            if (load) VLoad(scale, rt, bas, idx, 0); else VStore(scale, rt, bas, idx, 0);
            WriteBack(rn, writeBack);
        }
    }

    // ---- AdvSIMD structures: whole registers one after the other (LD1, ST1) or their elements in turn (LD2.. ST4) ----

    private static Fc StructKind(uint w, out int regs, out bool inTurn)
    {
        regs = 0; inTurn = false;
        // 0 Q 0011000 L 000000 opcode size Rn Rt, and with a post-index 0 Q 0011001 L 0 Rm opcode size Rn Rt
        if ((w & 0xBF800000) != 0x0C000000 && (w & 0xBFA00000) != 0x0C800000) return Fc.Unknown;
        if ((w & 0xBF800000) == 0x0C000000 && ((w >> 16) & 0x3F) != 0) return Fc.Unknown;
        switch ((w >> 12) & 15)
        {
            case 7: regs = 1; break;
            case 10: regs = 2; break;
            case 6: regs = 3; break;
            case 2: regs = 4; break;
            case 8: regs = 2; inTurn = true; break;
            case 4: regs = 3; inTurn = true; break;
            case 0: regs = 4; inTurn = true; break;
            default: return Fc.Unknown;
        }
        // (in turn, a register of one element is no encoding)
        return inTurn && ((w >> 10) & 3) == 3 && ((w >> 30) & 1) == 0 ? Fc.Unknown : Fc.Clob;
    }

    private Fc ClassifyStruct(uint w) => (w & 0xBF000000) == 0x0D000000 ? SingleStruct(w, 0, emit: false) : StructKind(w, out _, out _);

    /// <summary>
    /// LD1.. LD4 and ST1.. ST4 of one element: the element of one register, or the same element of up to four in a
    /// row; and LD1R, which fills the register with what it loads.
    /// </summary>
    private Fc SingleStruct(uint w, ulong pc, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, post = ((w >> 23) & 1) != 0, load = ((w >> 22) & 1) != 0;
        int rm = (int)(w >> 16) & 31, opcode = (int)(w >> 13) & 7, s = (int)(w >> 12) & 1, size = (int)(w >> 10) & 3;
        int rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        if (!post && rm != 0) return Fc.Unknown;
        int regs = ((opcode & 1) << 1 | (int)(w >> 21) & 1) + 1;
        int scale, index = 0;
        bool replicate = false;
        switch (opcode >> 1)
        {
            case 0: scale = 0; index = (q ? 8 : 0) | s << 2 | size; break;
            case 1 when (size & 1) == 0: scale = 1; index = (q ? 4 : 0) | s << 1 | size >> 1; break;
            case 2 when size == 0: scale = 2; index = (q ? 2 : 0) | s; break;
            case 2 when size == 1 && s == 0: scale = 3; index = q ? 1 : 0; break;
            case 3 when load && s == 0 && regs == 1: scale = size; replicate = true; break;
            default: return Fc.Unknown;
        }
        if (!emit) return Fc.Clob;
        BaseToRax(rn);
        var (bas, idx) = Access(regs << scale, !load, pc);
        if (replicate)
        {
            a.VM(P66, M38, scale switch { 0 => 0x78, 1 => 0x79, 2 => 0x58, _ => 0x59 }, X0, 0, bas, idx, 0);
            StQ(rt, X0, q);
        }
        else
        {
            for (int r = 0; r < regs; r++)
            {
                int element = CpuEngine.Vreg((rt + r) & 31) + (index << scale);
                if (load) { a.Load(scale, false, false, RCX, bas, idx, r << scale); a.Store(scale, RCX, R14, -1, element); }
                else { a.Load(scale, false, false, RCX, R14, -1, element); a.Store(scale, RCX, bas, idx, r << scale); }
            }
        }
        if (post)
        {
            int b = Src(rn, RAX);
            if (rm == 31) a.Lea(true, b, b, regs << scale);
            else a.LeaIdx(true, b, b, Src(rm, RCX), 0, 0);
            Commit(rn, b);
        }
        return Fc.Clob;
    }

    private void VecStruct(uint w, ulong pc)
    {
        if ((w & 0xBF000000) == 0x0D000000) { SingleStruct(w, pc, emit: true); return; }
        StructKind(w, out int regs, out bool inTurn);
        bool q = ((w >> 30) & 1) != 0, load = ((w >> 22) & 1) != 0, post = ((w >> 23) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        int scale = q ? 4 : 3, each = 1 << scale, total = regs * each;
        BaseToRax(rn);
        var (bas, idx) = Access(total, !load, pc);
        if (inTurn) InTurn(load, q, (int)(w >> 10) & 3, regs, rt, bas, idx);
        else
        {
            for (int i = 0; i < regs; i++)
            {
                int t = (rt + i) & 31;
                if (load) VLoad(scale, t, bas, idx, i * each); else VStore(scale, t, bas, idx, i * each);
            }
        }
        if (!post) return;
        int b = Src(rn, RAX);
        if (rm == 31) a.Lea(true, b, b, total);
        else a.LeaIdx(true, b, b, Src(rm, RCX), 0, 0);
        Commit(rn, b);
    }

    /// <summary>
    /// LD2.. LD4 and ST2.. ST4: memory has the first element of every register, then the second of every one, and
    /// so on. For two and for four whole registers that is the host's unpacking: a store interleaves the registers
    /// (for four, pairs of them and then the pairs), a load first gathers each register's elements within every
    /// 16 bytes by a shuffle, and then the gathered parts are whole elements of 64 (two) or 32 bits (four) to
    /// unpack. Three registers, and halves of registers, go element by element.
    /// </summary>
    private void InTurn(bool load, bool q, int size, int regs, int rt, int bas, int idx)
    {
        int T(int r) => (rt + r) & 31;
        void FromMemory(int x, int at) => a.VM(PF3, M0F, 0x6F, x, 0, bas, idx, at);
        void ToMemory(int x, int at) => a.VM(PF3, M0F, 0x7F, x, 0, bas, idx, at);

        if (q && regs == 2 && load)
        {
            FromMemory(X0, 0); FromMemory(X1, 16);
            if (size < 3)
            {
                // the even elements below, the odd ones above
                var (low, high) = size switch
                {
                    0 => (0x0E0C0A0806040200UL, 0x0F0D0B0907050301UL),
                    1 => (0x0D0C090805040100UL, 0x0F0E0B0A07060302UL),
                    _ => (0x0B0A090803020100UL, 0x0F0E0D0C07060504UL),
                };
                OpC(P66, M38, 0x00, X0, X0, low, high);
                OpC(P66, M38, 0x00, X1, X1, low, high);
            }
            a.V(P66, M0F, 0x6C, X2, X0, X1);
            a.V(P66, M0F, 0x6D, X0, X0, X1);
            St(T(0), X2); St(T(1), X0);
            return;
        }
        if (q && regs == 2)
        {
            Ld(X0, T(0));
            Tab(s_unpckl[size], X1, X0, T(1));
            Tab(s_unpckh[size], X0, X0, T(1));
            ToMemory(X1, 0); ToMemory(X0, 16);
            return;
        }
        if (q && regs == 4 && load)
        {
            for (int r = 0; r < 4; r++) FromMemory(r, r * 16);
            if (size == 3)
            {
                a.V(P66, M0F, 0x6C, X4, X0, X2); a.V(P66, M0F, 0x6D, X0, X0, X2);
                a.V(P66, M0F, 0x6C, X2, X1, X3); a.V(P66, M0F, 0x6D, X1, X1, X3);
                St(T(0), X4); St(T(1), X0); St(T(2), X2); St(T(3), X1);
                return;
            }
            if (size < 2)
            {
                // each register's four bytes (two words) of these 16 together
                var (low, high) = size == 0 ? (0x0D0905010C080400UL, 0x0F0B07030E0A0602UL) : (0x0B0A030209080100UL, 0x0F0E07060D0C0504UL);
                for (int r = 0; r < 4; r++) OpC(P66, M38, 0x00, r, r, low, high);
            }
            // four rows of four: the columns
            a.V(P66, M0F, 0x62, X4, X0, X1); a.V(P66, M0F, 0x6A, X0, X0, X1);
            a.V(P66, M0F, 0x62, X5, X2, X3); a.V(P66, M0F, 0x6A, X2, X2, X3);
            a.V(P66, M0F, 0x6C, X1, X4, X5); a.V(P66, M0F, 0x6D, X4, X4, X5);
            a.V(P66, M0F, 0x6C, X3, X0, X2); a.V(P66, M0F, 0x6D, X0, X0, X2);
            St(T(0), X1); St(T(1), X4); St(T(2), X3); St(T(3), X0);
            return;
        }
        if (q && regs == 4)
        {
            Ld(X0, T(0)); Tab(s_unpckl[size], X1, X0, T(1)); Tab(s_unpckh[size], X0, X0, T(1));
            Ld(X2, T(2)); Tab(s_unpckl[size], X3, X2, T(3)); Tab(s_unpckh[size], X2, X2, T(3));
            if (size == 3) { ToMemory(X1, 0); ToMemory(X3, 16); ToMemory(X0, 32); ToMemory(X2, 48); return; }
            TabR(s_unpckl[size + 1], X4, X1, X3); ToMemory(X4, 0);
            TabR(s_unpckh[size + 1], X1, X1, X3); ToMemory(X1, 16);
            TabR(s_unpckl[size + 1], X4, X0, X2); ToMemory(X4, 32);
            TabR(s_unpckh[size + 1], X0, X0, X2); ToMemory(X0, 48);
            return;
        }

        int elements = (q ? 16 : 8) >> size;
        for (int e = 0; e < elements; e++)
        {
            for (int r = 0; r < regs; r++)
            {
                int inMemory = (e * regs + r) << size, inRegister = Vr(T(r)) + (e << size);
                if (load) { a.Load(size, false, false, RCX, bas, idx, inMemory); a.Store(size, RCX, R14, -1, inRegister); }
                else { a.Load(size, false, false, RCX, R14, -1, inRegister); a.Store(size, RCX, bas, idx, inMemory); }
            }
        }
        if (load && !q) for (int r = 0; r < regs; r++) a.MovMI64(R14, Vr(T(r)) + 8, 0);
    }
}
