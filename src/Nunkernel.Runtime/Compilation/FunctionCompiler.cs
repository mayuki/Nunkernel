using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// Compiles one Wasm function to CIL.
/// The Wasm operand stack maps directly onto the CIL evaluation stack; values are spilled to temporary locals only
/// when a branch has to drop extra operands. Unreachable code is not emitted (to satisfy CIL's stack rules at branch targets).
/// </summary>
internal sealed partial class FunctionCompiler
{
    // Outline: the root of a function split off a bigger one (see FunctionCompiler.Splitting.cs)
    private enum CtrlKind { Function, Block, Loop, If, Outline }

    private sealed class Ctrl
    {
        public CtrlKind Kind;
        public Label Label;      // block/if: the end, loop: the start
        public Label ElseLabel;  // if only
        public int Height;       // stack height at block entry, excluding the block parameters
        public ValType[] Params = [];
        public ValType[] Results = [];
        public bool Branched;    // whether any branch targets the end label
        public bool HasElse;
        // A loop whose body starts with a br_table on a local (EmitBranchTable): the local, the labels of the
        // table's targets and of its default (null: not a plain label)
        public int DispatchLocal = -1;
        public Label[]? DispatchTargets;
        public Label? DispatchDefault;
    }

    private readonly CompilationContext _ctx;
    private readonly ILGenerator _il;
    private readonly FuncType _type;
    private readonly FunctionBody _body;
    private readonly string _name;
    private readonly int _paramCount;
    private readonly LocalBuilder?[] _locals; // the Wasm locals past the parameters, declared at their first use
    private readonly ValType[] _localTypes;
    private readonly List<ValType> _stack = new(64);
    private readonly List<Ctrl> _ctrl = new(64);
    private readonly Dictionary<(ValType, int), LocalBuilder> _temps = [];
    private LocalBuilder? _ea;
    private LocalBuilder? _memBase; // of a guarded memory, loaded at the method's entry
    private bool _unreachable;
    private int _skipDepth;
    // Smaller IL for an instruction whose only consumer follows it. The opcode byte after the instruction being
    // compiled (-1: none), an integer compare left to the if or br_if after it (which branches on it directly), and
    // a constant left to the shift after it (which then needs no mask)
    private int _nextOpcode = -1;
    private Cond _cond;
    private int _shiftAmount = -1;
    // State machines (see EmitBranchTable). The offset after the instruction being compiled; the loop whose body
    // has been nothing but blocks so far, then the local.get of its table's index and its wrap (_head*); and the
    // last constant, and the last local assigned one, with the offsets after them (_const*, _assigned*)
    private int _nextOffset;
    private Ctrl? _headLoop;
    private int _headNext, _headLocal = -1;
    private long _constValue;
    private int _constNext = -1, _assignedLocal, _assignedNext = -1;
    private long _assignedValue;

    /// <summary>The integer compares, for a branch that tests one directly.</summary>
    private enum Cond { None, Eqz, Eq, Ne, LtS, LtU, GtS, GtU, LeS, LeU, GeS, GeU }

    /// <summary>The tail calls compiled (return_call and return_call_indirect).</summary>
    public int TailCalls { get; private set; }

    public FunctionCompiler(CompilationContext ctx, MethodBuilder method, FuncType type, FunctionBody body, string name)
    {
        _ctx = ctx;
        _method = method;
        _il = method.GetILGenerator(Math.Max(64, body.Code.Length * 3));
        _type = type;
        _body = body;
        _name = name;
        _paramCount = type.Params.Length;
        _localTypes = [.. type.Params, .. body.Locals];
        // kwemu's functions declare every guest register and scratch value and use a part of them
        _locals = new LocalBuilder?[body.Locals.Length];
        Scan();
        if (_usesMemory) EmitMemoryBase();
        EmitAddressBases();
    }

    /// <summary>The IL local of a Wasm local that is not a parameter.</summary>
    private LocalBuilder Local(int index)
        => _locals[index - _paramCount] ??= _il.DeclareLocal(CompilationContext.ClrType(_localTypes[index]));

    public void Compile()
    {
        _ctrl.Add(new Ctrl { Kind = CtrlKind.Function, Height = 0, Results = _type.Results });
        _regions = PlanSplit();
        if (_regions is not null)
        {
            _liveness = FindLiveness(_regions);
            // Whole, the JIT would have compiled the function once, without optimizing it. Its parts do not go
            // through the tiers either: they would run instrumented until the runtime gets round to optimizing
            // methods this large in the background, which for an interpreter's loop is seconds of the slowest code.
            // The region methods take the flags of this one
            _method.SetImplementationFlags(_method.MethodImplementationFlags | MethodImplAttributes.AggressiveOptimization);
        }
        PlanHomes();
        var code = _body.Code.Span;
        var reader = new InstructionReader(code);
        // Diagnostics: NUNKERNEL_ILMAP (a regex of function names) and NUNKERNEL_ILMAP_DIR write, for each IL offset where
        // a Wasm instruction's IL starts, that instruction's offset in the module (to map a profile back to the Wasm)
        var ilMap = s_ilMapFunctions is not null && s_ilMapFunctions.IsMatch(_name) ? new System.Text.StringBuilder() : null;
        while (reader.Read(out var ins))
        {
            ilMap?.Append(System.Globalization.CultureInfo.InvariantCulture, $"{_il.ILOffset:x} {_body.CodeOffset + ins.Offset:x}\n");
            if (ins.Offset <= _skipUntil) continue; // inside a region compiled into a method of its own
            if (IsOmitted(ins.Offset)) continue;    // a load or store of a local that stays in memory
            _nextOpcode = reader.EndOfCode ? -1 : code[reader.Position];
            _nextOffset = reader.Position;
            try
            {
                // A region compiled into a method of its own (a sequence only where the planned stack height holds)
                if (!_unreachable && _regions is not null && _regions.TryGetValue(ins.Offset, out var region)
                    && (!region.Sequence || _stack.Count == _ctrl[^1].Height))
                {
                    EmitSplitRegion(region);
                }
                else if (_unreachable)
                {
                    SkipUnreachable(in ins);
                }
                else
                {
                    Emit(in ins);
                }
            }
            catch (Exception ex) when (ex is not WasmCompileException)
            {
                throw new WasmCompileException(
                    $"failed to compile {_name} at offset 0x{_body.CodeOffset + ins.Offset:x} ({OpcodeInfo.GetName(ins.Opcode)}): {ex.Message}", ex);
            }
            if (_ctrl.Count == 0) break;
        }
        if (_ctrl.Count != 0) throw new WasmCompileException($"{_name}: function body did not end properly");
        if (ilMap is not null)
        {
            string file = Path.Combine(Environment.GetEnvironmentVariable("NUNKERNEL_ILMAP_DIR") ?? ".",
                string.Concat(_name.Split(Path.GetInvalidFileNameChars())) + ".ilmap");
            File.WriteAllText(file, ilMap.ToString());
        }
    }

    private static readonly System.Text.RegularExpressions.Regex? s_ilMapFunctions =
        Environment.GetEnvironmentVariable("NUNKERNEL_ILMAP") is { Length: > 0 } pattern ? new(pattern) : null;

    // ---- Stack tracking ----

    private void Push(ValType t) => _stack.Add(t);

    private ValType Pop()
    {
        if (_stack.Count <= _ctrl[^1].Height) throw new WasmCompileException($"{_name}: operand stack underflow");
        var t = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return t;
    }

