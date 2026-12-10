// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nunkernel.GuestCpu;

// The engine's own interpreter: every instruction of the guest's CPU (ARMv8.0-A at EL0 with FP, AdvSIMD and the
// optional features of kwemu's contract), straight from the words, with nothing decoded ahead or kept.
//
// It is the first tier of blocks made as CIL (CpuEngineOptions.IlInterpret): code is interpreted until it has been
// reached often enough for a block, and while the block waits for the JIT (CpuEngineOptions.IlHot). And it is what
// every back end falls back on (CpuEngineOptions.Complete): an instruction without a translation, one that hands
// itself back, an access in two pages that faults, the last instructions of a slice that no block fits into.
// With it the engine needs no other interpreter behind it, and says itself what an instruction that does not
// run raises (CpuExit.Fault, Illegal, Breakpoint, Misaligned).
//
// Integer code, branches, loads and stores, which is nearly all of what is met, are in the loop below; the rest
// (FP and SIMD, exclusives and atomics, system instructions, an access that lies in two pages) is one call each
// (CpuEngine.Interpreter.Rare.cs and the files beside it).
//
// A stretch ends where a branch is taken. Where that leads on in the same page, to code that has no block and is
// not about to have one, the interpreter counts the arrival itself (PageCode.Heat, as the run loop does for code
// it finds no block for) and goes on: the way round the run loop, two lookups for a handful of instructions, cost
// as much as running them.
//
// It reads and writes the register file and NZCV as blocks made as CIL leave them at their ways out, looks into
// the TLB as they do and fills it as the run loop does for them, and takes a store into a page of code by the
// same way (FillTlb), so that what the engine knows of its pages holds whoever ran.
public sealed unsafe partial class CpuEngine
{
    /// <summary>Why the interpreter stopped.</summary>
    private enum Left
    {
        /// <summary>The instructions asked for have run, or a branch was taken to where the run loop must look.</summary>
        Done,
        /// <summary>The instruction at pc is not one it runs: the caller's interpreter's.</summary>
        NotOwn,
        /// <summary>An access to a page that is not there for it (<see cref="FaultAddress"/>); the instruction has not run.</summary>
        Fault,
        /// <summary>An SVC has retired.</summary>
        Syscall,
        /// <summary>The word at pc is no instruction of this CPU's, or one that EL0 may not run.</summary>
        Illegal,
        /// <summary>BRK.</summary>
        Breakpoint,
        /// <summary>An exclusive or acquire/release access at an address that is not a multiple of its size (<see cref="FaultAddress"/>).</summary>
        Misaligned,
    }

    private bool _own, _whole;
    private long _tlbIndexMask;
    private Left _left;
    private long _ownInstructions, _ownStretches, _ownLeftOver;
    private long _ownStepped; // (of them, those that blocks do not hold: not the first tier's)
    private int _ownMore; // (the stretches of the last call after its first)

    private void StartOwn()
    {
        _own = _il is not null && Opt.IlInterpret && !Opt.FixedOffset;
        _whole = Opt.Complete && !Opt.FixedOffset;
        _tlbIndexMask = (long)(Opt.TlbEntries - 1) << 4;
        _hotLess1 = (ushort)(Math.Clamp(Opt.IlHot, 1, BlockThere - 1) - 1);
    }

    /// <summary>
    /// Code that has no block's code yet (not made, or waiting for the JIT): run here as far as it is the engine's
    /// to interpret. True: on at the pc it left. False: the way out is exit, with the instructions that are the
    /// caller's interpreter's from pc on (<see cref="ExitCount"/>) where it is <see cref="CpuExit.Interpret"/>.
    /// </summary>
    private bool RunOwn(Block b, ulong* x, ref long budget, out CpuExit exit)
    {
        // (a slice that has ended is the caller's to end, and an interrupt its to report)
        if (!_own || !(b.Pending || b == _notMade) || budget <= 0 || **(uint**)(_state + SIrq) != 0)
        {
            // (the engine alone: a slice's end and an interrupt are a stop, whenever they are found: another CPU
            // may have raised the interrupt since the run loop looked)
            exit = _whole && (budget <= 0 || **(uint**)(_state + SIrq) != 0) ? CpuExit.Stop : NotMade(b);
            return false;
        }
        exit = CpuExit.Interpret;
        // (what another CPU announced as new code is looked at first, as before a block: the code may be gone)
        if (*(int*)(_state + SPoll) != 0) { TakeAnnounced(); return true; }
        if (b.Pending) { b.PendingHits++; _ilPendingHits++; }
        PageCode page = b.Page;
        // (for a caller that takes a block at a time, a stretch at a time)
        _stepBudget = budget;
        int ran = Interpret(x, page.Source, (int)Math.Min(budget, int.MaxValue), Opt.NoChain ? null : page.Heat, out Left left);
        budget -= ran;
        _ownInstructions += ran;
        _ownStretches += 1 + _ownMore;
        _ilStretches += _ownMore;
        switch (left)
        {
            case Left.Done:
                return true;
            case Left.Fault:
                _faults++;
                exit = CpuExit.Fault;
                return false;
            case Left.Syscall:
                exit = CpuExit.Syscall;
                return false;
            case Left.Illegal or Left.Breakpoint or Left.Misaligned when _whole:
                exit = Raised(left, *(uint*)(page.Source + (x[32] & 0xFFF)));
                return false;
            default:
                _ownLeftOver++;
                ExitCount = StretchAt(page.Source, x[32]);
                ExitWord = *(uint*)(page.Source + (x[32] & 0xFFF));
                return false;
        }
    }

