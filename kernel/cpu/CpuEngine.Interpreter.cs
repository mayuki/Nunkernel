// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nunkernel.GuestCpu;

// The engine's own interpreter: every instruction of the guest's CPU (ARMv8.0-A at EL0 with FP, AdvSIMD and the
// optional features of kwemu's contract).
//
// It is the first tier of blocks made as CIL (CpuEngineOptions.IlInterpret): code is interpreted until it has been
// reached often enough for a block, and while the block waits for the JIT (CpuEngineOptions.IlHot). It is what
// every back end falls back on (CpuEngineOptions.Complete): an instruction without a translation, one that hands
// itself back, an access in two pages that faults, the last instructions of a slice that no block fits into.
// And it is all of an engine that makes no blocks (CpuBackend.None). With it the engine needs no other
// interpreter behind it, and says itself what an instruction that does not run raises (CpuExit.Fault, Illegal,
// Breakpoint, Misaligned).
//
// Integer code, branches, loads and stores, which is nearly all of what is met, run in the loop below by a
// decoded form that is kept (CpuEngine.Interpreter.Decode.cs). Behind it is every instruction from its word, a
// call each: the same instructions again in the forms the loop has none for (CpuEngine.Interpreter.Word.cs), and
// the rest: FP and SIMD, exclusives and atomics, system instructions, an access that lies in two pages
// (CpuEngine.Interpreter.Rare.cs and the files beside it).
//
// A stretch ends where a branch is taken. Where that leads on in the same page, to code that has no block and is
// not about to have one, the interpreter counts the arrival itself (PageCode.Heat, as the run loop does for code
// it finds no block for) and goes on: the way round the run loop, two lookups for a handful of instructions, cost
// as much as running them. An engine that makes no blocks goes on in another page too, where it has been before.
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
    private uint _leftWord; // (the instruction that has not run, where the interpreter stopped at one)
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
        int ran = Interpret(x, page, (int)Math.Min(budget, int.MaxValue), Opt.NoChain ? null : page.Heat, out Left left);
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
                exit = Raised(left, _leftWord);
                return false;
            default:
                _ownLeftOver++;
                ExitCount = StretchAt(page.Source, x[32]);
                ExitWord = _leftWord;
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
        int ran = Interpret(x, page, (int)Math.Min(Math.Min(budget, count), int.MaxValue), null, out Left left);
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
                ExitWord = _leftWord;
                exit = CpuExit.Unsupported;
                return false;
            default:
                exit = Raised(left, _leftWord);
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
        int ran = Interpret(x, page, count, null, out Left left);
        budget -= ran;
        return left switch
        {
            Left.Done => CpuExit.Block, Left.Fault => CpuExit.Fault, Left.Syscall => CpuExit.Syscall, Left.NotOwn => CpuExit.Unsupported,
            _ => Raised(left, _leftWord),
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    /// <summary>a - b = r: its NZCV.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SubFlags(ulong a, ulong b, ulong r) => (uint)(r >> 63) << 3 | (r == 0 ? 4u : 0) | (a >= b ? 2u : 0) | (uint)(((a ^ b) & (a ^ r)) >> 63);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SubFlags(uint a, uint b, uint r) => r >> 31 << 3 | (r == 0 ? 4u : 0) | (a >= b ? 2u : 0) | ((a ^ b) & (a ^ r)) >> 31;

    /// <summary>a + b = r: its NZCV.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddFlags(ulong a, ulong b, ulong r) => (uint)(r >> 63) << 3 | (r == 0 ? 4u : 0) | (r < a ? 2u : 0) | (uint)(((a ^ r) & (b ^ r)) >> 63);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddFlags(uint a, uint b, uint r) => r >> 31 << 3 | (r == 0 ? 4u : 0) | (r < a ? 2u : 0) | ((a ^ r) & (b ^ r)) >> 31;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Nz(ulong r) => (uint)(r >> 63) << 3 | (r == 0 ? 4u : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Nz(uint r) => r >> 31 << 3 | (r == 0 ? 4u : 0);

    /// <summary>
    /// Runs the instructions at the pc in x, which is in the page: count of them at most, to a branch taken at most
    /// (an engine that makes no blocks: to one that the run loop must look at), and to the first that is not the
    /// interpreter's. How many have run; pc is where it left.
    /// </summary>
    /// <remarks>
    /// The instructions run in <see cref="Loop"/>, by their decoded form (CpuEngine.Interpreter.Decode.cs). What
    /// that cannot do without a call it comes back for: an instruction whose decoded form is to be made, and one
    /// that is run from its word (<see cref="One"/>): the instructions without a form of the loop's, and every load
    /// or store that finds no entry of the TLB for its bytes, which One fills, or finds to be a fault.
    /// </remarks>
    private int Interpret(ulong* x, PageCode page, int count, ushort[]? heat, out Left left)
    {
        byte* state = _state, source = page.Source;
        left = Left.Done;
        _ownMore = 0;
        if (count <= 0) return 0;
        ulong pc = x[32];
        Lap lap;
        // (NZCV as four bits, N to V: what blocks made as CIL keep; the machine code's form is the host's)
        lap.F = _managed ? *(uint*)(state + SFlags) & 15 : NzcvFromFlags(Flags) >> 28;
        lap.At = source + (pc & 0xFFF);
        lap.ToPc = (nint)(pc & ~0xFFFUL) - (nint)source;
        lap.ToOp = (nint)OpsOf(page) - ((nint)source << 2);
        lap.Mask = (ulong)_tlbIndexMask;
        lap.Hot = _hotLess1;
        lap.Alone = _alone;
        lap.Shared = Opt.Peers is not null;
        lap.More = 0;
        lap.Jump = false;
        lap.Target = 0;
        lap.Source = source;
        lap.Pages = null;
        lap.Plain = _alone && heat is null;
        if (_alone && !Opt.NoChain)
        {
            // (an engine that makes no blocks: the loop goes on in a page it has been in before, while the engine
            // has that page where it was: this one, the next time)
            if (_reached == null) _reached = (Reached*)NativeMemory.AllocZeroed(ReachedPages, (nuint)sizeof(Reached));
            lap.Pages = _reached;
            Reached* r = _reached + (page.Vpage & (ReachedPages - 1));
            r->Vpage = page.Vpage;
            r->Source = source;
            r->ToOp = lap.ToOp;
            r->Id = page.Id;
        }
        lap.Left = count;
        fixed (ushort* reached = heat)
        {
            lap.Heat = reached;
            while (true)
            {
                Why why = Loop(x, state, &lap);
                if (why == Why.Decode)
                {
                    Op* op = (Op*)(lap.ToOp + ((nint)lap.At << 2));
                    Decode(op, *(uint*)lap.At);
                    if (op->Kind == (byte)Kind.None) op->Kind = (byte)Kind.Slow;
                    continue;
                }
                if (why == Why.Slow)
                {
                    // From its word: an instruction without a form of the loop's, or an access the TLB has no entry for
                    ulong here = (ulong)((nint)lap.At + lap.ToPc);
                    uint flags = lap.F;
                    _ranInStep = count - lap.Left;
                    long stored = _unprotected;
                    Way way = One(x, *(uint*)lap.At, ref here, ref flags);
                    lap.F = flags;
                    if (way == Way.Next)
                    {
                        // (at the page's end the loop finds that for itself. Where it stored into a page of code,
                        // which may be this one, the loop goes on once the page's ops are compared with it: the
                        // run loop comes back here by OpsOf)
                        lap.At += 4;
                        if (--lap.Left != 0 && _unprotected == stored) continue;
                    }
                    else if (way == Way.Taken)
                    {
                        // (where the stretch goes on, or does not, is the loop's to say)
                        lap.Target = here;
                        lap.Jump = true;
                        continue;
                    }
                    else
                    {
                        // (an SVC has retired; anything else has not run)
                        if (way == Way.Syscall) { lap.At += 4; lap.Left--; left = Left.Syscall; }
                        else { left = _left; _leftWord = *(uint*)lap.At; }
                    }
                    lap.Target = (ulong)((nint)lap.At + lap.ToPc);
                }
                break;
            }
        }
        _ownMore = lap.More;
        x[32] = lap.Target;
        if (_managed) *(uint*)(state + SFlags) = lap.F;
        else Flags = FlagsFromNzcv(lap.F << 28);
        return count - lap.Left;
    }

    /// <summary>Why <see cref="Loop"/> came back.</summary>
    private enum Why
    {
        /// <summary>The instructions asked for have run, or the page's, or a branch was taken to where the run loop must look: <see cref="Lap.Target"/> is the pc.</summary>
        Done,
        /// <summary>The instruction at <see cref="Lap.At"/> has no decoded form yet.</summary>
        Decode,
        /// <summary>The instruction at <see cref="Lap.At"/> is to run from its word.</summary>
        Slow,
    }

    /// <summary>What <see cref="Loop"/> goes by, and where it is when it comes back.</summary>
    private struct Lap
    {
        // The instruction that runs is at At, in the host's memory, and Left of them may run, that one with them.
        // pc is At and ToPc; the instruction's op is at At, four times (an op is four words), and ToOp. After a
        // page's last instruction the ops have one more, which says that the page has ended (Kind.End)
        public byte* At;
        public byte* Source;    // the page's bytes
        public nint ToPc, ToOp;
        public ulong Mask;      // the TLB's index, in an address shifted by 8
        public ulong Target;    // where a branch was taken to, and the pc when the loop is done
        public ushort* Heat;    // PageCode.Heat, or null
        public Reached* Pages;  // (an engine that makes no blocks) the pages of code the loop may go on in, or null
        public int Left;
        public uint F;          // NZCV (N 8, Z 4, C 2, V 1)
        public int More;        // stretches after the first
        public ushort Hot;
        public bool Plain;      // the engine makes no blocks and counts no code: a branch inside the page is the loop's own
        public bool Alone;      // the engine makes no blocks
        public bool Jump;       // the instruction at At has run, from its word, and branched to Target
        public bool Shared;     // the CPU is one of several: what is atomic among them is One's
    }

    /// <summary>
    /// A page of code the interpreter has been in, of an engine that makes no blocks: where its bytes and its ops
    /// are, for as long as the engine has the page with this id at its address (<see cref="PageAt"/>).
    /// </summary>
    private struct Reached
    {
        public ulong Vpage;
        public byte* Source;
        public nint ToOp;
        public uint Id;
    }

    private const int ReachedPages = 4096;
    private Reached* _reached;

    /// <summary>
    /// The interpreter's loop: the instructions from <see cref="Lap.At"/> on, by their decoded forms. It calls
    /// nothing, so that what it goes by stays in registers from one instruction to the next.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Why Loop(ulong* x, byte* state, Lap* lap)
    {
        byte* at = lap->At;
        nint toPc = lap->ToPc, toOp = lap->ToOp;
        uint f = lap->F;
        ulong target;
        int left = lap->Left;
        nint by, isTaken;
        Op* op;
        Why why = Why.Done;
        if (lap->Jump)
        {
            lap->Jump = false;
            target = lap->Target;
            goto taken;
        }
    top:
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.None: goto None_; case Kind.End: goto End_; case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adr: goto Adr_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.AddsImm64: goto AddsImm64_; case Kind.AddsImm32: goto AddsImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmnImm64: goto CmnImm64_; case Kind.CmnImm32: goto CmnImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm64: goto OrrImm64_; case Kind.OrrImm32: goto OrrImm32_; case Kind.EorImm64: goto EorImm64_; case Kind.EorImm32: goto EorImm32_; case Kind.AndsImm64: goto AndsImm64_; case Kind.AndsImm32: goto AndsImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.TstImm32: goto TstImm32_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Sbfm32: goto Sbfm32_; case Kind.Bfm64: goto Bfm64_; case Kind.Bfm32: goto Bfm32_; case Kind.Extr64: goto Extr64_; case Kind.Extr32: goto Extr32_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Neg64: goto Neg64_; case Kind.Neg32: goto Neg32_; case Kind.Adds64: goto Adds64_; case Kind.Adds32: goto Adds32_; case Kind.Subs64: goto Subs64_; case Kind.Subs32: goto Subs32_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.AddExt64: goto AddExt64_; case Kind.SubExt64: goto SubExt64_; case Kind.CmpExt64: goto CmpExt64_; case Kind.And64: goto And64_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Eor64: goto Eor64_; case Kind.Eor32: goto Eor32_; case Kind.Ands64: goto Ands64_; case Kind.Ands32: goto Ands32_; case Kind.Tst64: goto Tst64_; case Kind.Tst32: goto Tst32_; case Kind.Csel64: goto Csel64_; case Kind.Csel32: goto Csel32_; case Kind.Csinc64: goto Csinc64_; case Kind.Csinc32: goto Csinc32_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.CcmpReg64: goto CcmpReg64_; case Kind.CcmpReg32: goto CcmpReg32_; case Kind.Mul64: goto Mul64_; case Kind.Mul32: goto Mul32_; case Kind.Madd64: goto Madd64_; case Kind.Madd32: goto Madd32_; case Kind.Umull: goto Umull_; case Kind.Smull: goto Smull_; case Kind.Lslv64: goto Lslv64_; case Kind.Lslv32: goto Lslv32_; case Kind.Lsrv64: goto Lsrv64_; case Kind.Lsrv32: goto Lsrv32_; case Kind.Clz64: goto Clz64_; case Kind.Clz32: goto Clz32_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.LdS32: goto LdS32_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.StR64: goto StR64_; case Kind.StR32: goto StR32_; case Kind.StR16: goto StR16_; case Kind.StR8: goto StR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.StpZ64: goto StpZ64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPost64: goto StpPost64_; case Kind.LdpPre64: goto LdpPre64_; case Kind.StpPre64: goto StpPre64_; case Kind.LdV32: goto LdV32_; case Kind.LdV64: goto LdV64_; case Kind.LdV128: goto LdV128_; case Kind.StV32: goto StV32_; case Kind.StV64: goto StV64_; case Kind.StV128: goto StV128_; case Kind.LdpV64: goto LdpV64_; case Kind.StpV64: goto StpV64_; case Kind.LdpV128: goto LdpV128_; case Kind.StpV128: goto StpV128_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; case Kind.Br: goto Br_; case Kind.Blr: goto Blr_; case Kind.MrsTpidr: goto MrsTpidr_; case Kind.MsrTpidr: goto MsrTpidr_; case Kind.MrsFpcr: goto MrsFpcr_; case Kind.FmovXD: goto FmovXD_; case Kind.FmovWS: goto FmovWS_; case Kind.FmovDX: goto FmovDX_; case Kind.FmovSW: goto FmovSW_; case Kind.LdLit64: goto LdLit64_; case Kind.LdLit32: goto LdLit32_; case Kind.LdLitS32: goto LdLitS32_; case Kind.LdS16: goto LdS16_; case Kind.LdS8: goto LdS8_; case Kind.LdS16W: goto LdS16W_; case Kind.LdS8W: goto LdS8W_; case Kind.LdRS32: goto LdRS32_; case Kind.LdRS16: goto LdRS16_; case Kind.LdRS8: goto LdRS8_; case Kind.LdRS16W: goto LdRS16W_; case Kind.LdRS8W: goto LdRS8W_; case Kind.Ldp32: goto Ldp32_; case Kind.Stp32: goto Stp32_; case Kind.LdRV32: goto LdRV32_; case Kind.LdRV64: goto LdRV64_; case Kind.LdRV128: goto LdRV128_; case Kind.StRV32: goto StRV32_; case Kind.StRV64: goto StRV64_; case Kind.StRV128: goto StRV128_; case Kind.MovOp64: goto MovOp64_; case Kind.MovOp32: goto MovOp32_; case Kind.AddOp64: goto AddOp64_; case Kind.AddOp32: goto AddOp32_; case Kind.SubOp64: goto SubOp64_; case Kind.SubOp32: goto SubOp32_; case Kind.CmpOp64: goto CmpOp64_; case Kind.CmpOp32: goto CmpOp32_; case Kind.Cmn64: goto Cmn64_; case Kind.Cmn32: goto Cmn32_; case Kind.AddExt32: goto AddExt32_; case Kind.SubExt32: goto SubExt32_; case Kind.CmpExt32: goto CmpExt32_; case Kind.CselG64: goto CselG64_; case Kind.CselG32: goto CselG32_; case Kind.CcmnImm64: goto CcmnImm64_; case Kind.CcmnImm32: goto CcmnImm32_; case Kind.CcmnReg64: goto CcmnReg64_; case Kind.CcmnReg32: goto CcmnReg32_; case Kind.Msub64: goto Msub64_; case Kind.Msub32: goto Msub32_; case Kind.Umaddl: goto Umaddl_; case Kind.Smaddl: goto Smaddl_; case Kind.Umulh: goto Umulh_; case Kind.Smulh: goto Smulh_; case Kind.Asrv64: goto Asrv64_; case Kind.Asrv32: goto Asrv32_; case Kind.Udiv64: goto Udiv64_; case Kind.Udiv32: goto Udiv32_; case Kind.Sdiv64: goto Sdiv64_; case Kind.Sdiv32: goto Sdiv32_; case Kind.Rbit64: goto Rbit64_; case Kind.Rbit32: goto Rbit32_; case Kind.Rev64: goto Rev64_; case Kind.Rev32: goto Rev32_; case Kind.LdAr64: goto LdAr64_; case Kind.LdAr32: goto LdAr32_; case Kind.LdAr16: goto LdAr16_; case Kind.LdAr8: goto LdAr8_; case Kind.StLr64: goto StLr64_; case Kind.StLr32: goto StLr32_; case Kind.StLr16: goto StLr16_; case Kind.StLr8: goto StLr8_; default: why = Why.Slow; goto back; }
    None_:
        {
                why = Why.Decode;
                goto back;
        }
    End_:
        {
                goto ended;
        }
    Nop_:
        {
                goto Nop_n;

            // ---- constants and moves ----
        }
    Nop_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    MovImm_:
        { x[op->A] = (ulong)op->Imm; goto MovImm_n;
        }
    MovImm_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Mov64_:
        { x[op->A] = x[op->B]; goto Mov64_n;
        }
    Mov64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Mov32_:
        { x[op->A] = (uint)x[op->B]; goto Mov32_n;
        }
    Mov32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Movk64_:
        { x[op->A] = (x[op->A] & ~(0xFFFFUL << op->B)) | (ulong)op->Imm; goto Movk64_n;
        }
    Movk64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Movk32_:
        { x[op->A] = (uint)((x[op->A] & ~(0xFFFFUL << op->B)) | (ulong)op->Imm); goto Movk32_n;
        }
    Movk32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Adr_:
        { x[op->A] = (ulong)((nint)at + toPc + (nint)op->Imm); goto Adr_n;
        }
    Adr_n:
        goto next;
    Adrp_:
        { x[op->A] = (ulong)((nint)lap->Source + toPc + (nint)op->Imm); goto Adrp_n;

            // ---- an immediate ----
        }
    Adrp_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    AddImm64_:
        { x[op->A] = x[op->B] + (ulong)op->Imm; goto AddImm64_n;
        }
    AddImm64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    AddImm32_:
        { x[op->A] = (uint)(x[op->B] + (ulong)op->Imm); goto AddImm32_n;
        }
    AddImm32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    AddsImm64_:
        { { ulong a = x[op->B], b = (ulong)op->Imm, r = a + b; f = AddFlags(a, b, r); x[op->A] = r; goto AddsImm64_n; }
        }
    AddsImm64_n:
        goto next;
    AddsImm32_:
        { { uint a = (uint)x[op->B], b = (uint)op->Imm, r = a + b; f = AddFlags(a, b, r); x[op->A] = r; goto AddsImm32_n; }
        }
    AddsImm32_n:
        goto next;
    SubsImm64_:
        { { ulong a = x[op->B], b = (ulong)op->Imm, r = a - b; f = SubFlags(a, b, r); x[op->A] = r; goto SubsImm64_n; }
        }
    SubsImm64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    SubsImm32_:
        { { uint a = (uint)x[op->B], b = (uint)op->Imm, r = a - b; f = SubFlags(a, b, r); x[op->A] = r; goto SubsImm32_n; }
        }
    SubsImm32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    CmnImm64_:
        { { ulong a = x[op->B], b = (ulong)op->Imm; f = AddFlags(a, b, a + b); goto CmnImm64_n; }
        }
    CmnImm64_n:
        goto next;
    CmnImm32_:
        { { uint a = (uint)x[op->B], b = (uint)op->Imm; f = AddFlags(a, b, a + b); goto CmnImm32_n; }
        }
    CmnImm32_n:
        goto next;
    CmpImm64_:
        { { ulong a = x[op->B], b = (ulong)op->Imm; f = SubFlags(a, b, a - b); goto CmpImm64_n; }
        }
    CmpImm64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    CmpImm32_:
        { { uint a = (uint)x[op->B], b = (uint)op->Imm; f = SubFlags(a, b, a - b); goto CmpImm32_n; }
        }
    CmpImm32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    AndImm_:
        { x[op->A] = x[op->B] & (ulong)op->Imm; goto AndImm_n;
        }
    AndImm_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    OrrImm64_:
        { x[op->A] = x[op->B] | (ulong)op->Imm; goto OrrImm64_n;
        }
    OrrImm64_n:
        goto next;
    OrrImm32_:
        { x[op->A] = (uint)x[op->B] | (ulong)op->Imm; goto OrrImm32_n;
        }
    OrrImm32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    EorImm64_:
        { x[op->A] = x[op->B] ^ (ulong)op->Imm; goto EorImm64_n;
        }
    EorImm64_n:
        goto next;
    EorImm32_:
        { x[op->A] = (uint)x[op->B] ^ (ulong)op->Imm; goto EorImm32_n;
        }
    EorImm32_n:
        goto next;
    AndsImm64_:
        { { ulong r = x[op->B] & (ulong)op->Imm; f = Nz(r); x[op->A] = r; goto AndsImm64_n; }
        }
    AndsImm64_n:
        goto next;
    AndsImm32_:
        { { uint r = (uint)x[op->B] & (uint)op->Imm; f = Nz(r); x[op->A] = r; goto AndsImm32_n; }
        }
    AndsImm32_n:
        goto next;
    TstImm64_:
        { f = Nz(x[op->B] & (ulong)op->Imm); goto TstImm64_n;
        }
    TstImm64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    TstImm32_:
        { f = Nz((uint)x[op->B] & (uint)op->Imm); goto TstImm32_n;

            // ---- fields ----
        }
    TstImm32_n:
        goto next;
    Ubfm_:
        { x[op->A] = (x[op->B] << op->C) >> (int)op->Imm; goto Ubfm_n;
        }
    Ubfm_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Sbfm64_:
        { x[op->A] = (ulong)((long)(x[op->B] << op->C) >> (int)op->Imm); goto Sbfm64_n;
        }
    Sbfm64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Sbfm32_:
        { x[op->A] = (uint)((long)(x[op->B] << op->C) >> (int)op->Imm); goto Sbfm32_n;
        }
    Sbfm32_n:
        goto next;
    Bfm64_:
        { { ulong m = (ulong)op->Imm; x[op->A] = (x[op->A] & ~m) | (BitOperations.RotateRight(x[op->B], op->C) & m); goto Bfm64_n; }
        }
    Bfm64_n:
        goto next;
    Bfm32_:
        { { uint m = (uint)op->Imm; x[op->A] = ((uint)x[op->A] & ~m) | (BitOperations.RotateRight((uint)x[op->B], op->C) & m); goto Bfm32_n; }
        }
    Bfm32_n:
        goto next;
    Extr64_:
        { x[op->A] = x[op->C] >> (int)op->Imm | x[op->B] << (64 - (int)op->Imm); goto Extr64_n;
        }
    Extr64_n:
        goto next;
    Extr32_:
        { x[op->A] = (uint)x[op->C] >> (int)op->Imm | (uint)x[op->B] << (32 - (int)op->Imm); goto Extr32_n;

            // ---- registers ----
        }
    Extr32_n:
        goto next;
    Add64_:
        { x[op->A] = x[op->B] + (x[op->C] << (int)op->Imm); goto Add64_n;
        }
    Add64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Add32_:
        { x[op->A] = (uint)(x[op->B] + (x[op->C] << (int)op->Imm)); goto Add32_n;
        }
    Add32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Sub64_:
        { x[op->A] = x[op->B] - (x[op->C] << (int)op->Imm); goto Sub64_n;
        }
    Sub64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Sub32_:
        { x[op->A] = (uint)(x[op->B] - (x[op->C] << (int)op->Imm)); goto Sub32_n;
        }
    Sub32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Neg64_:
        { x[op->A] = 0 - (x[op->C] << (int)op->Imm); goto Neg64_n;
        }
    Neg64_n:
        goto next;
    Neg32_:
        { x[op->A] = (uint)(0 - (x[op->C] << (int)op->Imm)); goto Neg32_n;
        }
    Neg32_n:
        goto next;
    Adds64_:
        { { ulong a = x[op->B], b = x[op->C], r = a + b; f = AddFlags(a, b, r); x[op->A] = r; goto Adds64_n; }
        }
    Adds64_n:
        goto next;
    Adds32_:
        { { uint a = (uint)x[op->B], b = (uint)x[op->C], r = a + b; f = AddFlags(a, b, r); x[op->A] = r; goto Adds32_n; }
        }
    Adds32_n:
        goto next;
    Subs64_:
        { { ulong a = x[op->B], b = x[op->C], r = a - b; f = SubFlags(a, b, r); x[op->A] = r; goto Subs64_n; }
        }
    Subs64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Subs32_:
        { { uint a = (uint)x[op->B], b = (uint)x[op->C], r = a - b; f = SubFlags(a, b, r); x[op->A] = r; goto Subs32_n; }
        }
    Subs32_n:
        goto next;
    Cmp64_:
        { { ulong a = x[op->B], b = x[op->C]; f = SubFlags(a, b, a - b); goto Cmp64_n; }
        }
    Cmp64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Cmp32_:
        { { uint a = (uint)x[op->B], b = (uint)x[op->C]; f = SubFlags(a, b, a - b); goto Cmp32_n; }
        }
    Cmp32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    AddExt64_:
        { x[op->A] = x[op->B] + Extended(x[op->C], op->Imm); goto AddExt64_n;
        }
    AddExt64_n:
        goto next;
    SubExt64_:
        { x[op->A] = x[op->B] - Extended(x[op->C], op->Imm); goto SubExt64_n;
        }
    SubExt64_n:
        goto next;
    CmpExt64_:
        { { ulong a = x[op->B], b = Extended(x[op->C], op->Imm); f = SubFlags(a, b, a - b); goto CmpExt64_n; }
        }
    CmpExt64_n:
        goto next;
    And64_:
        { x[op->A] = x[op->B] & Operand(x[op->C], op->Imm); goto And64_n;
        }
    And64_n:
        goto next;
    And32_:
        { x[op->A] = (uint)(x[op->B] & Operand((uint)x[op->C], op->Imm)); goto And32_n;
        }
    And32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Orr64_:
        { x[op->A] = x[op->B] | Operand(x[op->C], op->Imm); goto Orr64_n;
        }
    Orr64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Orr32_:
        { x[op->A] = (uint)(x[op->B] | Operand((uint)x[op->C], op->Imm)); goto Orr32_n;
        }
    Orr32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Eor64_:
        { x[op->A] = x[op->B] ^ Operand(x[op->C], op->Imm); goto Eor64_n;
        }
    Eor64_n:
        goto next;
    Eor32_:
        { x[op->A] = (uint)(x[op->B] ^ Operand((uint)x[op->C], op->Imm)); goto Eor32_n;
        }
    Eor32_n:
        goto next;
    Ands64_:
        { { ulong r = x[op->B] & Operand(x[op->C], op->Imm); f = Nz(r); x[op->A] = r; goto Ands64_n; }
        }
    Ands64_n:
        goto next;
    Ands32_:
        { { uint r = (uint)(x[op->B] & Operand((uint)x[op->C], op->Imm)); f = Nz(r); x[op->A] = r; goto Ands32_n; }
        }
    Ands32_n:
        goto next;
    Tst64_:
        { f = Nz(x[op->B] & Operand(x[op->C], op->Imm)); goto Tst64_n;
        }
    Tst64_n:
        goto next;
    Tst32_:
        { f = Nz((uint)(x[op->B] & Operand((uint)x[op->C], op->Imm))); goto Tst32_n;

            // ---- by a condition ----
        }
    Tst32_n:
        goto next;
    Csel64_:
        { x[op->A] = ((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C]; goto Csel64_n;
        }
    Csel64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Csel32_:
        { x[op->A] = (uint)(((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C]); goto Csel32_n;
        }
    Csel32_n:
        goto next;
    Csinc64_:
        { x[op->A] = ((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C] + 1; goto Csinc64_n;
        }
    Csinc64_n:
        goto next;
    Csinc32_:
        { x[op->A] = (uint)(((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C] + 1); goto Csinc32_n;
        }
    Csinc32_n:
        goto next;
    Cset_:
        { x[op->A] = (ulong)(op->Imm >> (int)f) & 1; goto Cset_n;
        }
    Cset_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    CcmpImm64_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmpImm64_n; }
                    ulong a = x[op->B], b = op->C;
                    f = SubFlags(a, b, a - b);
                    goto CcmpImm64_n;
                }
        }
    CcmpImm64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    CcmpImm32_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmpImm32_n; }
                    uint a = (uint)x[op->B], b = op->C;
                    f = SubFlags(a, b, a - b);
                    goto CcmpImm32_n;
                }
        }
    CcmpImm32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    CcmpReg64_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmpReg64_n; }
                    ulong a = x[op->B], b = x[op->C];
                    f = SubFlags(a, b, a - b);
                    goto CcmpReg64_n;
                }
        }
    CcmpReg64_n:
        goto next;
    CcmpReg32_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmpReg32_n; }
                    uint a = (uint)x[op->B], b = (uint)x[op->C];
                    f = SubFlags(a, b, a - b);
                    goto CcmpReg32_n;
                }

            // ---- products, shifts by a register ----
        }
    CcmpReg32_n:
        goto next;
    Mul64_:
        { x[op->A] = x[op->B] * x[op->C]; goto Mul64_n;
        }
    Mul64_n:
        goto next;
    Mul32_:
        { x[op->A] = (uint)(x[op->B] * x[op->C]); goto Mul32_n;
        }
    Mul32_n:
        goto next;
    Madd64_:
        { x[op->A] = x[(int)op->Imm] + x[op->B] * x[op->C]; goto Madd64_n;
        }
    Madd64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Madd32_:
        { x[op->A] = (uint)(x[(int)op->Imm] + x[op->B] * x[op->C]); goto Madd32_n;
        }
    Madd32_n:
        goto next;
    Umull_:
        { x[op->A] = (ulong)(uint)x[op->B] * (uint)x[op->C]; goto Umull_n;
        }
    Umull_n:
        goto next;
    Smull_:
        { x[op->A] = (ulong)((long)(int)x[op->B] * (int)x[op->C]); goto Smull_n;
        }
    Smull_n:
        goto next;
    Lslv64_:
        { x[op->A] = x[op->B] << (int)x[op->C]; goto Lslv64_n;
        }
    Lslv64_n:
        goto next;
    Lslv32_:
        { x[op->A] = (uint)x[op->B] << (int)x[op->C]; goto Lslv32_n;
        }
    Lslv32_n:
        goto next;
    Lsrv64_:
        { x[op->A] = x[op->B] >> (int)x[op->C]; goto Lsrv64_n;
        }
    Lsrv64_n:
        goto next;
    Lsrv32_:
        { x[op->A] = (uint)x[op->B] >> (int)x[op->C]; goto Lsrv32_n;
        }
    Lsrv32_n:
        goto next;
    Clz64_:
        { x[op->A] = (ulong)BitOperations.LeadingZeroCount(x[op->B]); goto Clz64_n;
        }
    Clz64_n:
        goto next;
    Clz32_:
        { x[op->A] = (ulong)BitOperations.LeadingZeroCount((uint)x[op->B]); goto Clz32_n;

            // ---- loads and stores: where the TLB has the bytes ----
        }
    Clz32_n:
        goto next;
    Ld64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    goto Ld64_n;
                }
        }
    Ld64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Ld32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    goto Ld32_n;
                }
        }
    Ld32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Ld16_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    goto Ld16_n;
                }
        }
    Ld16_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Ld8_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    goto Ld8_n;
                }
        }
    Ld8_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdS32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = (ulong)(long)*(int*)(ea + *(ulong*)(e + 8));
                    goto LdS32_n;
                }
        }
    LdS32_n:
        goto next;
    St64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = x[op->A];
                    goto St64_n;
                }
        }
    St64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    St32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)x[op->A];
                    goto St32_n;
                }
        }
    St32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    St16_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)x[op->A];
                    goto St16_n;
                }
        }
    St16_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    St8_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)x[op->A];
                    goto St8_n;
                }
        }
    St8_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StZ64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = 0;
                    goto StZ64_n;
                }
        }
    StZ64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StZ32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = 0;
                    goto StZ32_n;
                }
        }
    StZ32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StZ16_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = 0;
                    goto StZ16_n;
                }
        }
    StZ16_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StZ8_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = 0;
                    goto StZ8_n;
                }
        }
    StZ8_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdR64_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    goto LdR64_n;
                }
        }
    LdR64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdR32_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    goto LdR32_n;
                }
        }
    LdR32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdR16_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    goto LdR16_n;
                }
        }
    LdR16_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdR8_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    goto LdR8_n;
                }
        }
    LdR8_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StR64_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = Zr(x, op->A);
                    goto StR64_n;
                }
        }
    StR64_n:
        goto next;
    StR32_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)Zr(x, op->A);
                    goto StR32_n;
                }
        }
    StR32_n:
        goto next;
    StR16_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)Zr(x, op->A);
                    goto StR16_n;
                }
        }
    StR16_n:
        goto next;
    StR8_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)Zr(x, op->A);
                    goto StR8_n;
                }

            // (with write-back: C says whether the offset is the access's too)
        }
    StR8_n:
        goto next;
    LdWb64_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    goto LdWb64_n;
                }
        }
    LdWb64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdWb32_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    goto LdWb32_n;
                }
        }
    LdWb32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdWb16_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    goto LdWb16_n;
                }
        }
    LdWb16_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdWb8_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    goto LdWb8_n;
                }
        }
    LdWb8_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StWb64_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    goto StWb64_n;
                }
        }
    StWb64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StWb32_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    goto StWb32_n;
                }
        }
    StWb32_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StWb16_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    goto StWb16_n;
                }
        }
    StWb16_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StWb8_:
        {
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    goto StWb8_n;
                }

            // (pairs: both halves in one page, or the slow way)
        }
    StWb8_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Ldp64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    ulong first = h[0], second = h[1];
                    x[op->C] = second;
                    x[op->A] = first;
                    goto Ldp64_n;
                }
        }
    Ldp64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    Stp64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = Zr(x, op->A);
                    h[1] = Zr(x, op->C);
                    goto Stp64_n;
                }
        }
    Stp64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StpZ64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = 0;
                    h[1] = 0;
                    goto StpZ64_n;
                }
        }
    StpZ64_n:
        goto next;
    LdpPost64_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    ulong first = h[0], second = h[1];
                    x[op->C] = second;
                    x[op->A] = first;
                    x[op->B] = ea + (ulong)op->Imm;
                    goto LdpPost64_n;
                }
        }
    LdpPost64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    StpPost64_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = Zr(x, op->A);
                    h[1] = Zr(x, op->C);
                    x[op->B] = ea + (ulong)op->Imm;
                    goto StpPost64_n;
                }
        }
    StpPost64_n:
        goto next;
    LdpPre64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    ulong first = h[0], second = h[1];
                    x[op->C] = second;
                    x[op->A] = first;
                    x[op->B] = ea;
                    goto LdpPre64_n;
                }
        }
    LdpPre64_n:
        goto next;
    StpPre64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = Zr(x, op->A);
                    h[1] = Zr(x, op->C);
                    x[op->B] = ea;
                    goto StpPre64_n;
                }

            // (V registers: they are behind the others, 16 bytes each; a load of less clears the rest)
        }
    StpPre64_n:
        at += 4;
        if (--left == 0) goto done;
        op = (Op*)(toOp + ((nint)at << 2));
        switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
    LdV32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* v = x + KV / 8 + 2 * op->A;
                    v[0] = *(uint*)(ea + *(ulong*)(e + 8));
                    v[1] = 0;
                    goto LdV32_n;
                }
        }
    LdV32_n:
        goto next;
    LdV64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* v = x + KV / 8 + 2 * op->A;
                    v[0] = *(ulong*)(ea + *(ulong*)(e + 8));
                    v[1] = 0;
                    goto LdV64_n;
                }
        }
    LdV64_n:
        goto next;
    LdV128_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A;
                    ulong low = h[0], high = h[1];
                    v[0] = low;
                    v[1] = high;
                    goto LdV128_n;
                }
        }
    LdV128_n:
        goto next;
    StV32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)x[KV / 8 + 2 * op->A];
                    goto StV32_n;
                }
        }
    StV32_n:
        goto next;
    StV64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = x[KV / 8 + 2 * op->A];
                    goto StV64_n;
                }
        }
    StV64_n:
        goto next;
    StV128_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A;
                    h[0] = v[0];
                    h[1] = v[1];
                    goto StV128_n;
                }
        }
    StV128_n:
        goto next;
    LdpV64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A, v2 = x + KV / 8 + 2 * op->C;
                    ulong first = h[0], second = h[1];
                    v[0] = first;
                    v[1] = 0;
                    v2[0] = second;
                    v2[1] = 0;
                    goto LdpV64_n;
                }
        }
    LdpV64_n:
        goto next;
    StpV64_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = x[KV / 8 + 2 * op->A];
                    h[1] = x[KV / 8 + 2 * op->C];
                    goto StpV64_n;
                }
        }
    StpV64_n:
        goto next;
    LdpV128_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 31) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A, v2 = x + KV / 8 + 2 * op->C;
                    ulong a = h[0], b = h[1], c = h[2], d = h[3];
                    v[0] = a;
                    v[1] = b;
                    v2[0] = c;
                    v2[1] = d;
                    goto LdpV128_n;
                }
        }
    LdpV128_n:
        goto next;
    StpV128_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 31) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A, v2 = x + KV / 8 + 2 * op->C;
                    h[0] = v[0];
                    h[1] = v[1];
                    h[2] = v2[0];
                    h[3] = v2[1];
                    goto StpV128_n;
                }

            // ---- branches ----
            // (one that stays in the page goes on at the instruction it leads to, taken or not, with nothing
            // that is decided by which: `jump`. by: how far from this instruction; isTaken: all ones or none)
        }
    StpV128_n:
        goto next;
    B_:
        {
                by = (nint)op->Imm;
                isTaken = -1;
                goto B_j;
        }
    B_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Bl_:
        {
                x[30] = (ulong)((nint)at + toPc + 4);
                by = (nint)op->Imm;
                isTaken = -1;
                goto Bl_j;
        }
    Bl_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Bcond_:
        {
                isTaken = -(nint)((uint)(op->Mask >> (int)f) & 1);
                by = (nint)op->Imm;
                goto Bcond_j;
        }
    Bcond_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Cbz64_:
        { { ulong v = x[op->A]; isTaken = (nint)((v - 1) & ~v) >> 63; by = (nint)op->Imm; goto Cbz64_j; }
        }
    Cbz64_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Cbz32_:
        { { ulong v = (uint)x[op->A]; isTaken = (nint)((v - 1) & ~v) >> 63; by = (nint)op->Imm; goto Cbz32_j; }
        }
    Cbz32_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Cbnz64_:
        { { ulong v = x[op->A]; isTaken = ~((nint)((v - 1) & ~v) >> 63); by = (nint)op->Imm; goto Cbnz64_j; }
        }
    Cbnz64_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Cbnz32_:
        { { ulong v = (uint)x[op->A]; isTaken = ~((nint)((v - 1) & ~v) >> 63); by = (nint)op->Imm; goto Cbnz32_j; }
        }
    Cbnz32_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Tbz_:
        { isTaken = (nint)((x[op->A] >> op->C) & 1) - 1; by = (nint)op->Imm; goto Tbz_j;
        }
    Tbz_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Tbnz_:
        { isTaken = -(nint)((x[op->A] >> op->C) & 1); by = (nint)op->Imm; goto Tbnz_j;
        }
    Tbnz_j:
        {
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
            op = (Op*)(toOp + ((nint)at << 2));
            switch ((Kind)op->Kind) { case Kind.Nop: goto Nop_; case Kind.MovImm: goto MovImm_; case Kind.Mov64: goto Mov64_; case Kind.Mov32: goto Mov32_; case Kind.Movk64: goto Movk64_; case Kind.Movk32: goto Movk32_; case Kind.Adrp: goto Adrp_; case Kind.AddImm64: goto AddImm64_; case Kind.AddImm32: goto AddImm32_; case Kind.SubsImm64: goto SubsImm64_; case Kind.SubsImm32: goto SubsImm32_; case Kind.CmpImm64: goto CmpImm64_; case Kind.CmpImm32: goto CmpImm32_; case Kind.AndImm: goto AndImm_; case Kind.OrrImm32: goto OrrImm32_; case Kind.TstImm64: goto TstImm64_; case Kind.Ubfm: goto Ubfm_; case Kind.Sbfm64: goto Sbfm64_; case Kind.Add64: goto Add64_; case Kind.Add32: goto Add32_; case Kind.Sub64: goto Sub64_; case Kind.Sub32: goto Sub32_; case Kind.Subs64: goto Subs64_; case Kind.Cmp64: goto Cmp64_; case Kind.Cmp32: goto Cmp32_; case Kind.And32: goto And32_; case Kind.Orr64: goto Orr64_; case Kind.Orr32: goto Orr32_; case Kind.Csel64: goto Csel64_; case Kind.Cset: goto Cset_; case Kind.CcmpImm64: goto CcmpImm64_; case Kind.CcmpImm32: goto CcmpImm32_; case Kind.Madd64: goto Madd64_; case Kind.Ld64: goto Ld64_; case Kind.Ld32: goto Ld32_; case Kind.Ld16: goto Ld16_; case Kind.Ld8: goto Ld8_; case Kind.St64: goto St64_; case Kind.St32: goto St32_; case Kind.St16: goto St16_; case Kind.St8: goto St8_; case Kind.StZ64: goto StZ64_; case Kind.StZ32: goto StZ32_; case Kind.StZ16: goto StZ16_; case Kind.StZ8: goto StZ8_; case Kind.LdR64: goto LdR64_; case Kind.LdR32: goto LdR32_; case Kind.LdR16: goto LdR16_; case Kind.LdR8: goto LdR8_; case Kind.LdWb64: goto LdWb64_; case Kind.LdWb32: goto LdWb32_; case Kind.LdWb16: goto LdWb16_; case Kind.LdWb8: goto LdWb8_; case Kind.StWb64: goto StWb64_; case Kind.StWb32: goto StWb32_; case Kind.StWb16: goto StWb16_; case Kind.StWb8: goto StWb8_; case Kind.Ldp64: goto Ldp64_; case Kind.Stp64: goto Stp64_; case Kind.LdpPost64: goto LdpPost64_; case Kind.StpPre64: goto StpPre64_; case Kind.B: goto B_; case Kind.Bl: goto Bl_; case Kind.Bcond: goto Bcond_; case Kind.Cbz64: goto Cbz64_; case Kind.Cbz32: goto Cbz32_; case Kind.Cbnz64: goto Cbnz64_; case Kind.Cbnz32: goto Cbnz32_; case Kind.Tbz: goto Tbz_; case Kind.Tbnz: goto Tbnz_; default: goto top; }
        }
    Br_:
        {
                target = x[op->B];
                goto taken;
        }
    Blr_:
        {
                target = x[op->B];
                x[30] = (ulong)((nint)at + toPc + 4);
                goto taken;
        }
    MrsTpidr_:
        { x[op->A] = *(ulong*)((byte*)x + OffTpidr + RegsBias); goto MrsTpidr_n;
        }
    MrsTpidr_n:
        goto next;
    MsrTpidr_:
        { *(ulong*)((byte*)x + OffTpidr + RegsBias) = x[op->A]; goto MsrTpidr_n;
        }
    MsrTpidr_n:
        goto next;
    MrsFpcr_:
        { x[op->A] = *(uint*)((byte*)x + KFpcr); goto MrsFpcr_n;

            // ---- the bits of a V register's low half, to and from a general register ----
        }
    MrsFpcr_n:
        goto next;
    FmovXD_:
        { x[op->A] = x[KV / 8 + 2 * op->B]; goto FmovXD_n;
        }
    FmovXD_n:
        goto next;
    FmovWS_:
        { x[op->A] = (uint)x[KV / 8 + 2 * op->B]; goto FmovWS_n;
        }
    FmovWS_n:
        goto next;
    FmovDX_:
        { { ulong* v = x + KV / 8 + 2 * op->A; v[0] = x[op->B]; v[1] = 0; goto FmovDX_n; }
        }
    FmovDX_n:
        goto next;
    FmovSW_:
        { { ulong* v = x + KV / 8 + 2 * op->A; v[0] = (uint)x[op->B]; v[1] = 0; goto FmovSW_n; }
        }
    FmovSW_n:
        goto next;
    LdLit64_:
        {
                {
                    ulong ea = (ulong)((nint)at + toPc + (nint)op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = *(ulong*)h;
                    goto LdLit64_n;
                }
        }
    LdLit64_n:
        goto next;
    LdLit32_:
        {
                {
                    ulong ea = (ulong)((nint)at + toPc + (nint)op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = *(uint*)h;
                    goto LdLit32_n;
                }
        }
    LdLit32_n:
        goto next;
    LdLitS32_:
        {
                {
                    ulong ea = (ulong)((nint)at + toPc + (nint)op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(int*)h;
                    goto LdLitS32_n;
                }
        }
    LdLitS32_n:
        goto next;
    LdS16_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(short*)h;
                    goto LdS16_n;
                }
        }
    LdS16_n:
        goto next;
    LdS8_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(sbyte*)h;
                    goto LdS8_n;
                }
        }
    LdS8_n:
        goto next;
    LdS16W_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(short*)h;
                    goto LdS16W_n;
                }
        }
    LdS16W_n:
        goto next;
    LdS8W_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(sbyte*)h;
                    goto LdS8W_n;
                }
        }
    LdS8W_n:
        goto next;
    LdRS32_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(int*)h;
                    goto LdRS32_n;
                }
        }
    LdRS32_n:
        goto next;
    LdRS16_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(short*)h;
                    goto LdRS16_n;
                }
        }
    LdRS16_n:
        goto next;
    LdRS8_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(sbyte*)h;
                    goto LdRS8_n;
                }
        }
    LdRS8_n:
        goto next;
    LdRS16W_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(short*)h;
                    goto LdRS16W_n;
                }
        }
    LdRS16W_n:
        goto next;
    LdRS8W_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(sbyte*)h;
                    goto LdRS8W_n;
                }
        }
    LdRS8W_n:
        goto next;
    Ldp32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    uint first = *(uint*)h, second = *(uint*)(h + 4); x[op->C] = second; x[op->A] = first;
                    goto Ldp32_n;
                }
        }
    Ldp32_n:
        goto next;
    Stp32_:
        {
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    *(uint*)h = (uint)Zr(x, op->A); *(uint*)(h + 4) = (uint)Zr(x, op->C);
                    goto Stp32_n;
                }
        }
    Stp32_n:
        goto next;
    LdRV32_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; v[0] = *(uint*)h; v[1] = 0;
                    goto LdRV32_n;
                }
        }
    LdRV32_n:
        goto next;
    LdRV64_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; v[0] = *(ulong*)h; v[1] = 0;
                    goto LdRV64_n;
                }
        }
    LdRV64_n:
        goto next;
    LdRV128_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; ulong low = *(ulong*)h, high = *(ulong*)(h + 8); v[0] = low; v[1] = high;
                    goto LdRV128_n;
                }
        }
    LdRV128_n:
        goto next;
    StRV32_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    *(uint*)h = (uint)x[KV / 8 + 2 * op->A];
                    goto StRV32_n;
                }
        }
    StRV32_n:
        goto next;
    StRV64_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    *(ulong*)h = x[KV / 8 + 2 * op->A];
                    goto StRV64_n;
                }
        }
    StRV64_n:
        goto next;
    StRV128_:
        {
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; *(ulong*)h = v[0]; *(ulong*)(h + 8) = v[1];
                    goto StRV128_n;
                }
        }
    StRV128_n:
        goto next;
    MovOp64_:
        { x[op->A] = Operand(x[op->C], op->Imm); goto MovOp64_n;
        }
    MovOp64_n:
        goto next;
    MovOp32_:
        { x[op->A] = (uint)Operand((uint)x[op->C], op->Imm); goto MovOp32_n;
        }
    MovOp32_n:
        goto next;
    AddOp64_:
        { x[op->A] = x[op->B] + Operand(x[op->C], op->Imm); goto AddOp64_n;
        }
    AddOp64_n:
        goto next;
    AddOp32_:
        { x[op->A] = (uint)(x[op->B] + Operand((uint)x[op->C], op->Imm)); goto AddOp32_n;
        }
    AddOp32_n:
        goto next;
    SubOp64_:
        { x[op->A] = x[op->B] - Operand(x[op->C], op->Imm); goto SubOp64_n;
        }
    SubOp64_n:
        goto next;
    SubOp32_:
        { x[op->A] = (uint)(x[op->B] - Operand((uint)x[op->C], op->Imm)); goto SubOp32_n;
        }
    SubOp32_n:
        goto next;
    CmpOp64_:
        { { ulong a = x[op->B], b = Operand(x[op->C], op->Imm); f = SubFlags(a, b, a - b); goto CmpOp64_n; }
        }
    CmpOp64_n:
        goto next;
    CmpOp32_:
        { { uint a = (uint)x[op->B], b = (uint)Operand((uint)x[op->C], op->Imm); f = SubFlags(a, b, a - b); goto CmpOp32_n; }
        }
    CmpOp32_n:
        goto next;
    Cmn64_:
        { { ulong a = x[op->B], b = x[op->C]; f = AddFlags(a, b, a + b); goto Cmn64_n; }
        }
    Cmn64_n:
        goto next;
    Cmn32_:
        { { uint a = (uint)x[op->B], b = (uint)x[op->C]; f = AddFlags(a, b, a + b); goto Cmn32_n; }
        }
    Cmn32_n:
        goto next;
    AddExt32_:
        { x[op->A] = (uint)(x[op->B] + Extended(x[op->C], op->Imm)); goto AddExt32_n;
        }
    AddExt32_n:
        goto next;
    SubExt32_:
        { x[op->A] = (uint)(x[op->B] - Extended(x[op->C], op->Imm)); goto SubExt32_n;
        }
    SubExt32_n:
        goto next;
    CmpExt32_:
        { { uint a = (uint)x[op->B], b = (uint)Extended(x[op->C], op->Imm); f = SubFlags(a, b, a - b); goto CmpExt32_n; }
        }
    CmpExt32_n:
        goto next;
    CselG64_:
        {
        }
    CselG32_:
        {
                {
                    ulong r;
                    if (((op->Imm >> (int)f) & 1) != 0) r = Zr(x, op->B);
                    else
                    {
                        r = Zr(x, op->C);
                        int how = (int)(op->Imm >> 16);
                        r = how == 0 ? r : how == 1 ? r + 1 : how == 2 ? ~r : 0 - r;
                    }
                    x[op->A] = op->Kind == (byte)Kind.CselG64 ? r : (uint)r;
                    goto CselG32_n;
                }
        }
    CselG32_n:
        goto next;
    CcmnImm64_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmnImm64_n; }
                    ulong a = x[op->B], b = op->C;
                    f = AddFlags(a, b, a + b);
                    goto CcmnImm64_n;
                }
        }
    CcmnImm64_n:
        goto next;
    CcmnImm32_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmnImm32_n; }
                    uint a = (uint)x[op->B], b = op->C;
                    f = AddFlags(a, b, a + b);
                    goto CcmnImm32_n;
                }
        }
    CcmnImm32_n:
        goto next;
    CcmnReg64_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmnReg64_n; }
                    ulong a = x[op->B], b = x[op->C];
                    f = AddFlags(a, b, a + b);
                    goto CcmnReg64_n;
                }
        }
    CcmnReg64_n:
        goto next;
    CcmnReg32_:
        {
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; goto CcmnReg32_n; }
                    uint a = (uint)x[op->B], b = (uint)x[op->C];
                    f = AddFlags(a, b, a + b);
                    goto CcmnReg32_n;
                }
        }
    CcmnReg32_n:
        goto next;
    Msub64_:
        { x[op->A] = x[(int)op->Imm] - x[op->B] * x[op->C]; goto Msub64_n;
        }
    Msub64_n:
        goto next;
    Msub32_:
        { x[op->A] = (uint)(x[(int)op->Imm] - x[op->B] * x[op->C]); goto Msub32_n;
        }
    Msub32_n:
        goto next;
    Umaddl_:
        { x[op->A] = x[(int)op->Imm] + (ulong)(uint)x[op->B] * (uint)x[op->C]; goto Umaddl_n;
        }
    Umaddl_n:
        goto next;
    Smaddl_:
        { x[op->A] = x[(int)op->Imm] + (ulong)((long)(int)x[op->B] * (int)x[op->C]); goto Smaddl_n;
        }
    Smaddl_n:
        goto next;
    Umulh_:
        { x[op->A] = Math.BigMul(x[op->B], x[op->C], out _); goto Umulh_n;
        }
    Umulh_n:
        goto next;
    Smulh_:
        { x[op->A] = (ulong)Math.BigMul((long)x[op->B], (long)x[op->C], out _); goto Smulh_n;
        }
    Smulh_n:
        goto next;
    Asrv64_:
        { x[op->A] = (ulong)((long)x[op->B] >> (int)x[op->C]); goto Asrv64_n;
        }
    Asrv64_n:
        goto next;
    Asrv32_:
        { x[op->A] = (uint)((int)x[op->B] >> (int)x[op->C]); goto Asrv32_n;
        }
    Asrv32_n:
        goto next;
    Udiv64_:
        { { ulong b = x[op->C]; x[op->A] = b == 0 ? 0 : x[op->B] / b; goto Udiv64_n; }
        }
    Udiv64_n:
        goto next;
    Udiv32_:
        { { uint b = (uint)x[op->C]; x[op->A] = b == 0 ? 0 : (uint)x[op->B] / b; goto Udiv32_n; }
        }
    Udiv32_n:
        goto next;
    Sdiv64_:
        { { ulong a = x[op->B], b = x[op->C]; x[op->A] = b == 0 ? 0 : b == ulong.MaxValue ? 0 - a : (ulong)((long)a / (long)b); goto Sdiv64_n; }
        }
    Sdiv64_n:
        goto next;
    Sdiv32_:
        { { uint a = (uint)x[op->B], b = (uint)x[op->C]; x[op->A] = b == 0 ? 0 : b == uint.MaxValue ? 0 - a : (uint)((int)a / (int)b); goto Sdiv32_n; }
        }
    Sdiv32_n:
        goto next;
    Rbit64_:
        { x[op->A] = ReverseBits(x[op->B]); goto Rbit64_n;
        }
    Rbit64_n:
        goto next;
    Rbit32_:
        { x[op->A] = ReverseBits(x[op->B] << 32); goto Rbit32_n;
        }
    Rbit32_n:
        goto next;
    Rev64_:
        { x[op->A] = BinaryPrimitives.ReverseEndianness(x[op->B]); goto Rev64_n;
        }
    Rev64_n:
        goto next;
    Rev32_:
        { x[op->A] = BinaryPrimitives.ReverseEndianness((uint)x[op->B]); goto Rev32_n;
        }
    Rev32_n:
        goto next;
    LdAr64_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 7) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    goto LdAr64_n;
                }
        }
    LdAr64_n:
        goto next;
    LdAr32_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 3) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    goto LdAr32_n;
                }
        }
    LdAr32_n:
        goto next;
    LdAr16_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 1) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    goto LdAr16_n;
                }
        }
    LdAr16_n:
        goto next;
    LdAr8_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 0) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    goto LdAr8_n;
                }
        }
    LdAr8_n:
        goto next;
    StLr64_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 7) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = (ulong)Zr(x, op->A);
                    goto StLr64_n;
                }
        }
    StLr64_n:
        goto next;
    StLr32_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 3) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)Zr(x, op->A);
                    goto StLr32_n;
                }
        }
    StLr32_n:
        goto next;
    StLr16_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 1) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)Zr(x, op->A);
                    goto StLr16_n;
                }
        }
    StLr16_n:
        goto next;
    StLr8_:
        {
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 0) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)Zr(x, op->A);
                    goto StLr8_n;
                }
        }
    StLr8_n:
        goto next;
    next:
        at += 4;
        if (--left != 0) goto top;
    done:
        // The last of the instructions asked for
        lap->Target = (ulong)((nint)at + toPc);
        goto back;

    jump:
        {
            // A branch, taken or not: on at the instruction it leads to, where that is in this page and nothing
            // of the page's code is counted. Which of the two it is decides nothing here but an address.
            by = 4 + ((by - 4) & isTaken);
            byte* to = at + by;
            if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)at + toPc + by);
                goto taken;
            }
            at = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0)
            {
                lap->Target = (ulong)((nint)at + toPc);
                goto back;
            }
            goto top;
        }

    ended:
        // The page's end: nothing has run here
        target = (ulong)((nint)at + toPc);
        lap->Target = target;
        goto other;

    taken:
        // A branch was taken, and a stretch ends
        left--;
        lap->Target = target;
        if (left <= 0 || (target & 3) != 0) goto back;
        if (((target ^ (ulong)((nint)lap->Source + toPc)) & ~0xFFFUL) != 0) goto other;
        {
            // On with the next where that is in this page, has no block and is not to have one now, and nothing
            // waits for the run loop (which counts as this does: Heat)
            ushort* heat = lap->Heat;
            if (heat == null)
            {
                // (an engine that makes no blocks goes on in the page, unless something waits for the run loop)
                if (!lap->Alone || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto back;
            }
            else
            {
                ushort* reached = heat + ((int)(target >> 2) & 0x3FF);
                if (*reached >= lap->Hot || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto back;
                ++*reached;
            }
            goto on;
        }

    other:
        {
            // Another page. An engine that makes no blocks goes on there too, where the loop has been in it and
            // the engine still has it at that address (what PageAt answers without a look at the guest's tables)
            Reached* pages = lap->Pages;
            if (pages == null) goto back;
            ulong vpage = target >> 12;
            Reached* r = pages + (vpage & (ReachedPages - 1));
            uint id = *(uint*)(state + SSlots + (long)(vpage & (SlotCount - 1)) * 4);
            if (id == 0 || r->Id != id || r->Vpage != vpage) goto back;
            if (**(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto back;
            lap->Source = r->Source;
            toOp = r->ToOp;
            toPc = (nint)(target & ~0xFFFUL) - (nint)r->Source;
        }

    on:
        {
            // The next stretch
            lap->More++;
            at = lap->Source + (target & 0xFFF);
            goto top;
        }

    back:
        lap->At = at;
        lap->Left = left;
        lap->ToPc = toPc;
        lap->ToOp = toOp;
        lap->F = f;
        return why;
    }
}
