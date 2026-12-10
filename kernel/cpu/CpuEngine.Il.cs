// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Fc = Nunkernel.GuestCpu.Translator.Fc;

namespace Nunkernel.GuestCpu;

/// <summary>What the engine makes a block of guest code into.</summary>
public enum CpuBackend
{
    /// <summary>x64 machine code, written by the engine itself (Translator.cs).</summary>
    Native,
    /// <summary>CIL in a dynamic method, which the runtime's JIT compiles (IlTranslator.cs).</summary>
    Il,
    /// <summary>
    /// No blocks: the engine's interpreter runs everything (CpuEngine.Interpreter.cs), for a process that can have
    /// neither machine code of the engine's nor dynamic methods. With <see cref="CpuEngineOptions.Complete"/>.
    /// </summary>
    None,
}

// The engine with blocks made as CIL (CpuEngineOptions.Backend): the same pages, slots, TLBs and jump cache; a
// block's method is called by the run loop and goes on into other blocks by tail calls through cells (16 bytes of
// unmanaged memory each: the code to go on at, and for a jump into another page the id of the page it was linked
// for), which the run loop fills as the machine code's jumps are patched.
public sealed unsafe partial class CpuEngine
{
    private IlTranslator? _il;

    /// <summary>A jump of a block made as CIL: where it leads and its cell.</summary>
    internal readonly record struct IlSite(ulong Target, nint Cell, bool Across);

    private readonly List<IlSite> _ilSites = [];
    private readonly List<nint> _cellChunks = [];
    private int _cellChunk, _cellsUsed;
    private const int CellsPerChunk = 4096, CellBytes = 16;
    // Blocks unlinked: nothing refers to their code any more, but their methods are kept until the cache is emptied
    private readonly List<object> _graveyard = [];
    private long _ilBlocks;
    private const long IlBlocksMost = 1 << 18;
    private ulong _lastMissPc = ulong.MaxValue, _lastMissAddress;
    // (diagnostics: NUNKERNEL_CPU_TIMES=1 times the blocks' code apart from the engine's own work between them)
    private static readonly bool s_times = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_TIMES") == "1";
    internal long BlockTicks;

    /// <summary>Diagnostics: the ways out of blocks made as CIL, by reason.</summary>
    internal readonly long[] ExitsByReason = new long[16];

    // ---- code made when it is hot, compiled in the background (CpuEngineOptions.IlHot) ----

    private readonly ConcurrentQueue<(Block Block, nint Entry, int Generation)> _ilMade = new();
    private int _ilGeneration;
    private long _ilStretches, _ilInstalled, _ilPendingHits;
    private readonly Block _notMade = new(); // (what LookupOrMake gives for code that is not made yet)
    // (diagnostics: NUNKERNEL_CPU_IL_STRETCH=n has the interpreter run at least n instructions of code not made yet)
    private static readonly int s_stretch = int.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_CPU_IL_STRETCH"), out int n) ? n : 0;

    /// <summary>In a page's counts (PageCode.Heat): a block of the page starts here.</summary>
    private const ushort BlockThere = 0xFFFF;
    private ushort _hotLess1; // (a count of BlockThere is past it too)

    /// <summary>
    /// Code at pc that no block has been made for: counted, and made once it has been reached so often (to be
    /// compiled in the background); until then a stretch for the interpreter, to the first jump.
    /// </summary>
    private Block Heat(ulong pc, PageCode page)
    {
        ref ushort heat = ref (page.Heat ??= NewHeat(page))[(int)(pc >> 2) & 0x3FF];
        if (heat >= _hotLess1) return Make(pc, page, Form.Grouped);
        heat++;
        _ilStretches++;
        _notMade.Pc = pc;
        _notMade.Page = page;
        _notMade.InterpCount = 0; // (found when it is asked for: CountOf)
        _notMade.FirstWord = *(uint*)(page.Source + (pc & 0xFFF));
        return _notMade;
    }

