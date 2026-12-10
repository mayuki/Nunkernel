// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.CompilerServices;

namespace Nunkernel.GuestCpu;

// The interpreter's instructions beside its loop (CpuEngine.Interpreter.cs): what is rare in code that is run a few
// times, an instruction a call. Here the system instructions, the exclusives, acquire and release, the atomics,
// CRC32, the structures of vectors, and the loads and stores of the loop again for bytes that lie in two pages;
// FP and SIMD in the files beside this one.
//
// An instruction changes nothing unless it retires: every address it accesses is found first, and a page that is
// not there for the access is the fault (FaultAddress and FaultWrite say which), with registers and memory as they
// were. What EL0 may not run, and what ARMv8.0 with the contract's optional features does not have, is Illegal.
public sealed unsafe partial class CpuEngine
{
    // struct kw_regs, from its start
    private const int KFpcr = 268, KFpsr = 272, KV = 288;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Left Rare(ulong* x, uint w, ulong pc, ref uint f) => LeftOut(w) ? Left.Illegal : ((w >> 25) & 15) switch
    {
        10 or 11 => RareSystem(x, w, ref f),
        4 or 6 or 12 or 14 => RareMemory(x, w, pc),
        5 or 13 => RareRegister(x, w),
        7 or 15 => RareVector(x, w, ref f),
        // (8, 9: what the loop left of the immediates is no instruction; 0 to 3: nothing of this CPU's)
        _ => Left.Illegal,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong* V(ulong* x, int t) => (ulong*)((byte*)x + KV + 16 * t);

    // ---- system ----

    private Left RareSystem(ulong* x, uint w, ref uint f)
    {
        int rt = (int)w & 31;
        // BRK; SVC is the loop's, and HVC, SMC, HLT and DCPS are not EL0's
        if ((w & 0xFF000000) == 0xD4000000) return (w & 0xFFE0001F) == 0xD4200000 ? Left.Breakpoint : Left.Illegal;
        if ((w & 0xFFC00000) != 0xD5000000) return Left.Illegal;
        uint op0 = (w >> 19) & 3;
        ulong value = rt == 31 ? 0 : x[rt];
        if (op0 == 0)
        {
            // CLREX (hints and barriers are the loop's; PSTATE's fields are not EL0's to write)
            if ((w & 0xFFFFF0FF) != 0xD503305F) return Left.Illegal;
            Monitor = null;
            return Left.Done;
        }
        if (op0 == 1)
        {
            switch (w & 0xFFFFFFE0)
            {
                case 0xD50B7420:
                    {
                        // DC ZVA: the 64 bytes around the address, which no page boundary divides
                        byte* h = HostOf(_state, value & ~63UL, 64, true);
                        if (h == null) return Left.Fault;
                        new Span<byte>(h, 64).Clear();
                        return Left.Done;
                    }
                case 0xD50B7A20 or 0xD50B7B20 or 0xD50B7E20:
                    // DC CVAC, CVAU, CIVAC: no cache to clean, but the address must be one the guest may read
                    return HostOf(_state, value, 1, false) == null ? Left.Fault : Left.Done;
                case 0xD50B7520:
                    // IC IVAU: the guest announces new code at the address
                    CodeChanged(value);
                    _codeAnnounced = true;
                    return Left.Done;
                default:
                    return Left.Illegal;
            }
        }
        if (op0 == 2) return Left.Illegal;
        byte* regs = (byte*)x;
        switch (w & 0xFFFFFFE0)
        {
            case 0xD53B4200: value = (ulong)f << 28; break;                       // MRS of NZCV
            case 0xD51B4200: f = (uint)(value >> 28) & 15; return Left.Done;      // MSR
            case 0xD53B4400: value = *(uint*)(regs + KFpcr); break;               // FPCR
            case 0xD51B4400: *(uint*)(regs + KFpcr) = (uint)value & FpcrMask; return Left.Done;
            case 0xD53B4420: value = *(uint*)(regs + KFpsr); break;               // FPSR
            case 0xD51B4420: *(uint*)(regs + KFpsr) = (uint)value & FpsrMask; return Left.Done;
            // What the CPU says of itself: DC ZVA of 64 bytes; cache lines of 64 bytes, and an IC IVAU needed
            case 0xD53B00E0: value = 4; break;                                    // DCZID_EL0
            case 0xD53B0020: value = 0x8444C004; break;                           // CTR_EL0
            default:
                // (the ID registers, the counter and TPIDRRO_EL0 are EL0's to read; nothing else is)
                if (!Identification(w, out value)) return Left.Illegal;
                break;
        }
        if (rt != 31) x[rt] = value;
        return Left.Done;
    }

    // ---- CRC32 ----

    private static Left RareRegister(ulong* x, uint w)
    {
        // CRC32B, H, W, X and CRC32CB, H, W, X: Wd = the CRC of Wn and the low bytes of Rm. (Everything else of the
        // class is the loop's, or nothing of ARMv8.0's.)
        int size = (int)(w >> 10) & 3;
        if ((w & 0x7FE0E000) != 0x1AC04000 || (int)w < 0 != (size == 3)) return Left.Illegal;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        ulong r = IlTranslator.Crc(rn == 31 ? 0 : (uint)x[rn], rm == 31 ? 0 : x[rm], size | (int)((w >> 12) & 1) << 2);
        if (rd != 31) x[rd] = (uint)r;
        return Left.Done;
    }

    // ---- memory ----

    /// <summary>The bytes of a guest access into a buffer, wherever they lie; false: a fault, and nothing read.</summary>
    private bool ReadGuest(ulong ea, byte* into, int bytes)
    {
        int first = (int)Math.Min((ulong)bytes, 0x1000 - (ea & 0xFFF));
        byte* h = HostOf(_state, ea, first, false);
        if (h == null) return false;
        if (first == bytes)
        {
            Unsafe.CopyBlockUnaligned(into, h, (uint)bytes);
            return true;
        }
        byte* h2 = HostOf(_state, ea + (ulong)first, bytes - first, false);
        if (h2 == null) return false;
        Unsafe.CopyBlockUnaligned(into, h, (uint)first);
        Unsafe.CopyBlockUnaligned(into + first, h2, (uint)(bytes - first));
        return true;
    }

    /// <summary>The bytes of a guest access from a buffer; false: a fault, and nothing written, in either page.</summary>
    private bool WriteGuest(ulong ea, byte* from, int bytes)
    {
        int first = (int)Math.Min((ulong)bytes, 0x1000 - (ea & 0xFFF));
        byte* h = HostOf(_state, ea, first, true);
        if (h == null) return false;
        if (first == bytes)
        {
            Unsafe.CopyBlockUnaligned(h, from, (uint)bytes);
            return true;
        }
        byte* h2 = HostOf(_state, ea + (ulong)first, bytes - first, true);
        if (h2 == null) return false;
        Unsafe.CopyBlockUnaligned(h, from, (uint)first);
        Unsafe.CopyBlockUnaligned(h2, from + first, (uint)(bytes - first));
        return true;
    }

    private Left Misaligned(ulong ea)
    {
        FaultAddress = ea;
        return Left.Misaligned;
    }

    private Left RareMemory(ulong* x, uint w, ulong pc)
    {
        uint cls = (w >> 28) & 3;
        bool vec = (w & 1 << 26) != 0;
        int size = (int)(w >> 30), rt = (int)w & 31, rn = (int)(w >> 5) & 31, rm = (int)(w >> 16) & 31;
        byte* buffer = stackalloc byte[32];
        if (cls == 0)
        {
            if (vec) return Structures(x, w);
            return (w & 1 << 24) != 0 ? Left.Illegal : Exclusive(x, w);
        }
        if (cls == 1)
        {
            // LDR and LDRSW of a literal (LDAPUR, STLUR and the tags' are not ARMv8.0's)
            if ((w & 1 << 24) != 0) return Left.Illegal;
            if (size == 3) return vec ? Left.Illegal : Left.Done;
            ulong at = pc + (ulong)((long)((int)(w << 8) >> 13) << 2);
            int scale = vec ? 2 + size : size == 1 ? 3 : 2;
            if (!ReadGuest(at, buffer, 1 << scale)) return Left.Fault;
            if (vec) LoadVector(x, rt, buffer, scale);
            else if (rt != 31) x[rt] = size == 2 ? (ulong)(long)*(int*)buffer : LoadBytes(buffer, scale);
            return Left.Done;
        }
        if (cls == 2)
        {
            // LDP, STP, LDPSW, and the pairs of V registers
            int mode = (int)(w >> 23) & 3, rt2 = (int)(w >> 10) & 31;
            bool load = (w & 1 << 22) != 0;
            if (size == 3 || (!vec && size == 1 && (!load || mode == 0))) return Left.Illegal;
            int scale = vec ? 2 + size : size == 2 ? 3 : 2, bytes = 1 << scale;
            long disp = (long)((int)(w << 10) >> 25) << scale;
            ulong ea = x[rn] + (ulong)(mode == 1 ? 0 : disp);
            if (load)
            {
                if (!ReadGuest(ea, buffer, 2 * bytes)) return Left.Fault;
                if (vec)
                {
                    LoadVector(x, rt, buffer, scale);
                    LoadVector(x, rt2, buffer + bytes, scale);
                }
                else
                {
                    ulong first = size == 1 ? (ulong)(long)*(int*)buffer : LoadBytes(buffer, scale);
                    ulong second = size == 1 ? (ulong)(long)*(int*)(buffer + bytes) : LoadBytes(buffer + bytes, scale);
                    if (rt2 != 31) x[rt2] = second;
                    if (rt != 31) x[rt] = first;
                }
            }
            else
            {
                if (vec)
                {
                    StoreVector(x, rt, buffer, scale);
                    StoreVector(x, rt2, buffer + bytes, scale);
                }
                else
                {
                    StoreBytes(buffer, scale, rt == 31 ? 0 : x[rt]);
                    StoreBytes(buffer + bytes, scale, rt2 == 31 ? 0 : x[rt2]);
                }
                if (!WriteGuest(ea, buffer, 2 * bytes)) return Left.Fault;
            }
            if (mode is 1 or 3) x[rn] += (ulong)disp;
            return Left.Done;
        }
        {
            // The loads and stores of one register, as in the loop
            uint opc = (w >> 22) & 3;
            bool offset = (w & 1 << 24) != 0, byRegister = !offset && (w & 1 << 21) != 0, indexed = !offset && !byRegister;
            int mode = (int)(w >> 10) & 3;
            if (byRegister)
            {
                if (mode == 0) return Atomic(x, w);
                if (mode != 2 || (w & 1 << 14) == 0) return Left.Illegal; // (with authentication; no such extension of the index)
            }
            bool load;
            int scale = size;
            if (vec)
            {
                if ((opc & 2) != 0)
                {
                    if (size != 0) return Left.Illegal;
                    scale = 4;
                }
                if (indexed && mode == 2) return Left.Illegal;
                load = (opc & 1) != 0;
            }
            else
            {
                if (opc == 2 && size == 3) return indexed && mode != 0 ? Left.Illegal : Left.Done; // PRFM
                if (opc == 3 && size >= 2) return Left.Illegal;
                load = opc != 0;
            }
            ulong ea = x[rn];
            long writeBack = 0;
            if (offset) ea += (ulong)((w >> 10) & 0xFFF) << scale;
            else if (byRegister)
            {
                ulong index = rm == 31 ? 0 : x[rm];
                uint option = (w >> 13) & 7;
                if (option == 2) index = (uint)index;
                else if (option == 6) index = (ulong)(long)(int)index;
                ea += index << ((w & 1 << 12) != 0 ? scale : 0);
            }
            else
            {
                long imm = (int)(w << 11) >> 23;
                if (mode != 1) ea += (ulong)imm;
                if (mode is 1 or 3) writeBack = imm;
            }
            if (load)
            {
                if (!ReadGuest(ea, buffer, 1 << scale)) return Left.Fault;
                if (vec) LoadVector(x, rt, buffer, scale);
                else
                {
                    ulong v = opc == 1 ? LoadBytes(buffer, scale)
                        : scale == 0 ? (ulong)(long)*(sbyte*)buffer : scale == 1 ? (ulong)(long)*(short*)buffer : (ulong)(long)*(int*)buffer;
                    if (opc == 3) v = (uint)v;
                    if (rt != 31) x[rt] = v;
                }
            }
            else
            {
                if (vec) StoreVector(x, rt, buffer, scale);
                else StoreBytes(buffer, scale, rt == 31 ? 0 : x[rt]);
                if (!WriteGuest(ea, buffer, 1 << scale)) return Left.Fault;
            }
            if (indexed && mode is 1 or 3) x[rn] += (ulong)writeBack;
            return Left.Done;
        }
    }

    // ---- exclusives, acquire and release, compare and swap ----

    // The second half of what a load-exclusive of a pair read, for the store-exclusive of a CPU among several to
    // compare (the first is in the state, SExclValue, as generated code keeps it for one register)
    private ulong _monitorSecond;
    // A pair of 64-bit registers is compared and stored as one by no instruction that the runtime has: with several
    // CPUs those go one at a time, which is atomic among themselves and not against a plain store in between.
    private static readonly Lock s_pairs = new();

    private Left Exclusive(ulong* x, uint w)
    {
        int size = (int)(w >> 30), rs = (int)(w >> 16) & 31, rt2 = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        bool o2 = (w & 1 << 23) != 0, load = (w & 1 << 22) != 0, o1 = (w & 1 << 21) != 0, o0 = (w & 1 << 15) != 0;
        bool shared = Opt.Peers is not null;
        byte* state = _state;
        ulong ea = x[rn]; // (31: SP)
        int bytes = 1 << size;
        if (o2)
        {
            if ((ea & (ulong)(bytes - 1)) != 0) return Misaligned(ea);
            if (o1)
            {
                // CAS, CASA, CASL, CASAL: Rt stored where the bytes hold Rs, which gets what they held either way
                if (rt2 != 31) return Left.Illegal;
                byte* h = HostOf(state, ea, bytes, true);
                if (h == null) return Left.Fault;
                ulong expected = Narrowed(rs == 31 ? 0 : x[rs], size), value = rt == 31 ? 0 : x[rt], old;
                if (shared) old = IlTranslator.SharedCas((nint)h, expected, value, size);
                else
                {
                    old = LoadBytes(h, size);
                    if (old == expected) StoreBytes(h, size, value);
                }
                if (rs != 31) x[rs] = old;
                return Left.Done;
            }
            // LDAR, STLR (LDLAR and STLLR are not ARMv8.0's)
            if (!o0) return Left.Illegal;
            byte* at = HostOf(state, ea, bytes, !load);
            if (at == null) return Left.Fault;
            if (load)
            {
                ulong v = shared ? LoadAcquired(at, size) : LoadBytes(at, size);
                if (rt != 31) x[rt] = v;
            }
            else if (shared) IlTranslator.SharedStore((nint)at, rt == 31 ? 0 : x[rt], size);
            else StoreBytes(at, size, rt == 31 ? 0 : x[rt]);
            return Left.Done;
        }
        if (o1)
        {
            if (size < 2)
            {
                // CASP, CASPA, CASPL, CASPAL: two registers of 32 or 64 bits each way, Rs and Rt even
                if (rt2 != 31 || (rs & 1) != 0 || (rt & 1) != 0) return Left.Illegal;
                int half = 4 << size, scale = 2 + size;
                if ((ea & (ulong)(2 * half - 1)) != 0) return Misaligned(ea);
                byte* h = HostOf(state, ea, 2 * half, true);
                if (h == null) return Left.Fault;
                ulong e1 = Narrowed(x[rs], scale), e2 = Narrowed(rs + 1 == 31 ? 0 : x[rs + 1], scale);
                ulong v1 = x[rt], v2 = rt + 1 == 31 ? 0 : x[rt + 1], o1v, o2v;
                if (shared && scale == 2)
                {
                    ulong seen = IlTranslator.SharedCas((nint)h, e1 | e2 << 32, (uint)v1 | v2 << 32, 3);
                    o1v = (uint)seen; o2v = seen >> 32;
                }
                else
                {
                    if (shared) s_pairs.Enter();
                    o1v = LoadBytes(h, scale); o2v = LoadBytes(h + half, scale);
                    if (o1v == e1 && o2v == e2)
                    {
                        StoreBytes(h, scale, v1);
                        StoreBytes(h + half, scale, v2);
                    }
                    if (shared) s_pairs.Exit();
                }
                x[rs] = o1v;
                if (rs + 1 != 31) x[rs + 1] = o2v;
                return Left.Done;
            }
            {
                // LDXP, LDAXP, STXP, STLXP: two registers of 32 or 64 bits, exclusive as one access
                int half = 1 << size, total = 2 * half;
                if ((ea & (ulong)(total - 1)) != 0) return Misaligned(ea);
                if (load)
                {
                    // (the monitor opens before the access, as generated code has it)
                    Monitor = (ea, total);
                    byte* h = HostOf(state, ea, total, false);
                    if (h == null) return Left.Fault;
                    ulong first = shared ? LoadAcquired(h, size) : LoadBytes(h, size), second = shared ? LoadAcquired(h + half, size) : LoadBytes(h + half, size);
                    *(ulong*)(state + SExclValue) = first;
                    _monitorSecond = second;
                    if (rt != 31) x[rt] = first;
                    if (rt2 != 31) x[rt2] = second;
                    return Left.Done;
                }
                ulong status = 1;
                if (*(ulong*)(state + SExclAddr) == ea && *(int*)(state + SExclSize) == total)
                {
                    byte* h = HostOf(state, ea, total, true);
                    if (h == null) return Left.Fault;
                    ulong v1 = rt == 31 ? 0 : x[rt], v2 = rt2 == 31 ? 0 : x[rt2];
                    if (!shared)
                    {
                        StoreBytes(h, size, v1);
                        StoreBytes(h + half, size, v2);
                        status = 0;
                    }
                    else if (size == 2)
                    {
                        ulong expected = *(ulong*)(state + SExclValue) | _monitorSecond << 32;
                        if (IlTranslator.SharedCas((nint)h, expected, (uint)v1 | v2 << 32, 3) == expected) status = 0;
                    }
                    else
                    {
                        lock (s_pairs)
                        {
                            if (*(ulong*)h == *(ulong*)(state + SExclValue) && *(ulong*)(h + 8) == _monitorSecond)
                            {
                                *(ulong*)h = v1;
                                *(ulong*)(h + 8) = v2;
                                status = 0;
                            }
                        }
                    }
                }
                *(ulong*)(state + SExclAddr) = ulong.MaxValue;
                if (rs != 31) x[rs] = status;
                return Left.Done;
            }
        }
        if ((ea & (ulong)(bytes - 1)) != 0) return Misaligned(ea);
        if (load)
        {
            // LDXR, LDAXR
            Monitor = (ea, bytes);
            byte* h = HostOf(state, ea, bytes, false);
            if (h == null) return Left.Fault;
            ulong v = shared ? LoadAcquired(h, size) : LoadBytes(h, size);
            *(ulong*)(state + SExclValue) = v;
            if (rt != 31) x[rt] = v;
            return Left.Done;
        }
        {
            // STXR, STLXR: the store where the monitor is open on exactly these bytes; closed either way
            ulong status = 1;
            if (*(ulong*)(state + SExclAddr) == ea && *(int*)(state + SExclSize) == bytes)
            {
                byte* h = HostOf(state, ea, bytes, true);
                if (h == null) return Left.Fault;
                ulong v = rt == 31 ? 0 : x[rt];
                if (!shared)
                {
                    StoreBytes(h, size, v);
                    status = 0;
                }
                else
                {
                    // (with others: only if the bytes are still what the load-exclusive read)
                    ulong expected = *(ulong*)(state + SExclValue);
                    if (IlTranslator.SharedCas((nint)h, expected, v, size) == expected) status = 0;
                }
            }
            *(ulong*)(state + SExclAddr) = ulong.MaxValue;
            if (rs != 31) x[rs] = status;
            return Left.Done;
        }
    }

    private static ulong Narrowed(ulong v, int size) => size switch { 0 => (byte)v, 1 => (ushort)v, 2 => (uint)v, _ => v };

    private static ulong LoadAcquired(byte* h, int size) => size switch
    {
        0 => Volatile.Read(ref *h), 1 => Volatile.Read(ref *(ushort*)h), 2 => Volatile.Read(ref *(uint*)h), _ => Volatile.Read(ref *(ulong*)h),
    };

    /// <summary>LDADD, LDCLR, LDEOR, LDSET, LDSMAX, LDSMIN, LDUMAX, LDUMIN, SWP, and LDAPR.</summary>
    private Left Atomic(ulong* x, uint w)
    {
        if ((w & 1 << 26) != 0) return Left.Illegal;
        int size = (int)(w >> 30), bytes = 1 << size, rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        uint opc = (w >> 12) & 7;
        bool swap = (w & 1 << 15) != 0, shared = Opt.Peers is not null;
        ulong ea = x[rn];
        if (swap && opc != 0)
        {
            // LDAPR: a load-acquire
            if ((w & 0x3FFFFC00) != 0x38BFC000) return Left.Illegal;
            if ((ea & (ulong)(bytes - 1)) != 0) return Misaligned(ea);
            byte* at = HostOf(_state, ea, bytes, false);
            if (at == null) return Left.Fault;
            ulong v = shared ? LoadAcquired(at, size) : LoadBytes(at, size);
            if (rt != 31) x[rt] = v;
            return Left.Done;
        }
        if ((ea & (ulong)(bytes - 1)) != 0) return Misaligned(ea);
        byte* h = HostOf(_state, ea, bytes, true);
        if (h == null) return Left.Fault;
        ulong operand = Narrowed(rs == 31 ? 0 : x[rs], size), old;
        int op = swap ? 8 : (int)opc;
        if (shared) old = IlTranslator.SharedRmw((nint)h, operand, op | size << 4);
        else
        {
            old = LoadBytes(h, size);
            int bits = 8 << size;
            long so = (long)(old << (64 - bits)) >> (64 - bits), sv = (long)(operand << (64 - bits)) >> (64 - bits);
            StoreBytes(h, size, op switch
            {
                0 => old + operand, 1 => old & ~operand, 2 => old ^ operand, 3 => old | operand,
                4 => so >= sv ? old : operand, 5 => so <= sv ? old : operand,
                6 => old >= operand ? old : operand, 7 => old <= operand ? old : operand,
                _ => operand,
            });
        }
        if (rt != 31) x[rt] = old;
        return Left.Done;
    }

    // ---- the structures of vectors: LD1 to LD4, ST1 to ST4, of whole registers, of one element, replicated ----

    private Left Structures(ulong* x, uint w)
    {
        // 0 Q 00110 single post L R Rm opcode S size Rn Rt
        if ((int)w < 0 || (w & 0x3E000000) != 0x0C000000) return Left.Illegal;
        bool q = (w & 1 << 30) != 0, single = (w & 1 << 24) != 0, post = (w & 1 << 23) != 0, load = (w & 1 << 22) != 0, r = (w & 1 << 21) != 0;
        int rm = (int)(w >> 16) & 31, opcode = (int)(w >> 12) & 15, size = (int)(w >> 10) & 3, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        bool s = (w & 1 << 12) != 0;
        if (!post && rm != 0) return Left.Illegal;
        byte* buffer = stackalloc byte[64];
        ulong ea = x[rn];
        int total;
        if (!single)
        {
            if (r) return Left.Illegal;
            int rpt, selem;
            switch (opcode)
            {
                case 0: rpt = 1; selem = 4; break;
                case 2: rpt = 4; selem = 1; break;
                case 4: rpt = 1; selem = 3; break;
                case 6: rpt = 3; selem = 1; break;
                case 7: rpt = 1; selem = 1; break;
                case 8: rpt = 1; selem = 2; break;
                case 10: rpt = 2; selem = 1; break;
                default: return Left.Illegal;
            }
            if (size == 3 && !q && selem != 1) return Left.Illegal;
            int ebytes = 1 << size, elements = (q ? 16 : 8) >> size;
            total = rpt * selem * elements * ebytes;
            if (load && !ReadGuest(ea, buffer, total)) return Left.Fault;
            byte* at = buffer;
            for (int k = 0; k < rpt; k++)
                for (int e = 0; e < elements; e++)
                    for (int i = 0; i < selem; i++, at += ebytes)
                    {
                        byte* v = (byte*)V(x, (rt + k + i) & 31) + e * ebytes;
                        if (load) Unsafe.CopyBlockUnaligned(v, at, (uint)ebytes);
                        else Unsafe.CopyBlockUnaligned(at, v, (uint)ebytes);
                    }
            if (!load && !WriteGuest(ea, buffer, total)) return Left.Fault;
            // (a load of 64 bits leaves the register's upper half zero)
            if (load && !q)
                for (int k = 0; k < rpt * selem; k++) V(x, (rt + k) & 31)[1] = 0;
        }
        else
        {
            int scale = opcode >> 2, selem = ((opcode >> 1 & 1) << 1 | (r ? 1 : 0)) + 1, index = 0;
            bool replicate = false;
            switch (scale)
            {
                case 3:
                    if (!load || s) return Left.Illegal;
                    scale = size;
                    replicate = true;
                    break;
                case 0:
                    index = (q ? 8 : 0) | (s ? 4 : 0) | size;
                    break;
                case 1:
                    if ((size & 1) != 0) return Left.Illegal;
                    index = (q ? 4 : 0) | (s ? 2 : 0) | size >> 1;
                    break;
                default:
                    if ((size & 2) != 0) return Left.Illegal;
                    if ((size & 1) == 0) index = (q ? 2 : 0) | (s ? 1 : 0);
                    else
                    {
                        if (s) return Left.Illegal;
                        index = q ? 1 : 0;
                        scale = 3;
                    }
                    break;
            }
            int ebytes = 1 << scale;
            total = selem * ebytes;
            if (load && !ReadGuest(ea, buffer, total)) return Left.Fault;
            for (int i = 0; i < selem; i++)
            {
                byte* v = (byte*)V(x, (rt + i) & 31), at = buffer + i * ebytes;
                if (replicate)
                {
                    for (int e = 0; e < (q ? 16 : 8) >> scale; e++) Unsafe.CopyBlockUnaligned(v + e * ebytes, at, (uint)ebytes);
                    if (!q) ((ulong*)v)[1] = 0;
                }
                else if (load) Unsafe.CopyBlockUnaligned(v + index * ebytes, at, (uint)ebytes);
                else Unsafe.CopyBlockUnaligned(at, v + index * ebytes, (uint)ebytes);
            }
            if (!load && !WriteGuest(ea, buffer, total)) return Left.Fault;
        }
        if (post) x[rn] = ea + (rm == 31 ? (ulong)total : x[rm]);
        return Left.Done;
    }

    // ---- what the CPU says of itself ----

    /// <summary>
    /// The guest instructions that had retired when the caller entered <see cref="Run"/>: what the guest's counter
    /// (CNTVCT_EL0) counts, at a frequency of a gigahertz, as kwemu's does.
    /// </summary>
    public long CounterBase { get; set; }

    private long _runBudget, _stepBudget;
    private int _ranInStep;

    /// <summary>
    /// MRS of the registers that tell EL0 what the CPU is, and of its counter; false: not one that EL0 may read.
    /// The values are what kwemu's CPU has there (read in a guest: the registers of the ID space but for a few all
    /// zero), since the guest's programs were built and tested against them.
    /// </summary>
    /// <summary>
    /// ID_AA64ISAR0_EL1 for the optional parts that are run: AES (4: 2 with PMULL), SHA1 (8), SHA2 (12: 2 with
    /// SHA-512), CRC32 (16), Atomic (20: 2), SHA3 (32). With all of them 0x100212120, which is what kwemu's says.
    /// </summary>
    private ulong Isar0
    {
        get
        {
            ulong isa = Isa;
            return ((isa & IsaAes) != 0 ? (isa & IsaPmull) != 0 ? 2UL : 1 : 0) << 4
                | ((isa & IsaSha1) != 0 ? 1UL : 0) << 8
                | ((isa & IsaSha2) != 0 ? (isa & IsaSha512) != 0 ? 2UL : 1 : 0) << 12
                | ((isa & IsaCrc32) != 0 ? 1UL : 0) << 16
                | ((isa & IsaLse) != 0 ? 2UL : 0) << 20
                | ((isa & IsaSha3) != 0 ? 1UL : 0) << 32;
        }
    }

    private bool Identification(uint w, out ulong value)
    {
        value = 0;
        if ((w & 0xFFF80000) != 0xD5380000) return false;
        uint op1 = (w >> 16) & 7, crn = (w >> 12) & 15, crm = (w >> 8) & 15, op2 = (w >> 5) & 7;
        if (op1 == 0 && crn == 0)
        {
            switch (crm)
            {
                case 0:
                    // MIDR_EL1, MPIDR_EL1, REVIDR_EL1
                    if (op2 is not (0 or 5 or 6)) return false;
                    value = op2 == 0 ? 0xF0000UL : op2 == 5 ? 0x80000000UL : 0;
                    return true;
                case 1:
                    return false;
                default:
                    // ID_AA64PFR0_EL1 (EL0 and EL1 in AArch64, FP and AdvSIMD), ID_AA64DFR0_EL1, ID_AA64ISAR0_EL1
                    // (AES with PMULL, SHA-1, SHA-256 with SHA-512, CRC32, the LSE atomics, SHA-3), ID_AA64MMFR0_EL1
                    // (ID_AA64ISAR0_EL1 says of the optional parts what the CPU runs of them: SetIsa)
                    value = (crm, op2) switch { (4, 0) => 0x11, (5, 0) => 0x6, (6, 0) => Isar0, (7, 0) => 0x111FF000000, _ => 0 };
                    return true;
            }
        }
        if (op1 != 3) return false;
        if (crn == 13 && crm == 0 && op2 == 3) return true; // TPIDRRO_EL0: zero
        if (crn == 14 && crm == 0)
        {
            if (op2 == 0) value = 1_000_000_000; // CNTFRQ_EL0
            else if (op2 == 2) value = (ulong)(CounterBase + _runBudget - _stepBudget + _ranInStep); // CNTVCT_EL0
            else return false;
            return true;
        }
        return false;
    }
}
