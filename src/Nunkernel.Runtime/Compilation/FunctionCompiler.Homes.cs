using System.Numerics;
using System.Reflection.Emit;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// Registers that stay in memory (<see cref="CompilationContext.RegisterHomes"/>). kwemu's functions keep the
/// guest's registers in locals: a prologue loads every register a region uses from the register file, and the exit
/// stores those it writes. That suits an engine built for Wasm's locals. Here a region's twenty registers are twenty
/// values alive across its whole dispatch loop for a JIT with fourteen machine registers: most of them go from the
/// register file to the frame at the entry and back at the exit, and are loaded from and stored to the frame in
/// between, while an entry runs a block or two of the region's sixteen. So a local that mirrors memory gets no local
/// of the method: the memory it mirrors (its "home", a parameter's address plus a constant) stands for it.
/// <list type="bullet">
/// <item>local.get, local.set and local.tee of such a local are a load from and a store to its home.</item>
/// <item>The loads of the local from its home and the stores of it to its home (the prologue's, the exit's, and
/// those around a call) are left out.</item>
/// <item>A local.get that follows a local.set of the same local in a straight stretch of code (no label between
/// them where other code comes in, and no call) takes the value from the temporary the store took it from: no load,
/// and above all no wait for a store that has only just been issued (a register incremented and then used as an
/// address).</item>
/// </list>
/// A local that one member of the region uses many times keeps its local (the working registers of a long
/// straight-line computation, md5's rounds: there a load and a store per use cost more than the entry and exit do).
/// For the others the change must be nothing that a call or the caller can see. The check follows two facts about
/// each candidate through the function, for the function as written: whether its local holds what memory will hold
/// here (not between a call and the load that follows it), and whether memory as written holds what it will hold
/// here (not between an assignment and the store that follows it). A local.get needs the first; a call and every way
/// out of the function need the second. What the check cannot see is promised by whoever asks for the option:
/// nothing else accesses a home while the function runs.
/// </summary>
internal sealed partial class FunctionCompiler
{
    // The mark (_marks) of an instruction that emits nothing: part of a load or store of a local that stays in memory
    private const byte OmitMark = 0xFE;
    // Candidates are tracked as bits of a word; homes lie in the first bytes behind a parameter (kwemu's register file)
    private const int MaxHomes = 64, MaxHomeOffset = 4096, HomeSlots = MaxHomeOffset / 8;
    // A local that a member uses more often than this keeps its local. Measured on kwemu's code: with 8 and 16
    // md5sum runs as before, gzip 17% and 19% faster, sort 11% and 15%; with no limit md5sum takes 36% longer
    private const int MaxMemberReferences = 16;

    private int[]? _homes; // per Wasm local: -1 (a local of the method), or parameter << 16 | offset of its home
    // Per Wasm local in memory: the temporary that its stores take the value from, and the stretch of code of the last
    // one. Stretches are numbered: a new one starts where paths join (a loop's start, an else, an end) and after a call.
    // Not in a function that uses SIMD: the JIT's inlined vector code gives its method more locals than the JIT
    // tracks (the SHA-512 instructions' most), and past that number a temporary per register makes the code worse
    // (1-3% more instructions with the limit lowered to try it; in the guest, SHA-512 and SHA-256 1.5-3% slower and
    // no SIMD workload clearly faster). There the stores share one temporary
    private LocalBuilder?[]? _stored;
    private int[]? _storedIn;
    private int _stretch = 1;

    /// <summary>The locals compiled as the memory they mirror.</summary>
    public int RegistersInMemory { get; private set; }

    /// <summary>A candidate: a local loaded from a parameter's address + a constant.</summary>
    private struct Home
    {
        public int Local, Parameter, Offset;
        public bool Shared;                         // another local has the same home
        public int Member, InMember, MaxInMember;   // the member that used it last, its uses there, and the most in one member
        public int Gets, Sets, Tees, Loads, Stores; // those in code that is compiled (Gets: of memory, not of the temporary
                                                    // of a store in the same stretch), and the loads and stores left out
        public Cost Delta;                          // what leaving it in memory adds to the IL
    }