    private static ushort[] NewHeat(PageCode page)
    {
        ushort[] heat = new ushort[0x400];
        foreach (int key in page.ByPc.Keys)
            if (key >> 10 == (int)Form.Grouped) heat[key & 0x3FF] = BlockThere;
        return heat;
    }

    /// <summary>How many instructions from pc are a stretch for the interpreter: to the first jump, as a block's are.</summary>
    private int StretchAt(byte* source, ulong pc)
    {
        int n = 0;
        for (ulong p = pc, end = (pc | 0xFFF) + 1; p < end && n < Opt.MaxBlock; p += 4)
        {
            n++;
            if ((_classes!.ClassOf(*(uint*)(source + (p & 0xFFF))) & (Fc.Jump | Fc.End)) != 0) break;
        }
        return Math.Max(n, s_stretch);
    }

    /// <summary>How many instructions from a block's pc are the interpreter's, of a block without code.</summary>
    private int CountOf(Block b) => b.InterpCount != 0 ? b.InterpCount : b.InterpCount = StretchAt(b.Page.Source, b.Pc);

    /// <summary>
    /// Whether a block of the page at pc is worth a place in another's region: always where blocks are made the first
    /// time; else where it is made already, or its code has been reached a quarter as often as makes a block.
    /// </summary>
    internal bool Warm(PageCode page, ulong pc)
    {
        if (Opt.IlHot <= 0) return true;
        return page.ByPc.ContainsKey(Key(pc)) || page.Heat is { } heat && heat[(int)(pc >> 2) & 0x3FF] >= Opt.IlHot / 4;
    }

    // ---- the second tier: regions of what is entered most ----
    //
    // A block made when it is hot is a method of its own, without a region, which counts its entries: a region is
    // the code of its blocks again (and a block of straight-line code is in the region of every block that leads
    // to it), which the JIT costs three times as much for code that is warm only (in a session of Node.js 329 MB
    // of CIL for 105, the JIT's 117 s for 48, and the session 62 s for 40). Entered so often (IlTranslator.Promotes:
    // NUNKERNEL_CPU_IL_PROMOTE) its method leaves to ask for its region, which the JIT compiles in the background
    // and which then takes the place of its code: the cells and the jump cache that lead to it lead there.

    private long _ilPromoted;
    private static long IlCompilerWaitTicks => IlCompiler.WaitTicks;

    /// <summary>A counter of a method's entries, from the cells' chunks (gone with them when all code goes).</summary>
    private nint NewCounter()
    {
        if (_cellChunk == _cellChunks.Count) _cellChunks.Add((nint)NativeMemory.AllocZeroed(CellsPerChunk * CellBytes));
        nint cell = _cellChunks[_cellChunk] + _cellsUsed * CellBytes;
        if (++_cellsUsed == CellsPerChunk) { _cellChunk++; _cellsUsed = 0; }
        *(int*)cell = IlTranslator.PromoteAfter;
        return cell;
    }

    /// <summary>The block's region made in the background, to take the place of its code (once).</summary>
    private void Promote(Block b)
    {
        if (b.Promoted || b.Gone || _il is null) return;
        b.Promoted = true;
        if (_il.Translate(b.Pc, b.Page, b.Form, compile: false, promote: true) is not { } region) return;
        region.Replaces = b;
        region.Page = b.Page;
        region.Pc = b.Pc;
        region.Form = b.Form;
        _ilPromoted++;
        CompileLater(region);
    }

