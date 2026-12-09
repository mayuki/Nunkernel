using static Nunkernel.GuestCpu.Asm;

namespace Nunkernel.GuestCpu;

// Scalar floating point. The registers are in the register file; XMM0..XMM3 carry what an instruction works on.
//
// x64 and A64 agree on IEEE 754 arithmetic where no NaN is involved and FPCR is zero (round to nearest, no flushing,
// no default NaN): so generated code checks FPCR once a block, and an operation whose result is a NaN hands the
// instruction back to the interpreter, which knows A64's rules for those. (A conversion to an integer that cannot
// hold the value does not: a guest's JIT makes many, and A64's result is simple.) The cumulative exception flags
// come from the host's MXCSR (CpuEngine.Run).
internal unsafe sealed partial class Translator
{
    private const int X0 = 0, X1 = 1, X2 = 2, X3 = 3;

    private bool _fpcrChecked;
    private readonly bool _fma = System.Runtime.Intrinsics.X86.Fma.IsSupported;
    private readonly bool _avx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported;
    private readonly bool _bmi2 = System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported && Environment.GetEnvironmentVariable("NUNKERNEL_CPU_BMI2") != "0";
    private readonly bool _aes = System.Runtime.Intrinsics.X86.Aes.IsSupported;
    private readonly bool _clmul = System.Runtime.Intrinsics.X86.Pclmulqdq.IsSupported;
    private readonly bool _sha = System.Runtime.Intrinsics.X86.X86Base.IsSupported && (System.Runtime.Intrinsics.X86.X86Base.CpuId(7, 0).Ebx & 1 << 29) != 0;

    private static int Vr(int n) => CpuEngine.Vreg(n);

    /// <summary>vmovdqu x, V[n]</summary>
    private void Ld(int x, int n) => a.VM(PF3, M0F, 0x6F, x, 0, R14, -1, Vr(n));
    /// <summary>vmovdqu V[n], x</summary>
    private void St(int n, int x) => a.VM(PF3, M0F, 0x7F, x, 0, R14, -1, Vr(n));
    /// <summary>x = the low 64 or 32 bits of V[n] (at a byte offset), the rest zero.</summary>
    private void LdLow(int x, int n, bool dbl, int at = 0)
    {
        if (dbl) a.VM(PF3, M0F, 0x7E, x, 0, R14, -1, Vr(n) + at); else a.VM(P66, M0F, 0x6E, x, 0, R14, -1, Vr(n) + at);
    }
    /// <summary>op dst, src, V[n]</summary>
    private void Op(int pp, int map, int op, int dst, int src, int n, bool w = false) => a.VM(pp, map, op, dst, src, R14, -1, Vr(n), w);
    /// <summary>op dst, src, a 16-byte constant</summary>
    private void OpC(int pp, int map, int op, int dst, int src, ulong low, ulong high) => a.VM(pp, map, op, dst, src, R13, -1, _e.Constant(low, high));
    private void Zero(int x) => a.V(P66, M0F, 0xEF, x, x, x);
    private void Ones(int x) => a.V(P66, M0F, 0x76, x, x, x);
    /// <summary>vmovq x, x: the upper half becomes zero.</summary>
    private void Low64(int x) => a.V(PF3, M0F, 0x7E, x, 0, x);
    private void StQ(int d, int x, bool q) { if (!q) Low64(x); St(d, x); }
    /// <summary>x = a general register's 64 or 32 bits, the rest zero.</summary>
    private void FromGpr(int x, int h, bool w64) => a.V(P66, M0F, 0x6E, x, 0, h, w64);

    /// <summary>The block's FP instructions assume FPCR = 0; anything else makes this instruction the interpreter's. Reads no flags.</summary>
    private void GuardFpcr(ulong pc)
    {
        if (_fpcrChecked) return;
        _fpcrChecked = true;
        a.MovRM(false, RCX, R14, CpuEngine.OffFpcr);
        byte* ok = a.Jrcxz();
        HandBackJump(a.Jmp(), pc);
        a.Here8(ok);
    }