    /// <summary>
    /// A load of a candidate from its home (local.get p, i32.wrap_i64, i64.load, local.set) or a store of it to its
    /// home (local.get p, i32.wrap_i64, local.get, i64.store): the offsets of the four instructions.
    /// </summary>
    private readonly record struct HomeAccess(int Start, int Wrap, int Third, int Fourth, int Home, bool Load);

    /// <summary>An open block, loop or if of the survey.</summary>
    private struct SurveyFrame
    {
        public bool Loop;
        public bool Member;          // a block at the head of a dispatch loop: a member's code starts at its end
        public int Ordinal, Parent;  // of a loop: its number in code order, and the frame of the loop around it (-1: none)
        public ulong Writes;         // of a loop: the candidates assigned in it
    }

    /// <summary>An open block, loop or if of the check: the facts at its label, and for an if at its else.</summary>
    private struct CheckFrame
    {
        public byte Kind;            // the opcode: 0x02, 0x03, 0x04
        public bool Branched, HasElse;
        public ulong Local, Memory, ElseLocal, ElseMemory;
    }

    /// <summary>
    /// Chooses the locals that stay in memory, for a function that is compiled whole (a region method has locals of
    /// its own for what it uses). On success the instructions to leave out are marked and <see cref="_homes"/> is set.
    /// </summary>
    private void PlanHomes()
    {
        if (!_ctx.RegisterHomes || _outline is not null || _regions is not null || _hoisted is null || _marks is null) return;
        var code = _body.Code.Span;
        var marks = _marks;
        int parameters = Math.Min(_paramCount, MaxHoistedParameters);

        // 1. A survey of the whole function: the candidates and their homes, the loads and stores between the two,
        // how often a member uses each candidate, which other accesses touch a home, what each loop assigns
        Span<Home> homes = stackalloc Home[MaxHomes];
        int count = 0;
        int[]? homeOf = null;                                         // per local: its candidate, -1 none yet, -2 never
        List<HomeAccess>? accesses = null;
        Span<ulong> touched = stackalloc ulong[parameters * (HomeSlots / 64)];
        touched.Clear();
        var loopWrites = new List<ulong>();
        var frames = new SurveyFrame[32];
        // A member: the code from one end of a block at a dispatch loop's head to the next (kwemu's regions; see
        // EmitBranchTable). Code outside such a loop, and a function without one, counts as one member
        int depth = 0, innerLoop = -1, member = 0;
        bool head = false;
        var reader = new InstructionReader(code);
        while (reader.Read(out var ins))
        {
            switch (ins.Opcode)
            {
                case 0x02 or 0x03 or 0x04:
                    if (depth == frames.Length) Array.Resize(ref frames, depth * 2);
                    frames[depth] = new SurveyFrame { Member = head && ins.Opcode == 0x02 };
                    if (ins.Opcode == 0x03)
                    {
                        head = IsDispatchHead(reader);
                        if (head) member++;
                        frames[depth] = new SurveyFrame { Loop = true, Member = head, Ordinal = loopWrites.Count, Parent = innerLoop };
                        loopWrites.Add(0);
                        innerLoop = depth;
                    }
                    depth++;
                    break;
                case 0x0B when depth > 0:
                    {
                        ref var f = ref frames[--depth];
                        if (f.Member) member++;
                        if (!f.Loop) break;
                        loopWrites[f.Ordinal] = f.Writes;
                        innerLoop = f.Parent;
                        if (f.Parent >= 0) frames[f.Parent].Writes |= f.Writes;
                        break;
                    }
                case 0x0E:
                    head = false;
                    break;
                case 0x20 when ins.Imm < parameters && marks[ins.Offset] == SkipMark:
                    {
                        // The address of an access through the parameter's address base: of a candidate's load or store?
                        int p = (int)ins.Imm;
                        var peek = reader;
                        if (!peek.Read(out var wrap) || wrap.Opcode != 0xA7 || !peek.Read(out var third) || !peek.Read(out var fourth)) break;
                        bool load = third.Opcode == 0x29 && fourth.Opcode == 0x21 && marks[third.Offset] == 1 + p;
                        bool store = third.Opcode == 0x20 && fourth.Opcode == 0x37 && marks[fourth.Offset] == 1 + p;
                        if (!load && !store) break;
                        long local = load ? fourth.Imm : third.Imm, offset = load ? third.Imm : fourth.Imm;
                        if (local < _paramCount || local >= _localTypes.Length || _localTypes[local] != ValType.I64) break;
                        if (homeOf is null)
                        {
                            homeOf = new int[_localTypes.Length];
                            Array.Fill(homeOf, -1);
                        }
                        int h = homeOf[local];
                        if (h == -1 && load)
                        {
                            // The local's first load: from its home, if no other local has that one
                            h = -2;
                            if (offset % 8 == 0 && offset <= MaxHomeOffset - 8 && count < MaxHomes)
                            {
                                h = count;
                                for (int other = 0; other < count; other++)
                                {
                                    if (homes[other].Parameter != p || homes[other].Offset != offset) continue;
                                    homes[other].Shared = true;
                                    h = -2;
                                }
                                if (h >= 0) homes[count++] = new Home { Local = (int)local, Parameter = p, Offset = (int)offset };
                            }
                            homeOf[local] = h;
                        }
                        if (h < 0 || homes[h].Parameter != p || homes[h].Offset != offset) break; // ordinary instructions
                        (accesses ??= []).Add(new HomeAccess(ins.Offset, wrap.Offset, third.Offset, fourth.Offset, h, load));
                        reader = peek;
                        break;
                    }
                case 0x20 or 0x21 or 0x22 when homeOf is not null && ins.Imm < homeOf.Length && homeOf[ins.Imm] >= 0:
                    {
                        ref var home = ref homes[homeOf[ins.Imm]];
                        if (home.Member != member) (home.Member, home.InMember) = (member, 0);
                        home.MaxInMember = Math.Max(home.MaxInMember, ++home.InMember);
                        if (ins.Opcode != 0x20 && innerLoop >= 0) frames[innerLoop].Writes |= 1UL << homeOf[ins.Imm];
                        break;
                    }
                case (>= 0x28 and <= 0x3E) or (>= Instruction.SimdBase and <= Instruction.SimdBase + 0x5D) when marks[ins.Offset] is > 0 and < OmitMark && ins.Imm < MaxHomeOffset:
                    {
                        // Another access through a parameter: the homes it overlaps are not their locals' alone
                        int p = marks[ins.Offset] - 1;
                        int size = ins.IsSimd ? SimdInstructions.AccessSize(ins.SimdOpcode) : AccessSize(ins.Opcode);
                        int last = (int)Math.Min((ins.Imm + size - 1) / 8, HomeSlots - 1);
                        for (int slot = (int)ins.Imm / 8; slot <= last; slot++) touched[p * (HomeSlots / 64) + slot / 64] |= 1UL << (slot % 64);
                        break;
                    }
            }
        }
        if (count == 0) return;

        ulong eligible = 0;
        for (int h = 0; h < count; h++)
        {
            ref var home = ref homes[h];
            int slot = home.Offset / 8;
            bool shared = home.Shared || (touched[home.Parameter * (HomeSlots / 64) + slot / 64] >> (slot % 64) & 1) != 0;
            if (!shared && home.MaxInMember <= MaxMemberReferences) eligible |= 1UL << h;
        }
        if (eligible == 0) return;

        // 2. The check, and what the change does to the IL
        ulong kept = eligible & ~CheckHomes(code, homes, homeOf!, accesses!, loopWrites);
        if (kept == 0) return;
        var local1 = new Cost { Bytes = 2, Instructions = 1, LocalRefs = 1 };  // local.get and local.set, as Cost.Add counts them
        var tee = new Cost { Bytes = 3, Instructions = 2, LocalRefs = 1 };
        var dup = new Cost { Bytes = 1, Instructions = 1 };
        var delta = default(Cost);
        for (int h = 0; h < count; h++)
        {
            if ((kept >> h & 1) == 0) continue;
            ref var home = ref homes[h];
            var load = default(Cost);
            load.Add(new Instruction { Opcode = 0x29, Imm = home.Offset }, guarded: true, next: -1, constantShift: false, mark: 1);
            var store = default(Cost);
            store.Add(new Instruction { Opcode = 0x37, Imm = home.Offset }, guarded: true, next: -1, constantShift: false, mark: 1);
            home.Delta = (load - local1) * home.Gets + (store - local1) * home.Sets + (dup + store - tee) * home.Tees
                - (load + local1) * home.Loads - (local1 + store) * home.Stores;
            delta += home.Delta;
        }
        if (_ctx.Split is { } split)
        {
            // A load and a store per use are more IL than a local's. A function that the planner lets through whole
            // must stay one: the locals that add most keep their locals until it does
            while (WholeFunction(_scanned + delta).Load > split.Threshold)
            {
                int most = -1;
                for (int h = 0; h < count; h++)
                {
                    if ((kept >> h & 1) != 0 && (most < 0 || homes[h].Delta.Load > homes[most].Delta.Load)) most = h;
                }
                if (most < 0 || homes[most].Delta.Load <= 0) return; // nothing left that would help
                kept &= ~(1UL << most);
                delta -= homes[most].Delta;
            }
            if (kept == 0) return;
            Estimated = WholeFunction(_scanned + delta);
        }

        _homes = new int[_localTypes.Length];
        Array.Fill(_homes, -1);
        _stored = new LocalBuilder?[_localTypes.Length];
        _storedIn = new int[_localTypes.Length];
        for (int h = 0; h < count; h++)
        {
            if ((kept >> h & 1) != 0) _homes[homes[h].Local] = homes[h].Parameter << 16 | homes[h].Offset;
        }
        foreach (var access in accesses!)
        {
            if ((kept >> access.Home & 1) == 0) continue;
            marks[access.Start] = marks[access.Wrap] = marks[access.Third] = marks[access.Fourth] = OmitMark;
        }
        RegistersInMemory = BitOperations.PopCount(kept);
    }