    private CpuExit Raised(Left left, uint word)
    {
        ExitWord = word;
        return left switch { Left.Illegal => CpuExit.Illegal, Left.Breakpoint => CpuExit.Breakpoint, _ => CpuExit.Misaligned };
    }

    /// <summary>
    /// With <see cref="CpuEngineOptions.Complete"/>: up to count instructions from the pc in x by the interpreter,
    /// whatever they are. True: on at the pc it left. False: the way out is exit.
    /// </summary>
    private bool Step(ulong* x, ref long budget, long count, out CpuExit exit)
    {
        exit = CpuExit.Stop;
        ulong pc = x[32];
        if ((pc & 3) != 0)
        {
            FaultAddress = pc;
            exit = CpuExit.Misaligned;
            return false;
        }
        if (PageAt(pc >> 12) is not { } page)
        {
            // (a full cache is emptied first: then the page is looked for again)
            if (CacheFull && pc >> 48 == 0 && _pages.ResolveExec(pc >> 12) != null) { FlushCode(); return true; }
            FaultAddress = pc;
            FaultWrite = false;
            FaultExec = true;
            _faults++;
            exit = CpuExit.Fault;
            return false;
        }
        _stepBudget = budget;
        int ran = Interpret(x, page.Source, (int)Math.Min(Math.Min(budget, count), int.MaxValue), null, out Left left);
        budget -= ran;
        _ownInstructions += ran;
        _ownStepped += ran;
        _ownStretches++;
        switch (left)
        {
            case Left.Done:
                return true;
            case Left.Fault:
                _faults++;
                exit = CpuExit.Fault;
                return false;
            case Left.Syscall:
                exit = CpuExit.Syscall;
                return false;
            case Left.NotOwn:
                // (not yet the interpreter's: the caller's, one instruction)
                _ownLeftOver++;
                ExitCount = 1;
                ExitWord = *(uint*)(page.Source + (x[32] & 0xFFF));
                exit = CpuExit.Unsupported;
                return false;
            default:
                exit = Raised(left, *(uint*)(page.Source + (x[32] & 0xFFF)));
                return false;
        }
    }

    /// <summary>
    /// For tests: the interpreter alone, on up to count instructions from the pc in regs. <see cref="CpuExit.Block"/>:
    /// they have run, or a branch was taken; <see cref="CpuExit.Unsupported"/>: the instruction at pc is not its own;
    /// <see cref="CpuExit.Fault"/> and <see cref="CpuExit.Syscall"/> as from <see cref="Run"/>.
    /// </summary>
    public CpuExit InterpretAlone(byte* regs, ref long budget, int count)
    {
        if (Opt.FixedOffset) throw new InvalidOperationException("the engine's interpreter looks guest memory up in the TLB");
        _tlbIndexMask = (long)(Opt.TlbEntries - 1) << 4;
        ulong* x = (ulong*)regs;
        ulong pc = x[32];
        if ((pc & 3) != 0 || PageAt(pc >> 12) is not { } page) return CpuExit.NoBlock;
        _runBudget = _stepBudget = budget;
        int ran = Interpret(x, page.Source, count, null, out Left left);
        budget -= ran;
        return left switch
        {
            Left.Done => CpuExit.Block, Left.Fault => CpuExit.Fault, Left.Syscall => CpuExit.Syscall, Left.NotOwn => CpuExit.Unsupported,
            _ => Raised(left, *(uint*)(page.Source + (x[32] & 0xFFF))),
        };
    }

    // By condition (without its lowest bit, which inverts): the values of NZCV (N 8, Z 4, C 2, V 1) it holds for
    private static ReadOnlySpan<ushort> Conditions => [0xF0F0, 0xCCCC, 0xFF00, 0xAAAA, 0x0C0C, 0xAA55, 0x0A05, 0xFFFF];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Holds(uint cond, uint f) => cond >= 14 || (((uint)Conditions[(int)(cond >> 1)] >> (int)f) & 1) != (cond & 1);