    /// <summary>
    /// XMM0 holds a result, not yet stored. A NaN is the interpreter's to make, and so is the smallest normal number:
    /// A64 calls a result tiny before it is rounded and the host after, and that is the one result where the
    /// underflow flag can differ. One compare of the magnitude finds both.
    /// </summary>
    private void NanCheck(bool dbl, ulong pc)
    {
        a.VM(P66, M0F, 0xDB, X1, X0, R13, -1, _e.Constant(dbl ? 0x7FFFFFFFFFFFFFFFUL : 0x7FFFFFFFUL, 0));
        a.VMFlags(dbl ? P66 : P0, M0F, 0x2E, X1, R13, _e.Constant(dbl ? 0x0010000000000000UL : 0x00800000UL, 0));
        HandBackIf(CcE, pc);
    }

    private static ulong FpImm(uint imm8, bool dbl)
    {
        ulong sign = imm8 >> 7, b6 = (imm8 >> 6) & 1, low = imm8 & 0x3F;
        if (dbl) return sign << 63 | (b6 ^ 1) << 62 | (b6 != 0 ? 0xFFUL << 54 : 0) | low << 48;
        return sign << 31 | (b6 ^ 1) << 30 | (b6 != 0 ? 0x1FUL << 25 : 0) | low << 19;
    }

    /// <summary>Compares XMM0 with XMM1 and leaves NZCV in the host's flags as the engine keeps it.</summary>
    private void FpCompare(bool dbl, bool signaling)
    {
        a.VFlags(dbl ? P66 : P0, M0F, signaling ? 0x2F : 0x2E, X0, X1);
        // Above or equal: the host's flags are A64's already. Below is N alone, unordered C and V.
        byte* done = a.Jcc8(CcAE);
        a.MovRI(RAX, CpuEngine.FlagsFromNzcv(0x8u << 28));
        byte* set = a.Jcc8(CcNP);
        a.MovRI(RAX, CpuEngine.FlagsFromNzcv(0x3u << 28));
        a.Here8(set);
        a.AddAl(0x7F);
        a.Sahf();
        a.Here8(done);
    }