    /// <summary>Whether the body of the loop at the reader starts with blocks and a br_table on a local: a dispatch loop (see EmitBranchTable).</summary>
    private static bool IsDispatchHead(InstructionReader reader)
    {
        int blocks = 0;
        while (reader.Read(out var ins))
        {
            if (ins.Opcode == 0x02 && ins.BlockType == -64)
            {
                blocks++;
                continue;
            }
            if (blocks == 0 || ins.Opcode != 0x20 || !reader.Read(out ins)) return false;
            if (ins.Opcode == 0xA7 && !reader.Read(out ins)) return false;
            return ins.Opcode == 0x0E;
        }
        return false;
    }

    /// <summary>The bytes a load or store accesses.</summary>
    private static int AccessSize(int opcode) => opcode switch
    {
        0x29 or 0x2B or 0x37 or 0x39 => 8,
        0x28 or 0x2A or 0x34 or 0x35 or 0x36 or 0x38 or 0x3E => 4,
        0x2E or 0x2F or 0x32 or 0x33 or 0x3B or 0x3D => 2,
        _ => 1,
    };

    /// <summary>
    /// Follows the candidates through the function as written (in the code that is compiled: the reachable code, as
    /// <see cref="Emit"/> finds it) and returns those that cannot stay in memory. Per candidate, two facts:
    /// "local" (its local holds what its home will hold at this point once it stays in memory) and "memory" (its
    /// home as written holds that too).
    /// <list type="bullet">
    /// <item>A load of the local from its home: local becomes what memory is. A store to its home: memory becomes what local is.</item>
    /// <item>An assignment: local holds, memory does not (the store is still to come). A local.get needs local.</item>
    /// <item>A call may read and write every home: it needs memory, and after it no local holds.</item>
    /// <item>A return, a tail call and the function's end need memory.</item>
    /// <item>Where paths join, a fact holds if it holds on each. A loop starts with the facts at its entry, less
    /// memory for what it assigns; a branch back to it must bring as much.</item>
    /// </list>
    /// A trap is no way out that matters: what is in memory after one is not the guest's state any more.
    /// <para>
    /// It also counts what the function costs with a candidate in memory: a local.get after an assignment in the
    /// same stretch of code reads a temporary, as <see cref="EmitLoadHome"/> does, and is no load.
    /// </para>
    /// </summary>
    private ulong CheckHomes(ReadOnlySpan<byte> code, Span<Home> homes, int[] homeOf, List<HomeAccess> accesses, List<ulong> loopWrites)
    {
        var frames = new CheckFrame[32];
        int depth = 0, skipDepth = 0, nextAccess = 0, nextLoop = 0;
        ulong local = 0, memory = ulong.MaxValue, failed = 0;
        ulong assigned = 0; // in this stretch of code (see _stretch)
        bool reachable = true;
        var reader = new InstructionReader(code);
        while (reader.Read(out var ins))
        {
            if (!reachable)
            {
                // Not compiled: up to the else or the end that code is reachable after
                switch (ins.Opcode)
                {
                    case 0x02 or 0x03 or 0x04:
                        if (ins.Opcode == 0x03) nextLoop++;
                        skipDepth++;
                        continue;
                    case 0x05 when skipDepth == 0:
                        break;
                    case 0x0B:
                        if (skipDepth == 0) break;
                        skipDepth--;
                        continue;
                    default:
                        continue;
                }
            }
            switch (ins.Opcode)
            {
                case 0x02 or 0x03 or 0x04:
                    if (depth == frames.Length) Array.Resize(ref frames, depth * 2);
                    if (ins.Opcode == 0x03)
                    {
                        memory &= ~loopWrites[nextLoop++];
                        assigned = 0;
                    }
                    frames[depth++] = ins.Opcode switch
                    {
                        0x03 => new CheckFrame { Kind = 0x03, Local = local, Memory = memory },
                        0x04 => new CheckFrame { Kind = 0x04, Local = ulong.MaxValue, Memory = ulong.MaxValue, ElseLocal = local, ElseMemory = memory },
                        _ => new CheckFrame { Kind = 0x02, Local = ulong.MaxValue, Memory = ulong.MaxValue },
                    };
                    break;
                case 0x05:
                    {
                        assigned = 0;
                        ref var f = ref frames[depth - 1];
                        if (reachable)
                        {
                            f.Local &= local;
                            f.Memory &= memory;
                            f.Branched = true;
                        }
                        f.HasElse = true;
                        (local, memory, reachable) = (f.ElseLocal, f.ElseMemory, true);
                        break;
                    }
                case 0x0B:
                    {
                        assigned = 0;
                        if (depth == 0)
                        {
                            if (reachable) failed |= ~memory; // the function's end returns
                            return failed;
                        }
                        ref var f = ref frames[--depth];
                        if (f.Kind == 0x03) break; // a loop's label is its start: its end is reached by falling out of it only
                        if (f.Kind == 0x04 && !f.HasElse)
                        {
                            // Without an else, the path that skips the if joins here
                            f.Local &= f.ElseLocal;
                            f.Memory &= f.ElseMemory;
                            f.Branched = true;
                        }
                        if (!f.Branched) break;
                        if (reachable)
                        {
                            local &= f.Local;
                            memory &= f.Memory;
                        }
                        else
                        {
                            (local, memory, reachable) = (f.Local, f.Memory, true);
                        }
                        break;
                    }
                case 0x00:
                    reachable = false;
                    break;
                case 0x0C:
                    Branch((int)ins.Imm, frames);
                    reachable = false;
                    break;
                case 0x0D:
                    Branch((int)ins.Imm, frames);
                    break;
                case 0x0E:
                    foreach (uint target in ins.Targets) Branch((int)target, frames);
                    reachable = false;
                    break;
                case 0x0F or 0x12 or 0x13:
                    failed |= ~memory;
                    reachable = false;
                    break;
                case 0x10 or 0x11:
                    failed |= ~memory;
                    local = 0;
                    assigned = 0;
                    break;
                case 0x20:
                    {
                        while (nextAccess < accesses.Count && accesses[nextAccess].Start < ins.Offset) nextAccess++;
                        if (nextAccess < accesses.Count && accesses[nextAccess].Start == ins.Offset)
                        {
                            var access = accesses[nextAccess++];
                            ulong bit = 1UL << access.Home;
                            if (access.Load)
                            {
                                homes[access.Home].Loads++;
                                local = (local & ~bit) | (memory & bit);
                            }
                            else
                            {
                                homes[access.Home].Stores++;
                                memory = (memory & ~bit) | (local & bit);
                            }
                            reader.Read(out _);
                            reader.Read(out _);
                            reader.Read(out _);
                        }
                        else if (ins.Imm < homeOf.Length && homeOf[ins.Imm] is >= 0 and var h)
                        {
                            if (_usesSimd || (assigned >> h & 1) == 0) homes[h].Gets++;
                            failed |= ~local & (1UL << h);
                        }
                        break;
                    }
                case 0x21 or 0x22 when ins.Imm < homeOf.Length && homeOf[ins.Imm] >= 0:
                    {
                        int h = homeOf[ins.Imm];
                        if (ins.Opcode == 0x21) homes[h].Sets++;
                        else homes[h].Tees++;
                        local |= 1UL << h;
                        memory &= ~(1UL << h);
                        assigned |= 1UL << h;
                        break;
                    }
            }
        }
        return ulong.MaxValue; // the code did not end

        void Branch(int label, CheckFrame[] open)
        {
            if (label >= depth)
            {
                failed |= ~memory; // to the function's label: a return
                return;
            }
            ref var f = ref open[depth - 1 - label];
            if (f.Kind == 0x03)
            {
                failed |= (f.Local & ~local) | (f.Memory & ~memory);
            }
            else
            {
                f.Local &= local;
                f.Memory &= memory;
                f.Branched = true;
            }
        }
    }

