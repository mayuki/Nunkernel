using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// Splitting huge functions. CoreCLR's JIT compiles a method with more than 60,000 bytes of IL, 20,000 IL
/// instructions, 2,000 basic blocks or 8,000 local references with MinOpts instead of optimizing it (and offers no
/// setting to change that). The IL of every Wasm instruction is estimated against these limits (<see cref="Cost"/>):
/// a function past <see cref="FunctionSplitOptions.Threshold"/> of them has some of its blocks, loops and sequences of
/// instructions compiled into methods of their own ("regions", chosen by <see cref="PlanSplit"/>) until what remains is
/// down to <see cref="FunctionSplitOptions.Target"/>. Entering and leaving a region costs a call and copies of locals,
/// so only as much moves out as needed: branches between the code that stays remain jumps.
/// <list type="bullet">
/// <item>A region method takes the Wasm locals the region uses by reference. It copies them into locals of its own at
/// entry (so that the JIT keeps them in registers) and stores those it assigns back at every exit.</item>
/// <item>It returns 0 when the region ends normally, or k when it leaves by a branch to a label outside it (or a
/// return): the caller then takes that branch. Values that leave with it, and the region's results, go through
/// further references to locals of the caller.</item>
/// <item>Values on the operand stack below the region stay on the caller's evaluation stack.</item>
/// </list>
/// </summary>
internal sealed partial class FunctionCompiler
{
    /// <summary>
    /// Code compiled into a method of its own: a block or loop (from its opcode to its end), or a sequence of
    /// instructions at a point where the body's part of the operand stack is empty, in [Start, Stop).
    /// </summary>
    private sealed record Region(int Start, int Stop, bool Sequence);

    /// <summary>The state of a region method: how it reaches the caller's locals and labels.</summary>
    private sealed class Outline
    {
        /// <summary>The caller's control frames around the region, innermost last (the label arities matter).</summary>
        public required List<(CtrlKind Kind, ValType[] Arity)> Outer { get; init; }
        /// <summary>Per Wasm local: the region method's parameter holding a reference to it, or -1.</summary>
        public required int[] LocalParam { get; init; }
        /// <summary>The Wasm locals the region assigns (stored back at every exit).</summary>
        public required int[] Written { get; init; }
        /// <summary>(type, n): the parameter that refers to the caller's n-th value slot of that type.</summary>
        public required Dictionary<(ValType, int), int> ValueParams { get; init; }
        /// <summary>The exits, in code order (code = index + 1): the caller's label depth (relative to the region).</summary>
        public List<int> Exits { get; } = [];
    }

    private readonly MethodBuilder _method;
    private Dictionary<int, Region>? _regions; // by the offset of their first instruction
    private int _skipUntil = -1;
    private Outline? _outline;                 // set in a region method
    private LocalBuilder?[]? _localMap;        // in a region method: Wasm local → IL local
    private readonly Dictionary<(ValType, int), LocalBuilder> _valueSlots = [];

    /// <summary>Region methods split off this function.</summary>
    public int SplitRegions { get; private set; }

    /// <summary>The IL of the region methods split off this function (bytes).</summary>
    public int SplitILSize { get; private set; }

    /// <summary>What the planner takes the function's IL to be, whole (only with <see cref="CompilationContext.Split"/>).</summary>
    public ILCost Estimated { get; private set; }

    /// <summary>A compiler for one region of <paramref name="parent"/>'s function, emitting into <paramref name="method"/>.</summary>
    private FunctionCompiler(FunctionCompiler parent, MethodBuilder method, Outline outline, int[] referenced, Region region)
    {
        _ctx = parent._ctx;
        _method = method;
        _type = parent._type;
        _body = parent._body;
        _name = parent._name;
        _paramCount = parent._paramCount;
        _localTypes = parent._localTypes;
        _locals = [];
        _outline = outline;
        _il = method.GetILGenerator();
        EmitMemoryBase(_body.Code.Span[region.Start..region.Stop]);
        _localMap = new LocalBuilder?[_localTypes.Length];
        foreach (int l in referenced) _localMap[l] = _il.DeclareLocal(CompilationContext.ClrType(_localTypes[l]));
    }