    private Fc ScalarFp(uint w, ulong pc, int i, bool emit)
    {
        uint type = (w >> 22) & 3;
        bool dbl = type == 1;
        int rd = (int)w & 31, rn = (int)(w >> 5) & 31, rm = (int)(w >> 16) & 31;
        int pp = dbl ? PF2 : PF3;

        if ((w & 0xFF000000) == 0x1F000000)
        {
            // FMADD, FMSUB, FNMADD, FNMSUB: fused, as the host's are
            if (type > 1 || !_fma) return Fc.Unknown;
            if (!emit) return Fc.Clob;
            bool o1 = ((w >> 21) & 1) != 0, o0 = ((w >> 15) & 1) != 0;
            GuardFpcr(pc);
            LdLow(X0, (int)(w >> 10) & 31, dbl);
            LdLow(X1, rn, dbl);
            Op(P66, M38, (o1, o0) switch { (false, false) => 0xB9, (false, true) => 0xBD, (true, false) => 0xBF, _ => 0xBB }, X0, X1, rm, w: dbl);
            NanCheck(dbl, pc);
            St(rd, X0);
            return Fc.Clob;
        }
        if ((w & 0x7F200000) == 0x1E000000) return FixedPoint(w, pc, emit);
        if ((w & 0x7F200000) != 0x1E200000) return Fc.Unknown;
        if ((w & 0xFC00) == 0) return FpInteger(w, pc, emit);
        if ((w >> 31) != 0 || type > 1) return Fc.Unknown;

        switch ((w >> 10) & 3)
        {
            case 0 when ((w >> 12) & 1) != 0:
                {
                    // FMOV #imm
                    if (((w >> 5) & 31) != 0) return Fc.Unknown;
                    if (!emit) return Fc.None;
                    a.MovRI(RAX, FpImm((w >> 13) & 0xFF, dbl));
                    FromGpr(X0, RAX, dbl);
                    St(rd, X0);
                    return Fc.None;
                }
            case 0 when ((w >> 13) & 1) != 0:
                {
                    // FCMP, FCMPE, with a register or with zero
                    if (((w >> 14) & 3) != 0 || (w & 7) != 0) return Fc.Unknown;
                    if (!emit) return Fc.Sets;
                    bool zero = ((w >> 3) & 1) != 0, signaling = ((w >> 4) & 1) != 0;
                    GuardFpcr(pc);
                    LdLow(X0, rn, dbl);
                    if (zero) Zero(X1); else LdLow(X1, rm, dbl);
                    FpCompare(dbl, signaling);
                    SetFlags(i);
                    return Fc.Sets;
                }
            case 0:
                {
                    // One source
                    if (((w >> 14) & 1) == 0) return Fc.Unknown;
                    uint opcode = (w >> 15) & 63;
                    switch (opcode)
                    {
                        case 0:
                            if (!emit) return Fc.None;
                            LdLow(X0, rn, dbl);
                            St(rd, X0);
                            return Fc.None;
                        case 1 or 2:
                            if (!emit) return Fc.None;
                            LdLow(X0, rn, dbl);
                            if (opcode == 1) OpC(P66, M0F, 0xDB, X0, X0, dbl ? 0x7FFFFFFFFFFFFFFFUL : 0x7FFFFFFFUL, 0);
                            else OpC(P66, M0F, 0xEF, X0, X0, dbl ? 1UL << 63 : 1UL << 31, 0);
                            St(rd, X0);
                            return Fc.None;
                        case 3:
                            if (!emit) return Fc.Clob;
                            GuardFpcr(pc);
                            LdLow(X0, rn, dbl);
                            a.V(pp, M0F, 0x51, X0, X0, X0);
                            NanCheck(dbl, pc);
                            St(rd, X0);
                            return Fc.Clob;
                        case 4 or 5:
                            // FCVT between single and double
                            if (opcode == 4 != dbl) return Fc.Unknown;
                            if (!emit) return Fc.Clob;
                            GuardFpcr(pc);
                            LdLow(X0, rn, dbl);
                            Zero(X1);
                            a.V(pp, M0F, 0x5A, X0, X1, X0);
                            NanCheck(!dbl, pc);
                            St(rd, X0);
                            return Fc.Clob;
                        case 8 or 9 or 10 or 11 or 14 or 15:
                            {
                                // FRINTN, FRINTP, FRINTM, FRINTZ: a direction, and no inexact; FRINTX and FRINTI: the mode's (nearest)
                                if (!emit) return Fc.Clob;
                                int mode = opcode switch { 8 => 0x8, 9 => 0xA, 10 => 0x9, 11 => 0xB, 14 => 0x4, _ => 0xC };
                                GuardFpcr(pc);
                                LdLow(X0, rn, dbl);
                                a.VI(P66, M3A, dbl ? 0x0B : 0x0A, X0, X0, X0, mode);
                                NanCheck(dbl, pc);
                                St(rd, X0);
                                return Fc.Clob;
                            }
                        case 12:
                            // FRINTA: to the nearest, a half away from zero
                            if (!emit) return Fc.Clob;
                            GuardFpcr(pc);
                            LdLow(X0, rn, dbl);
                            RoundAway(dbl);
                            NanCheck(dbl, pc);
                            St(rd, X0);
                            return Fc.Clob;
                        default: return Fc.Unknown;
                    }
                }
            case 1:
                {
                    // FCCMP, FCCMPE
                    if (!emit) return Fc.Reads | Fc.Sets;
                    int cond = (int)(w >> 12) & 15;
                    GuardFpcr(pc);
                    EnsureFlags(pc);
                    byte* toElse = cond < 14 ? a.Jcc8(Cc(cond ^ 1)) : null;
                    LdLow(X0, rn, dbl);
                    LdLow(X1, rm, dbl);
                    FpCompare(dbl, ((w >> 4) & 1) != 0);
                    if (toElse != null)
                    {
                        byte* toEnd = a.Jmp8();
                        a.Here8(toElse);
                        a.MovRI(RAX, CpuEngine.FlagsFromNzcv((w & 15) << 28));
                        a.AddAl(0x7F);
                        a.Sahf();
                        a.Here8(toEnd);
                    }
                    SetFlags(i);
                    return Fc.Reads | Fc.Sets;
                }
            case 2:
                {
                    uint opcode = (w >> 12) & 15;
                    if (opcode > 8) return Fc.Unknown;
                    if (!emit) return Fc.Clob;
                    GuardFpcr(pc);
                    LdLow(X0, rn, dbl);
                    if (opcode is 4 or 5 or 6 or 7)
                    {
                        // The larger or the smaller; with no NaN the "number" forms are the same. The host's own
                        // gives its second operand for two zeros, so both orders, and the signs combined.
                        bool max = opcode is 4 or 6;
                        LdLow(X1, rm, dbl);
                        a.VFlags(dbl ? P66 : P0, M0F, 0x2E, X0, X1);
                        HandBackIf(CcP, pc);
                        a.V(pp, M0F, max ? 0x5F : 0x5D, X2, X0, X1);
                        a.V(pp, M0F, max ? 0x5F : 0x5D, X3, X1, X0);
                        a.V(P66, M0F, max ? 0xDB : 0xEB, X0, X2, X3);
                        St(rd, X0);
                        return Fc.Clob;
                    }
                    Op(pp, M0F, opcode switch { 0 or 8 => 0x59, 1 => 0x5E, 2 => 0x58, _ => 0x5C }, X0, X0, rm);
                    NanCheck(dbl, pc);
                    if (opcode == 8) OpC(P66, M0F, 0xEF, X0, X0, dbl ? 1UL << 63 : 1UL << 31, 0);
                    St(rd, X0);
                    return Fc.Clob;
                }
            default:
                {
                    // FCSEL
                    if (!emit) return Fc.Reads;
                    int cond = (int)(w >> 12) & 15;
                    EnsureFlags(pc);
                    LdLow(X0, rn, dbl);
                    if (cond < 14)
                    {
                        byte* keep = a.Jcc8(Cc(cond));
                        LdLow(X0, rm, dbl);
                        a.Here8(keep);
                    }
                    St(rd, X0);
                    return Fc.Reads;
                }
        }
    }

