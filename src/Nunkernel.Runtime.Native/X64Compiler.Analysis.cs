using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Native;

internal sealed partial class X64Compiler
{
    // ---- The pass before code generation ----
    //
    // It decodes the body once (code generation walks the array), counts the uses of every local (the most used get
    // machine registers for the whole function), finds the parameters that are never assigned (their low 32 bits,
    // the address kwemu forms from them, get a register of their own: a "view"), the locals that may be read before
    // they are written (only those are zeroed at entry), and refuses what the compiler does not do.

    private Instruction[] _code = [];
    private uint[][] _tables = [];
    private int _codeCount;

    private void Analyze()
    {
        var list = new List<Instruction>(_body.Code.Length / 2);
        var tables = new List<uint[]>();
        var reader = new InstructionReader(_body.Code.Span);
        while (reader.Read(out var ins))
        {
            if (ins.Opcode == 0x0E)
            {
                // The reader reuses its buffer: keep a copy, and the copy's index in Imm2
                ins.Imm2 = tables.Count;
                tables.Add([.. ins.Targets]);
                ins.Targets = default;
            }
            list.Add(ins);
        }
        _code = [.. list];
        _codeCount = _code.Length;
        _tables = [.. tables];

        int n = _nLocals;
        var uses = new long[n];
        var wrapUses = new long[n];
        _assigned = new bool[n];
        _needsInit = new bool[n];

        // Definite assignment over the structured control flow: a bit per local. An unreachable point holds every
        // bit (the identity of the intersection at merges). A branch to a loop goes to its head, whose state is the
        // state on entry (a path only adds assignments), so one pass suffices.
        int words = (n + 63) / 64;
        var state = new ulong[words];
        for (int p = 0; p < _nParams; p++) state[p / 64] |= 1UL << p;
        var ctrl = new List<(byte Kind, ulong[]? Label, ulong[]? Entry, ulong[]? Then)>();
        ulong[] All() { var a = new ulong[words]; Array.Fill(a, ulong.MaxValue); return a; }
        void Intersect(ulong[] into, ulong[] with) { for (int w = 0; w < words; w++) into[w] &= with[w]; }
        void MergeInto(int depth)
        {
            int at = ctrl.Count - 1 - depth;
            var c = ctrl[at];
            if (c.Kind == 0x03) return; // a loop's label is its head
            if (c.Label is null) c.Label = (ulong[])state.Clone();
            else Intersect(c.Label, state);
            ctrl[at] = c;
        }
        ctrl.Add((0xFF, null, null, null)); // the function
        // Uses weigh more inside loops (four times per level, up to three): the registers go where the code repeats
        int loops = 0;
        long weightNow = 1;

        for (int i = 0; i < _codeCount; i++)
        {
            ref var ins = ref _code[i];
            switch (ins.Opcode)
            {
                case 0x00: // unreachable
                case 0x0F: // return
                case 0x13: // return_call_indirect
                    if (ins.Opcode == 0x13) CheckCallType((int)ins.Imm, (int)ins.Imm2, tail: true);
                    state = All();
                    break;
                case 0x02 or 0x03 or 0x04:
                    if (ins.BlockType >= 0) throw Unsupported("a block type given by type index");
                    if (ins.Opcode == 0x03) weightNow = 1L << (_options.LoopWeightShift * Math.Min(++loops, 3));
                    ctrl.Add((ins.Opcode == 0x04 ? (byte)0x04 : (byte)ins.Opcode, null, ins.Opcode == 0x04 ? (ulong[])state.Clone() : null, null));
                    break;
                case 0x05:
                    {
                        var c = ctrl[^1];
                        c.Then = state;
                        ctrl[^1] = c;
                        state = (ulong[])c.Entry!.Clone();
                        break;
                    }
                case 0x0B:
                    {
                        var c = ctrl[^1];
                        ctrl.RemoveAt(ctrl.Count - 1);
                        if (c.Kind == 0x03) weightNow = 1L << (_options.LoopWeightShift * Math.Min(--loops, 3));
                        if (c.Kind == 0x04)
                        {
                            Intersect(state, c.Then ?? c.Entry!);
                        }
                        if (c.Label is not null) Intersect(state, c.Label);
                        break;
                    }
                case 0x0C:
                    MergeInto((int)ins.Imm);
                    state = All();
                    break;
                case 0x0D:
                    MergeInto((int)ins.Imm);
                    break;
                case 0x0E:
                    foreach (uint t in _tables[(int)ins.Imm2]) MergeInto((int)t);
                    state = All();
                    break;
                case 0x11:
                    CheckCallType((int)ins.Imm, (int)ins.Imm2, tail: false);
                    break;
                case 0x20:
                    {
                        int l = (int)ins.Imm;
                        uses[l] += weightNow;
                        if ((state[l / 64] & (1UL << l)) == 0) _needsInit[l] = true;
                        if (i + 1 < _codeCount && _code[i + 1].Opcode == 0xA7 /* i32.wrap_i64 */) wrapUses[l] += weightNow;
                        break;
                    }
                case 0x21 or 0x22:
                    {
                        int l = (int)ins.Imm;
                        // A constant stored is one instruction to memory as to a register (kwemu's exits set their
                        // pc and status so, inside its loop): it does not weigh as a use in the loop does
                        uses[l] += _options.LightConstantStores && i > 0 && _code[i - 1].Opcode is 0x41 or 0x42 ? 1 : weightNow;
                        _assigned[l] = true;
                        state[l / 64] |= 1UL << l;
                        break;
                    }
                default:
                    if (!IsSupported(ins.Opcode))
                        throw Unsupported(ins.IsSimd ? Compilation.SimdInstructions.GetName(ins.SimdOpcode) ?? "SIMD" : OpcodeInfo.GetName(ins.Opcode));
                    if (UsesXmm(ins.Opcode)) _usesXmm = true;
                    if (ins.IsSimd) UsesSimd = true;
                    break;
            }
        }

        PlanHomes();
        AllocateLocals(uses, wrapUses);
        CommitHomes();
    }