    // ---- Planning ----

    /// <summary>An estimate of the IL emitted for some Wasm code, in the units of the JIT's MinOpts limits.</summary>
    private struct Cost
    {
        public int Bytes, Instructions, Blocks, LocalRefs;

        /// <summary>The largest share of a limit (1 = at the limit).</summary>
        public readonly double Load => Math.Max(
            Math.Max((double)Bytes / ILCost.MaxBytes, (double)Instructions / ILCost.MaxInstructions),
            Math.Max((double)Blocks / ILCost.MaxBasicBlocks, (double)LocalRefs / ILCost.MaxLocalReferences));

        public void Add(int bytes, int instructions, int blocks = 0, int localRefs = 0)
        {
            Bytes += bytes;
            Instructions += instructions;
            Blocks += blocks;
            LocalRefs += localRefs;
        }

        public static Cost operator +(Cost a, Cost b) => new() { Bytes = a.Bytes + b.Bytes, Instructions = a.Instructions + b.Instructions, Blocks = a.Blocks + b.Blocks, LocalRefs = a.LocalRefs + b.LocalRefs };
        public static Cost operator -(Cost a, Cost b) => new() { Bytes = a.Bytes - b.Bytes, Instructions = a.Instructions - b.Instructions, Blocks = a.Blocks - b.Blocks, LocalRefs = a.LocalRefs - b.LocalRefs };