    /// <summary>Conversions between FP and integer registers, and the moves between them.</summary>
    private Fc FpInteger(uint w, ulong pc, bool emit)
    {
        uint type = (w >> 22) & 3, rmode = (w >> 19) & 3, opcode = (w >> 16) & 7;
        bool sf = (w >> 31) != 0, dbl = type == 1;
        int rd = (int)w & 31, rn = (int)(w >> 5) & 31;
        int pp = dbl ? PF2 : PF3;
        if (type == 2)
        {
            // FMOV between X and the upper half of V
            if (!sf || rmode != 1 || opcode < 6) return Fc.Unknown;
            if (!emit) return Fc.None;
            if (opcode == 6) { if (rd != 31) { int d = Dst(rd, RAX); a.MovRM(true, d, R14, Vr(rn) + 8); Commit(rd, d); } }
            else a.MovMR(true, R14, Vr(rd) + 8, SrcZ(rn, RAX));
            return Fc.None;
        }
        if (type == 3) return Fc.Unknown;
        if (opcode >= 6)
        {
            // FMOV: the bits as they are
            if (rmode != 0 || sf != dbl) return Fc.Unknown;
            if (!emit) return Fc.None;
            if (opcode == 6) { if (rd != 31) { int d = Dst(rd, RAX); a.MovRM(sf, d, R14, Vr(rn)); Commit(rd, d); } }
            else { FromGpr(X0, SrcZ(rn, RAX), sf); St(rd, X0); }
            return Fc.None;
        }
        if (opcode is 2 or 3)
        {
            // SCVTF, UCVTF
            if (rmode != 0) return Fc.Unknown;
            bool unsigned = opcode == 3;
            if (!emit) return unsigned && sf ? Fc.Clob : Fc.None;
            GuardFpcr(pc);
            IntegerToFp(SrcZ(rn, RAX), sf, unsigned, dbl, pc);
            St(rd, X0);
            return unsigned && sf ? Fc.Clob : Fc.None;
        }
        if (opcode is 4 or 5)
        {
            // FCVTAS, FCVTAU: rounded as FRINTA rounds, and that converted; inexact where the rounding changed the value
            if (rmode != 0) return Fc.Unknown;
            if (!emit) return Fc.Clob;
            GuardFpcr(pc);
            LdLow(X0, rn, dbl);
            a.V(P66, M0F, 0x6F, X5, 0, X0);
            RoundAway(dbl);
            FpToInteger(3, opcode == 5, sf, dbl, before: X5);
            SetReg(rd, RAX);
            return Fc.Clob;
        }
        {
            // FCVT{N,P,M,Z}{S,U}
            if (opcode > 1) return Fc.Unknown;
            if (!emit) return Fc.Clob;
            GuardFpcr(pc);
            LdLow(X0, rn, dbl);
            FpToInteger((int)rmode, opcode == 1, sf, dbl);
            SetReg(rd, RAX);
            return Fc.Clob;
        }
    }