    /// <summary>a + b + carry, and its NZCV.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Add64(ulong a, ulong b, uint carry, out uint f)
    {
        ulong r = a + b + carry;
        f = (uint)(r >> 63) << 3 | (r == 0 ? 4u : 0) | (r < a || (carry != 0 && r == a) ? 2u : 0) | (uint)(((a ^ r) & (b ^ r)) >> 63);
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Add32(uint a, uint b, uint carry, out uint f)
    {
        ulong wide = (ulong)a + b + carry;
        uint r = (uint)wide;
        f = r >> 31 << 3 | (r == 0 ? 4u : 0) | (uint)(wide >> 32) << 1 | ((a ^ r) & (b ^ r)) >> 31;
        return r;
    }

    /// <summary>N and Z of a result (of 32 bits: zero-extended), C and V clear.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Nz(ulong r, bool sf) => (uint)(r >> (sf ? 63 : 31)) << 3 | (r == 0 ? 4u : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Shifted(ulong v, uint type, int amount, bool sf)
    {
        if (sf)
            return type switch { 0 => v << amount, 1 => v >> amount, 2 => (ulong)((long)v >> amount), _ => BitOperations.RotateRight(v, amount) };
        uint u = (uint)v;
        return type switch { 0 => u << amount, 1 => u >> amount, 2 => (uint)((int)u >> amount), _ => BitOperations.RotateRight(u, amount) };
    }

    private static ulong Ones(int n) => n >= 64 ? ulong.MaxValue : (1UL << n) - 1;

    /// <summary>The immediate of AND, ORR, EOR and ANDS (N, immr, imms), or false where the fields are none.</summary>
    private static bool LogicalImmediate(uint w, out ulong imm)
    {
        imm = 0;
        bool sf = (int)w < 0;
        uint n = (w >> 22) & 1, immr = (w >> 16) & 63, imms = (w >> 10) & 63;
        uint high = n << 6 | (~imms & 63);
        if (high < 2 || (n != 0 && !sf)) return false;
        int size = 1 << BitOperations.Log2(high);
        uint s = imms & (uint)(size - 1), r = immr & (uint)(size - 1);
        if (s == size - 1) return false;
        ulong element = (1UL << (int)(s + 1)) - 1;
        if (r != 0) element = (element >> (int)r | element << (size - (int)r)) & Ones(size);
        for (int at = 0; at < 64; at += size) imm |= element << at;
        if (!sf) imm = (uint)imm;
        return true;
    }

    private static ulong ReverseBits(ulong v)
    {
        v = (v >> 1 & 0x5555555555555555) | (v & 0x5555555555555555) << 1;
        v = (v >> 2 & 0x3333333333333333) | (v & 0x3333333333333333) << 2;
        v = (v >> 4 & 0x0F0F0F0F0F0F0F0F) | (v & 0x0F0F0F0F0F0F0F0F) << 4;
        return BinaryPrimitives.ReverseEndianness(v);
    }

    /// <summary>
    /// The host address of bytes at a guest address, as generated code finds it; where the TLB has no entry the
    /// engine fills it as for a block's miss. Null: the access is not made here (<see cref="_left"/> says why).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* HostOf(byte* state, ulong ea, int bytes, bool write)
    {
        byte* entry = state + (write ? STlbW : STlbR) + (long)(ea >> 8 & (ulong)_tlbIndexMask);
        if (*(ulong*)entry == ((ea + (ulong)(bytes - 1)) & ~0xFFFUL)) return (byte*)((long)ea + *(long*)(entry + 8));
        return HostOfMissed(ea, bytes, write);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte* HostOfMissed(ulong ea, int bytes, bool write)
    {
        // (bytes in two pages are the caller's interpreter's)
        if ((ea & 0xFFF) + (ulong)bytes > 0x1000) { _left = Left.NotOwn; return null; }
        _noPage = false;
        if (!FillTlb(ea, write))
        {
            FaultAddress = ea;
            FaultWrite = write;
            FaultExec = false;
            _left = Left.Fault;
            return null;
        }
        byte* entry = _state + (write ? STlbW : STlbR) + (long)(ea >> 8 & (ulong)_tlbIndexMask);
        if (*(ulong*)entry == (ea & ~0xFFFUL)) return (byte*)((long)ea + *(long*)(entry + 8));
        _left = Left.NotOwn;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong LoadBytes(byte* h, int scale) => scale switch { 0 => *h, 1 => *(ushort*)h, 2 => *(uint*)h, _ => *(ulong*)h };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreBytes(byte* h, int scale, ulong v)
    {
        switch (scale)
        {
            case 0: *h = (byte)v; break;
            case 1: *(ushort*)h = (ushort)v; break;
            case 2: *(uint*)h = (uint)v; break;
            default: *(ulong*)h = v; break;
        }
    }

    /// <summary>V[t] = the 1 &lt;&lt; scale bytes at h, the rest of the register zero.</summary>
    private static void LoadVector(ulong* x, int t, byte* h, int scale)
    {
        ulong* v = (ulong*)((byte*)x + OffPc + RegsBias + 32 + 16 * t);
        if (scale == 4) { ulong low = *(ulong*)h, high = *(ulong*)(h + 8); v[0] = low; v[1] = high; return; }
        v[0] = LoadBytes(h, scale);
        v[1] = 0;
    }

    /// <summary>The low 1 &lt;&lt; scale bytes of V[t] to h.</summary>
    private static void StoreVector(ulong* x, int t, byte* h, int scale)
    {
        ulong* v = (ulong*)((byte*)x + OffPc + RegsBias + 32 + 16 * t);
        if (scale == 4) { *(ulong*)h = v[0]; *(ulong*)(h + 8) = v[1]; return; }
        StoreBytes(h, scale, v[0]);
    }

    /// <summary>
    /// Runs the instructions at the pc in x from the page whose bytes are at source: count of them at most, to a
    /// branch taken at most, and to the first that is not the interpreter's. How many have run; pc is where it left.
    /// </summary>
    private int Interpret(ulong* x, byte* source, int count, ushort[]? heat, out Left left)
    {
        byte* state = _state;
        ulong pc = x[32], start = pc;
        // (NZCV as four bits, N to V: what blocks made as CIL keep; the machine code's form is the host's)
        uint f = _managed ? *(uint*)(state + SFlags) & 15 : NzcvFromFlags(Flags) >> 28;
        int ran = 0, further = 0;
        ushort hot = _hotLess1;
        left = Left.Done;
        while (ran < count)
        {
            uint w = *(uint*)(source + (pc & 0xFFF));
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
                                if (rd != 31) x[rd] = sf ? (pc & ~0xFFFUL) + (ulong)(imm << 12) : pc + (ulong)imm;
                                break;
                            }
                        case 2:
                            {
                                // ADD, ADDS, SUB, SUBS of an immediate (Xn and, without flags, Xd: 31 is SP)
                                ulong imm = (w >> 10) & 0xFFF, a = x[rn];
                                if ((w & 1 << 22) != 0) imm <<= 12;
                                bool sub = (w & 1 << 30) != 0;
                                if ((w & 1 << 29) == 0)
                                {
                                    ulong r = sub ? a - imm : a + imm;
                                    x[rd] = sf ? r : (uint)r;
                                }
                                else
                                {
                                    ulong r = sf ? Add64(a, sub ? ~imm : imm, sub ? 1u : 0, out f) : Add32((uint)a, sub ? ~(uint)imm : (uint)imm, sub ? 1u : 0, out f);
                                    if (rd != 31) x[rd] = r;
                                }
                                break;
                            }
                        case 4:
                            {
                                // AND, ORR, EOR (Xd: 31 is SP) and ANDS of an immediate
                                if (!LogicalImmediate(w, out ulong imm)) goto rare;
                                ulong a = rn == 31 ? 0 : x[rn];
                                uint opc = (w >> 29) & 3;
                                ulong r = opc == 1 ? a | imm : opc == 2 ? a ^ imm : a & imm;
                                if (!sf) r = (uint)r;
                                if (opc != 3) x[rd] = r;
                                else
                                {
                                    f = Nz(r, sf);
                                    if (rd != 31) x[rd] = r;
                                }
                                break;
                            }
                        case 5:
                            {
                                // MOVN, MOVZ, MOVK
                                uint opc = (w >> 29) & 3;
                                int shift = (int)((w >> 21) & 3) * 16;
                                if (opc == 1 || (!sf && shift > 16)) goto rare;
                                ulong imm = (ulong)((w >> 5) & 0xFFFF) << shift;
                                ulong r = opc == 0 ? ~imm : opc == 2 ? imm : ((rd == 31 ? 0 : x[rd]) & ~(0xFFFFUL << shift)) | imm;
                                if (rd != 31) x[rd] = sf ? r : (uint)r;
                                break;
                            }
                        case 6:
                            {
                                // SBFM, BFM, UBFM: a field of Xn at the bottom of Xd, or the bottom of Xn as a field of Xd
                                uint opc = (w >> 29) & 3;
                                int immr = (int)(w >> 16) & 63, imms = (int)(w >> 10) & 63, size = sf ? 64 : 32;
                                if (opc == 3 || ((w >> 22) & 1) != (sf ? 1u : 0) || immr >= size || imms >= size) goto rare;
                                ulong src = rn == 31 ? 0 : x[rn];
                                int width, at;
                                if (imms >= immr) { width = imms - immr + 1; at = 0; src >>= immr; }
                                else { width = imms + 1; at = size - immr; }
                                ulong field = (src & Ones(width)) << at, r;
                                if (opc == 2) r = field;
                                else if (opc == 0) r = (field >> (at + width - 1) & 1) != 0 ? field | ~Ones(at + width) : field;
                                else r = ((rd == 31 ? 0 : x[rd]) & ~(Ones(width) << at)) | field;
                                if (rd != 31) x[rd] = sf ? r : (uint)r;
                                break;
                            }
                        case 7:
                            {
                                // EXTR
                                int lsb = (int)(w >> 10) & 63;
                                if ((w & 0x60200000) != 0 || ((w >> 22) & 1) != (sf ? 1u : 0) || (!sf && lsb >= 32)) goto rare;
                                ulong high = rn == 31 ? 0 : x[rn], low = rm == 31 ? 0 : x[rm], r;
                                if (sf) r = lsb == 0 ? low : low >> lsb | high << (64 - lsb);
                                else r = lsb == 0 ? (uint)low : (uint)low >> lsb | (uint)high << (32 - lsb);
                                if (rd != 31) x[rd] = r;
                                break;
                            }
                        default:
                            goto rare;
                    }
                    break;

                case 10 or 11:
                    if ((w & 0x7C000000) == 0x14000000)
                    {
                        // B, BL
                        if (sf) x[30] = pc + 4;
                        pc += (ulong)(long)((int)(w << 6) >> 4);
                        goto taken;
                    }
                    if ((w & 0x7E000000) == 0x34000000)
                    {
                        // CBZ, CBNZ
                        ulong v = rd == 31 ? 0 : x[rd];
                        if (!sf) v = (uint)v;
                        if ((v == 0) == ((w & 1 << 24) == 0)) goto taken19;
                        break;
                    }
                    if ((w & 0x7E000000) == 0x36000000)
                    {
                        // TBZ, TBNZ
                        ulong v = rd == 31 ? 0 : x[rd];
                        int bit = (int)(w >> 31 << 5 | ((w >> 19) & 31));
                        if (((v >> bit) & 1) == ((w >> 24) & 1))
                        {
                            pc += (ulong)((long)((int)(w << 13) >> 18) << 2);
                            goto taken;
                        }
                        break;
                    }
                    if ((w & 0xFF000010) == 0x54000000)
                    {
                        // B.cond
                        if (Holds(w & 15, f)) goto taken19;
                        break;
                    }
                    if ((w & 0xFF9FFC1F) == 0xD61F0000)
                    {
                        // BR, BLR, RET
                        uint opc = (w >> 21) & 3;
                        if (opc == 3) goto rare;
                        ulong target = rn == 31 ? 0 : x[rn];
                        if (opc == 1) x[30] = pc + 4;
                        pc = target;
                        goto taken;
                    }
                    if ((w & 0xFFE0001F) == 0xD4000001)
                    {
                        // SVC: retired, pc behind it
                        if (!Opt.SvcExits) { left = Left.NotOwn; goto done; }
                        pc += 4;
                        ran++;
                        left = Left.Syscall;
                        goto done;
                    }
                    if ((w & 0xFFFFF01F) == 0xD503201F) break; // hints
                    if ((w & 0xFFFFF01F) == 0xD503301F)
                    {
                        // DSB, DMB, ISB: nothing for one CPU
                        if ((w >> 5 & 7) is not (4 or 5 or 6)) goto rare;
                        if (Opt.Peers is not null) Interlocked.MemoryBarrier();
                        break;
                    }
                    if ((w & 0xFFDFFFE0) == 0xD51BD040)
                    {
                        // MRS, MSR of TPIDR_EL0
                        ulong* tpidr = (ulong*)((byte*)x + OffTpidr + RegsBias);
                        if ((w & 1 << 21) == 0) *tpidr = rd == 31 ? 0 : x[rd];
                        else if (rd != 31) x[rd] = *tpidr;
                        break;
                    }
                    goto rare;

                taken19:
                    pc += (ulong)((long)((int)(w << 8) >> 13) << 2);
                    goto taken;

                case 4 or 6 or 12 or 14:
                    {
                        uint cls = (w >> 28) & 3;
                        bool vec = (w & 1 << 26) != 0;
                        int size = (int)(w >> 30);
                        if (cls == 0) goto rare; // exclusives, acquire and release, compare and swap; structures
                        if (cls == 1)
                        {
                            // LDR and LDRSW of a literal; PRFM
                            if ((w & 1 << 24) != 0) goto rare;
                            if (size == 3) { if (vec) goto rare; break; }
                            ulong at = pc + (ulong)((long)((int)(w << 8) >> 13) << 2);
                            int scale = vec ? 2 + size : size == 1 ? 3 : 2;
                            byte* h = HostOf(state, at, 1 << scale, false);
                            if (h == null) goto missed;
                            if (vec) LoadVector(x, rd, h, scale);
                            else if (rd != 31) x[rd] = size == 2 ? (ulong)(long)*(int*)h : LoadBytes(h, scale);
                            break;
                        }
                        if (cls == 2)
                        {
                            // LDP, STP, LDPSW, and the pairs of V registers; the no-allocate forms as the others
                            int mode = (int)(w >> 23) & 3, rt2 = (int)(w >> 10) & 31;
                            bool load = (w & 1 << 22) != 0;
                            if (size == 3 || (!vec && size == 1 && (!load || mode == 0))) goto rare;
                            int scale = vec ? 2 + size : size == 2 ? 3 : 2, bytes = 1 << scale;
                            long disp = (long)((int)(w << 10) >> 25) << scale;
                            ulong ea = x[rn] + (ulong)(mode == 1 ? 0 : disp);
                            // (both halves found before anything is loaded or stored)
                            byte* h, h2;
                            if ((ea & 0xFFF) + (ulong)(2 * bytes) <= 0x1000)
                            {
                                h = HostOf(state, ea, 2 * bytes, !load);
                                if (h == null) goto missed;
                                h2 = h + bytes;
                            }
                            else
                            {
                                h = HostOf(state, ea, bytes, !load);
                                if (h == null) goto missed;
                                h2 = HostOf(state, ea + (ulong)bytes, bytes, !load);
                                if (h2 == null) goto missed;
                            }
                            if (vec)
                            {
                                if (load) { LoadVector(x, rd, h, scale); LoadVector(x, rt2, h2, scale); }
                                else { StoreVector(x, rd, h, scale); StoreVector(x, rt2, h2, scale); }
                            }
                            else if (load)
                            {
                                ulong first = size == 1 ? (ulong)(long)*(int*)h : LoadBytes(h, scale);
                                ulong second = size == 1 ? (ulong)(long)*(int*)h2 : LoadBytes(h2, scale);
                                if (rt2 != 31) x[rt2] = second;
                                if (rd != 31) x[rd] = first;
                            }
                            else
                            {
                                StoreBytes(h, scale, rd == 31 ? 0 : x[rd]);
                                StoreBytes(h2, scale, rt2 == 31 ? 0 : x[rt2]);
                            }
                            if (mode is 1 or 3) x[rn] += (ulong)disp;
                            break;
                        }
                        {
                            // The loads and stores of one register: at an unsigned offset, at a register's, at an
                            // immediate's with or without write-back (the unprivileged ones as LDUR and STUR)
                            uint opc = (w >> 22) & 3;
                            bool indexed = (w & 1 << 24) == 0 && (w & 1 << 21) == 0;
                            int mode = (int)(w >> 10) & 3;
                            if ((w & 1 << 24) == 0 && (w & 1 << 21) != 0 && (mode != 2 || (w & 1 << 14) == 0)) goto rare; // atomics; with authentication
                            bool load;
                            int scale = size;
                            if (vec)
                            {
                                if ((opc & 2) != 0) { if (size != 0) goto rare; scale = 4; }
                                if (indexed && mode == 2) goto rare;
                                load = (opc & 1) != 0;
                            }
                            else
                            {
                                if (opc == 2 && size == 3)
                                {
                                    // PRFM: nothing (it has no forms with write-back)
                                    if (indexed && mode != 0) goto rare;
                                    break;
                                }
                                if (opc == 3 && size >= 2) goto rare;
                                load = opc != 0;
                            }
                            ulong ea = x[rn];
                            long writeBack = 0;
                            if ((w & 1 << 24) != 0) ea += (ulong)((w >> 10) & 0xFFF) << scale;
                            else if (!indexed)
                            {
                                // UXTW, LSL, SXTW, SXTX, scaled by the access or not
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
                            byte* h = HostOf(state, ea, 1 << scale, !load);
                            if (h == null) goto missed;
                            if (vec)
                            {
                                if (load) LoadVector(x, rd, h, scale); else StoreVector(x, rd, h, scale);
                            }
                            else if (!load) StoreBytes(h, scale, rd == 31 ? 0 : x[rd]);
                            else
                            {
                                ulong v = opc == 1 ? LoadBytes(h, scale)
                                    : scale == 0 ? (ulong)(long)*(sbyte*)h : scale == 1 ? (ulong)(long)*(short*)h : (ulong)(long)*(int*)h;
                                if (opc == 3) v = (uint)v;
                                if (rd != 31) x[rd] = v;
                            }
                            if (indexed && mode is 1 or 3) x[rn] += (ulong)writeBack;
                            break;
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
                            if (!sf && imm6 >= 32) goto rare;
                            ulong a = rn == 31 ? 0 : x[rn], b = Shifted(rm == 31 ? 0 : x[rm], type, imm6, sf);
                            if ((w & 1 << 21) != 0) b = ~b;
                            uint opc = (w >> 29) & 3;
                            ulong r = opc == 1 ? a | b : opc == 2 ? a ^ b : a & b;
                            if (!sf) r = (uint)r;
                            if (opc == 3) f = Nz(r, sf);
                            if (rd != 31) x[rd] = r;
                            break;
                        }
                        ulong left0, right;
                        if ((w & 1 << 21) == 0)
                        {
                            // ADD, ADDS, SUB, SUBS of a shifted register
                            if (type == 3 || (!sf && imm6 >= 32)) goto rare;
                            left0 = rn == 31 ? 0 : x[rn];
                            right = Shifted(rm == 31 ? 0 : x[rm], type, imm6, sf);
                        }
                        else
                        {
                            // and of an extended one (Xn and, without flags, Xd: 31 is SP)
                            int by = (int)(w >> 10) & 7;
                            if (type != 0 || by > 4) goto rare;
                            left0 = x[rn];
                            right = rm == 31 ? 0 : x[rm];
                            right = ((w >> 13) & 7) switch
                            {
                                0 => (byte)right, 1 => (ushort)right, 2 => (uint)right, 4 => (ulong)(long)(sbyte)right,
                                5 => (ulong)(long)(short)right, 6 => (ulong)(long)(int)right, _ => right,
                            } << by;
                        }
                        ulong sum;
                        if (!sets) sum = sub ? left0 - right : left0 + right;
                        else sum = sf ? Add64(left0, sub ? ~right : right, sub ? 1u : 0, out f) : Add32((uint)left0, sub ? ~(uint)right : (uint)right, sub ? 1u : 0, out f);
                        if (!sf) sum = (uint)sum;
                        if ((w & 1 << 21) != 0 && !sets) x[rd] = sum;
                        else if (rd != 31) x[rd] = sum;
                        break;
                    }
                    switch ((w >> 21) & 15)
                    {
                        case 0:
                            {
                                // ADC, ADCS, SBC, SBCS
                                if ((w & 0xFC00) != 0) goto rare;
                                ulong a = rn == 31 ? 0 : x[rn], b = rm == 31 ? 0 : x[rm];
                                if ((w & 1 << 30) != 0) b = ~b;
                                uint carry = f >> 1 & 1;
                                ulong r;
                                if ((w & 1 << 29) != 0) r = sf ? Add64(a, b, carry, out f) : Add32((uint)a, (uint)b, carry, out f);
                                else r = a + b + carry;
                                if (rd != 31) x[rd] = sf ? r : (uint)r;
                                break;
                            }
                        case 2:
                            {
                                // CCMN, CCMP, of a register or an immediate
                                if ((w & 0x20000410) != 0x20000000) goto rare;
                                if (!Holds((w >> 12) & 15, f)) { f = w & 15; break; }
                                ulong a = rn == 31 ? 0 : x[rn], b = (w & 1 << 11) != 0 ? (ulong)rm : rm == 31 ? 0 : x[rm];
                                bool sub = (w & 1 << 30) != 0;
                                if (sf) Add64(a, sub ? ~b : b, sub ? 1u : 0, out f);
                                else Add32((uint)a, sub ? ~(uint)b : (uint)b, sub ? 1u : 0, out f);
                                break;
                            }
                        case 4:
                            {
                                // CSEL, CSINC, CSINV, CSNEG
                                if ((w & 0x20000800) != 0) goto rare;
                                ulong r;
                                if (Holds((w >> 12) & 15, f)) r = rn == 31 ? 0 : x[rn];
                                else
                                {
                                    r = rm == 31 ? 0 : x[rm];
                                    bool inverts = (w & 1 << 30) != 0, more = (w & 1 << 10) != 0;
                                    r = !inverts ? more ? r + 1 : r : more ? 0 - r : ~r;
                                }
                                if (rd != 31) x[rd] = sf ? r : (uint)r;
                                break;
                            }
                        case 6:
                            {
                                if ((w & 1 << 29) != 0) goto rare;
                                uint opcode = (w >> 10) & 63;
                                ulong a = rn == 31 ? 0 : x[rn], r;
                                if ((w & 1 << 30) != 0)
                                {
                                    // RBIT, REV16, REV, REV32, CLZ, CLS
                                    if (rm != 0) goto rare;
                                    if (!sf) a = (uint)a;
                                    switch (opcode)
                                    {
                                        case 0: r = sf ? ReverseBits(a) : ReverseBits(a << 32); break;
                                        case 1: r = (a & 0xFF00FF00FF00FF00) >> 8 | (a & 0x00FF00FF00FF00FF) << 8; break;
                                        case 2: r = sf ? (ulong)BinaryPrimitives.ReverseEndianness((uint)(a >> 32)) << 32 | BinaryPrimitives.ReverseEndianness((uint)a) : BinaryPrimitives.ReverseEndianness((uint)a); break;
                                        case 3: if (!sf) goto rare; r = BinaryPrimitives.ReverseEndianness(a); break;
                                        case 4: r = sf ? (ulong)BitOperations.LeadingZeroCount(a) : (ulong)BitOperations.LeadingZeroCount((uint)a); break;
                                        case 5: r = sf ? (ulong)BitOperations.LeadingZeroCount(a ^ (ulong)((long)a >> 1)) - 1 : (ulong)BitOperations.LeadingZeroCount((uint)a ^ (uint)((int)a >> 1)) - 1; break;
                                        default: goto rare;
                                    }
                                }
                                else
                                {
                                    // UDIV, SDIV, LSLV, LSRV, ASRV, RORV
                                    ulong b = rm == 31 ? 0 : x[rm];
                                    if (!sf) { a = (uint)a; b = (uint)b; }
                                    switch (opcode)
                                    {
                                        case 2: r = b == 0 ? 0 : a / b; break;
                                        case 3:
                                            if (sf) r = b == 0 ? 0 : b == ulong.MaxValue ? 0 - a : (ulong)((long)a / (long)b);
                                            else r = b == 0 ? 0 : b == uint.MaxValue ? 0 - a : (ulong)((int)a / (int)b);
                                            break;
                                        case 8 or 9 or 10 or 11: r = Shifted(a, opcode - 8, (int)b & (sf ? 63 : 31), sf); break;
                                        default: goto rare;
                                    }
                                }
                                if (rd != 31) x[rd] = sf ? r : (uint)r;
                                break;
                            }
                        case >= 8:
                            {
                                // MADD, MSUB, SMADDL, SMSUBL, UMADDL, UMSUBL, SMULH, UMULH
                                if ((w & 0x60000000) != 0) goto rare;
                                uint kind = (w >> 21) & 7;
                                int ra = (int)(w >> 10) & 31;
                                bool minus = (w & 1 << 15) != 0;
                                ulong a = rn == 31 ? 0 : x[rn], b = rm == 31 ? 0 : x[rm], add = ra == 31 ? 0 : x[ra], r;
                                if (kind == 0) r = a * b;
                                else if (!sf) goto rare;
                                else if (kind == 1) r = (ulong)((long)(int)a * (int)b);
                                else if (kind == 5) r = (ulong)(uint)a * (uint)b;
                                else if (kind is 2 or 6)
                                {
                                    if (minus) goto rare;
                                    if (rd != 31) x[rd] = kind == 2 ? (ulong)Math.BigMul((long)a, (long)b, out _) : Math.BigMul(a, b, out _);
                                    break;
                                }
                                else goto rare;
                                r = minus ? add - r : add + r;
                                if (rd != 31) x[rd] = sf ? r : (uint)r;
                                break;
                            }
                        default:
                            goto rare;
                    }
                    break;

                default:
                    goto rare;
            }
            ran++;
            pc += 4;
            if ((pc & 0xFFF) == 0) break; // (the page's end)
            continue;
        missed:
            // (bytes in two pages are found the long way; a fault is the instruction's end)
            if (_left != Left.NotOwn) { left = _left; goto done; }
        rare:
            {
                // The rest of the instruction set, an instruction a call: it changes nothing unless it retires
                _ranInStep = ran;
                Left how = Rare(x, w, pc, ref f);
                if (how != Left.Done) { left = how; goto done; }
                ran++;
                pc += 4;
                if ((pc & 0xFFF) == 0) break;
                continue;
            }
        taken:
            // A branch was taken, and a stretch ends. On with the next where that is in this page, has no block and
            // is not to have one now, and nothing waits for the run loop (which counts as this does: Heat)
            ran++;
            if (ran >= count || ((pc ^ start) & ~0xFFFUL) != 0 || (pc & 3) != 0) break;
            if (heat is null)
            {
                // (an engine that makes no blocks goes on in the page, unless something waits for the run loop)
                if (!_alone || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) break;
                further++;
                continue;
            }
            ref ushort reached = ref heat[(int)(pc >> 2) & 0x3FF];
            if (reached >= hot || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) break;
            reached++;
            further++;
        }
    done:
        _ownMore = further;
        x[32] = pc;
        if (_managed) *(uint*)(state + SFlags) = f;
        else Flags = FlagsFromNzcv(f << 28);
        return ran;
    }
}
