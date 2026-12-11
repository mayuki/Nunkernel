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
        bool ownJumps = lap.Plain && Opt.OwnJumps;
        fixed (ushort* reached = heat)
        {
            lap.Heat = reached;
            while (true)
            {
                // (an engine that makes no blocks: the loop whose forms have their own jumps, CpuEngine.Interpreter.Alone.g.cs)
                Why why = ownJumps ? LoopAlone(x, state, &lap) : Loop(x, state, &lap);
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

    /// <summary>Where the instruction of an op is, in the host's memory (<see cref="Lap.ToOp"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* AtOf(Op* op, nint toOp) => (byte*)(((nint)op - toOp) >> 2);

    /// <summary>
    /// The interpreter's loop: the instructions from <see cref="Lap.At"/> on, by their decoded forms. It calls
    /// nothing, so that what it goes by stays in registers from one instruction to the next.
    /// </summary>
    private static Why Loop(ulong* x, byte* state, Lap* lap)
    {
        // The instruction that runs is known by its op, which is where the loop is: the next instruction's is the
        // next op. Where the instruction is (for its pc, and when the loop comes back) is worked out from the op
        nint toPc = lap->ToPc, toOp = lap->ToOp;
        Op* op = (Op*)(toOp + ((nint)lap->At << 2));
        uint f = lap->F;
        ulong target;
        int left = lap->Left;
        nint by, isTaken;
        Why why = Why.Done;
        if (lap->Jump)
        {
            lap->Jump = false;
            target = lap->Target;
            goto taken;
        }
    top:
        switch ((Kind)op->Kind)
        {
            case Kind.None:
                why = Why.Decode;
                goto back;
            case Kind.End:
                goto ended;

            case Kind.Nop:
                break;

            // ---- constants and moves ----
            case Kind.MovImm: x[op->A] = (ulong)op->Imm; break;
            case Kind.Mov64: x[op->A] = x[op->B]; break;
            case Kind.Mov32: x[op->A] = (uint)x[op->B]; break;
            case Kind.Movk64: x[op->A] = (x[op->A] & ~(0xFFFFUL << op->B)) | (ulong)op->Imm; break;
            case Kind.Movk32: x[op->A] = (uint)((x[op->A] & ~(0xFFFFUL << op->B)) | (ulong)op->Imm); break;
            case Kind.Adr: x[op->A] = (ulong)((nint)AtOf(op, toOp) + toPc + (nint)op->Imm); break;
            case Kind.Adrp: x[op->A] = (ulong)((nint)lap->Source + toPc + (nint)op->Imm); break;

            // ---- an immediate ----
            case Kind.AddImm64: x[op->A] = x[op->B] + (ulong)op->Imm; break;
            case Kind.AddImm32: x[op->A] = (uint)(x[op->B] + (ulong)op->Imm); break;
            case Kind.AddsImm64: { ulong a = x[op->B], b = (ulong)op->Imm, r = a + b; f = AddFlags(a, b, r); x[op->A] = r; break; }
            case Kind.AddsImm32: { uint a = (uint)x[op->B], b = (uint)op->Imm, r = a + b; f = AddFlags(a, b, r); x[op->A] = r; break; }
            case Kind.SubsImm64: { ulong a = x[op->B], b = (ulong)op->Imm, r = a - b; f = SubFlags(a, b, r); x[op->A] = r; break; }
            case Kind.SubsImm32: { uint a = (uint)x[op->B], b = (uint)op->Imm, r = a - b; f = SubFlags(a, b, r); x[op->A] = r; break; }
            case Kind.CmnImm64: { ulong a = x[op->B], b = (ulong)op->Imm; f = AddFlags(a, b, a + b); break; }
            case Kind.CmnImm32: { uint a = (uint)x[op->B], b = (uint)op->Imm; f = AddFlags(a, b, a + b); break; }
            case Kind.CmpImm64: { ulong a = x[op->B], b = (ulong)op->Imm; f = SubFlags(a, b, a - b); break; }
            case Kind.CmpImm32: { uint a = (uint)x[op->B], b = (uint)op->Imm; f = SubFlags(a, b, a - b); break; }
            case Kind.AndImm: x[op->A] = x[op->B] & (ulong)op->Imm; break;
            case Kind.OrrImm64: x[op->A] = x[op->B] | (ulong)op->Imm; break;
            case Kind.OrrImm32: x[op->A] = (uint)x[op->B] | (ulong)op->Imm; break;
            case Kind.EorImm64: x[op->A] = x[op->B] ^ (ulong)op->Imm; break;
            case Kind.EorImm32: x[op->A] = (uint)x[op->B] ^ (ulong)op->Imm; break;
            case Kind.AndsImm64: { ulong r = x[op->B] & (ulong)op->Imm; f = Nz(r); x[op->A] = r; break; }
            case Kind.AndsImm32: { uint r = (uint)x[op->B] & (uint)op->Imm; f = Nz(r); x[op->A] = r; break; }
            case Kind.TstImm64: f = Nz(x[op->B] & (ulong)op->Imm); break;
            case Kind.TstImm32: f = Nz((uint)x[op->B] & (uint)op->Imm); break;

            // ---- fields ----
            case Kind.Ubfm: x[op->A] = (x[op->B] << op->C) >> (int)op->Imm; break;
            case Kind.Sbfm64: x[op->A] = (ulong)((long)(x[op->B] << op->C) >> (int)op->Imm); break;
            case Kind.Sbfm32: x[op->A] = (uint)((long)(x[op->B] << op->C) >> (int)op->Imm); break;
            case Kind.Bfm64: { ulong m = (ulong)op->Imm; x[op->A] = (x[op->A] & ~m) | (BitOperations.RotateRight(x[op->B], op->C) & m); break; }
            case Kind.Bfm32: { uint m = (uint)op->Imm; x[op->A] = ((uint)x[op->A] & ~m) | (BitOperations.RotateRight((uint)x[op->B], op->C) & m); break; }
            case Kind.Extr64: x[op->A] = x[op->C] >> (int)op->Imm | x[op->B] << (64 - (int)op->Imm); break;
            case Kind.Extr32: x[op->A] = (uint)x[op->C] >> (int)op->Imm | (uint)x[op->B] << (32 - (int)op->Imm); break;

            // ---- registers ----
            case Kind.Add64: x[op->A] = x[op->B] + (x[op->C] << (int)op->Imm); break;
            case Kind.Add32: x[op->A] = (uint)(x[op->B] + (x[op->C] << (int)op->Imm)); break;
            case Kind.Sub64: x[op->A] = x[op->B] - (x[op->C] << (int)op->Imm); break;
            case Kind.Sub32: x[op->A] = (uint)(x[op->B] - (x[op->C] << (int)op->Imm)); break;
            case Kind.Neg64: x[op->A] = 0 - (x[op->C] << (int)op->Imm); break;
            case Kind.Neg32: x[op->A] = (uint)(0 - (x[op->C] << (int)op->Imm)); break;
            case Kind.Adds64: { ulong a = x[op->B], b = x[op->C], r = a + b; f = AddFlags(a, b, r); x[op->A] = r; break; }
            case Kind.Adds32: { uint a = (uint)x[op->B], b = (uint)x[op->C], r = a + b; f = AddFlags(a, b, r); x[op->A] = r; break; }
            case Kind.Subs64: { ulong a = x[op->B], b = x[op->C], r = a - b; f = SubFlags(a, b, r); x[op->A] = r; break; }
            case Kind.Subs32: { uint a = (uint)x[op->B], b = (uint)x[op->C], r = a - b; f = SubFlags(a, b, r); x[op->A] = r; break; }
            case Kind.Cmp64: { ulong a = x[op->B], b = x[op->C]; f = SubFlags(a, b, a - b); break; }
            case Kind.Cmp32: { uint a = (uint)x[op->B], b = (uint)x[op->C]; f = SubFlags(a, b, a - b); break; }
            case Kind.AddExt64: x[op->A] = x[op->B] + Extended(x[op->C], op->Imm); break;
            case Kind.SubExt64: x[op->A] = x[op->B] - Extended(x[op->C], op->Imm); break;
            case Kind.CmpExt64: { ulong a = x[op->B], b = Extended(x[op->C], op->Imm); f = SubFlags(a, b, a - b); break; }
            case Kind.And64: x[op->A] = x[op->B] & Operand(x[op->C], op->Imm); break;
            case Kind.And32: x[op->A] = (uint)(x[op->B] & Operand((uint)x[op->C], op->Imm)); break;
            case Kind.Orr64: x[op->A] = x[op->B] | Operand(x[op->C], op->Imm); break;
            case Kind.Orr32: x[op->A] = (uint)(x[op->B] | Operand((uint)x[op->C], op->Imm)); break;
            case Kind.Eor64: x[op->A] = x[op->B] ^ Operand(x[op->C], op->Imm); break;
            case Kind.Eor32: x[op->A] = (uint)(x[op->B] ^ Operand((uint)x[op->C], op->Imm)); break;
            case Kind.Ands64: { ulong r = x[op->B] & Operand(x[op->C], op->Imm); f = Nz(r); x[op->A] = r; break; }
            case Kind.Ands32: { uint r = (uint)(x[op->B] & Operand((uint)x[op->C], op->Imm)); f = Nz(r); x[op->A] = r; break; }
            case Kind.Tst64: f = Nz(x[op->B] & Operand(x[op->C], op->Imm)); break;
            case Kind.Tst32: f = Nz((uint)(x[op->B] & Operand((uint)x[op->C], op->Imm))); break;

            // ---- by a condition ----
            case Kind.Csel64: x[op->A] = ((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C]; break;
            case Kind.Csel32: x[op->A] = (uint)(((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C]); break;
            case Kind.Csinc64: x[op->A] = ((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C] + 1; break;
            case Kind.Csinc32: x[op->A] = (uint)(((op->Imm >> (int)f) & 1) != 0 ? x[op->B] : x[op->C] + 1); break;
            case Kind.Cset: x[op->A] = (ulong)(op->Imm >> (int)f) & 1; break;
            case Kind.CcmpImm64:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    ulong a = x[op->B], b = op->C;
                    f = SubFlags(a, b, a - b);
                    break;
                }
            case Kind.CcmpImm32:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    uint a = (uint)x[op->B], b = op->C;
                    f = SubFlags(a, b, a - b);
                    break;
                }
            case Kind.CcmpReg64:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    ulong a = x[op->B], b = x[op->C];
                    f = SubFlags(a, b, a - b);
                    break;
                }
            case Kind.CcmpReg32:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    uint a = (uint)x[op->B], b = (uint)x[op->C];
                    f = SubFlags(a, b, a - b);
                    break;
                }

            // ---- products, shifts by a register ----
            case Kind.Mul64: x[op->A] = x[op->B] * x[op->C]; break;
            case Kind.Mul32: x[op->A] = (uint)(x[op->B] * x[op->C]); break;
            case Kind.Madd64: x[op->A] = x[(int)op->Imm] + x[op->B] * x[op->C]; break;
            case Kind.Madd32: x[op->A] = (uint)(x[(int)op->Imm] + x[op->B] * x[op->C]); break;
            case Kind.Umull: x[op->A] = (ulong)(uint)x[op->B] * (uint)x[op->C]; break;
            case Kind.Smull: x[op->A] = (ulong)((long)(int)x[op->B] * (int)x[op->C]); break;
            case Kind.Lslv64: x[op->A] = x[op->B] << (int)x[op->C]; break;
            case Kind.Lslv32: x[op->A] = (uint)x[op->B] << (int)x[op->C]; break;
            case Kind.Lsrv64: x[op->A] = x[op->B] >> (int)x[op->C]; break;
            case Kind.Lsrv32: x[op->A] = (uint)x[op->B] >> (int)x[op->C]; break;
            case Kind.Clz64: x[op->A] = (ulong)BitOperations.LeadingZeroCount(x[op->B]); break;
            case Kind.Clz32: x[op->A] = (ulong)BitOperations.LeadingZeroCount((uint)x[op->B]); break;

            // ---- loads and stores: where the TLB has the bytes ----
            case Kind.Ld64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.Ld32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.Ld16:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.Ld8:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdS32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = (ulong)(long)*(int*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.St64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = x[op->A];
                    break;
                }
            case Kind.St32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)x[op->A];
                    break;
                }
            case Kind.St16:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)x[op->A];
                    break;
                }
            case Kind.St8:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)x[op->A];
                    break;
                }
            case Kind.StZ64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = 0;
                    break;
                }
            case Kind.StZ32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = 0;
                    break;
                }
            case Kind.StZ16:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = 0;
                    break;
                }
            case Kind.StZ8:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = 0;
                    break;
                }
            case Kind.LdR64:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdR32:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdR16:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdR8:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.StR64:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = Zr(x, op->A);
                    break;
                }
            case Kind.StR32:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)Zr(x, op->A);
                    break;
                }
            case Kind.StR16:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)Zr(x, op->A);
                    break;
                }
            case Kind.StR8:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)Zr(x, op->A);
                    break;
                }

            // (with write-back: C says whether the offset is the access's too)
            case Kind.LdWb64:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.LdWb32:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.LdWb16:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.LdWb8:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.StWb64:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.StWb32:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.StWb16:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }
            case Kind.StWb8:
                {
                    ulong b = x[op->B], ea = b + (ulong)(op->Imm & -(long)op->C);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)Zr(x, op->A);
                    x[op->B] = b + (ulong)op->Imm;
                    break;
                }

            // (pairs: both halves in one page, or the slow way)
            case Kind.Ldp64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    ulong first = h[0], second = h[1];
                    x[op->C] = second;
                    x[op->A] = first;
                    break;
                }
            case Kind.Stp64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = Zr(x, op->A);
                    h[1] = Zr(x, op->C);
                    break;
                }
            case Kind.StpZ64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = 0;
                    h[1] = 0;
                    break;
                }
            case Kind.LdpPost64:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    ulong first = h[0], second = h[1];
                    x[op->C] = second;
                    x[op->A] = first;
                    x[op->B] = ea + (ulong)op->Imm;
                    break;
                }
            case Kind.StpPost64:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = Zr(x, op->A);
                    h[1] = Zr(x, op->C);
                    x[op->B] = ea + (ulong)op->Imm;
                    break;
                }
            case Kind.LdpPre64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    ulong first = h[0], second = h[1];
                    x[op->C] = second;
                    x[op->A] = first;
                    x[op->B] = ea;
                    break;
                }
            case Kind.StpPre64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = Zr(x, op->A);
                    h[1] = Zr(x, op->C);
                    x[op->B] = ea;
                    break;
                }

            // (V registers: they are behind the others, 16 bytes each; a load of less clears the rest)
            case Kind.LdV32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* v = x + KV / 8 + 2 * op->A;
                    v[0] = *(uint*)(ea + *(ulong*)(e + 8));
                    v[1] = 0;
                    break;
                }
            case Kind.LdV64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* v = x + KV / 8 + 2 * op->A;
                    v[0] = *(ulong*)(ea + *(ulong*)(e + 8));
                    v[1] = 0;
                    break;
                }
            case Kind.LdV128:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A;
                    ulong low = h[0], high = h[1];
                    v[0] = low;
                    v[1] = high;
                    break;
                }
            case Kind.StV32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)x[KV / 8 + 2 * op->A];
                    break;
                }
            case Kind.StV64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = x[KV / 8 + 2 * op->A];
                    break;
                }
            case Kind.StV128:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A;
                    h[0] = v[0];
                    h[1] = v[1];
                    break;
                }
            case Kind.LdpV64:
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
                    break;
                }
            case Kind.StpV64:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8));
                    h[0] = x[KV / 8 + 2 * op->A];
                    h[1] = x[KV / 8 + 2 * op->C];
                    break;
                }
            case Kind.LdpV128:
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
                    break;
                }
            case Kind.StpV128:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 31) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    ulong* h = (ulong*)(ea + *(ulong*)(e + 8)), v = x + KV / 8 + 2 * op->A, v2 = x + KV / 8 + 2 * op->C;
                    h[0] = v[0];
                    h[1] = v[1];
                    h[2] = v2[0];
                    h[3] = v2[1];
                    break;
                }

            // ---- branches ----
            // (one that stays in the page goes on at the instruction it leads to, taken or not, with nothing
            // that is decided by which: `jump`. by: how far from this instruction; isTaken: all ones or none)
            case Kind.B:
                by = (nint)op->Imm;
                isTaken = -1;
                goto jump;
            case Kind.Bl:
                x[30] = (ulong)((nint)AtOf(op, toOp) + toPc + 4);
                by = (nint)op->Imm;
                isTaken = -1;
                goto jump;
            case Kind.Bcond:
                isTaken = -(nint)((uint)(op->Mask >> (int)f) & 1);
                by = (nint)op->Imm;
                goto jump;
            case Kind.Cbz64: { ulong v = x[op->A]; isTaken = (nint)((v - 1) & ~v) >> 63; by = (nint)op->Imm; goto jump; }
            case Kind.Cbz32: { ulong v = (uint)x[op->A]; isTaken = (nint)((v - 1) & ~v) >> 63; by = (nint)op->Imm; goto jump; }
            case Kind.Cbnz64: { ulong v = x[op->A]; isTaken = ~((nint)((v - 1) & ~v) >> 63); by = (nint)op->Imm; goto jump; }
            case Kind.Cbnz32: { ulong v = (uint)x[op->A]; isTaken = ~((nint)((v - 1) & ~v) >> 63); by = (nint)op->Imm; goto jump; }
            case Kind.Tbz: isTaken = (nint)((x[op->A] >> op->C) & 1) - 1; by = (nint)op->Imm; goto jump;
            case Kind.Tbnz: isTaken = -(nint)((x[op->A] >> op->C) & 1); by = (nint)op->Imm; goto jump;
            case Kind.Br:
                target = x[op->B];
                goto taken;
            case Kind.Blr:
                target = x[op->B];
                x[30] = (ulong)((nint)AtOf(op, toOp) + toPc + 4);
                goto taken;

            case Kind.MrsTpidr: x[op->A] = *(ulong*)((byte*)x + OffTpidr + RegsBias); break;
            case Kind.MsrTpidr: *(ulong*)((byte*)x + OffTpidr + RegsBias) = x[op->A]; break;
            case Kind.MrsFpcr: x[op->A] = *(uint*)((byte*)x + KFpcr); break;

            // ---- the bits of a V register's low half, to and from a general register ----
            case Kind.FmovXD: x[op->A] = x[KV / 8 + 2 * op->B]; break;
            case Kind.FmovWS: x[op->A] = (uint)x[KV / 8 + 2 * op->B]; break;
            case Kind.FmovDX: { ulong* v = x + KV / 8 + 2 * op->A; v[0] = x[op->B]; v[1] = 0; break; }
            case Kind.FmovSW: { ulong* v = x + KV / 8 + 2 * op->A; v[0] = (uint)x[op->B]; v[1] = 0; break; }

            case Kind.LdLit64:
                {
                    ulong ea = (ulong)((nint)AtOf(op, toOp) + toPc + (nint)op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = *(ulong*)h;
                    break;
                }
            case Kind.LdLit32:
                {
                    ulong ea = (ulong)((nint)AtOf(op, toOp) + toPc + (nint)op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = *(uint*)h;
                    break;
                }
            case Kind.LdLitS32:
                {
                    ulong ea = (ulong)((nint)AtOf(op, toOp) + toPc + (nint)op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(int*)h;
                    break;
                }
            case Kind.LdS16:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(short*)h;
                    break;
                }
            case Kind.LdS8:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(sbyte*)h;
                    break;
                }
            case Kind.LdS16W:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(short*)h;
                    break;
                }
            case Kind.LdS8W:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(sbyte*)h;
                    break;
                }
            case Kind.LdRS32:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(int*)h;
                    break;
                }
            case Kind.LdRS16:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(short*)h;
                    break;
                }
            case Kind.LdRS8:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (ulong)(long)*(sbyte*)h;
                    break;
                }
            case Kind.LdRS16W:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 1) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(short*)h;
                    break;
                }
            case Kind.LdRS8W:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    x[op->A] = (uint)*(sbyte*)h;
                    break;
                }
            case Kind.Ldp32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    uint first = *(uint*)h, second = *(uint*)(h + 4); x[op->C] = second; x[op->A] = first;
                    break;
                }
            case Kind.Stp32:
                {
                    ulong ea = x[op->B] + (ulong)op->Imm;
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    *(uint*)h = (uint)Zr(x, op->A); *(uint*)(h + 4) = (uint)Zr(x, op->C);
                    break;
                }
            case Kind.LdRV32:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; v[0] = *(uint*)h; v[1] = 0;
                    break;
                }
            case Kind.LdRV64:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; v[0] = *(ulong*)h; v[1] = 0;
                    break;
                }
            case Kind.LdRV128:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; ulong low = *(ulong*)h, high = *(ulong*)(h + 8); v[0] = low; v[1] = high;
                    break;
                }
            case Kind.StRV32:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 3) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    *(uint*)h = (uint)x[KV / 8 + 2 * op->A];
                    break;
                }
            case Kind.StRV64:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 7) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    *(ulong*)h = x[KV / 8 + 2 * op->A];
                    break;
                }
            case Kind.StRV128:
                {
                    ulong ea = x[op->B] + Index(x[op->C], op->Imm);
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (*(ulong*)e != ((ea + 15) & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    byte* h = (byte*)(ea + *(ulong*)(e + 8));
                    ulong* v = x + KV / 8 + 2 * op->A; *(ulong*)h = v[0]; *(ulong*)(h + 8) = v[1];
                    break;
                }
            case Kind.MovOp64: x[op->A] = Operand(x[op->C], op->Imm); break;
            case Kind.MovOp32: x[op->A] = (uint)Operand((uint)x[op->C], op->Imm); break;
            case Kind.AddOp64: x[op->A] = x[op->B] + Operand(x[op->C], op->Imm); break;
            case Kind.AddOp32: x[op->A] = (uint)(x[op->B] + Operand((uint)x[op->C], op->Imm)); break;
            case Kind.SubOp64: x[op->A] = x[op->B] - Operand(x[op->C], op->Imm); break;
            case Kind.SubOp32: x[op->A] = (uint)(x[op->B] - Operand((uint)x[op->C], op->Imm)); break;
            case Kind.CmpOp64: { ulong a = x[op->B], b = Operand(x[op->C], op->Imm); f = SubFlags(a, b, a - b); break; }
            case Kind.CmpOp32: { uint a = (uint)x[op->B], b = (uint)Operand((uint)x[op->C], op->Imm); f = SubFlags(a, b, a - b); break; }
            case Kind.Cmn64: { ulong a = x[op->B], b = x[op->C]; f = AddFlags(a, b, a + b); break; }
            case Kind.Cmn32: { uint a = (uint)x[op->B], b = (uint)x[op->C]; f = AddFlags(a, b, a + b); break; }
            case Kind.AddExt32: x[op->A] = (uint)(x[op->B] + Extended(x[op->C], op->Imm)); break;
            case Kind.SubExt32: x[op->A] = (uint)(x[op->B] - Extended(x[op->C], op->Imm)); break;
            case Kind.CmpExt32: { uint a = (uint)x[op->B], b = (uint)Extended(x[op->C], op->Imm); f = SubFlags(a, b, a - b); break; }
            case Kind.CselG64:
            case Kind.CselG32:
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
                    break;
                }
            case Kind.CcmnImm64:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    ulong a = x[op->B], b = op->C;
                    f = AddFlags(a, b, a + b);
                    break;
                }
            case Kind.CcmnImm32:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    uint a = (uint)x[op->B], b = op->C;
                    f = AddFlags(a, b, a + b);
                    break;
                }
            case Kind.CcmnReg64:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    ulong a = x[op->B], b = x[op->C];
                    f = AddFlags(a, b, a + b);
                    break;
                }
            case Kind.CcmnReg32:
                {
                    if (((op->Imm >> (int)f) & 1) == 0) { f = op->A; break; }
                    uint a = (uint)x[op->B], b = (uint)x[op->C];
                    f = AddFlags(a, b, a + b);
                    break;
                }
            case Kind.Msub64: x[op->A] = x[(int)op->Imm] - x[op->B] * x[op->C]; break;
            case Kind.Msub32: x[op->A] = (uint)(x[(int)op->Imm] - x[op->B] * x[op->C]); break;
            case Kind.Umaddl: x[op->A] = x[(int)op->Imm] + (ulong)(uint)x[op->B] * (uint)x[op->C]; break;
            case Kind.Smaddl: x[op->A] = x[(int)op->Imm] + (ulong)((long)(int)x[op->B] * (int)x[op->C]); break;
            case Kind.Umulh: x[op->A] = Math.BigMul(x[op->B], x[op->C], out _); break;
            case Kind.Smulh: x[op->A] = (ulong)Math.BigMul((long)x[op->B], (long)x[op->C], out _); break;
            case Kind.Asrv64: x[op->A] = (ulong)((long)x[op->B] >> (int)x[op->C]); break;
            case Kind.Asrv32: x[op->A] = (uint)((int)x[op->B] >> (int)x[op->C]); break;
            case Kind.Udiv64: { ulong b = x[op->C]; x[op->A] = b == 0 ? 0 : x[op->B] / b; break; }
            case Kind.Udiv32: { uint b = (uint)x[op->C]; x[op->A] = b == 0 ? 0 : (uint)x[op->B] / b; break; }
            case Kind.Sdiv64: { ulong a = x[op->B], b = x[op->C]; x[op->A] = b == 0 ? 0 : b == ulong.MaxValue ? 0 - a : (ulong)((long)a / (long)b); break; }
            case Kind.Sdiv32: { uint a = (uint)x[op->B], b = (uint)x[op->C]; x[op->A] = b == 0 ? 0 : b == uint.MaxValue ? 0 - a : (uint)((int)a / (int)b); break; }
            case Kind.Rbit64: x[op->A] = ReverseBits(x[op->B]); break;
            case Kind.Rbit32: x[op->A] = ReverseBits(x[op->B] << 32); break;
            case Kind.Rev64: x[op->A] = BinaryPrimitives.ReverseEndianness(x[op->B]); break;
            case Kind.Rev32: x[op->A] = BinaryPrimitives.ReverseEndianness((uint)x[op->B]); break;
            case Kind.LdAr64:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 7) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ulong*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdAr32:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 3) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(uint*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdAr16:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 1) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(ushort*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.LdAr8:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbR + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 0) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    x[op->A] = *(byte*)(ea + *(ulong*)(e + 8));
                    break;
                }
            case Kind.StLr64:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 7) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ulong*)(ea + *(ulong*)(e + 8)) = (ulong)Zr(x, op->A);
                    break;
                }
            case Kind.StLr32:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 3) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(uint*)(ea + *(ulong*)(e + 8)) = (uint)Zr(x, op->A);
                    break;
                }
            case Kind.StLr16:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 1) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(ushort*)(ea + *(ulong*)(e + 8)) = (ushort)Zr(x, op->A);
                    break;
                }
            case Kind.StLr8:
                {
                    ulong ea = x[op->B];
                    byte* e = state + STlbW + (long)(ea >> 8 & lap->Mask);
                    if (lap->Shared || (ea & 0) != 0 || *(ulong*)e != (ea & ~0xFFFUL)) { why = Why.Slow; goto back; }
                    *(byte*)(ea + *(ulong*)(e + 8)) = (byte)Zr(x, op->A);
                    break;
                }
            // (From its word: an instruction without a form here)
            case Kind.Slow:
            default:
                why = Why.Slow;
                goto back;
        }
    next:
        op++;
        if (--left != 0) goto top;
        // The last of the instructions asked for
        lap->Target = (ulong)((nint)AtOf(op, toOp) + toPc);
        goto back;

    jump:
        {
            // A branch, taken or not: on at the instruction it leads to, where that is in this page and nothing
            // of the page's code is counted. Which of the two it is decides nothing here but an address.
            by = 4 + ((by - 4) & isTaken);
            // (a page's ops are 16 KiB at a multiple of 16 KiB, and the op after them is the next 16 KiB's)
            Op* to = (Op*)((byte*)op + (by << 2));
            if (!lap->Plain || (((nint)to ^ (nint)op) & ~(nint)0x3FFF) != 0)
            {
                if (isTaken == 0) goto next;
                target = (ulong)((nint)AtOf(op, toOp) + toPc + by);
                goto taken;
            }
            op = to;
            lap->More -= (int)isTaken;
            if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0)
            {
                lap->Target = (ulong)((nint)AtOf(op, toOp) + toPc);
                goto back;
            }
            goto top;
        }

    ended:
        // The page's end: nothing has run here
        target = (ulong)((nint)AtOf(op, toOp) + toPc);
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
            op = (Op*)(toOp + ((nint)(lap->Source + (target & 0xFFF)) << 2));
            goto top;
        }

    back:
        lap->At = AtOf(op, toOp);
        lap->Left = left;
        lap->ToPc = toPc;
        lap->ToOp = toOp;
        lap->F = f;
        return why;
    }
}