    /// <summary>A region compiled: its code takes the place of the block's, where the page still has the words it was made of.</summary>
    private void Install(Block b, Block region, nint entry)
    {
        if (b.Gone || entry == 0 || b.Entry == 0 || !Same(region, b.Page.Source)) return;
        // (and in the other pages of a region across pages)
        if (region.Others is { } others)
            foreach (var (page, at, count) in others)
                for (int d = 0; d < count; d++)
                    if (*(uint*)(page.Source + _arena[at + 2 * d]) != _arena[at + 2 * d + 1]) return;
        nint old = b.Entry;
        b.Entry = entry;
        if (b.Incoming is { } cells)
            foreach (nint cell in cells)
                if (*(nint*)cell == old) *(nint*)cell = entry;
        if (region.SelfCells is { } own)
        {
            foreach (nint cell in own) *(nint*)cell = entry;
            (b.Incoming ??= []).AddRange(own);
        }
        byte* jc = _state + SJc + (long)((b.Pc >> 2) & (JcSize - 1)) * JcEntry;
        if (*(nint*)(jc + 8) == old) *(nint*)(jc + 8) = entry;
        // (what the region rests on; the old code stays while a frame of it may wait on a call)
        b.DepsAt = region.DepsAt;
        b.DepsCount = region.DepsCount;
        if (b.Method is not null) _graveyard.Add(b.Method);
        b.Method = region.Method;
        // A region across pages: in each other page a block that stands for it, without code but with the words it
        // read there, which goes when the page is found changed, and the region with it (the page is protected
        // from stores by the engine as any page of code is)
        if (region.Others is { } shadowed)
            foreach (var (page, at, count) in shadowed)
            {
                var shadow = new Block { Page = page, Pc = page.Vpage << 12, Form = b.Form, DepsAt = at, DepsCount = count, Owner = b };
                page.Blocks.Add(shadow);
                (b.Shadows ??= []).Add(shadow);
                if (AddCodeSource(page)) Protect(page.Source);
            }
    }

    /// <summary>A pending block's method to the JIT, on a thread of its own (<see cref="IlCompiler"/>).</summary>
    private void CompileLater(Block b)
    {
        var dm = (DynamicMethod)b.Method!;
        int generation = _ilGeneration;
        IlTranslator il = _il!;
        IlCompiler.Queue(b, () =>
        {
            // (a block gone meanwhile, or all code: nothing to compile)
            if (generation != _ilGeneration || (b.Replaces ?? b).Gone) return;
            nint entry;
            try { entry = il.Compile(dm); }
            catch (Exception) { entry = 0; } // (the interpreter's, then, as code without a translation)
            _ilMade.Enqueue((b, entry, generation));
        });
    }

    /// <summary>The blocks the JIT has compiled meanwhile: their code is entered from now on.</summary>
    private void TakeMade()
    {
        while (_ilMade.TryDequeue(out var made))
        {
            Block b = made.Block;
            if (made.Generation != _ilGeneration) continue;
            if (b.Replaces is { } replaced) { Install(replaced, b, made.Entry); continue; }
            if (b.Gone) continue;
            b.Pending = false;
            if (made.Entry == 0) continue;
            b.Entry = made.Entry;
            if (b.SelfCells is { } cells)
            {
                foreach (nint cell in cells) *(nint*)cell = b.Entry;
                (b.Incoming ??= []).AddRange(cells);
                b.SelfCells = null;
            }
            _ilInstalled++;
        }
    }

    /// <summary>The way out for a block without code: the interpreter's for so many instructions.</summary>
    private CpuExit NotMade(Block b)
    {
        ExitCount = CountOf(b);
        ExitWord = b.FirstWord;
        if (b.Pending) { b.PendingHits++; _ilPendingHits++; return CpuExit.Interpret; }
        return b == _notMade ? CpuExit.Interpret : CpuExit.Unsupported;
    }

    /// <summary>
    /// The JIT's threads for blocks compiled in the background, for every engine of the process: all the cores but
    /// one, one to four (<c>NUNKERNEL_CPU_IL_THREADS</c>: another number). A JIT's compile is a millisecond of one core.
    /// </summary>
    private static class IlCompiler
    {
        // The compiles asked for, in order; a thread takes the one whose block has been reached most while it waited
        // (each time a way out to the interpreter), the first asked for of those (IL_JIT_ORDER=fifo: the first)
        private static readonly bool s_fifo = Environment.GetEnvironmentVariable("IL_JIT_ORDER") == "fifo";
        private static readonly List<(Block Block, Action Compile, long Queued)> s_jobs = Start();