        /// <summary>
        /// Adds what <see cref="Emit"/> emits for <paramref name="ins"/>: the same IL instruction for instruction, but
        /// for the operands a branch drops (stack adjustments) and with every label taken for the start of a block.
        /// </summary>
        /// <param name="guarded">Memory accesses carry no bounds check (<see cref="CompilationContext.GuardedMemory"/>).</param>
        /// <param name="next">The opcode byte after the instruction (-1: none): an integer compare before an if or a br_if, and a constant before a shift, leave their IL to that instruction.</param>
        /// <param name="constantShift">The instruction is a shift whose amount is the constant before it.</param>
        public void Add(in Instruction ins, bool guarded, int next, bool constantShift)
        {
            switch (ins.Opcode)
            {
                case 0x01 or 0x02: break;
                case 0x03 or 0x0B: Add(0, 0, 1); break;                                 // a label that may start a block
                case 0x04 or 0x05 or 0x0C or 0x0D: Add(5, 1, 1); break;                 // one branch
                case 0x0E: Add(10 + 4 * (ins.Targets.Count - 1), 2, 2); break;          // switch, br
                case 0x00: Add(6, 2, 1); break;                                         // call, throw
                case 0x0F: Add(1, 1, 1); break;
                case 0x10: Add(5, 1); break;
                case 0x11: Add(49, 16, 2, 5); break;                                    // type check, calli
                case 0x12: Add(8, 3, 1); break;                                         // tail. call, ret
                case 0x13: Add(52, 18, 3, 5); break;
                case 0x1A: Add(1, 1); break;
                case 0x1B or 0x1C: Add(5, 1); break;
                case 0x20 or 0x21: Add(2, 1, 0, 1); break;
                case 0x22: Add(3, 2, 0, 1); break;
                case 0x23 or 0x24: Add(5, 1); break;
                // On a guarded memory: base + address (+ offset) and the access; a store keeps its value in a temporary meanwhile
                case >= 0x28 and <= 0x35 when guarded:
                    Add(4 + OffsetBytes(ins.Imm) + (ins.Opcode >= 0x30 ? 1 : 0), 4 + (ins.Imm != 0 ? 2 : 0) + (ins.Opcode >= 0x30 ? 1 : 0), 0, 1);
                    break;
                case >= 0x36 and <= 0x3E when guarded:
                    Add(8 + OffsetBytes(ins.Imm) + (ins.Opcode >= 0x3C ? 1 : 0), 6 + (ins.Imm != 0 ? 2 : 0) + (ins.Opcode >= 0x3C ? 1 : 0), 0, 3);
                    break;
                // Checked: the effective address in a temporary, the compare with the bound, the trap
                case >= 0x28 and <= 0x35: Add(33 + (ins.Imm != 0 ? 10 : 0) + (ins.Opcode >= 0x30 ? 1 : 0), 13 + (ins.Imm != 0 ? 2 : 0) + (ins.Opcode >= 0x30 ? 1 : 0), 2, 4); break;
                case >= 0x36 and <= 0x3E: Add(37 + (ins.Imm != 0 ? 10 : 0) + (ins.Opcode >= 0x3C ? 1 : 0), 15 + (ins.Imm != 0 ? 2 : 0) + (ins.Opcode >= 0x3C ? 1 : 0), 2, 6); break;
                case 0x3F: Add(9, 4); break;
                case 0x40: Add(10, 2); break;
                case 0x41:
                    if (next is >= 0x74 and <= 0x76) Add(I32ConstBytes((int)ins.Imm & 31), 1);
                    else Add(I32ConstBytes((int)ins.Imm), 1);
                    break;
                case 0x42:
                    if (next is >= 0x86 and <= 0x88) Add(I32ConstBytes((int)(ins.Imm & 63)), 1);
                    else Add(9, 1);
                    break;
                case 0x43: Add(5, 1); break;
                case 0x44: Add(9, 1); break;
                // Integer compares: nothing when a branch follows (it tests the operands itself)
                case >= 0x45 and <= 0x5A when next is 0x04 or 0x0D: break;
                case 0x45: Add(3, 2); break;                                            // ldc.i4.0, ceq
                case 0x50: Add(11, 2); break;                                           // ldc.i8 0, ceq
                case 0x46 or 0x48 or 0x49 or 0x4A or 0x4B or 0x51 or 0x53 or 0x54 or 0x55 or 0x56: Add(2, 1); break;
                case >= 0x45 and <= 0x5A: Add(5, 3); break;                             // negated: ldc.i4.0, ceq after it
                case 0x5B or 0x5D or 0x5E or 0x61 or 0x63 or 0x64: Add(2, 1); break;
                case >= 0x5B and <= 0x66: Add(5, 3); break;
                case (>= 0x74 and <= 0x76) or (>= 0x86 and <= 0x88) when constantShift: Add(1, 1); break;
                case >= 0x74 and <= 0x76: Add(4, 3); break;                             // the amount masked
                case >= 0x86 and <= 0x88: Add(5, 4); break;
                // Calls of helpers
                case (>= 0x67 and <= 0x69) or 0x6F or 0x77 or 0x78 or (>= 0x79 and <= 0x7B) or 0x81 or 0x89 or 0x8A
                    or 0x8B or (>= 0x8D and <= 0x91) or (>= 0x96 and <= 0x99) or (>= 0x9B and <= 0x9F) or (>= 0xA4 and <= 0xA6)
                    or (>= 0xA8 and <= 0xAB) or (>= 0xAE and <= 0xB1) or 0xB3 or 0xB5 or 0xB8 or 0xBA or (>= 0xBC and <= 0xBF)
                    or (>= 0xFC00 and <= 0xFC07):
                    Add(5, 1);
                    break;
                case >= 0xC2 and <= 0xC4: Add(2, 2); break;
                case >= 0xFC08 and <= 0xFC0B: Add(26, 6); break;
                default: Add(1, 1); break;                                              // arithmetic and conversions: one opcode
            }
        }

        private static int I32ConstBytes(int value) => value is >= -1 and <= 8 ? 1 : value is >= sbyte.MinValue and <= sbyte.MaxValue ? 2 : 5;

        /// <summary>The IL that adds a memory access's offset: the constant and the add.</summary>
        private static int OffsetBytes(long offset) => offset == 0 ? 0 : offset <= int.MaxValue ? I32ConstBytes((int)offset) + 1 : 11;
    }