    private void Pop(ValType expected)
    {
        var t = Pop();
        if (t != expected) throw new WasmCompileException($"{_name}: type mismatch (expected {expected.ToShortName()}, got {t.ToShortName()})");
    }

    private LocalBuilder Temp(ValType t, int slot)
    {
        if (!_temps.TryGetValue((t, slot), out var lb))
        {
            lb = _il.DeclareLocal(CompilationContext.ClrType(t));
            _temps[(t, slot)] = lb;
        }
        return lb;
    }

    private LocalBuilder EaTemp => _ea ??= _il.DeclareLocal(typeof(ulong));

    // ---- Skipping unreachable code ----

    private void SkipUnreachable(in Instruction ins)
    {
        switch (ins.Opcode)
        {
            case 0x02 or 0x03 or 0x04:
                _skipDepth++;
                break;
            case 0x05 when _skipDepth == 0:
                HandleElse();
                break;
            case 0x0B:
                if (_skipDepth > 0) _skipDepth--;
                else HandleEnd();
                break;
        }
    }

    // ---- Control flow ----

    private (ValType[] Params, ValType[] Results) BlockSignature(long blockType)
    {
        if (blockType == -64) return ([], []);
        if (blockType < 0)
        {
            var vt = (ValType)(byte)(blockType & 0x7F);
            return ([], [vt]);
        }
        var ft = _ctx.Module.Types[(int)blockType];
        return (ft.Params, ft.Results);
    }

    private Ctrl PushCtrl(CtrlKind kind, long blockType)
    {
        var (ps, rs) = BlockSignature(blockType);
        var c = new Ctrl
        {
            Kind = kind,
            Params = ps,
            Results = rs,
            Height = _stack.Count - ps.Length,
        };
        if (c.Height < _ctrl[^1].Height) throw new WasmCompileException($"{_name}: block parameters underflow");
        _ctrl.Add(c);
        return c;
    }

    private void HandleElse()
    {
        EndStretch();
        var c = _ctrl[^1];
        if (c.Kind != CtrlKind.If) throw new WasmCompileException($"{_name}: else without if");
        if (!_unreachable)
        {
            _il.Emit(OpCodes.Br, c.Label);
            c.Branched = true;
        }
        _il.MarkLabel(c.ElseLabel);
        c.HasElse = true;
        _stack.RemoveRange(c.Height, _stack.Count - c.Height);
        _stack.AddRange(c.Params);
        // A real Ctrl is only created in reachable code, so the else arm is always reachable
        _unreachable = false;
    }

    private void HandleEnd()
    {
        EndStretch();
        var c = _ctrl[^1];
        if (c.Kind == CtrlKind.Function)
        {
            if (!_unreachable) EmitReturn();
            _ctrl.RemoveAt(_ctrl.Count - 1);
            return;
        }

        bool reachable = !_unreachable;
        switch (c.Kind)
        {
            case CtrlKind.If:
                if (!c.HasElse)
                {
                    // An if without else: the not-taken path joins here (params == results)
                    _il.MarkLabel(c.ElseLabel);
                    reachable = true;
                }
                if (c.Branched)
                {
                    _il.MarkLabel(c.Label);
                    reachable = true;
                }
                break;
            case CtrlKind.Block:
                if (c.Branched)
                {
                    _il.MarkLabel(c.Label);
                    reachable = true;
                }
                break;
            case CtrlKind.Loop:
                break;
        }

        _stack.RemoveRange(c.Height, _stack.Count - c.Height);
        _stack.AddRange(c.Results);
        _ctrl.RemoveAt(_ctrl.Count - 1);
        _unreachable = !reachable;
    }

    /// <summary>Emits IL that keeps only the values the branch target expects and drops the extra values below them (the type stack is unchanged).</summary>
    private void EmitStackAdjust(int height, ValType[] keep)
    {
        int extras = _stack.Count - height - keep.Length;
        if (extras < 0) throw new WasmCompileException($"{_name}: branch operand underflow");
        if (extras == 0) return;
        for (int i = keep.Length - 1; i >= 0; i--)
            _il.Emit(OpCodes.Stloc, Temp(keep[i], i));
        for (int i = 0; i < extras; i++) _il.Emit(OpCodes.Pop);
        for (int i = 0; i < keep.Length; i++)
            _il.Emit(OpCodes.Ldloc, Temp(keep[i], i));
    }

    private void EmitReturn()
    {
        if (_outline is not null)
        {
            EmitExit(_outline.Outer.Count - 1);
            return;
        }
        EmitStackAdjust(0, _type.Results);
        _il.Emit(OpCodes.Ret);
    }

    /// <summary>An unconditional branch (br, and each br_table target).</summary>
    private void EmitBranch(int depth)
    {
        if (IsExit(depth, out int outer))
        {
            EmitExit(outer);
            return;
        }
        var c = _ctrl[^(depth + 1)];
        if (c.Kind == CtrlKind.Function)
        {
            EmitReturn();
            return;
        }
        var keep = c.Kind == CtrlKind.Loop ? c.Params : c.Results;
        EmitStackAdjust(c.Height, keep);
        _il.Emit(OpCodes.Br, c.Label);
        if (c.Kind != CtrlKind.Loop) c.Branched = true;
    }

    /// <summary>
    /// A br to a dispatch loop right after a constant was assigned to the loop's index local: the branch goes to
    /// the table's target for that constant, not to the loop's head (which would only load the local and jump
    /// through the table: an indirect jump, where this is a direct one). False: not such a branch, nothing emitted.
    /// </summary>
    private bool EmitDispatchedBranch(int depth)
    {
        if (IsExit(depth, out _)) return false;
        var c = _ctrl[^(depth + 1)];
        if (c.Kind != CtrlKind.Loop || c.DispatchTargets is null || c.DispatchLocal != _assignedLocal) return false;
        // The table's operand is the i32 (the low half of an i64 local), unsigned
        uint index = (uint)_assignedValue;
        Label target;
        if (index < (uint)c.DispatchTargets.Length) target = c.DispatchTargets[index];
        else if (c.DispatchDefault is { } other) target = other;
        else return false;
        EmitStackAdjust(c.Height, c.Params);
        _il.Emit(OpCodes.Br, target);
        return true;
    }

    private void EmitBranchIf(int depth)
    {
        Pop(ValType.I32);
        if (IsExit(depth, out _) || _ctrl[^(depth + 1)].Kind == CtrlKind.Function)
        {
            var skip = _il.DefineLabel();
            _il.Emit(BranchOn(taken: false), skip);
            EmitBranch(depth);
            _il.MarkLabel(skip);
            return;
        }
        var c = _ctrl[^(depth + 1)];
        var keep = c.Kind == CtrlKind.Loop ? c.Params : c.Results;
        int extras = _stack.Count - c.Height - keep.Length;
        if (extras == 0)
        {
            _il.Emit(BranchOn(taken: true), c.Label);
        }
        else
        {
            var skip = _il.DefineLabel();
            _il.Emit(BranchOn(taken: false), skip);
            EmitStackAdjust(c.Height, keep);
            _il.Emit(OpCodes.Br, c.Label);
            _il.MarkLabel(skip);
        }
        if (c.Kind != CtrlKind.Loop) c.Branched = true;
    }