        private static List<(Block, Action, long)> Start()
        {
            // (three on this study's host of four cores: Node.js's session took 39 s for 43 with two, 1 for 2 for the
            // shell's workloads' first round)
            int threads = int.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_CPU_IL_THREADS"), out int n) && n > 0 ? n : Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
            for (int i = 0; i < threads; i++)
                new Thread(Work) { IsBackground = true, Name = "CIL blocks" }.Start();
            return [];
        }

        private static void Work()
        {
            while (true)
            {
                (Block Block, Action Compile, long Queued) job;
                lock (s_jobs)
                {
                    while (s_jobs.Count == 0) System.Threading.Monitor.Wait(s_jobs);
                    int best = 0;
                    if (!s_fifo)
                        for (int i = 1, most = Priority(s_jobs[0].Block); i < s_jobs.Count; i++)
                            if (Priority(s_jobs[i].Block) is var p && p > most) { best = i; most = p; }
                    job = s_jobs[best];
                    s_jobs.RemoveAt(best);
                }
                Interlocked.Add(ref WaitTicks, Stopwatch.GetTimestamp() - job.Queued);
                job.Compile();
            }
        }

        /// <summary>
        /// How much a compile is wanted: a block's ways out to the interpreter while it waited; a region (whose block
        /// has code) as much as a block reached as often as makes one.
        /// </summary>
        private static int Priority(Block b) => b.Replaces is not null ? RegionPriority : b.PendingHits;
        private const int RegionPriority = 128;

        public static void Queue(Block b, Action compile)
        {
            lock (s_jobs)
            {
                s_jobs.Add((b, compile, Stopwatch.GetTimestamp()));
                System.Threading.Monitor.Pulse(s_jobs);
            }
        }

        /// <summary>Diagnostics: how long the compiles waited for a thread of the JIT, together.</summary>
        public static long WaitTicks;
    }

    /// <summary>A new jump site of the block being made: its index (for the run loop) and its cell, empty.</summary>
    internal (int Site, nint Cell) NewIlSite(ulong target, bool across)
    {
        if (_cellChunk == _cellChunks.Count) _cellChunks.Add((nint)NativeMemory.AllocZeroed(CellsPerChunk * CellBytes));
        nint cell = _cellChunks[_cellChunk] + _cellsUsed * CellBytes;
        if (++_cellsUsed == CellsPerChunk) { _cellChunk++; _cellsUsed = 0; }
        _ilSites.Add(new IlSite(target, cell, across));
        return (_ilSites.Count - 1, cell);
    }

    /// <summary>The block with code at pc of the page being translated, if there is one (for a jump within the page).</summary>
    internal Block? BlockInPage(PageCode page, ulong pc)
        => page.ByPc.TryGetValue(Key(pc), out Block? b) && b.Entry != 0 ? b : null;

    /// <summary>The block with code at pc of another page and its page's id, if that page's slot is filled now.</summary>
    internal Block? BlockAcross(ulong pc, out uint pageId)
    {
        pageId = 0;
        ulong vpage = pc >> 12;
        int index = (int)(vpage & (SlotCount - 1));
        PageCode? page = _slotPage[index];
        if (page is null || page.Vpage != vpage || Slot(index) == 0 || (pc & 3) != 0) return null;
        if (!page.ByPc.TryGetValue(Key(pc), out Block? b) || b.Entry == 0) return null;
        pageId = page.Id;
        return b;
    }