    private sealed class Node
    {
        public int Start, End = -1;
        public Cost Cost;
        public ushort Opcode;
        public long BlockType;
        public int Base;                 // operand stack height at the start of its body (below its parameters)
        public int Results;
        public bool EnteredUnreachable;
        // Positions at its own level where its part of the operand stack is empty, with its cost so far; a new list
        // starts at else (a sequence must not cross into the other arm)
        public List<List<(int Offset, Cost At)>> Cuts { get; } = [[]];
        public List<Node> Children { get; } = [];
    }

    /// <summary>A candidate region: a block or loop, or a sequence of instructions of a body.</summary>
    private sealed record Candidate(int Start, int Stop, Cost Cost, bool Loop, bool Sequence);

    /// <summary>
    /// Chooses the regions of a function above the threshold (none for smaller ones). Candidates are blocks and loops
    /// without parameters that fit (an if consumes its condition and has two arms), and, in bodies too large for that,
    /// sequences of instructions between points where the body's part of the operand stack is empty. The candidates
    /// that contain no other go first (kwemu's region members are loops, and the blocks around them hold its dispatch),
    /// the largest first, until what remains fits.
    /// </summary>
    private Dictionary<int, Region>? PlanSplit()
    {
        var options = _ctx.Split;
        if (options is null || _outline is not null) return null;

        // The tree of blocks, loops and ifs with the cost of each (everything inside it included), and the cuts
        var root = new Node { Start = -1 };
        var nodes = new List<Node>();
        var open = new Stack<Node>();
        open.Push(root);
        int height = 0;
        bool unreachable = false, cuts = true;
        // Tail calls stay in the function itself: a region method could only call and return, keeping two frames
        var tailCalls = new List<int>();
        var code = _body.Code.Span;
        var reader = new InstructionReader(code);
        bool constantShift = false;
        while (reader.Read(out var ins))
        {
            var cur = open.Peek();
            if (!unreachable && height == cur.Base && ins.Opcode is not (0x05 or 0x0B)) cur.Cuts[^1].Add((ins.Offset, cur.Cost));
            int next = reader.EndOfCode ? -1 : code[reader.Position];
            var cost = default(Cost);
            // Unreachable code is not emitted, but for the labels at its ends
            if (!unreachable || ins.Opcode is 0x05 or 0x0B) cost.Add(in ins, _ctx.GuardedMemory, next, constantShift);
            constantShift = (ins.Opcode == 0x41 && next is >= 0x74 and <= 0x76) || (ins.Opcode == 0x42 && next is >= 0x86 and <= 0x88);
            foreach (var n in open) n.Cost += cost;
            switch (ins.Opcode)
            {
                case 0x02 or 0x03 or 0x04:
                    {
                        if (ins.Opcode == 0x04) height--;
                        var (ps, rs) = BlockSignature(ins.BlockType);
                        var node = new Node
                        {
                            Start = ins.Offset, Opcode = ins.Opcode, BlockType = ins.BlockType, Cost = cost,
                            Base = height - ps.Length, Results = rs.Length, EnteredUnreachable = unreachable,
                        };
                        cur.Children.Add(node);
                        nodes.Add(node);
                        open.Push(node);
                        break;
                    }
                case 0x05:
                    if (!unreachable && height == cur.Base) cur.Cuts[^1].Add((ins.Offset, cur.Cost));
                    cur.Cuts.Add([]);
                    height = cur.Base + BlockSignature(cur.BlockType).Params.Length;
                    unreachable = cur.EnteredUnreachable;
                    break;
                case 0x0B when open.Count > 1:
                    if (!unreachable && height == cur.Base) cur.Cuts[^1].Add((ins.Offset, cur.Cost));
                    open.Pop().End = ins.Offset;
                    height = cur.Base + cur.Results;
                    unreachable = cur.EnteredUnreachable;
                    break;
                case 0x0B:
                    break;
                case 0x12 or 0x13:
                    tailCalls.Add(ins.Offset);
                    unreachable = true;
                    break;
                case 0x00 or 0x0C or 0x0E or 0x0F:
                    unreachable = true;
                    break;
                default:
                    if (StackEffect(in ins) is { } effect) height += effect;
                    else cuts = false; // an instruction this does not know: no sequences
                    break;
            }
        }
        // The whole function: with the memory's base loaded at its entry and the ret at its end
        Estimated = new ILCost(root.Cost.Bytes + 7, root.Cost.Instructions + 3, root.Cost.Blocks + 1, root.Cost.LocalRefs + 1, _localTypes.Length);
        if (Estimated.Load <= options.Threshold) return null;

        var candidates = new List<Candidate>();
        foreach (var n in nodes)
        {
            if (n.End < 0 || n.Cost.Load < options.MinRegion) continue;
            if (n.Opcode != 0x04 && n.Cost.Load <= options.MaxRegion && BlockSignature(n.BlockType).Params.Length == 0)
                candidates.Add(new Candidate(n.Start, n.End + 1, n.Cost, n.Opcode == 0x03, Sequence: false));
        }
        if (cuts)
        {
            foreach (var n in nodes.Prepend(root))
            {
                if (n.Cost.Load <= options.MaxRegion) continue;
                foreach (var list in n.Cuts) Chunk(list);
            }
        }
        candidates.RemoveAll(c => tailCalls.Exists(offset => c.Start <= offset && offset < c.Stop));
        // Leaves first, then the largest
        var ordered = candidates
            .OrderBy(c => candidates.Any(o => o != c && c.Start <= o.Start && o.Stop <= c.Stop))
            .ThenByDescending(c => c.Cost.Load);

        var taken = new List<Candidate>();
        var regions = new Dictionary<int, Region>();
        var remaining = root.Cost;
        foreach (var c in ordered)
        {
            if (remaining.Load <= options.Target) break;
            if (taken.Any(t => t.Start < c.Stop && c.Start < t.Stop)) continue; // overlaps one taken already
            taken.Add(c);
            regions[c.Start] = new Region(c.Start, c.Stop, c.Sequence);
            remaining -= c.Cost;
        }
        return regions.Count > 0 ? regions : null;

        // Sequences of a body, as long as they fit, from cut to cut
        void Chunk(List<(int Offset, Cost At)> list)
        {
            int i = 0;
            while (i < list.Count - 1)
            {
                int last = -1;
                for (int j = i + 1; j < list.Count && (list[j].At - list[i].At).Load <= options.MaxRegion; j++) last = j;
                if (last < 0)
                {
                    i++; // what follows this cut is too large alone: its blocks are candidates of their own
                    continue;
                }
                var cost = list[last].At - list[i].At;
                if (cost.Load >= options.MinRegion) candidates.Add(new Candidate(list[i].Offset, list[last].Offset, cost, Loop: false, Sequence: true));
                i = last;
            }
        }
    }