    /// <summary>
    /// Whether <paramref name="ins"/>, the next instruction of a loop's body, keeps the loop a candidate for a
    /// dispatch loop: blocks without results, then the local.get of the table's index, the wrap of an i64 index,
    /// and the br_table itself.
    /// </summary>
    private bool ContinuesHead(in Instruction ins)
    {
        switch (ins.Opcode)
        {
            case 0x02 when _headLocal < 0 && ins.BlockType == -64:
                break;
            case 0x20 when _headLocal < 0 && !IsSkipped(ins.Offset):
                _headLocal = (int)ins.Imm;
                break;
            case 0xA7 when _headLocal >= 0 && _localTypes[_headLocal] == ValType.I64 && _nextOpcode == 0x0E:
                break;
            case 0x0E when _headLocal >= 0:
                return true; // the chain ends here
            default:
                return false;
        }
        // An i32 index is the table's operand as it is; an i64 one needs its wrap
        if (ins.Opcode == 0x20 && _nextOpcode != (_localTypes[_headLocal] == ValType.I64 ? 0xA7 : 0x0E)) return false;
        _headNext = _nextOffset;
        return true;
    }

    /// <summary>
    /// br_table. <paramref name="dispatchLoop"/>: the table is the first thing the body of that loop does, on a local:
    /// a state machine (kwemu's regions, with a target per member). The loop keeps the labels of the table's
    /// targets, so that a branch to the loop right after a constant is assigned to the local can go to the target
    /// itself (<see cref="EmitDispatchedBranch"/>).
    /// </summary>
    private void EmitBranchTable(ArraySegment<uint> targets, Ctrl? dispatchLoop = null)
    {
        Pop(ValType.I32);
        int n = targets.Count - 1;
        bool direct = true;
        for (int i = 0; i < targets.Count && direct; i++)
        {
            if (IsExit((int)targets[i], out _)) { direct = false; break; }
            var c = _ctrl[^((int)targets[i] + 1)];
            if (c.Kind == CtrlKind.Function) { direct = false; break; }
            var keep = c.Kind == CtrlKind.Loop ? c.Params : c.Results;
            if (_stack.Count - c.Height - keep.Length != 0) direct = false;
        }

        if (direct)
        {
            var labels = new Label[n];
            for (int i = 0; i < n; i++)
            {
                var c = _ctrl[^((int)targets[i] + 1)];
                labels[i] = c.Label;
                if (c.Kind != CtrlKind.Loop) c.Branched = true;
            }
            if (n > 0) _il.Emit(OpCodes.Switch, labels);
            else _il.Emit(OpCodes.Pop);
            if (dispatchLoop is not null && _ctrl.Contains(dispatchLoop))
            {
                dispatchLoop.DispatchLocal = _headLocal;
                dispatchLoop.DispatchTargets = labels;
                // The default too, if it is a label of this method that takes no values
                if (!IsExit((int)targets[n], out _) && _ctrl[^((int)targets[n] + 1)] is { Kind: not CtrlKind.Function } d
                    && _stack.Count - d.Height - (d.Kind == CtrlKind.Loop ? d.Params : d.Results).Length == 0)
                    dispatchLoop.DispatchDefault = d.Label;
            }
            EmitBranch((int)targets[n]);
        }
        else
        {
            // One trampoline per target to adjust the stack
            var trampolines = new Dictionary<uint, Label>();
            var labels = new Label[n];
            for (int i = 0; i < n; i++)
            {
                if (!trampolines.TryGetValue(targets[i], out var l))
                {
                    l = _il.DefineLabel();
                    trampolines[targets[i]] = l;
                }
                labels[i] = l;
            }
            if (n > 0) _il.Emit(OpCodes.Switch, labels);
            else _il.Emit(OpCodes.Pop);
            EmitBranch((int)targets[n]);
            foreach (var (depth, label) in trampolines)
            {
                _il.MarkLabel(label);
                EmitBranch((int)depth);
            }
        }
        _unreachable = true;
    }

    // ---- Locals ----

    private void EmitLoadLocal(int index)
    {
        if (_localMap is not null)
        {
            _il.Emit(OpCodes.Ldloc, _localMap[index]!);
        }
        else if (index < _paramCount)
        {
            EmitLoadArgument(index);
        }
        else if (IsInMemory(index, out int parameter, out int offset))
        {
            EmitLoadHome(index, parameter, offset);
        }
        else
        {
            _il.Emit(OpCodes.Ldloc, Local(index));
        }
    }

    private void EmitLoadArgument(int index)
    {
        switch (index)
        {
            case 0: _il.Emit(OpCodes.Ldarg_0); break;
            case 1: _il.Emit(OpCodes.Ldarg_1); break;
            case 2: _il.Emit(OpCodes.Ldarg_2); break;
            case 3: _il.Emit(OpCodes.Ldarg_3); break;
            case <= 255: _il.Emit(OpCodes.Ldarg_S, (byte)index); break;
            default: _il.Emit(OpCodes.Ldarg, (short)index); break;
        }
    }

    private void EmitStoreLocal(int index)
    {
        if (_localMap is not null)
        {
            _il.Emit(OpCodes.Stloc, _localMap[index]!);
        }
        else if (index < _paramCount)
        {
            if (index <= 255) _il.Emit(OpCodes.Starg_S, (byte)index);
            else _il.Emit(OpCodes.Starg, (short)index);
        }
        else if (IsInMemory(index, out int parameter, out int offset))
        {
            EmitStoreHome(index, parameter, offset);
        }
        else
        {
            _il.Emit(OpCodes.Stloc, Local(index));
        }
    }

    // ---- Memory ----

    /// <summary>
    /// For a guarded memory: keeps the memory's base in a local of the method (the first one declared, for the
    /// shortest IL). The memory never moves, and a local is what the JIT keeps in a register: a static field it would
    /// load again after every store.
    /// </summary>
    private void EmitMemoryBase()
    {
        _memBase = _il.DeclareLocal(typeof(nint));
        _il.Emit(OpCodes.Ldsfld, _ctx.MemField);
        _il.Emit(OpCodes.Stloc, _memBase);
    }

    /// <summary>Whether code accesses memory with loads and stores (on a guarded memory, those need the base).</summary>
    private static bool UsesMemory(ReadOnlySpan<byte> code)
    {
        var reader = new InstructionReader(code);
        while (reader.Read(out var ins))
        {
            if (ins.Opcode is >= 0x28 and <= 0x3E || IsSimdAccess(in ins) || IsAtomicAccess(in ins)) return true;
        }
        return false;
    }