    private void CheckCallType(int typeIndex, int table, bool tail)
    {
        if (table != 0) throw Unsupported("a table other than table 0");
        var t = _module.Types[typeIndex];
        if (!IsCallType(t)) throw Unsupported($"a call of type {t}");
        if (tail && !t.Equals(_type)) throw Unsupported("a tail call of another type than the function's");
    }

    /// <summary>The one call type the trampolines make: (i64, i64, i64, i64) -> i64, kwemu's.</summary>
    internal static bool IsCallType(FuncType t)
        => t.Params is [ValType.I64, ValType.I64, ValType.I64, ValType.I64] && t.Results is [ValType.I64];

    /// <summary>The locals' homes: the most used scalar ones in registers, every one with a slot in the frame.</summary>
    private void AllocateLocals(long[] uses, long[] wrapUses)
    {
        int n = _nLocals;
        // A view (the zero-extended low half) of every parameter that is never assigned and whose low half is used
        _view = new int[_nParams];
        var viewOf = new List<int>();
        var homesOf = PlannedHomeParameters();
        for (int p = 0; p < _nParams; p++)
        {
            _view[p] = -1;
            if (!_assigned[p] && (wrapUses[p] > 0 || homesOf[p]) && _localTypes[p] == ValType.I64)
            {
                _view[p] = n + viewOf.Count;
                viewOf.Add(p);
            }
        }
        _nAll = n + viewOf.Count;
        var types = new ValType[_nAll];
        Array.Copy(_localTypes, types, n);
        for (int v = 0; v < viewOf.Count; v++) types[n + v] = ValType.I32;
        _localTypes = types;
        _viewParam = [.. viewOf];

        var weight = new long[_nAll];
        for (int l = 0; l < n; l++) weight[l] = uses[l];
        for (int v = 0; v < viewOf.Count; v++)
        {
            int p = viewOf[v];
            // The view of a parameter that registers stay behind addresses them: it must have a register
            weight[n + v] = homesOf[p] ? long.MaxValue / 2 : wrapUses[p] * _options.ViewWeight;
            weight[p] = uses[p] - wrapUses[p];
        }

        _localReg = new Reg[_nAll];
        Array.Fill(_localReg, Reg.None);
        var candidates = Enumerable.Range(0, _nAll)
            .Where(l => _localTypes[l] is ValType.I64 or ValType.I32 && weight[l] >= 2)
            .OrderByDescending(l => weight[l]).ThenBy(l => l)
            .Take(Math.Min(_options.LocalRegisters, s_localPool.Length))
            .ToArray();
        for (int k = 0; k < candidates.Length; k++) _localReg[candidates[k]] = s_localPool[k];
        if (Diagnose) AllocationDiagnostics = string.Join(" ", Enumerable.Range(0, _nAll).Where(l => weight[l] > 0).OrderByDescending(l => weight[l]).Take(16)
            .Select(l => $"{(l >= n ? "v" + _viewParam[l - n] : l.ToString())}:{(weight[l] > 1L << 40 ? "max" : weight[l].ToString())}{(_localReg[l] != Reg.None ? "*" : "")}"));

        // Frame slots: the parameters live in the header, scalars take 8 bytes, vectors 16 (aligned)
        _localSlot = new int[_nAll];
        int offset = NativeRuntime.FrameLocals;
        for (int l = 0; l < n; l++)
        {
            if (l < _nParams)
            {
                if (l >= 4) throw Unsupported("more than four parameters");
                _localSlot[l] = NativeRuntime.FrameParams + 8 * l;
            }
            else if (_localTypes[l] == ValType.V128)
            {
                offset = (offset + 15) & ~15;
                _localSlot[l] = offset;
                offset += 16;
            }
            else
            {
                _localSlot[l] = offset;
                offset += 8;
            }
        }
        for (int v = n; v < _nAll; v++) _localSlot[v] = -1;
        _spillBase = (offset + 15) & ~15;
        if (_spillBase > NativeRuntime.FrameSize - 256) throw Unsupported($"a frame of {_spillBase} bytes for the locals");
    }

    /// <summary>Diagnostics: the most used locals and their weights (* got a register).</summary>
    internal string AllocationDiagnostics { get; private set; } = "";

    private static bool IsSupported(ushort op) => op switch
    {
        0x01 or 0x1A or 0x1B or 0x1C => true,
        >= 0x28 and <= 0x3F => true,  // loads, stores, memory.size
        >= 0x41 and <= 0x44 => true,  // constants
        >= 0x45 and <= 0xC4 => true,  // numeric instructions
        _ => SimdSupported(op),
    };

    private static NotSupportedException Unsupported(string what) => new($"the native compiler has no {what}");
}