    /// <summary>How an instruction changes the height of the operand stack, or null for one this does not know.</summary>
    private int? StackEffect(in Instruction ins) => ins.Opcode switch
    {
        0x01 => 0,
        0x0D => -1,
        0x10 => _ctx.Module.GetFunctionType((int)ins.Imm) is var f ? f.Results.Length - f.Params.Length : 0,
        0x11 => _ctx.Module.Types[(int)ins.Imm] is var t ? t.Results.Length - t.Params.Length - 1 : 0,
        0x1A => -1,
        0x1B or 0x1C => -2,
        0x20 or 0x23 => 1,
        0x21 or 0x24 => -1,
        0x22 => 0,
        >= 0x28 and <= 0x35 => 0,
        >= 0x36 and <= 0x3E => -2,
        0x3F => 1,
        0x40 => 0,
        >= 0x41 and <= 0x44 => 1,
        0x45 or 0x50 => 0,
        >= 0x46 and <= 0x66 => -1,
        >= 0x67 and <= 0x69 => 0,
        >= 0x6A and <= 0x78 => -1,
        >= 0x79 and <= 0x7B => 0,
        >= 0x7C and <= 0x8A => -1,
        >= 0x8B and <= 0x91 => 0,
        >= 0x92 and <= 0x98 => -1,
        >= 0x99 and <= 0x9F => 0,
        >= 0xA0 and <= 0xA6 => -1,
        >= 0xA7 and <= 0xC4 => 0,
        >= 0xFC00 and <= 0xFC07 => 0,
        0xFC08 or 0xFC0A or 0xFC0B => -3,
        0xFC09 => 0,
        _ => null,
    };