    /// <summary>
    /// At the method's entry: base + parameter, for every parameter whose loads and stores use that instead of forming
    /// the address each time (<see cref="Scan"/>). <paramref name="map"/>: a region method's own copies of the locals.
    /// </summary>
    private void EmitAddressBases(LocalBuilder?[]? map = null)
    {
        if (_hoisted is null) return;
        _addressBases = new LocalBuilder?[_hoisted.Length];
        for (int p = 0; p < _hoisted.Length; p++)
        {
            if (!_hoisted[p] || (map is not null && map[p] is null)) continue;
            _addressBases[p] = _il.DeclareLocal(typeof(nint));
            _il.Emit(OpCodes.Ldloc, _memBase!);
            if (map is not null) _il.Emit(OpCodes.Ldloc, map[p]!);
            else EmitLoadLocal(p);
            if (_localTypes[p] == ValType.I64) _il.Emit(OpCodes.Conv_U4); // i32.wrap_i64
            _il.Emit(OpCodes.Conv_U);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _addressBases[p]!);
        }
    }

    /// <summary>The parameter whose address base the load or store at <paramref name="offset"/> uses, or -1.</summary>
    private int AddressBaseOf(int offset)
    {
        int mark = _marks is null ? 0 : _marks[_codeOffset + offset];
        return mark is > 0 and < SkipMark ? mark - 1 : -1;
    }

    /// <summary>Pushes the pointer of an access relative to a parameter's address base.</summary>
    private void EmitBasedAddress(int parameter, long offset)
    {
        _il.Emit(OpCodes.Ldloc, _addressBases![parameter]!);
        EmitOffset(offset);
    }

    private void EmitOffset(long offset)
    {
        if (offset == 0) return;
        if (offset <= int.MaxValue)
        {
            EmitI32Const((int)offset);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I8, offset);
            _il.Emit(OpCodes.Conv_U);
        }
        _il.Emit(OpCodes.Add);
    }

    private static int SizeLog2(int size) => size switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new ArgumentOutOfRangeException(nameof(size)) };

    /// <summary>
    /// Computes the effective address from the i32 address on the stack and pushes the native pointer: checked against
    /// the bounds first, or, for a guarded memory, unchecked (base + address + offset lies in the memory's reservation
    /// whatever the address is, and faults there when it is out of bounds).
    /// </summary>
    private void EmitAddress(long offset, int size)
    {
        if (_ctx.GuardedMemory)
        {
            _il.Emit(OpCodes.Conv_U); // zero-extends
            _il.Emit(OpCodes.Ldloc, _memBase!);
            _il.Emit(OpCodes.Add);
            EmitOffset(offset);
            return;
        }
        var ea = EaTemp;
        _il.Emit(OpCodes.Conv_U8);
        if (offset != 0)
        {
            _il.Emit(OpCodes.Ldc_I8, offset);
            _il.Emit(OpCodes.Add);
        }
        _il.Emit(OpCodes.Stloc, ea);
        var ok = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, ea);
        if (size == 16)
        {
            // A v128 access: ea + 16 <= size is ea + 8 <= size - 8 (no field holds size - 16)
            _il.Emit(OpCodes.Ldc_I4_8);
            _il.Emit(OpCodes.Conv_U8);
            _il.Emit(OpCodes.Add);
            size = 8;
        }
        _il.Emit(OpCodes.Ldsfld, _ctx.MemLimitFields[SizeLog2(size)]);
        _il.Emit(OpCodes.Ble_Un, ok);
        _il.Emit(OpCodes.Ldloc, ea);
        _il.Emit(OpCodes.Call, CompilationContext.Op("OutOfBounds"));
        _il.Emit(OpCodes.Throw);
        _il.MarkLabel(ok);
        _il.Emit(OpCodes.Ldsfld, _ctx.MemField);
        _il.Emit(OpCodes.Ldloc, ea);
        _il.Emit(OpCodes.Conv_U);
        _il.Emit(OpCodes.Add);
    }

    private void EmitLoad(in Instruction ins, int size, OpCode load, OpCode? convert, ValType result)
    {
        Pop(ValType.I32);
        // The address is on the stack, or it is relative to a parameter's address base (then nothing was pushed)
        if (AddressBaseOf(ins.Offset) is >= 0 and var parameter) EmitBasedAddress(parameter, ins.Imm);
        else EmitAddress(ins.Imm, size);
        _il.Emit(load);
        if (convert is { } c) _il.Emit(c);
        Push(result);
    }

    private void EmitStore(in Instruction ins, int size, OpCode store, ValType valueType, OpCode? convert)
    {
        Pop(valueType);
        Pop(ValType.I32);
        var tmp = Temp(valueType, 0);
        _il.Emit(OpCodes.Stloc, tmp);
        if (AddressBaseOf(ins.Offset) is >= 0 and var parameter) EmitBasedAddress(parameter, ins.Imm);
        else EmitAddress(ins.Imm, size);
        _il.Emit(OpCodes.Ldloc, tmp);
        if (convert is { } c) _il.Emit(c);
        _il.Emit(store);
    }

    // ---- Operators ----

    private void Binary(ValType t, OpCode op)
    {
        Pop(t); Pop(t);
        _il.Emit(op);
        Push(t);
    }

    // Rotations call BitOperations, which the JIT expands as an instruction wherever it is, not WasmOps, which it does not
    // inline into a method with many locals (see FunctionCompiler.SimdDirect.cs): an i32 is passed as the uint it is, an i64's count narrowed to the int it is taken modulo
    private static readonly MethodInfo RotateLeft32 = typeof(System.Numerics.BitOperations).GetMethod("RotateLeft", [typeof(uint), typeof(int)])!;
    private static readonly MethodInfo RotateRight32 = typeof(System.Numerics.BitOperations).GetMethod("RotateRight", [typeof(uint), typeof(int)])!;
    private static readonly MethodInfo RotateLeft64 = typeof(System.Numerics.BitOperations).GetMethod("RotateLeft", [typeof(ulong), typeof(int)])!;
    private static readonly MethodInfo RotateRight64 = typeof(System.Numerics.BitOperations).GetMethod("RotateRight", [typeof(ulong), typeof(int)])!;

    private void RotateI64(MethodInfo m)
    {
        Pop(ValType.I64); Pop(ValType.I64);
        _il.Emit(OpCodes.Conv_I4);
        _il.Emit(OpCodes.Call, m);
        Push(ValType.I64);
    }

    private void BinaryCall(ValType t, MethodInfo m)
    {
        Pop(t); Pop(t);
        _il.Emit(OpCodes.Call, m);
        Push(t);
    }

    private void Unary(ValType t, OpCode op)
    {
        Pop(t);
        _il.Emit(op);
        Push(t);
    }

    private void UnaryCall(ValType from, ValType to, MethodInfo m)
    {
        Pop(from);
        _il.Emit(OpCodes.Call, m);
        Push(to);
    }

    private void Compare(ValType t, OpCode op, bool negate)
    {
        Pop(t); Pop(t);
        _il.Emit(op);
        if (negate)
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ceq);
        }
        Push(ValType.I32);
    }

    /// <summary>
    /// An integer compare. When an if or a br_if follows, nothing is emitted here: that instruction branches on the
    /// operands itself (<see cref="BranchOn"/>), one IL instruction instead of up to four.
    /// </summary>
    private void IntCompare(ValType t, Cond cond)
    {
        Pop(t);
        if (cond != Cond.Eqz) Pop(t);
        Push(ValType.I32);
        if (_nextOpcode is 0x04 or 0x0D)
        {
            _cond = cond;
            return;
        }
        switch (cond)
        {
            case Cond.Eqz:
                if (t == ValType.I64) _il.Emit(OpCodes.Ldc_I8, 0L);
                else _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
                return;
            case Cond.Eq: _il.Emit(OpCodes.Ceq); return;
            case Cond.LtS: _il.Emit(OpCodes.Clt); return;
            case Cond.LtU: _il.Emit(OpCodes.Clt_Un); return;
            case Cond.GtS: _il.Emit(OpCodes.Cgt); return;
            case Cond.GtU: _il.Emit(OpCodes.Cgt_Un); return;
            // The others are the negations of these
            case Cond.Ne: _il.Emit(OpCodes.Ceq); break;
            case Cond.LeS: _il.Emit(OpCodes.Cgt); break;
            case Cond.LeU: _il.Emit(OpCodes.Cgt_Un); break;
            case Cond.GeS: _il.Emit(OpCodes.Clt); break;
            case Cond.GeU: _il.Emit(OpCodes.Clt_Un); break;
        }
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ceq);
    }

    /// <summary>
    /// The branch of an if or a br_if: on the i32 condition on the stack (<paramref name="taken"/>: when it is
    /// non-zero), or, after a compare that was left to it, on the compare's operands.
    /// </summary>
    private OpCode BranchOn(bool taken)
    {
        var cond = _cond;
        _cond = Cond.None;
        return cond switch
        {
            Cond.None => taken ? OpCodes.Brtrue : OpCodes.Brfalse,
            Cond.Eqz => taken ? OpCodes.Brfalse : OpCodes.Brtrue,
            Cond.Eq => taken ? OpCodes.Beq : OpCodes.Bne_Un,
            Cond.Ne => taken ? OpCodes.Bne_Un : OpCodes.Beq,
            Cond.LtS => taken ? OpCodes.Blt : OpCodes.Bge,
            Cond.LtU => taken ? OpCodes.Blt_Un : OpCodes.Bge_Un,
            Cond.GtS => taken ? OpCodes.Bgt : OpCodes.Ble,
            Cond.GtU => taken ? OpCodes.Bgt_Un : OpCodes.Ble_Un,
            Cond.LeS => taken ? OpCodes.Ble : OpCodes.Bgt,
            Cond.LeU => taken ? OpCodes.Ble_Un : OpCodes.Bgt_Un,
            Cond.GeS => taken ? OpCodes.Bge : OpCodes.Blt,
            Cond.GeU => taken ? OpCodes.Bge_Un : OpCodes.Blt_Un,
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>
    /// An integer constant. When a shift follows, nothing is emitted here: the shift takes the amount as an i32
    /// constant, already reduced to the operand's width, instead of masking it at run time.
    /// </summary>
    private void IntConst(ValType t, long value)
    {
        Push(t);
        _constValue = value;
        _constNext = _nextOffset;
        if (t == ValType.I32 ? _nextOpcode is >= 0x74 and <= 0x76 : _nextOpcode is >= 0x86 and <= 0x88)
        {
            _shiftAmount = (int)(value & (t == ValType.I32 ? 31 : 63));
            return;
        }
        if (t == ValType.I32) EmitI32Const((int)value);
        else _il.Emit(OpCodes.Ldc_I8, value);
    }

    private void Shift(ValType t, OpCode op)
    {
        Pop(t); Pop(t);
        if (_shiftAmount >= 0)
        {
            EmitI32Const(_shiftAmount);
            _shiftAmount = -1;
            _il.Emit(op);
            Push(t);
            return;
        }
        if (t == ValType.I64)
        {
            _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Ldc_I4_S, (sbyte)63);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I4_S, (sbyte)31);
        }
        _il.Emit(OpCodes.And);
        _il.Emit(op);
        Push(t);
    }

    private void Convert(ValType from, ValType to, params OpCode[] ops)
    {
        Pop(from);
        foreach (var op in ops) _il.Emit(op);
        Push(to);
    }

    /// <summary>Pushes an i32 constant in the shortest form.</summary>
    private void EmitI32Const(int value)
    {
        switch (value)
        {
            case -1: _il.Emit(OpCodes.Ldc_I4_M1); break;
            case 0: _il.Emit(OpCodes.Ldc_I4_0); break;
            case 1: _il.Emit(OpCodes.Ldc_I4_1); break;
            case 2: _il.Emit(OpCodes.Ldc_I4_2); break;
            case 3: _il.Emit(OpCodes.Ldc_I4_3); break;
            case 4: _il.Emit(OpCodes.Ldc_I4_4); break;
            case 5: _il.Emit(OpCodes.Ldc_I4_5); break;
            case 6: _il.Emit(OpCodes.Ldc_I4_6); break;
            case 7: _il.Emit(OpCodes.Ldc_I4_7); break;
            case 8: _il.Emit(OpCodes.Ldc_I4_8); break;
            case >= sbyte.MinValue and <= sbyte.MaxValue: _il.Emit(OpCodes.Ldc_I4_S, (sbyte)value); break;
            default: _il.Emit(OpCodes.Ldc_I4, value); break;
        }
    }

    private void EmitTrap(string helper)
    {
        _il.Emit(OpCodes.Call, CompilationContext.Op(helper));
        _il.Emit(OpCodes.Throw);
    }

    // ---- Instructions ----

    private void Emit(in Instruction ins)
    {
        const ValType I32 = ValType.I32, I64 = ValType.I64, F32 = ValType.F32, F64 = ValType.F64;
        // The head of a loop stays a candidate for a dispatch loop while it is blocks, the index's local.get and its wrap
        if (_headLoop is not null && !(ins.Offset == _headNext && ContinuesHead(in ins))) _headLoop = null;
        switch (ins.Opcode)
        {
            case 0x00: // unreachable
                EmitTrap("Unreachable");
                _unreachable = true;
                break;
            case 0x01: // nop
                break;
            case 0x02: // block
                {
                    var c = PushCtrl(CtrlKind.Block, ins.BlockType);
                    c.Label = _il.DefineLabel();
                    break;
                }
            case 0x03: // loop
                {
                    var c = PushCtrl(CtrlKind.Loop, ins.BlockType);
                    EndStretch(); // branches come back here
                    c.Label = _il.DefineLabel();
                    _il.MarkLabel(c.Label);
                    if (c.Params.Length == 0)
                    {
                        _headLoop = c;
                        _headNext = _nextOffset;
                        _headLocal = -1;
                    }
                    break;
                }
            case 0x04: // if
                {
                    Pop(I32);
                    var c = PushCtrl(CtrlKind.If, ins.BlockType);
                    c.Label = _il.DefineLabel();
                    c.ElseLabel = _il.DefineLabel();
                    _il.Emit(BranchOn(taken: false), c.ElseLabel);
                    break;
                }
            case 0x05: // else
                HandleElse();
                break;
            case 0x0B: // end
                HandleEnd();
                break;
            case 0x0C: // br
                if (!(_assignedNext == ins.Offset && EmitDispatchedBranch((int)ins.Imm))) EmitBranch((int)ins.Imm);
                _unreachable = true;
                break;
            case 0x0D: // br_if
                EmitBranchIf((int)ins.Imm);
                break;
            case 0x0E: // br_table
                EmitBranchTable(ins.Targets, _headLoop is not null && _headLocal >= 0 ? _headLoop : null);
                break;
            case 0x0F: // return
                EmitReturn();
                _unreachable = true;
                break;
            case 0x10: // call
                EmitCall((int)ins.Imm);
                EndStretch(); // the callee may have written what this code stored
                break;
            case 0x11: // call_indirect
                EmitCallIndirect((int)ins.Imm, (int)ins.Imm2, tail: false);
                EndStretch();
                break;
            case 0x12: // return_call
                EmitReturnCall((int)ins.Imm);
                _unreachable = true;
                break;
            case 0x13: // return_call_indirect
                EmitCallIndirect((int)ins.Imm, (int)ins.Imm2, tail: true);
                _unreachable = true;
                break;
            case 0x1A: // drop
                Pop();
                _il.Emit(OpCodes.Pop);
                break;
            case 0x1B or 0x1C: // select
                {
                    Pop(I32);
                    var t = Pop();
                    Pop(t);
                    var helper = t switch
                    {
                        I32 => "SelectI32",
                        I64 => "SelectI64",
                        F32 => "SelectF32",
                        F64 => "SelectF64",
                        ValType.V128 => null,
                        _ => throw new NotSupportedException($"select on {t.ToShortName()}"),
                    };
                    _il.Emit(OpCodes.Call, helper is null ? SimdSelect : CompilationContext.Op(helper));
                    Push(t);
                    break;
                }
            case 0x20: // local.get
                // Nothing to push when the value is only the address of a load or store that uses the parameter's address base
                if (!IsSkipped(ins.Offset)) EmitLoadLocal((int)ins.Imm);
                Push(_localTypes[ins.Imm]);
                break;
            case 0x21: // local.set
                Pop(_localTypes[ins.Imm]);
                EmitStoreLocal((int)ins.Imm);
                if (_constNext == ins.Offset)
                {
                    // A constant assigned: if a branch to a dispatch loop on this local follows, it knows the target
                    _assignedLocal = (int)ins.Imm;
                    _assignedValue = _constValue;
                    _assignedNext = _nextOffset;
                }
                break;
            case 0x22: // local.tee
                Pop(_localTypes[ins.Imm]);
                _il.Emit(OpCodes.Dup);
                EmitStoreLocal((int)ins.Imm);
                Push(_localTypes[ins.Imm]);
                break;
            case 0x23: // global.get
                _il.Emit(OpCodes.Ldsfld, _ctx.GlobalFields[ins.Imm]);
                Push(_ctx.Module.GetGlobalType((int)ins.Imm).Type);
                break;
            case 0x24: // global.set
                Pop(_ctx.Module.GetGlobalType((int)ins.Imm).Type);
                _il.Emit(OpCodes.Stsfld, _ctx.GlobalFields[ins.Imm]);
                break;

            // loads
            case 0x28: EmitLoad(in ins, 4, OpCodes.Ldind_I4, null, I32); break;
            case 0x29: EmitLoad(in ins, 8, OpCodes.Ldind_I8, null, I64); break;
            case 0x2A: EmitLoad(in ins, 4, OpCodes.Ldind_R4, null, F32); break;
            case 0x2B: EmitLoad(in ins, 8, OpCodes.Ldind_R8, null, F64); break;
            case 0x2C: EmitLoad(in ins, 1, OpCodes.Ldind_I1, null, I32); break;
            case 0x2D: EmitLoad(in ins, 1, OpCodes.Ldind_U1, null, I32); break;
            case 0x2E: EmitLoad(in ins, 2, OpCodes.Ldind_I2, null, I32); break;
            case 0x2F: EmitLoad(in ins, 2, OpCodes.Ldind_U2, null, I32); break;
            case 0x30: EmitLoad(in ins, 1, OpCodes.Ldind_I1, OpCodes.Conv_I8, I64); break;
            case 0x31: EmitLoad(in ins, 1, OpCodes.Ldind_U1, OpCodes.Conv_U8, I64); break;
            case 0x32: EmitLoad(in ins, 2, OpCodes.Ldind_I2, OpCodes.Conv_I8, I64); break;
            case 0x33: EmitLoad(in ins, 2, OpCodes.Ldind_U2, OpCodes.Conv_U8, I64); break;
            case 0x34: EmitLoad(in ins, 4, OpCodes.Ldind_I4, OpCodes.Conv_I8, I64); break;
            case 0x35: EmitLoad(in ins, 4, OpCodes.Ldind_U4, OpCodes.Conv_U8, I64); break;

            // stores
            case 0x36: EmitStore(in ins, 4, OpCodes.Stind_I4, I32, null); break;
            case 0x37: EmitStore(in ins, 8, OpCodes.Stind_I8, I64, null); break;
            case 0x38: EmitStore(in ins, 4, OpCodes.Stind_R4, F32, null); break;
            case 0x39: EmitStore(in ins, 8, OpCodes.Stind_R8, F64, null); break;
            case 0x3A: EmitStore(in ins, 1, OpCodes.Stind_I1, I32, null); break;
            case 0x3B: EmitStore(in ins, 2, OpCodes.Stind_I2, I32, null); break;
            case 0x3C: EmitStore(in ins, 1, OpCodes.Stind_I1, I64, OpCodes.Conv_I4); break;
            case 0x3D: EmitStore(in ins, 2, OpCodes.Stind_I2, I64, OpCodes.Conv_I4); break;
            case 0x3E: EmitStore(in ins, 4, OpCodes.Stind_I4, I64, OpCodes.Conv_I4); break;

            case 0x3F: // memory.size
                _il.Emit(OpCodes.Ldsfld, _ctx.MemSizeField);
                _il.Emit(OpCodes.Ldc_I4_S, (sbyte)16);
                _il.Emit(OpCodes.Shr_Un);
                _il.Emit(OpCodes.Conv_I4);
                Push(I32);
                break;
            case 0x40: // memory.grow
                Pop(I32);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemSizeField);
                _il.Emit(OpCodes.Call, CompilationContext.Op("MemoryGrow"));
                Push(I32);
                break;

            case 0x41: IntConst(I32, ins.Imm); break;
            case 0x42: IntConst(I64, ins.Imm); break;
            case 0x43: _il.Emit(OpCodes.Ldc_R4, BitConverter.Int32BitsToSingle((int)ins.Imm)); Push(F32); break;
            case 0x44: _il.Emit(OpCodes.Ldc_R8, BitConverter.Int64BitsToDouble(ins.Imm)); Push(F64); break;

            // i32 comparisons
            case 0x45: IntCompare(I32, Cond.Eqz); break;
            case 0x46: IntCompare(I32, Cond.Eq); break;
            case 0x47: IntCompare(I32, Cond.Ne); break;
            case 0x48: IntCompare(I32, Cond.LtS); break;
            case 0x49: IntCompare(I32, Cond.LtU); break;
            case 0x4A: IntCompare(I32, Cond.GtS); break;
            case 0x4B: IntCompare(I32, Cond.GtU); break;
            case 0x4C: IntCompare(I32, Cond.LeS); break;
            case 0x4D: IntCompare(I32, Cond.LeU); break;
            case 0x4E: IntCompare(I32, Cond.GeS); break;
            case 0x4F: IntCompare(I32, Cond.GeU); break;

            // i64 comparisons
            case 0x50: IntCompare(I64, Cond.Eqz); break;
            case 0x51: IntCompare(I64, Cond.Eq); break;
            case 0x52: IntCompare(I64, Cond.Ne); break;
            case 0x53: IntCompare(I64, Cond.LtS); break;
            case 0x54: IntCompare(I64, Cond.LtU); break;
            case 0x55: IntCompare(I64, Cond.GtS); break;
            case 0x56: IntCompare(I64, Cond.GtU); break;
            case 0x57: IntCompare(I64, Cond.LeS); break;
            case 0x58: IntCompare(I64, Cond.LeU); break;
            case 0x59: IntCompare(I64, Cond.GeS); break;
            case 0x5A: IntCompare(I64, Cond.GeU); break;

            // f32 / f64 comparisons (le/ge negate the .un forms so that unordered compares false)
            case 0x5B: Compare(F32, OpCodes.Ceq, false); break;
            case 0x5C: Compare(F32, OpCodes.Ceq, true); break;
            case 0x5D: Compare(F32, OpCodes.Clt, false); break;
            case 0x5E: Compare(F32, OpCodes.Cgt, false); break;
            case 0x5F: Compare(F32, OpCodes.Cgt_Un, true); break;
            case 0x60: Compare(F32, OpCodes.Clt_Un, true); break;
            case 0x61: Compare(F64, OpCodes.Ceq, false); break;
            case 0x62: Compare(F64, OpCodes.Ceq, true); break;
            case 0x63: Compare(F64, OpCodes.Clt, false); break;
            case 0x64: Compare(F64, OpCodes.Cgt, false); break;
            case 0x65: Compare(F64, OpCodes.Cgt_Un, true); break;
            case 0x66: Compare(F64, OpCodes.Clt_Un, true); break;

            // i32 arithmetic
            case 0x67: UnaryCall(I32, I32, CompilationContext.Op("I32Clz")); break;
            case 0x68: UnaryCall(I32, I32, CompilationContext.Op("I32Ctz")); break;
            case 0x69: UnaryCall(I32, I32, CompilationContext.Op("I32Popcnt")); break;
            case 0x6A: Binary(I32, OpCodes.Add); break;
            case 0x6B: Binary(I32, OpCodes.Sub); break;
            case 0x6C: Binary(I32, OpCodes.Mul); break;
            case 0x6D: Binary(I32, OpCodes.Div); break;
            case 0x6E: Binary(I32, OpCodes.Div_Un); break;
            case 0x6F: BinaryCall(I32, CompilationContext.Op("I32RemS")); break;
            case 0x70: Binary(I32, OpCodes.Rem_Un); break;
            case 0x71: Binary(I32, OpCodes.And); break;
            case 0x72: Binary(I32, OpCodes.Or); break;
            case 0x73: Binary(I32, OpCodes.Xor); break;
            case 0x74: Shift(I32, OpCodes.Shl); break;
            case 0x75: Shift(I32, OpCodes.Shr); break;
            case 0x76: Shift(I32, OpCodes.Shr_Un); break;
            case 0x77: BinaryCall(I32, RotateLeft32); break;
            case 0x78: BinaryCall(I32, RotateRight32); break;

            // i64 arithmetic
            case 0x79: UnaryCall(I64, I64, CompilationContext.Op("I64Clz")); break;
            case 0x7A: UnaryCall(I64, I64, CompilationContext.Op("I64Ctz")); break;
            case 0x7B: UnaryCall(I64, I64, CompilationContext.Op("I64Popcnt")); break;
            case 0x7C: Binary(I64, OpCodes.Add); break;
            case 0x7D: Binary(I64, OpCodes.Sub); break;
            case 0x7E: Binary(I64, OpCodes.Mul); break;
            case 0x7F: Binary(I64, OpCodes.Div); break;
            case 0x80: Binary(I64, OpCodes.Div_Un); break;
            case 0x81: BinaryCall(I64, CompilationContext.Op("I64RemS")); break;
            case 0x82: Binary(I64, OpCodes.Rem_Un); break;
            case 0x83: Binary(I64, OpCodes.And); break;
            case 0x84: Binary(I64, OpCodes.Or); break;
            case 0x85: Binary(I64, OpCodes.Xor); break;
            case 0x86: Shift(I64, OpCodes.Shl); break;
            case 0x87: Shift(I64, OpCodes.Shr); break;
            case 0x88: Shift(I64, OpCodes.Shr_Un); break;
            case 0x89: RotateI64(RotateLeft64); break;
            case 0x8A: RotateI64(RotateRight64); break;

            // f32 arithmetic
            case 0x8B: UnaryCall(F32, F32, CompilationContext.MathFAbs); break;
            case 0x8C: Unary(F32, OpCodes.Neg); break;
            case 0x8D: UnaryCall(F32, F32, CompilationContext.MathFCeiling); break;
            case 0x8E: UnaryCall(F32, F32, CompilationContext.MathFFloor); break;
            case 0x8F: UnaryCall(F32, F32, CompilationContext.MathFTruncate); break;
            case 0x90: UnaryCall(F32, F32, CompilationContext.Op("F32Nearest")); break;
            case 0x91: UnaryCall(F32, F32, CompilationContext.MathFSqrt); break;
            case 0x92: Binary(F32, OpCodes.Add); break;
            case 0x93: Binary(F32, OpCodes.Sub); break;
            case 0x94: Binary(F32, OpCodes.Mul); break;
            case 0x95: Binary(F32, OpCodes.Div); break;
            case 0x96: BinaryCall(F32, CompilationContext.Op("F32Min")); break;
            case 0x97: BinaryCall(F32, CompilationContext.Op("F32Max")); break;
            case 0x98: BinaryCall(F32, CompilationContext.MathFCopySign); break;

            // f64 arithmetic
            case 0x99: UnaryCall(F64, F64, CompilationContext.MathAbs); break;
            case 0x9A: Unary(F64, OpCodes.Neg); break;
            case 0x9B: UnaryCall(F64, F64, CompilationContext.MathCeiling); break;
            case 0x9C: UnaryCall(F64, F64, CompilationContext.MathFloor); break;
            case 0x9D: UnaryCall(F64, F64, CompilationContext.MathTruncate); break;
            case 0x9E: UnaryCall(F64, F64, CompilationContext.Op("F64Nearest")); break;
            case 0x9F: UnaryCall(F64, F64, CompilationContext.MathSqrt); break;
            case 0xA0: Binary(F64, OpCodes.Add); break;
            case 0xA1: Binary(F64, OpCodes.Sub); break;
            case 0xA2: Binary(F64, OpCodes.Mul); break;
            case 0xA3: Binary(F64, OpCodes.Div); break;
            case 0xA4: BinaryCall(F64, CompilationContext.Op("F64Min")); break;
            case 0xA5: BinaryCall(F64, CompilationContext.Op("F64Max")); break;
            case 0xA6: BinaryCall(F64, CompilationContext.MathCopySign); break;

            // conversions
            case 0xA7: // i32.wrap_i64
                if (IsSkipped(ins.Offset)) { Pop(I64); Push(I32); }
                else Convert(I64, I32, OpCodes.Conv_I4);
                break;
            case 0xA8: UnaryCall(F32, I32, CompilationContext.Op("I32TruncF32S")); break;
            case 0xA9: UnaryCall(F32, I32, CompilationContext.Op("I32TruncF32U")); break;
            case 0xAA: UnaryCall(F64, I32, CompilationContext.Op("I32TruncF64S")); break;
            case 0xAB: UnaryCall(F64, I32, CompilationContext.Op("I32TruncF64U")); break;
            case 0xAC: Convert(I32, I64, OpCodes.Conv_I8); break;
            case 0xAD: Convert(I32, I64, OpCodes.Conv_U8); break;
            case 0xAE: UnaryCall(F32, I64, CompilationContext.Op("I64TruncF32S")); break;
            case 0xAF: UnaryCall(F32, I64, CompilationContext.Op("I64TruncF32U")); break;
            case 0xB0: UnaryCall(F64, I64, CompilationContext.Op("I64TruncF64S")); break;
            case 0xB1: UnaryCall(F64, I64, CompilationContext.Op("I64TruncF64U")); break;
            case 0xB2: Convert(I32, F32, OpCodes.Conv_R4); break;
            case 0xB3: UnaryCall(I32, F32, CompilationContext.Op("F32ConvertI32U")); break;
            case 0xB4: Convert(I64, F32, OpCodes.Conv_R4); break;
            case 0xB5: UnaryCall(I64, F32, CompilationContext.Op("F32ConvertI64U")); break;
            case 0xB6: Convert(F64, F32, OpCodes.Conv_R4); break;
            case 0xB7: Convert(I32, F64, OpCodes.Conv_R8); break;
            case 0xB8: UnaryCall(I32, F64, CompilationContext.Op("F64ConvertI32U")); break;
            case 0xB9: Convert(I64, F64, OpCodes.Conv_R8); break;
            case 0xBA: UnaryCall(I64, F64, CompilationContext.Op("F64ConvertI64U")); break;
            case 0xBB: Convert(F32, F64, OpCodes.Conv_R8); break;
            case 0xBC: UnaryCall(F32, I32, CompilationContext.Op("I32ReinterpretF32")); break;
            case 0xBD: UnaryCall(F64, I64, CompilationContext.Op("I64ReinterpretF64")); break;
            case 0xBE: UnaryCall(I32, F32, CompilationContext.Op("F32ReinterpretI32")); break;
            case 0xBF: UnaryCall(I64, F64, CompilationContext.Op("F64ReinterpretI64")); break;

            // sign extension
            case 0xC0: Convert(I32, I32, OpCodes.Conv_I1); break;
            case 0xC1: Convert(I32, I32, OpCodes.Conv_I2); break;
            case 0xC2: Convert(I64, I64, OpCodes.Conv_I1, OpCodes.Conv_I8); break;
            case 0xC3: Convert(I64, I64, OpCodes.Conv_I2, OpCodes.Conv_I8); break;
            case 0xC4: Convert(I64, I64, OpCodes.Conv_I4, OpCodes.Conv_I8); break;

            // saturating truncation
            case 0xFC00: UnaryCall(F32, I32, CompilationContext.Op("I32TruncSatF32S")); break;
            case 0xFC01: UnaryCall(F32, I32, CompilationContext.Op("I32TruncSatF32U")); break;
            case 0xFC02: UnaryCall(F64, I32, CompilationContext.Op("I32TruncSatF64S")); break;
            case 0xFC03: UnaryCall(F64, I32, CompilationContext.Op("I32TruncSatF64U")); break;
            case 0xFC04: UnaryCall(F32, I64, CompilationContext.Op("I64TruncSatF32S")); break;
            case 0xFC05: UnaryCall(F32, I64, CompilationContext.Op("I64TruncSatF32U")); break;
            case 0xFC06: UnaryCall(F64, I64, CompilationContext.Op("I64TruncSatF64S")); break;
            case 0xFC07: UnaryCall(F64, I64, CompilationContext.Op("I64TruncSatF64U")); break;

            // bulk memory
            case 0xFC08: // memory.init
                Pop(I32); Pop(I32); Pop(I32);
                _il.Emit(OpCodes.Ldsfld, _ctx.PassiveDataField);
                _il.Emit(OpCodes.Ldc_I4, (int)ins.Imm);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemField);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemSizeField);
                _il.Emit(OpCodes.Call, CompilationContext.Op("MemoryInit"));
                break;
            case 0xFC09: // data.drop
                _il.Emit(OpCodes.Ldsfld, _ctx.PassiveDataField);
                _il.Emit(OpCodes.Ldc_I4, (int)ins.Imm);
                _il.Emit(OpCodes.Ldnull);
                _il.Emit(OpCodes.Stelem_Ref);
                break;
            case 0xFC0A: // memory.copy
                Pop(I32); Pop(I32); Pop(I32);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemField);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemSizeField);
                _il.Emit(OpCodes.Call, CompilationContext.Op("MemoryCopy"));
                break;
            case 0xFC0B: // memory.fill
                Pop(I32); Pop(I32); Pop(I32);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemField);
                _il.Emit(OpCodes.Ldsfld, _ctx.MemSizeField);
                _il.Emit(OpCodes.Call, CompilationContext.Op("MemoryFill"));
                break;

            default:
                if (ins.IsSimd)
                {
                    EmitSimd(in ins);
                    break;
                }
                if (ins.IsAtomic)
                {
                    EmitAtomic(in ins);
                    break;
                }
                throw new WasmCompileException($"{_name}: unsupported instruction {OpcodeInfo.GetName(ins.Opcode)}");
        }
    }

    private void EmitCall(int funcIndex)
    {
        var ft = _ctx.Module.GetFunctionType(funcIndex);
        for (int i = ft.Params.Length - 1; i >= 0; i--) Pop(ft.Params[i]);
        _il.Emit(OpCodes.Call, _ctx.Functions[funcIndex]);
        foreach (var r in ft.Results) Push(r);
    }

    /// <summary>
    /// A tail call's arguments: the stack must hold nothing else (CIL's rule for the tail. prefix), so operands below
    /// them are dropped, as a return would drop them.
    /// </summary>
    private void EmitTailCallArguments(FuncType callee)
    {
        TailCalls++;
        // The split planner keeps tail calls in the function itself (PlanSplit): a region method has its own frame
        if (_outline is not null) throw new WasmCompileException($"{_name}: a tail call in a region split off the function");
        EmitStackAdjust(0, callee.Params);
        for (int i = callee.Params.Length - 1; i >= 0; i--) Pop(callee.Params[i]);
    }

    /// <summary>
    /// return_call: the callee's results are this function's, and the call replaces this frame (tail. call, ret), so
    /// any number of tail calls in a row run in constant stack space.
    /// </summary>
    private void EmitReturnCall(int funcIndex)
    {
        EmitTailCallArguments(_ctx.Module.GetFunctionType(funcIndex));
        _il.Emit(OpCodes.Tailcall);
        _il.Emit(OpCodes.Call, _ctx.Functions[funcIndex]);
        _il.Emit(OpCodes.Ret);
    }

    /// <summary>call_indirect, or return_call_indirect (<paramref name="tail"/>: the call replaces this frame).</summary>
    private void EmitCallIndirect(int typeIndex, int tableIndex, bool tail)
    {
        if (tableIndex != 0) throw new WasmCompileException($"{_name}: call_indirect on table {tableIndex} is not supported");
        var ft = _ctx.Module.Types[typeIndex];
        Pop(ValType.I32);
        var idx = Temp(ValType.I32, Math.Max(15, ft.Params.Length)); // past the slots a stack adjustment uses
        _il.Emit(OpCodes.Stloc, idx);
        if (tail) EmitTailCallArguments(ft);
        else for (int i = ft.Params.Length - 1; i >= 0; i--) Pop(ft.Params[i]);

        // The entry (FunctionTable): inside the table, whose length is a constant, and of the callee's type (an
        // empty entry has a type ID that is no function's). Its address stays on the stack for the entry point.
        var fail = _il.DefineLabel();
        var ok = _il.DefineLabel();
        _il.Emit(OpCodes.Ldsfld, _ctx.TableField);
        _il.Emit(OpCodes.Ldloc, idx);
        _il.Emit(OpCodes.Conv_U);
        _il.Emit(OpCodes.Ldc_I4_4); // FunctionTable.EntryShift
        _il.Emit(OpCodes.Shl);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, idx);
        _il.Emit(OpCodes.Ldc_I4, _ctx.TableSize);
        _il.Emit(OpCodes.Bge_Un, fail);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Ldc_I4_8); // FunctionTable.TypeIdOffset
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldind_I4);
        _il.Emit(OpCodes.Ldc_I4, _ctx.CanonicalTypeIds[typeIndex]);
        _il.Emit(OpCodes.Beq, ok);
        _il.MarkLabel(fail);
        _il.Emit(OpCodes.Pop);
        _il.Emit(OpCodes.Ldloc, idx);
        _il.Emit(OpCodes.Ldsfld, _ctx.TableField);
        _il.Emit(OpCodes.Ldc_I4, _ctx.TableSize);
        _il.Emit(OpCodes.Call, CompilationContext.Op("IndirectCallTrap"));
        _il.Emit(OpCodes.Throw);
        _il.MarkLabel(ok);
        _il.Emit(OpCodes.Ldind_I);
        if (tail) _il.Emit(OpCodes.Tailcall);
        _il.EmitCalli(OpCodes.Calli, CallingConventions.Standard,
            CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft), null);
        if (tail) _il.Emit(OpCodes.Ret);
        else foreach (var r in ft.Results) Push(r);
    }
}

public sealed class WasmCompileException : Exception
{
    public WasmCompileException(string message) : base(message) { }
    public WasmCompileException(string message, Exception inner) : base(message, inner) { }
}