    /// <summary>The home of a Wasm local that stays in memory.</summary>
    private bool IsInMemory(int local, out int parameter, out int offset)
    {
        int home = _homes is null ? -1 : _homes[local];
        (parameter, offset) = (home >> 16, home & 0xFFFF);
        return home >= 0;
    }

    /// <summary>Whether the instruction at <paramref name="offset"/> emits nothing: part of a load or store of a local that stays in memory.</summary>
    private bool IsOmitted(int offset) => _homes is not null && _marks![_codeOffset + offset] == OmitMark;

    /// <summary>A new stretch of code starts: what the code before has stored may not be what memory holds here.</summary>
    private void EndStretch() => _stretch++;

    /// <summary>
    /// local.get of a local that stays in memory: a load from its home, or, when this stretch of code has stored the
    /// local, the temporary that the store took its value from.
    /// </summary>
    private void EmitLoadHome(int local, int parameter, int offset)
    {
        if (_storedIn![local] == _stretch)
        {
            _il.Emit(OpCodes.Ldloc, _stored![local]!);
            return;
        }
        EmitBasedAddress(parameter, offset);
        _il.Emit(OpCodes.Ldind_I8);
    }

    /// <summary>local.set of a local that stays in memory: a store to its home, through a temporary of the local's own.</summary>
    private void EmitStoreHome(int local, int parameter, int offset)
    {
        var value = _usesSimd ? Temp(ValType.I64, 0) : _stored![local] ??= _il.DeclareLocal(typeof(long));
        _il.Emit(OpCodes.Stloc, value);
        EmitBasedAddress(parameter, offset);
        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Stind_I8);
        if (!_usesSimd) _storedIn![local] = _stretch;
    }
}