    /// <summary>
    /// SCVTF and UCVTF of an integer that counts fractions (its lowest bits are below the binary point): the integer
    /// converted, which rounds once, and that scaled by a power of two, which is exact.
    /// </summary>
    private Fc FixedPoint(uint w, ulong pc, bool emit)
    {
        uint type = (w >> 22) & 3, rmode = (w >> 19) & 3, opcode = (w >> 16) & 7;
        bool sf = (w >> 31) != 0, dbl = type == 1, unsigned = opcode == 3;
        int scale = (int)(w >> 10) & 63, fraction = 64 - scale, rd = (int)w & 31, rn = (int)(w >> 5) & 31;
        if (type > 1 || (!sf && scale < 32)) return Fc.Unknown;
        if (rmode == 3 && opcode <= 1)
        {
            // FCVTZS, FCVTZU with a binary point: the value scaled up, which is exact, and converted as without one.
            // A value of 2^64 or more is past every integer as it is (and scaled, it could be past the format): it
            // is converted as it is.
            if (!emit) return Fc.Clob;
            GuardFpcr(pc);
            LdLow(X0, rn, dbl);
            OpC(P66, M0F, 0xDB, X1, X0, AbsMask(dbl), 0);
            a.VMFlags(dbl ? P66 : P0, M0F, 0x2E, X1, R13, _e.Constant(dbl ? 0x43F0000000000000UL : 0x5F800000UL, 0));
            byte* large = a.Jcc8(CcAE);
            a.MovRI(RAX, dbl ? (ulong)(1023 + fraction) << 52 : (ulong)(127 + fraction) << 23);
            FromGpr(X1, RAX, dbl);
            a.V(dbl ? PF2 : PF3, M0F, 0x59, X0, X0, X1);
            a.Here8(large);
            FpToInteger(3, opcode == 1, sf, dbl);
            SetReg(rd, RAX);
            return Fc.Clob;
        }
        if (rmode != 0 || opcode is not (2 or 3)) return Fc.Unknown;
        if (!emit) return Fc.Clob;
        GuardFpcr(pc);
        IntegerToFp(SrcZ(rn, RAX), sf, unsigned, dbl, pc);
        a.MovRI(RAX, dbl ? (ulong)(1023 - fraction) << 52 : (ulong)(127 - fraction) << 23);
        FromGpr(X1, RAX, dbl);
        a.V(dbl ? PF2 : PF3, M0F, 0x59, X0, X0, X1);
        St(rd, X0);
        return Fc.Clob;
    }

    /// <summary>
    /// XMM0 = the integer in a general register as FP, the rest of XMM0 zero. Exact for 32 bits through 64; an
    /// unsigned 64 with its top bit set is the interpreter's.
    /// </summary>
    private void IntegerToFp(int s, bool sf, bool unsigned, bool dbl, ulong pc)
    {
        if (!sf) { if (unsigned) a.MovRR(false, RAX, s); else a.Movsxd(RAX, s); s = RAX; }
        else if (unsigned) { a.Test(true, s, s); HandBackIf(CcS, pc); }
        Zero(X0);
        a.V(dbl ? PF2 : PF3, M0F, 0x2A, X0, X0, s, w: true);
    }

