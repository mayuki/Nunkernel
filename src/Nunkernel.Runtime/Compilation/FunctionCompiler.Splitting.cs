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
/// down to <see cref="FunctionSplitOptions.Target"/>. Entering and leaving a region costs a call with the live locals
/// as arguments, so only as much moves out as needed: branches between the code that stays remain jumps.
/// <list type="bullet">
/// <item>A region method has locals of its own for the Wasm locals the region uses. It takes the values of those that
/// are live where it starts (<see cref="FindLiveness"/>), and gives back those it assigns that are live where it
/// leaves for, through references to copies the caller makes for the call: the caller's own locals stay what the JIT
/// keeps in registers, their addresses are never taken. What the region uses for itself is not passed at all.</item>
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
        /// <summary>The Wasm locals the region gives back, each with the parameter that refers to the caller's copy.</summary>
        public required (int Local, int Parameter)[] Returned { get; init; }
        /// <summary>(type, n): the parameter that refers to the caller's n-th value slot of that type.</summary>
        public required Dictionary<(ValType, int), int> ValueParams { get; init; }
        /// <summary>The exits, in code order (code = index + 1): the caller's label depth (relative to the region).</summary>
        public List<int> Exits { get; } = [];
        /// <summary>With locals to give back, every exit goes through one block that stores them: its label and the code to return.</summary>
        public Label Leave;
        public LocalBuilder? ExitCode;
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

    // What Scan found, shared with the region methods' compilers
    private bool _usesMemory;
    private bool _usesSimd; // a SIMD instruction anywhere (known when Scan estimates the IL or looks for address bases)
    // Per offset of the function's code: 0, the mark of a local.get or i32.wrap_i64 that emits nothing (its value is
    // only the address of a load or store relative to a parameter's address base), 1 + that parameter at the load
    // or store, or the mark of an instruction left out with a local that stays in memory (PlanHomes). Null when no
    // parameter has an address base
    private byte[]? _marks;
    private bool[]? _hoisted;              // per parameter: base + parameter is kept in a local
    private LocalBuilder?[]? _addressBases; // those locals, of this method
    private int _codeOffset;               // of this method's code in the function's (a region's start)
    private Cost _scanned;
    private const byte SkipMark = 0xFF;
    private const int MaxHoistedParameters = 64, AccessWindow = 64;
    // What a byte of Wasm code comes to at most, as a share of the JIT's limits (ILCost). The densest instruction
    // is an indirect tail call: three bytes for four basic blocks of 2,000 (and 26 IL instructions of 20,000, 67
    // bytes of IL of 60,000); a checked store is three bytes and six local references of 8,000
    private const double MaxLoadPerByte = 1.0 / 1500;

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
        _marks = parent._marks;
        _hoisted = parent._hoisted;
        _codeOffset = region.Start;
        _il = method.GetILGenerator();
        if (_ctx.GuardedMemory && UsesMemory(_body.Code.Span[region.Start..region.Stop])) EmitMemoryBase();
        _localMap = new LocalBuilder?[_localTypes.Length];
        foreach (int l in referenced) _localMap[l] = _il.DeclareLocal(CompilationContext.ClrType(_localTypes[l]));
    }

    // ---- The scan before compiling ----

    /// <summary>
    /// One pass over the function before any IL is emitted. It finds out whether the function accesses memory, and for
    /// a function that may be split (<see cref="CompilationContext.Split"/>) what its IL will come to
    /// (<see cref="Estimated"/>): the planner, which builds a tree of the function's blocks, only runs past the
    /// threshold. A function too small to get there is not estimated either (<see cref="MaxLoadPerByte"/>), unless
    /// <see cref="CompilationContext.EstimateAll"/> asks for it. With <see cref="CompilationContext.HoistAddresses"/> it also finds the parameters to keep an address
    /// base for: those that are never assigned and whose value is the address of at least two loads or stores
    /// (local.get, i32.wrap_i64 for an i64, then the load, or the store after its value). kwemu's functions address
    /// most of what they access that way, through cpu and the pointer to the registers.
    /// </summary>
    private void Scan()
    {
        var code = _body.Code.Span;
        bool estimate = _ctx.Split is { } split && (_ctx.EstimateAll || code.Length * MaxLoadPerByte > split.Threshold);
        bool hoist = _ctx.HoistAddresses && _ctx.GuardedMemory && _paramCount > 0;
        if (!estimate && !hoist)
        {
            _usesMemory = _ctx.GuardedMemory && UsesMemory(code);
            return;
        }

        int parameters = Math.Min(_paramCount, MaxHoistedParameters);
        Span<bool> assigned = stackalloc bool[parameters];
        Span<int> uses = stackalloc int[parameters];
        var saved = hoist ? new Cost[parameters] : null;
        // The accesses found: the offsets of the local.get, of its wrap (or -1) and of the load or store, and the parameter
        List<(int Get, int Wrap, int Access, int Parameter)>? found = null;
        var total = default(Cost);
        // Reachability as the planner tracks it: code after a block is reachable if the block was
        var entered = new List<bool>(32);
        bool unreachable = false, constantShift = false;
        var reader = new InstructionReader(code);
        while (reader.Read(out var ins))
        {
            int next = reader.EndOfCode ? -1 : code[reader.Position];
            if (ins.Opcode is >= 0x28 and <= 0x3E || IsSimdAccess(in ins) || IsAtomicAccess(in ins)) _usesMemory |= _ctx.GuardedMemory;
            _usesSimd |= ins.IsSimd;
            if (!unreachable || ins.Opcode is 0x05 or 0x0B) total.Add(in ins, _ctx.GuardedMemory, next, constantShift, mark: 0);
            constantShift = (ins.Opcode == 0x41 && next is >= 0x74 and <= 0x76) || (ins.Opcode == 0x42 && next is >= 0x86 and <= 0x88);
            switch (ins.Opcode)
            {
                case 0x02 or 0x03 or 0x04:
                    entered.Add(unreachable);
                    break;
                case 0x05 when entered.Count > 0:
                    unreachable = entered[^1];
                    break;
                case 0x0B when entered.Count > 0:
                    unreachable = entered[^1];
                    entered.RemoveAt(entered.Count - 1);
                    break;
                case 0x00 or 0x0C or 0x0E or 0x0F or 0x12 or 0x13:
                    unreachable = true;
                    break;
                case 0x21 or 0x22 when ins.Imm < parameters:
                    assigned[(int)ins.Imm] = true;
                    break;
                case 0x20 when hoist && !unreachable && ins.Imm < parameters && !assigned[(int)ins.Imm]:
                    {
                        // The value's only use is the address of a load or store? Then base + parameter can stand for it
                        int p = (int)ins.Imm;
                        bool wrap = _localTypes[p] == ValType.I64;
                        if (!wrap && _localTypes[p] != ValType.I32) break;
                        if (!FindAccess(code, reader.Position, wrap, out var access)) break;
                        (found ??= []).Add((ins.Offset, wrap ? reader.Position : -1, access.Offset, p));
                        uses[p]++;
                        // What the local.get, the wrap and the access cost as they are, less the access through the base
                        var plain = default(Cost);
                        plain.Add(in ins, _ctx.GuardedMemory, -1, false, mark: 0);
                        if (wrap) plain.Add(1, 1);
                        plain.Add(in access, _ctx.GuardedMemory, -1, false, mark: 0);
                        var based = default(Cost);
                        based.Add(in access, _ctx.GuardedMemory, -1, false, mark: (byte)(1 + p));
                        saved![p] += plain - based;
                        break;
                    }
            }
        }

        if (found is not null)
        {
            // An address base pays from the second access on; a parameter assigned anywhere keeps none
            var hoisted = new bool[_paramCount];
            bool any = false;
            for (int p = 0; p < parameters; p++)
            {
                hoisted[p] = uses[p] >= 2 && !assigned[p];
                any |= hoisted[p];
                if (hoisted[p]) total = total - saved![p] + Cost.AddressBase;
            }
            if (any)
            {
                var marks = new byte[code.Length];
                foreach (var (get, wrap, access, p) in found)
                {
                    if (!hoisted[p]) continue;
                    marks[get] = SkipMark;
                    if (wrap >= 0) marks[wrap] = SkipMark;
                    marks[access] = (byte)(1 + p);
                }
                _marks = marks;
                _hoisted = hoisted;
            }
        }
        _scanned = total;
        if (estimate) Estimated = WholeFunction(total);
    }

    /// <summary>The whole function for <paramref name="code"/>'s IL: with the memory's base loaded at its entry and the ret at its end.</summary>
    private ILCost WholeFunction(Cost code) => new(code.Bytes + 7, code.Instructions + 3, code.Blocks + 1, code.LocalRefs + 1, _localTypes.Length);

    /// <summary>
    /// Whether the value a local.get pushes (after an i32.wrap_i64 at <paramref name="position"/> when
    /// <paramref name="wrap"/>) is consumed as the address of a load or store, reached through straight-line code
    /// only: that instruction then.
    /// </summary>
    private bool FindAccess(ReadOnlySpan<byte> code, int position, bool wrap, out Instruction access)
    {
        access = default;
        var reader = new InstructionReader(code[position..]);
        if (wrap && (!reader.Read(out var first) || first.Opcode != 0xA7)) return false;
        int above = 0; // operands pushed after the address and not consumed yet
        for (int i = 0; i < AccessWindow && reader.Read(out var ins); i++)
        {
            if (!TryGetStackUse(in ins, out int pops, out int pushes)) return false; // control flow, or unknown
            if (pops > above)
            {
                // The instruction consumes the value: as its address, if a load takes it from the top or a store from under its value
                bool address = ins.Opcode is >= 0x28 and <= 0x35 ? above == 0 : ins.Opcode is >= 0x36 and <= 0x3E ? above == 1 : IsSimdAddress(in ins, above);
                if (!address) return false;
                ins.Offset += position;
                access = ins;
                return true;
            }
            above += pushes - pops;
        }
        return false;
    }

    /// <summary>What an instruction of straight-line code pops and pushes; false for control flow and instructions this does not know.</summary>
    private bool TryGetStackUse(in Instruction ins, out int pops, out int pushes)
    {
        if (TryGetSimdStackUse(in ins, out pops, out pushes) || TryGetAtomicStackUse(in ins, out pops, out pushes)) return true;
        (pops, pushes) = ins.Opcode switch
        {
            0x01 => (0, 0),
            0x10 => _ctx.Module.GetFunctionType((int)ins.Imm) is var f ? (f.Params.Length, f.Results.Length) : default,
            0x11 => _ctx.Module.Types[(int)ins.Imm] is var t ? (t.Params.Length + 1, t.Results.Length) : default,
            0x1A => (1, 0),
            0x1B or 0x1C => (3, 1),
            0x20 or 0x23 => (0, 1),
            0x21 or 0x24 => (1, 0),
            0x22 => (1, 1),
            >= 0x28 and <= 0x35 => (1, 1),
            >= 0x36 and <= 0x3E => (2, 0),
            0x3F => (0, 1),
            0x40 => (1, 1),
            >= 0x41 and <= 0x44 => (0, 1),
            0x45 or 0x50 => (1, 1),
            >= 0x46 and <= 0x66 => (2, 1),
            >= 0x67 and <= 0x69 => (1, 1),
            >= 0x6A and <= 0x78 => (2, 1),
            >= 0x79 and <= 0x7B => (1, 1),
            >= 0x7C and <= 0x8A => (2, 1),
            >= 0x8B and <= 0x91 => (1, 1),
            >= 0x92 and <= 0x98 => (2, 1),
            >= 0x99 and <= 0x9F => (1, 1),
            >= 0xA0 and <= 0xA6 => (2, 1),
            >= 0xA7 and <= 0xC4 => (1, 1),
            >= 0xFC00 and <= 0xFC07 => (1, 1),
            0xFC08 or 0xFC0A or 0xFC0B => (3, 0),
            0xFC09 => (0, 0),
            _ => (-1, 0),
        };
        return pops >= 0;
    }

    /// <summary>Whether the local.get or i32.wrap_i64 at <paramref name="offset"/> emits nothing (see <see cref="Scan"/>).</summary>
    private bool IsSkipped(int offset) => _marks is not null && _marks[_codeOffset + offset] == SkipMark;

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
        public static Cost operator *(Cost a, int n) => new() { Bytes = a.Bytes * n, Instructions = a.Instructions * n, Blocks = a.Blocks * n, LocalRefs = a.LocalRefs * n };

        /// <summary>
        /// Adds what <see cref="Emit"/> emits for <paramref name="ins"/>: the same IL instruction for instruction, but
        /// for the operands a branch drops (stack adjustments) and with every label taken for the start of a block.
        /// </summary>
        /// <param name="guarded">Memory accesses carry no bounds check (<see cref="CompilationContext.GuardedMemory"/>).</param>
        /// <param name="next">The opcode byte after the instruction (-1: none): an integer compare before an if or a br_if, and a constant before a shift, leave their IL to that instruction.</param>
        /// <param name="constantShift">The instruction is a shift whose amount is the constant before it.</param>
        /// <param name="mark">The instruction's mark (<see cref="_marks"/>): a skipped local.get or wrap emits nothing, a load or store with a parameter's address base less.</param>
        public void Add(in Instruction ins, bool guarded, int next, bool constantShift, byte mark)
        {
            if (AddSimdCost(ref this, in ins, guarded, mark) || AddAtomicCost(ref this, in ins, guarded)) return;
            switch (ins.Opcode)
            {
                case 0x20 or 0xA7 when mark == SkipMark: break;
                // Through a parameter's address base: the base (+ offset) and the access
                case >= 0x28 and <= 0x35 when mark != 0:
                    Add(2 + OffsetBytes(ins.Imm) + (ins.Opcode >= 0x30 ? 1 : 0), 2 + (ins.Imm != 0 ? 2 : 0) + (ins.Opcode >= 0x30 ? 1 : 0), 0, 1);
                    break;
                case >= 0x36 and <= 0x3E when mark != 0:
                    Add(6 + OffsetBytes(ins.Imm) + (ins.Opcode >= 0x3C ? 1 : 0), 4 + (ins.Imm != 0 ? 2 : 0) + (ins.Opcode >= 0x3C ? 1 : 0), 0, 3);
                    break;
                case 0x01 or 0x02: break;
                case 0x03 or 0x0B: Add(0, 0, 1); break;                                 // a label that may start a block
                case 0x04 or 0x05 or 0x0C or 0x0D: Add(5, 1, 1); break;                 // one branch
                case 0x0E: Add(10 + 4 * (ins.Targets.Count - 1), 2, 2); break;          // switch, br
                case 0x00: Add(6, 2, 1); break;                                         // call, throw
                case 0x0F: Add(1, 1, 1); break;
                case 0x10: Add(5, 1); break;
                case 0x11: Add(64, 24, 3, 4); break;                                    // the table's entry, its checks, calli
                case 0x12: Add(8, 3, 1); break;                                         // tail. call, ret
                case 0x13: Add(67, 26, 4, 4); break;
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
                case 0x89 or 0x8A: Add(6, 2); break;                                    // the count narrowed: conv.i4
                // Calls of helpers (and of BitOperations' rotations)
                case (>= 0x67 and <= 0x69) or 0x6F or 0x77 or 0x78 or (>= 0x79 and <= 0x7B) or 0x81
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

        /// <summary>base + parameter at the method's entry: ldloc, ldarg, conv.u4, conv.u, add, stloc.</summary>
        public static Cost AddressBase => new() { Bytes = 8, Instructions = 6, LocalRefs = 3 };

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
        public int Loops;                // the loops around it
        public bool EnteredUnreachable;
        // Positions at its own level where its part of the operand stack is empty, with its cost so far; a new list
        // starts at else (a sequence must not cross into the other arm)
        public List<List<(int Offset, Cost At)>> Cuts { get; } = [[]];
        public List<Node> Children { get; } = [];
    }

    /// <summary>A candidate region: a block or loop, or a sequence of instructions of a body, inside that many loops.</summary>
    private sealed record Candidate(int Start, int Stop, Cost Cost, int Loops, bool Sequence);

    /// <summary>
    /// Chooses the regions of a function above the threshold (none for smaller ones). Candidates are blocks and loops
    /// without parameters that fit (an if consumes its condition and has two arms), and, in bodies too large for that,
    /// sequences of instructions between points where the body's part of the operand stack is empty. They move out
    /// in the order of <see cref="FunctionSplitOptions.Order"/> until what remains fits.
    /// </summary>
    private Dictionary<int, Region>? PlanSplit()
    {
        var options = _ctx.Split;
        // Scan has estimated the whole function: most need no plan
        if (options is null || _outline is not null || Estimated.Load <= options.Threshold) return null;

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
            if (!unreachable || ins.Opcode is 0x05 or 0x0B) cost.Add(in ins, _ctx.GuardedMemory, next, constantShift, _marks is null ? (byte)0 : _marks[ins.Offset]);
            constantShift = (ins.Opcode == 0x41 && next is >= 0x74 and <= 0x76) || (ins.Opcode == 0x42 && next is >= 0x86 and <= 0x88);
            // A block's, loop's or if's own instruction opens its node; the node's cost joins its parent's at its end
            if (ins.Opcode is not (0x02 or 0x03 or 0x04)) cur.Cost += cost;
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
                            Loops = cur.Loops + (cur.Opcode == 0x03 ? 1 : 0),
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
                    open.Peek().Cost += cur.Cost;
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
        // The tree's root has every instruction's cost; Scan's total has the address bases on top
        System.Diagnostics.Debug.Assert((root.Cost + AddressBaseCosts()).Equals(_scanned), "the planner and the scan disagree about the function's IL");

        var candidates = new List<Candidate>();
        foreach (var n in nodes)
        {
            if (n.End < 0 || n.Cost.Load < options.MinRegion) continue;
            if (n.Opcode != 0x04 && n.Cost.Load <= options.MaxRegion && BlockSignature(n.BlockType).Params.Length == 0)
                candidates.Add(new Candidate(n.Start, n.End + 1, n.Cost, n.Loops, Sequence: false));
        }
        if (cuts)
        {
            foreach (var n in nodes.Prepend(root))
            {
                if (n.Cost.Load <= options.MaxRegion) continue;
                foreach (var list in n.Cuts) Chunk(list, n.Loops + (n.Opcode == 0x03 ? 1 : 0));
            }
        }
        candidates.RemoveAll(c => tailCalls.Exists(offset => c.Start <= offset && offset < c.Stop));
        var ordered = (options.Order == SplitOrder.OutsideLoopsFirst
            ? candidates.OrderBy(c => c.Loops)
            : candidates.OrderBy(c => candidates.Any(o => o != c && c.Start <= o.Start && o.Stop <= c.Stop)))
            .ThenByDescending(c => c.Cost.Load);

        var taken = new List<Candidate>();
        var regions = new Dictionary<int, Region>();
        var remaining = root.Cost + AddressBaseCosts();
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
        void Chunk(List<(int Offset, Cost At)> list, int loops)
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
                if (cost.Load >= options.MinRegion) candidates.Add(new Candidate(list[i].Offset, list[last].Offset, cost, loops, Sequence: true));
                i = last;
            }
        }
    }

    private Cost AddressBaseCosts()
    {
        var cost = default(Cost);
        if (_hoisted is not null)
        {
            foreach (bool hoisted in _hoisted)
                if (hoisted) cost += Cost.AddressBase;
        }
        return cost;
    }

    /// <summary>How an instruction changes the height of the operand stack, or null for one this does not know.</summary>
    private int? StackEffect(in Instruction ins) => TryGetSimdStackUse(in ins, out int pops, out int pushes) || TryGetAtomicStackUse(in ins, out pops, out pushes) ? pushes - pops : ins.Opcode switch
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
        var written = new HashSet<int>();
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

        // Of the locals it uses: those live at its start are passed, by value unless it assigns them and they are live
        // where it leaves for. Those go by reference (to a copy), like the ones it assigns first that are live afterwards
        var live = _liveness![region.Start];
        var passed = new List<int>();
        var returned = new List<(int Local, int Parameter)>();
        foreach (int l in referenced)
        {
            if (written.Contains(l) && IsLive(live.Out, l)) returned.Add((l, 0));
            else if (IsLive(live.In, l)) passed.Add(l);
        }

        // Signature: int (value..., ref copy..., ref value slot...)
        var paramTypes = new List<Type>();
        foreach (int l in passed) paramTypes.Add(CompilationContext.ClrType(_localTypes[l]));
        for (int i = 0; i < returned.Count; i++)
        {
            returned[i] = (returned[i].Local, paramTypes.Count);
            paramTypes.Add(CompilationContext.ClrType(_localTypes[returned[i].Local]).MakeByRefType());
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
        var outline = new Outline { Outer = outer, Returned = [.. returned], ValueParams = valueParams };
        var child = new FunctionCompiler(this, method, outline, [.. referenced], region);
        child.CompileRegion(region, passed, live.In);
        SplitRegions++;
        SplitILSize += method.GetILGenerator().ILOffset;

        // The call: the values, references to the copies of the locals it gives back (value slots past those that
        // carry values, holding the local's value if that is live), then to the value slots
        foreach (int l in passed) EmitLoadLocal(l);
        var copies = new LocalBuilder[returned.Count];
        var used = new Dictionary<ValType, int>(valueCount);
        for (int i = 0; i < copies.Length; i++)
        {
            int l = returned[i].Local;
            var t = _localTypes[l];
            int n = used.GetValueOrDefault(t);
            used[t] = n + 1;
            copies[i] = ValueSlot(t, n);
            if (IsLive(live.In, l))
            {
                EmitLoadLocal(l);
                _il.Emit(OpCodes.Stloc, copies[i]);
            }
            _il.Emit(OpCodes.Ldloca, copies[i]);
        }
        foreach (var key in valueParams.OrderBy(kv => kv.Value).Select(kv => kv.Key))
            _il.Emit(OpCodes.Ldloca, ValueSlot(key.Item1, key.Item2));
        _il.Emit(OpCodes.Call, method);
        // With its code on the stack: the locals it gave back
        for (int i = 0; i < copies.Length; i++)
        {
            _il.Emit(OpCodes.Ldloc, copies[i]);
            EmitStoreLocal(returned[i].Local);
        }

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

    /// <summary>
    /// The region method's body. <paramref name="passed"/>: the locals whose values are the first parameters;
    /// <paramref name="liveIn"/>: the locals live at the region's start.
    /// </summary>
    private void CompileRegion(Region region, List<int> passed, ulong[] liveIn)
    {
        var o = _outline!;
        // The values passed, and what the caller's copies of the locals to give back hold if that is live
        for (int i = 0; i < passed.Count; i++)
        {
            EmitLoadArgument(i);
            _il.Emit(OpCodes.Stloc, _localMap![passed[i]]!);
        }
        foreach (var (l, parameter) in o.Returned)
        {
            if (!IsLive(liveIn, l)) continue;
            EmitLoadArgument(parameter);
            EmitLoadIndirect(_localTypes[l]);
            _il.Emit(OpCodes.Stloc, _localMap![l]!);
        }
        if (o.Returned.Length > 0)
        {
            o.Leave = _il.DefineLabel();
            o.ExitCode = _il.DeclareLocal(typeof(int));
        }
        if (_memBase is not null) EmitAddressBases(_localMap);

        _ctrl.Add(new Ctrl { Kind = CtrlKind.Outline, Height = 0 });
        var code = _body.Code.Span[region.Start..region.Stop];
        var reader = new InstructionReader(code);
        while (reader.Read(out var ins))
        {
            _nextOpcode = reader.EndOfCode ? -1 : code[reader.Position];
            _nextOffset = reader.Position;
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
        if (!_unreachable) EmitExitWith([.. _stack], 0, last: true);
        if (o.Returned.Length > 0)
        {
            _il.MarkLabel(o.Leave);
            foreach (var (l, parameter) in o.Returned)
            {
                EmitLoadArgument(parameter);
                _il.Emit(OpCodes.Ldloc, _localMap![l]!);
                EmitStoreIndirect(_localTypes[l]);
            }
            _il.Emit(OpCodes.Ldloc, o.ExitCode!);
            _il.Emit(OpCodes.Ret);
        }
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

    /// <summary>
    /// Stores the values on the stack in the value slots and returns <paramref name="code"/>: through the block that
    /// stores the locals to give back, if there are any (<paramref name="last"/>: that block follows).
    /// </summary>
    private void EmitExitWith(ValType[] values, int code, bool last = false)
    {
        var o = _outline!;
        for (int i = values.Length - 1; i >= 0; i--) _il.Emit(OpCodes.Stloc, Temp(values[i], i));
        var seen = new Dictionary<ValType, int>();
        for (int i = 0; i < values.Length; i++)
        {
            int n = seen.GetValueOrDefault(values[i]);
            seen[values[i]] = n + 1;
            EmitLoadArgument(o.ValueParams[(values[i], n)]);
            _il.Emit(OpCodes.Ldloc, Temp(values[i], i));
            EmitStoreIndirect(values[i]);
        }
        _il.Emit(OpCodes.Ldc_I4, code);
        if (o.ExitCode is null)
        {
            _il.Emit(OpCodes.Ret);
            return;
        }
        _il.Emit(OpCodes.Stloc, o.ExitCode);
        if (!last) _il.Emit(OpCodes.Br, o.Leave);
    }

    private void EmitLoadIndirect(ValType t)
    {
        if (t == ValType.V128) _il.Emit(OpCodes.Ldobj, CompilationContext.ClrType(t));
        else _il.Emit(t switch
        {
            ValType.I32 => OpCodes.Ldind_I4,
            ValType.I64 => OpCodes.Ldind_I8,
            ValType.F32 => OpCodes.Ldind_R4,
            ValType.F64 => OpCodes.Ldind_R8,
            _ => throw new NotSupportedException(t.ToShortName()),
        });
    }

    private void EmitStoreIndirect(ValType t)
    {
        if (t == ValType.V128) _il.Emit(OpCodes.Stobj, CompilationContext.ClrType(t));
        else _il.Emit(t switch
        {
            ValType.I32 => OpCodes.Stind_I4,
            ValType.I64 => OpCodes.Stind_I8,
            ValType.F32 => OpCodes.Stind_R4,
            ValType.F64 => OpCodes.Stind_R8,
            _ => throw new NotSupportedException(t.ToShortName()),
        });
    }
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
    /// fits is left whole, and one that does not gives up no more than needed: a region costs a call at every entry,
    /// with the locals that are live there as its arguments.
    /// </summary>
    public static FunctionSplitOptions Default { get; } = new();

    /// <summary>
    /// The defaults with <see cref="SplitOrder.OutsideLoopsFirst"/>: for a compiled program such as the kernel, whose
    /// huge functions keep their inner loops (an interpreter's) and give up what runs once per call.
    /// </summary>
    public static FunctionSplitOptions OutsideLoops { get; } = new() { Order = SplitOrder.OutsideLoopsFirst };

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

    /// <summary>Which of the blocks, loops and sequences that can move out do so first.</summary>
    public SplitOrder Order { get; init; } = SplitOrder.LeavesFirst;
}

/// <summary>The order in which the parts of a huge function move into methods of their own.</summary>
public enum SplitOrder
{
    /// <summary>
    /// Those that contain no other, the largest first. For kwemu's modules: their members are loops, and the blocks
    /// around them hold the dispatch that every branch between members goes through.
    /// </summary>
    LeavesFirst,

    /// <summary>
    /// Those inside the fewest loops, the largest first. For compiled programs: what a function runs once goes
    /// before what it repeats, in as few parts as possible, and its inner loops stay whole.
    /// </summary>
    OutsideLoopsFirst,
}