    /// <summary>A block made as CIL goes: every cell that leads to it is emptied, and its entry of the jump cache.</summary>
    private void UnlinkIl(Block b)
    {
        if (b.Incoming is { } cells)
            foreach (nint cell in cells)
                if (*(nint*)cell == b.Entry) *(nint*)cell = 0;
        byte* entry = _state + SJc + (long)((b.Pc >> 2) & (JcSize - 1)) * JcEntry;
        if (*(nint*)(entry + 8) == b.Entry) *(ulong*)entry = ulong.MaxValue;
        if (b.Method is not null) _graveyard.Add(b.Method);
    }

    private void FlushIl()
    {
        _ilSites.Clear();
        foreach (nint chunk in _cellChunks) NativeMemory.Clear((void*)chunk, CellsPerChunk * CellBytes);
        _cellChunk = _cellsUsed = 0;
        _graveyard.Clear();
        _ilBlocks = 0;
        _ilGeneration++; // (what is compiled meanwhile is of code that is gone)
    }

    private void DisposeIl()
    {
        foreach (nint chunk in _cellChunks) NativeMemory.Free((void*)chunk);
        _cellChunks.Clear();
    }

    /// <summary>Links a cell to a block (the block's code is entered there from now on).</summary>
    private static void Link(nint cell, Block target)
    {
        if (*(nint*)cell == target.Entry) return;
        *(nint*)cell = target.Entry;
        (target.Incoming ??= []).Add(cell);
    }

    /// <summary>
    /// <see cref="Bounce"/> for an access within one page: the instruction alone on a window of the page's bytes
    /// around the access, which go back to the page afterwards. Gives the block's code, or 0 for the interpreter.
    /// </summary>
    private nint BounceOne(ulong pc, ulong address, int size, bool write)
    {
        ulong pageStart = address & ~0xFFFUL;
        ulong low = Math.Clamp(address - Math.Min(address - pageStart, (ulong)BounceBefore), pageStart, pageStart + 4096 - BounceBytes);
        byte* first = address >> 48 == 0 ? _pages.ResolveData(address >> 12, write) : null;
        if (first == null) return 0;
        PageCode? page = PageAt(pc >> 12);
        if (page is null) return 0;
        if (!page.ByPc.TryGetValue(Key(pc, Form.Bounced), out Block? block))
        {
            if (CacheFull) return 0;
            block = Make(pc, page, Form.Bounced);
        }
        if (block.Entry == 0) return 0;
        if (write && IsCodeSource(first)) Unprotect(first);
        byte* window = _state + SBounce;
        first += low & 0xFFF;
        Buffer.MemoryCopy(first, window, BounceBytes, BounceBytes);
        new ReadOnlySpan<byte>(window, BounceBytes).CopyTo(_bounceWas);
        *(long*)(_state + SBounceAddend) = (long)window - (long)low;
        _bounced = true; _bounceWrite = write; _bounceFirst = first; _bounceSecond = null; _bounceHead = BounceBytes;
        return block.Entry;
    }