    /// <summary>
    /// RAX = the FP value in XMM0 as an integer, rounded as rmode says (0 nearest, 1 up, 2 down, 3 toward zero).
    /// Inside the integer's range: round as asked (raising inexact), then convert. Whether the value is inside is
    /// found by comparing first, which raises nothing: the host's conversion would call a value outside invalid, and
    /// the rounding before it inexact, where A64 has its own rules. Those are, for a value that rounds to something
    /// outside, the range's end and "invalid" alone, and zero for a NaN. They are made here too, away from the
    /// blocks, since a guest's JIT converts what it has and looks at the result afterwards. The first comparison
    /// leaves a margin at both ends, where the rounding decides; what turns out to be inside after all goes back.
    /// </summary>
    private void FpToInteger(int rmode, bool unsigned, bool sf, bool dbl, int before = -1)
    {
        int pp = dbl ? PF2 : PF3, cmp = dbl ? P66 : P0;
        // the smallest value of the integer: -2^31 or -2^63, or zero
        int lowest = unsigned ? -1 : _e.Constant(dbl ? (sf ? 0xC3E0000000000000UL : 0xC1E0000000000000UL) : sf ? 0xDF000000UL : 0xCF000000UL, 0);
        byte* low;
        if (unsigned) { Zero(X1); a.VFlags(cmp, M0F, 0x2E, X0, X1); low = a.Jcc(CcB); }
        else { a.VMFlags(cmp, M0F, 0x2E, X0, R13, lowest); low = a.Jcc(CcBE); }
        // below the largest value of the integer (the nearest FP number below it that leaves room to round up)
        ulong high = (unsigned, sf, dbl) switch
        {
            (false, false, true) => 0x41DFFFFFFFC00000, (false, false, false) => 0x4EFFFFFF,
            (false, true, true) => 0x43E0000000000000, (false, true, false) => 0x5F000000,
            (true, false, true) => 0x41EFFFFFFFE00000, (true, false, false) => 0x4F7FFFFF,
            (true, true, true) => 0x43F0000000000000, _ => 0x5F800000,
        };
        a.VMFlags(cmp, M0F, 0x2E, X0, R13, _e.Constant(high, 0));
        byte* above = a.Jcc(CcAE);
        byte* inside = a.P;
        if (before >= 0)
        {
            // (the value was rounded by the caller, from what that register holds: inexact if that changed it)
            a.VFlags(cmp, M0F, 0x2E, X0, before);
            byte* same = a.Jcc8(CcE);
            a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrIxc);
            a.Here8(same);
        }
        if (rmode != 3) a.VI(P66, M3A, dbl ? 0x0B : 0x0A, X0, X0, X0, rmode switch { 0 => 0, 1 => 2, _ => 1 });
        if (unsigned && sf)
        {
            // From 2^63 up: converted less 2^63, which is exact, and given the top bit
            int half = _e.Constant(dbl ? 0x43E0000000000000UL : 0x5F000000UL, 0);
            a.VMFlags(cmp, M0F, 0x2E, X0, R13, half);
            byte* small = a.Jcc8(CcB);
            a.VM(pp, M0F, 0x5C, X0, X0, R13, -1, half);
            a.V(pp, M0F, 0x2C, RAX, 0, X0, w: true);
            a.MovRI(RCX, 1UL << 63);
            a.Alu(XOR, true, RAX, RCX);
            byte* done = a.Jmp8();
            a.Here8(small);
            a.V(pp, M0F, 0x2C, RAX, 0, X0, w: true);
            a.Here8(done);
        }
        else a.V(pp, M0F, 0x2C, RAX, 0, X0, w: sf || unsigned);

        byte* back = a.P;
        byte* hot = ToCold();
        Patch32(low, a.P); Patch32(above, a.P);
        ulong least = unsigned ? 0 : sf ? 1UL << 63 : 0x80000000, most = (unsigned, sf) switch
        {
            (false, false) => 0x7FFFFFFF, (false, true) => long.MaxValue, (true, false) => uint.MaxValue, _ => ulong.MaxValue,
        };
        // the first value past the integer's largest: 2^31, 2^63, 2^32, 2^64
        ulong past = (unsigned, sf, dbl) switch
        {
            (false, false, true) => 0x41E0000000000000, (false, false, false) => 0x4F000000,
            (false, true, true) => 0x43E0000000000000, (false, true, false) => 0x5F000000,
            (true, false, true) => 0x41F0000000000000, (true, false, false) => 0x4F800000,
            (true, true, true) => 0x43F0000000000000, _ => 0x5F800000,
        };
        a.VFlags(cmp, M0F, 0x2E, X0, X0);
        byte* nan = a.Jcc8(CcP);
        a.VI(P66, M3A, dbl ? 0x0B : 0x0A, X1, X0, X0, 8 | rmode switch { 0 => 0, 1 => 2, 2 => 1, _ => 3 }); // rounded, and nothing raised
        if (unsigned) { Zero(X2); a.VFlags(cmp, M0F, 0x2E, X1, X2); }
        else a.VMFlags(cmp, M0F, 0x2E, X1, R13, lowest);
        byte* below = a.Jcc8(CcB);
        a.VMFlags(cmp, M0F, 0x2E, X1, R13, _e.Constant(past, 0));
        a.JccTo(CcB, inside);
        a.MovRI(RAX, most);
        byte* invalid = a.Jmp8();
        a.Here8(nan);
        a.MovRI(RAX, 0);
        byte* invalid2 = a.Jmp8();
        a.Here8(below);
        a.MovRI(RAX, least);
        a.Here8(invalid); a.Here8(invalid2);
        a.AluMI(OR, false, R14, CpuEngine.OffFpsr, CpuEngine.FpsrIoc);
        a.JmpTo(back);
        ToHot(hot);
    }
}