    // ---- The caller's side ----

    /// <summary>Compiles <paramref name="region"/> into a method of its own and emits its call and the dispatch of its exits.</summary>
    private void EmitSplitRegion(Region region)
    {
        var code = _body.Code.Span[region.Start..region.Stop];
        var reader = new InstructionReader(code);
        ValType[] results = [];
        if (!region.Sequence)
        {
            reader.Read(out var first);
            results = BlockSignature(first.BlockType).Results;
        }

        // The caller's labels, as the region method sees them
        var outer = new List<(CtrlKind, ValType[])>(_ctrl.Count);
        foreach (var c in _ctrl)
            outer.Add((c.Kind, c.Kind switch { CtrlKind.Loop => c.Params, CtrlKind.Function => _type.Results, _ => c.Results }));

        // The locals it uses and assigns, and the values that leave it (by type)
        var referenced = new SortedSet<int>();
        var written = new SortedSet<int>();
        var valueCount = new Dictionary<ValType, int>();
        Need(results);
        int depth = region.Sequence ? 0 : 1; // the region's own block or loop
        while (reader.Read(out var ins))
        {
            switch (ins.Opcode)
            {
                case 0x02 or 0x03 or 0x04: depth++; break;
                case 0x0B: depth--; break;
                case 0x0C or 0x0D: Leaves((int)ins.Imm); break;
                case 0x0E: foreach (uint t in ins.Targets) Leaves((int)t); break;
                case 0x0F: Need(_type.Results); break;
                case 0x20: referenced.Add((int)ins.Imm); break;
                case 0x21 or 0x22: referenced.Add((int)ins.Imm); written.Add((int)ins.Imm); break;
            }
        }

        // Signature: int (ref local..., ref value slot...)
        var localParam = new int[_localTypes.Length];
        Array.Fill(localParam, -1);
        var paramTypes = new List<Type>();
        foreach (int l in referenced)
        {
            localParam[l] = paramTypes.Count;
            paramTypes.Add(CompilationContext.ClrType(_localTypes[l]).MakeByRefType());
        }
        var valueParams = new Dictionary<(ValType, int), int>();
        foreach (var (t, n) in valueCount.OrderBy(kv => kv.Key))
            for (int i = 0; i < n; i++)
            {
                valueParams[(t, i)] = paramTypes.Count;
                paramTypes.Add(CompilationContext.ClrType(t).MakeByRefType());
            }

        var owner = (TypeBuilder)_method.DeclaringType!;
        var method = owner.DefineMethod($"{_method.Name}$region{region.Start:x}", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            typeof(int), [.. paramTypes]);
        method.SetImplementationFlags(_method.MethodImplementationFlags);
        var outline = new Outline { Outer = outer, LocalParam = localParam, Written = [.. written], ValueParams = valueParams };
        var child = new FunctionCompiler(this, method, outline, [.. referenced], region);
        child.CompileRegion(region);
        SplitRegions++;
        SplitILSize += method.GetILGenerator().ILOffset;

        // The call: references to the locals, then to the value slots
        foreach (int l in referenced)
        {
            if (_localMap is not null) _il.Emit(OpCodes.Ldloca, _localMap[l]!);
            else if (l < _paramCount) _il.Emit(OpCodes.Ldarga, (short)l);
            else _il.Emit(OpCodes.Ldloca, _locals[l - _paramCount]);
        }
        foreach (var key in valueParams.OrderBy(kv => kv.Value).Select(kv => kv.Key))
            _il.Emit(OpCodes.Ldloca, ValueSlot(key.Item1, key.Item2));
        _il.Emit(OpCodes.Call, method);

        // 0: the region ended (its results in the slots); k: take the k-th exit's branch with its values
        var fall = _il.DefineLabel();
        var exits = new Label[outline.Exits.Count];
        for (int i = 0; i < exits.Length; i++) exits[i] = _il.DefineLabel();
        if (exits.Length > 0)
        {
            _il.Emit(OpCodes.Switch, [fall, .. exits]);
            _il.Emit(OpCodes.Br, fall);
        }
        else
        {
            _il.Emit(OpCodes.Pop);
        }
        for (int i = 0; i < exits.Length; i++)
        {
            _il.MarkLabel(exits[i]);
            int target = outline.Exits[i];
            var carried = outer[^(target + 1)].Item2;
            LoadValues(carried);
            EmitBranch(target);
            _stack.RemoveRange(_stack.Count - carried.Length, carried.Length);
        }
        _il.MarkLabel(fall);
        LoadValues(results);
        _unreachable = false;
        _skipUntil = region.Stop - 1;

        void Leaves(int labelDepth)
        {
            if (labelDepth >= depth) Need(outer[^(labelDepth - depth + 1)].Item2);
        }

        void Need(ValType[] values)
        {
            foreach (var g in values.GroupBy(v => v))
                valueCount[g.Key] = Math.Max(valueCount.GetValueOrDefault(g.Key), g.Count());
        }
    }