    /// <summary>A block made as CIL entered: with the guest registers its method takes as arguments (IlTranslator.PassedRegs).</summary>
    private int Enter(nint host, byte* regs, long budget)
    {
        ulong* x = (ulong*)regs;
        int[] p = IlTranslator.PassedRegs;
        return p.Length switch
        {
            0 => ((delegate*<byte*, byte*, long, int>)host)(regs, _state, budget),
            1 => ((delegate*<byte*, byte*, long, ulong, int>)host)(regs, _state, budget, x[p[0]]),
            2 => ((delegate*<byte*, byte*, long, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]]),
            3 => ((delegate*<byte*, byte*, long, ulong, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]], x[p[2]]),
            4 => ((delegate*<byte*, byte*, long, ulong, ulong, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]], x[p[2]], x[p[3]]),
            _ => ((delegate*<byte*, byte*, long, ulong, ulong, ulong, ulong, ulong, int>)host)(regs, _state, budget, x[p[0]], x[p[1]], x[p[2]], x[p[3]], x[p[4]]),
        };
    }

    /// <summary><see cref="RunBlocks"/> for blocks made as CIL: the same ways out, taken the same way.</summary>
    private CpuExit RunBlocksIl(byte* regs, ref long budget)
    {
        ulong* x = (ulong*)regs;
        ref ulong pc = ref x[32];
        if (*(int*)(_state + SPoll) != 0) TakeAnnounced();
        while (true)
        {
            // (the engine alone: a slice ends where its budget does, or an interrupt waits)
            if (_whole && (budget <= 0 || **(uint**)(_state + SIrq) != 0)) return CpuExit.Stop;
            Block? block = LookupOrMake(pc);
            if (block is null)
            {
                if (!_whole) return CpuExit.NoBlock;
                if (NoCode(pc) is { } why) return why;
                continue;
            }
            if (block.Entry == 0)
            {
                // Code that is not made yet is the first tier's; an instruction that has no CIL is the interpreter's too
                CpuExit way;
                bool on = _whole && !(_own && (block.Pending || block == _notMade)) ? Step(x, ref budget, CountOf(block), out way) : RunOwn(block, x, ref budget, out way);
                if (!on) return way;
                if (Opt.NoChain) return CpuExit.Block;
                continue;
            }
            nint host = block.Entry;
        enter:
            *(nint*)(_state + SRetDepth) = 0; // (no frame of a guest call is left: their return addresses go)
            *(byte**)(_state + SRegs) = regs;
            long t0 = s_times ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            int reason = Enter(host, regs, budget);
            if (s_times) BlockTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            budget = *(long*)(_state + SBudget);
            if (_bounced) EndBounce();
            _nativeExits++;
            if ((uint)reason < (uint)ExitsByReason.Length) ExitsByReason[reason]++;
            if (reason != ExitTlbMiss) _lastMissPc = ulong.MaxValue;
            switch (reason)
            {
                case ExitLink:
                    {
                        _linkExits++;
                        IlSite site = _ilSites[*(int*)(_state + SInfo)];
                        pc = site.Target;
                        if (Opt.NoChain) return CpuExit.Block;
                        // Into another page: right as it is once the page's slot holds the page it was linked for
                        uint guard = *(uint*)(site.Cell + 8);
                        if (site.Across && guard != 0 && PageAt(site.Target >> 12) is { } there && there.Id == guard && *(nint*)site.Cell != 0)
                        {
                            host = *(nint*)site.Cell;
                            goto enter;
                        }
                        // (the engine alone: the loop's start says what there is at pc, and what to do without)
                        if (_whole && LookupOrMake(site.Target) is not { Entry: not 0 }) continue;
                        if (LookupOrMake(site.Target) is not { } target) return CpuExit.NoBlock;
                        if (target.Entry == 0)
                        {
                            if (!RunOwn(target, x, ref budget, out CpuExit way)) return way;
                            continue;
                        }
                        if (site.Across) *(uint*)(site.Cell + 8) = target.Page.Id;
                        Link(site.Cell, target);
                        host = target.Entry;
                        goto enter;
                    }
                case ExitPromote:
                    {
                        // Entered often enough for its region: asked for, and on in the code as it is
                        if (PageAt(pc >> 12) is { } p && p.ByPc.TryGetValue(Key(pc), out Block? hot) && hot.Entry != 0)
                        {
                            Promote(hot);
                            host = hot.Entry;
                            goto enter;
                        }
                        continue;
                    }
                case ExitIndirect:
                    {
                        _indirectMisses++;
                        if (Opt.NoChain) return CpuExit.Block;
                        byte* entry = _state + SJc + (long)((pc >> 2) & (JcSize - 1)) * JcEntry;
                        if (*(ulong*)entry == pc && PageAt(pc >> 12) is { } there && there.Id == *(uint*)(entry + 16) && *(ulong*)entry == pc)
                        {
                            host = *(nint*)(entry + 8);
                            goto enter;
                        }
                        if (_whole && LookupOrMake(pc) is not { Entry: not 0 }) continue;
                        if (LookupOrMake(pc) is not { } target) return CpuExit.NoBlock;
                        if (target.Entry == 0)
                        {
                            if (!RunOwn(target, x, ref budget, out CpuExit way)) return way;
                            continue;
                        }
                        *(ulong*)entry = pc;
                        *(nint*)(entry + 8) = target.Entry;
                        *(uint*)(entry + 16) = target.Page.Id;
                        host = target.Entry;
                        goto enter;
                    }
                case ExitTlbMiss:
                    {
                        // The instruction at pc has not run: with the TLB filled, on from it (a block that starts there)
                        ulong address = *(ulong*)(_state + SInfo2);
                        int info = *(int*)(_state + SInfo);
                        bool write = (info & 1) != 0;
                        int size = info >> 1;
                        bool onePage = (address & 0xFFF) + (ulong)size <= 0x1000;
                        _noPage = false;
                        // (the same miss again at once: what was filled did not stay, as for a store into the page of
                        // the block made to go on, which takes the page out of the write TLB: the interpreter's)
                        bool again = pc == _lastMissPc && address == _lastMissAddress;
                        if (onePage && !again && FillTlb(address, write))
                        {
                            _lastMissPc = pc; _lastMissAddress = address;
                            continue;
                        }
                        _lastMissPc = ulong.MaxValue;
                        if (onePage && _noPage)
                        {
                            FaultAddress = address;
                            FaultWrite = write;
                            FaultExec = false;
                            _faults++;
                            return CpuExit.Fault;
                        }
                        if (!onePage && size <= BounceBytes / 2 && Bounce(pc, address, size, write) is not 0 and var alone)
                        {
                            host = alone;
                            goto enter;
                        }
                        // A store into a page of code (its own, say), whose block to go on with takes the page out of
                        // the write TLB again as it is made: the instruction alone, on the engine's window
                        if (onePage && again && size <= BounceBytes / 2 && BounceOne(pc, address, size, write) is not 0 and var one)
                        {
                            host = one;
                            goto enter;
                        }
                        _handBacks++;
                        if (_whole)
                        {
                            if (!Step(x, ref budget, 1, out CpuExit way)) return way;
                            if (Opt.NoChain) return CpuExit.Block;
                            continue;
                        }
                        return CpuExit.HandBack;
                    }
                case ExitBounce:
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitCode:
                    CodeChanged(*(ulong*)(_state + SInfo2));
                    _codeAnnounced = true;
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitHandBack:
                    budget += *(int*)(_state + SInfo) >> 8;
                    _handBacks++;
                    if (_whole)
                    {
                        if (!Step(x, ref budget, 1, out CpuExit way)) return way;
                        if (Opt.NoChain) return CpuExit.Block;
                        continue;
                    }
                    return CpuExit.HandBack;
                case ExitSyscall:
                    return CpuExit.Syscall;
                case ExitBudget:
                    if (*(int*)(_state + SPoll) != 0)
                    {
                        TakeAnnounced();
                        continue;
                    }
                    if (_whole && budget > 0 && **(uint**)(_state + SIrq) == 0)
                    {
                        // The budget does not cover the block: the slice's last instructions one by one, to its end
                        if (!Step(x, ref budget, budget, out CpuExit way)) return way;
                        if (Opt.NoChain) return CpuExit.Block;
                        continue;
                    }
                    return CpuExit.Stop;
                case ExitUnsupported:
                    if (Opt.NoChain) return CpuExit.Block;
                    continue;
                case ExitReturn:
                    continue; // (a return to a frame that is not there: on at its pc)
                default:
                    throw new InvalidOperationException($"a block made as CIL left for reason {reason}");
            }
        }
    }
}