    /// <summary>Pushes values the region method left in the value slots.</summary>
    private void LoadValues(ValType[] values)
    {
        var seen = new Dictionary<ValType, int>();
        foreach (var t in values)
        {
            int n = seen.GetValueOrDefault(t);
            seen[t] = n + 1;
            _il.Emit(OpCodes.Ldloc, ValueSlot(t, n));
            Push(t);
        }
    }

    private LocalBuilder ValueSlot(ValType t, int n)
    {
        if (!_valueSlots.TryGetValue((t, n), out var lb))
        {
            lb = _il.DeclareLocal(CompilationContext.ClrType(t));
            _valueSlots[(t, n)] = lb;
        }
        return lb;
    }

    // ---- The region method's side ----

    private void CompileRegion(Region region)
    {
        var o = _outline!;
        // Copy the caller's locals in
        for (int l = 0; l < o.LocalParam.Length; l++)
        {
            if (o.LocalParam[l] < 0) continue;
            _il.Emit(OpCodes.Ldarg, (short)o.LocalParam[l]);
            _il.Emit(LoadIndirect(_localTypes[l]));
            _il.Emit(OpCodes.Stloc, _localMap![l]!);
        }

        _ctrl.Add(new Ctrl { Kind = CtrlKind.Outline, Height = 0 });
        var code = _body.Code.Span[region.Start..region.Stop];
        var reader = new InstructionReader(code);
        while (reader.Read(out var ins))
        {
            _nextOpcode = reader.EndOfCode ? -1 : code[reader.Position];
            try
            {
                if (_unreachable) SkipUnreachable(in ins);
                else Emit(in ins);
            }
            catch (Exception ex) when (ex is not WasmCompileException)
            {
                throw new WasmCompileException(
                    $"failed to compile {_name} at offset 0x{_body.CodeOffset + region.Start + ins.Offset:x} ({OpcodeInfo.GetName(ins.Opcode)}): {ex.Message}", ex);
            }
        }
        if (_ctrl.Count != 1) throw new WasmCompileException($"{_name}: the region at 0x{region.Start:x} did not end properly");
        // The region ended: its results (on the stack; nothing after a sequence) go to the value slots, code 0
        if (!_unreachable) EmitExitWith([.. _stack], 0);
    }

    /// <summary>In a region method, whether a branch of that depth leaves the region, and to which of the caller's labels.</summary>
    private bool IsExit(int depth, out int outer)
    {
        outer = depth - (_ctrl.Count - 1);
        return _outline is not null && outer >= 0;
    }

    /// <summary>Leaves the region method for the caller's label at <paramref name="outer"/> (the caller's innermost frame is 0).</summary>
    private void EmitExit(int outer)
    {
        var o = _outline!;
        int code = o.Exits.IndexOf(outer) + 1;
        if (code == 0)
        {
            o.Exits.Add(outer);
            code = o.Exits.Count;
        }
        var carried = o.Outer[^(outer + 1)].Arity;
        EmitStackAdjust(0, carried);
        EmitExitWith(carried, code);
    }

    /// <summary>Stores the values on the stack in the value slots and the assigned locals back, and returns <paramref name="code"/>.</summary>
    private void EmitExitWith(ValType[] values, int code)
    {
        var o = _outline!;
        for (int i = values.Length - 1; i >= 0; i--) _il.Emit(OpCodes.Stloc, Temp(values[i], i));
        var seen = new Dictionary<ValType, int>();
        for (int i = 0; i < values.Length; i++)
        {
            int n = seen.GetValueOrDefault(values[i]);
            seen[values[i]] = n + 1;
            _il.Emit(OpCodes.Ldarg, (short)o.ValueParams[(values[i], n)]);
            _il.Emit(OpCodes.Ldloc, Temp(values[i], i));
            _il.Emit(StoreIndirect(values[i]));
        }
        foreach (int l in o.Written)
        {
            _il.Emit(OpCodes.Ldarg, (short)o.LocalParam[l]);
            _il.Emit(OpCodes.Ldloc, _localMap![l]!);
            _il.Emit(StoreIndirect(_localTypes[l]));
        }
        _il.Emit(OpCodes.Ldc_I4, code);
        _il.Emit(OpCodes.Ret);
    }

    private static OpCode LoadIndirect(ValType t) => t switch
    {
        ValType.I32 => OpCodes.Ldind_I4,
        ValType.I64 => OpCodes.Ldind_I8,
        ValType.F32 => OpCodes.Ldind_R4,
        ValType.F64 => OpCodes.Ldind_R8,
        _ => throw new NotSupportedException(t.ToShortName()),
    };

    private static OpCode StoreIndirect(ValType t) => t switch
    {
        ValType.I32 => OpCodes.Stind_I4,
        ValType.I64 => OpCodes.Stind_I8,
        ValType.F32 => OpCodes.Stind_R4,
        ValType.F64 => OpCodes.Stind_R8,
        _ => throw new NotSupportedException(t.ToShortName()),
    };
}

/// <summary>
/// How huge functions are split into several methods, so that CoreCLR's JIT optimizes them: it compiles a method past
/// 60,000 bytes of IL, 20,000 IL instructions, 2,000 basic blocks or 8,000 local references with MinOpts
/// (<see cref="ILCost"/>). Sizes are shares of these limits (1 = the first of them reached), estimated from the Wasm
/// code; the estimate follows the emitted IL closely and errs above it.
/// </summary>
public sealed record FunctionSplitOptions
{
    /// <summary>
    /// The defaults: a function past 98% of a limit is cut down to 88%, with regions of 1% to 50%. A function that
    /// fits is left whole, and one that does not gives up no more than needed: a region costs a call and copies of
    /// locals at every entry, and a function's locals that a region shares stay in memory.
    /// </summary>
    public static FunctionSplitOptions Default { get; } = new();

    /// <summary>No function is split.</summary>
    public static FunctionSplitOptions Never { get; } = new() { Threshold = double.PositiveInfinity };

    /// <summary>Functions larger than this are split.</summary>
    public double Threshold { get; init; } = 0.98;

    /// <summary>What may remain of a split function: regions move out until it is down to this.</summary>
    public double Target { get; init; } = 0.88;

    /// <summary>The largest block or loop that moves into a method of its own.</summary>
    public double MaxRegion { get; init; } = 0.5;

    /// <summary>The smallest: smaller blocks and loops stay where they are.</summary>
    public double MinRegion { get; init; } = 0.01;
}
