using System.Diagnostics;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Native.X64Assembler;

namespace Nunkernel.Runtime.Native;

/// <summary>What a native function needs to know about the instance it runs in: all of it constant.</summary>
internal sealed class NativeTarget
{
    /// <summary>The memory's base (a guarded memory: addresses are not checked).</summary>
    public required nint MemoryBase { get; init; }
    /// <summary>The memory's size in pages (memory.size; it does not grow).</summary>
    public required long MemoryPages { get; init; }
    /// <summary>The kernel's function table (<see cref="FunctionTable.Address"/>) and its length.</summary>
    public required nint Table { get; init; }
    public required int TableLength { get; init; }
    /// <summary>16 bytes per table entry: the native entry point and the chain entry point of the entry's native code, or 0.</summary>
    public required nint Records { get; init; }
    /// <summary>The canonical type ID of each of the module's types (the kernel's registry).</summary>
    public required Func<FuncType, int> TypeId { get; init; }
}

/// <summary>Choices of the native compiler.</summary>
internal sealed record X64CompilerOptions
{
    /// <summary>How many locals get machine registers (at most 8).</summary>
    public int LocalRegisters { get; init; } = 8;
    /// <summary>Branch straight to a member of kwemu's dispatch loop when the index local is a known constant.</summary>
    public bool DirectDispatch { get; init; } = true;
    /// <summary>Locals that mirror kwemu's register file stay in it (see X64Compiler.Homes).</summary>
    public bool RegisterHomes { get; init; } = true;
    /// <summary>A local.get right after a local.set of a local in memory takes the register the store took the value from.</summary>
    public bool ForwardStores { get; init; } = true;

    /// <summary>A 64-bit cell that every entry into the code increments (0: none).</summary>
    public nint EntryCounter { get; init; }
    /// <summary>Caches of locals and known constants carry over labels that only forward branches reach (ifs, blocks).</summary>
    public bool MergeCaches { get; init; } = true;
    /// <summary>How much more a use inside a loop weighs, per level: 1 &lt;&lt; this.</summary>
    public int LoopWeightShift { get; init; } = 2;
    /// <summary>How much more a use of a parameter's view (an address into the register file or the CPU's state) weighs.</summary>
    public int ViewWeight { get; init; } = 1;
    /// <summary>An i64 operation masked to 32 bits right after is compiled as a 32-bit operation.</summary>
    public bool Fuse32 { get; init; } = true;
    /// <summary>Constants stored to a local weigh as one use, wherever they are (the registers go to locals that are read).</summary>
    public bool LightConstantStores { get; init; } = true;

    public static X64CompilerOptions Default { get; } = new();

    /// <summary>
    /// Options from a list such as "regs=9,nohomes,noforward,nodispatch,noconst" (diagnostics: NUNKERNEL_JIT_NATIVE_OPTS).
    /// </summary>
    public static X64CompilerOptions Parse(string? text)
    {
        var o = Default;
        foreach (var item in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            o = item switch
            {
                _ when item.StartsWith("regs=") => o with { LocalRegisters = int.Parse(item[5..]) },
                "nohomes" => o with { RegisterHomes = false },
                "noforward" => o with { ForwardStores = false },
                "nodispatch" => o with { DirectDispatch = false },
                "noconst" => o with { LightConstantStores = false },
                "nofuse" => o with { Fuse32 = false },
                "nomerge" => o with { MergeCaches = false },
                _ when item.StartsWith("loop=") => o with { LoopWeightShift = int.Parse(item[5..]) },
                _ when item.StartsWith("view=") => o with { ViewWeight = int.Parse(item[5..]) },
                _ => throw new ArgumentException($"unknown native compiler option {item}"),
            };
        }
        return o;
    }
}

/// <summary>
/// Compiles one Wasm function (kwemu's JIT modules have one) to x64 machine code in a single pass over its
/// instructions. The operand stack is kept lazily (constants, locals and comparisons become code only where they are
/// used, so most operands are immediates, registers or memory operands of the instruction that uses them), the most
/// used locals stay in machine registers for the whole function, and comparisons feed branches, selects and
/// conditional moves through the flags.
/// </summary>
/// <remarks>
/// Native ABI (see <see cref="NativeRuntime"/>): entered with the parameters in rdi, rsi, rdx, rcx and the frame in r8,
/// returns rax (the result) and rdx (the status). rbp holds the frame and r15 the memory's base. A chained entry
/// (another native module's tail call) finds its parameters in the frame's header.
/// </remarks>
internal sealed partial class X64Compiler
{
    // The registers locals may get (in this order), and the scratch registers of the operand stack
    private static readonly Reg[] s_localPool = [Reg.Rbx, Reg.R12, Reg.R13, Reg.R14, Reg.Rsi, Reg.Rdi, Reg.R8, Reg.R9, Reg.R11, Reg.R10];
    private static readonly Reg[] s_scratchOrder = [Reg.Rax, Reg.Rcx, Reg.Rdx, Reg.R10, Reg.R11, Reg.R9, Reg.R8, Reg.Rdi, Reg.Rsi, Reg.R14, Reg.R13, Reg.R12, Reg.Rbx];
    private const Reg MemBase = Reg.R15, Frame = Reg.Rbp;

    private readonly X64Assembler _a = new(16384);
    private readonly NativeTarget _t;
    private readonly WasmModule _module;
    private readonly FuncType _type;
    private readonly FunctionBody _body;
    private readonly X64CompilerOptions _options;

    private readonly int _nParams, _nLocals;
    private int _nAll;
    private ValType[] _localTypes;
    private Reg[] _localReg = [];
    private int[] _localSlot = [];
    private bool[] _assigned = [], _needsInit = [];
    private int[] _view = [];        // per parameter: its view's local index, or -1
    private int[] _viewParam = [];   // per view (index - _nLocals): its parameter
    private int _spillBase, _maxDepth;

    public X64Compiler(WasmModule module, int function, NativeTarget target, X64CompilerOptions? options = null)
    {
        _module = module;
        _t = target;
        _options = options ?? X64CompilerOptions.Default;
        int defined = function - module.ImportedFunctionCount;
        _type = module.GetFunctionType(function);
        _body = module.Bodies[defined];
        _nParams = _type.Params.Length;
        _nLocals = _nParams + _body.Locals.Length;
        _localTypes = [.. _type.Params, .. _body.Locals];
        if (_type.Results.Length > 1) throw Unsupported("multiple results");
        if (!IsCallType(_type)) throw Unsupported($"a function of type {_type}");
    }

    /// <summary>The offset of the chained entry in the code.</summary>
    public int ChainOffset { get; private set; }

    /// <summary>Statistics: call_indirect and return_call_indirect instructions compiled.</summary>
    public int Calls => _calls;
    public int TailCalls => _tailCalls;

    /// <summary>Statistics: the function has SIMD instructions.</summary>
    public bool UsesSimd { get; private set; }

    /// <summary>Statistics: the locals that got registers.</summary>
    public int LocalsInRegisters => _localReg.Count(r => r != Reg.None);

    /// <summary>Compiles the function; the code is position-independent, entered at offset 0.</summary>
    public byte[] Compile()
    {
        Analyze();
        Array.Fill(_gprOwner, Free);
        Array.Fill(_xmmOwner, Free);
        _cachedIn = new int[_nAll];
        UncacheAll();
        foreach (var r in (ReadOnlySpan<Reg>)[Reg.Rsp, Frame, MemBase]) _gprOwner[(int)r] = Fixed;
        foreach (var r in _localReg) if (r != Reg.None) _gprOwner[(int)r] = Fixed;

        EmitPrologue();
        _ctrl.Add(new Ctrl { Kind = CtrlKind.Function, Label = new Label(), Base = 0, Result = _type.Results.Length > 0 ? _type.Results[0] : null });
        for (_pc = 0; _pc < _codeCount; _pc++)
        {
            ref var ins = ref _code[_pc];
            if (_omit[_pc]) continue; // a load or store of a local that stays in memory
            if (_unreachable)
            {
                SkipUnreachable(ins);
                continue;
            }
            EmitInstruction(ref ins);
        }
        if (_ctrl.Count != 0) throw new InvalidOperationException("unbalanced control in the function");
        EmitStubs();
        _a.FinishTables();
        if (_spillBase + 16 * _maxDepth > NativeRuntime.FrameSize)
            throw Unsupported($"a frame of {_spillBase + 16 * _maxDepth} bytes");
        return _a.Code.ToArray();
    }

    // ---- The operand stack ----

    private enum K : byte { Const, Reg, Xmm, Local, Stack, Flags }

    private struct Val
    {
        public K Kind;
        public ValType Type;
        public int R;          // the register (Reg, Xmm), the local (Local), the slot (Stack)
        public long Imm, Imm2; // Const (an i32 sign-extended; a v128 in both)
        public Cond Cc;        // Flags: true when this condition holds
        public bool Dirty;     // an i32 in the low half of a 64-bit register whose high half is not zero

        public static Val Constant(ValType t, long imm, long imm2 = 0) => new() { Kind = K.Const, Type = t, Imm = imm, Imm2 = imm2 };
        public static Val InReg(ValType t, Reg r, bool dirty = false) => new() { Kind = K.Reg, Type = t, R = (int)r, Dirty = dirty };
        public static Val InXmm(ValType t, int x) => new() { Kind = K.Xmm, Type = t, R = x };
        public static Val OfLocal(ValType t, int local, bool dirty = false) => new() { Kind = K.Local, Type = t, R = local, Dirty = dirty };
        public static Val OfFlags(Cond cc) => new() { Kind = K.Flags, Type = ValType.I32, Cc = cc };

        public readonly Reg Gpr => (Reg)R;
        public readonly bool IsConst => Kind == K.Const;
    }

    private const int Free = -1, Temp = -2, Fixed = -3;

    // Values of locals in memory (a home or a frame slot) that a free scratch register holds: the register a
    // local.set took the value from. Reads of the local take the register (no load that would wait for the store
    // just issued), and the store itself waits (write-back, "dirty"): until the register is wanted for something else,
    // or the code reaches a label, a branch, a call or a way out (FlushDirty), where memory must hold every local.
    // A straight stretch of code that works on a few of kwemu's registers (md5's rounds) then keeps them in machine
    // registers and stores each once. A cached register is free: taking it stores its value if it is dirty.
    private readonly int[] _cacheOf = new int[16];   // per register: the local whose value it holds, or -1
    private int[] _cachedIn = [];                   // per local: the register that holds its value, or -1

    private int _dirty; // cached registers whose value memory does not hold yet

    /// <summary>The register is wanted for something else: its value goes to memory first if it is dirty.</summary>
    private void Uncache(Reg r)
    {
        int l = _cacheOf[(int)r];
        if (l < 0) return;
        if ((_dirty >> (int)r & 1) != 0)
        {
            _a.Store(LocalSlot(l), r, 8);
            _dirty &= ~(1 << (int)r);
        }
        _cachedIn[l] = -1;
        _cacheOf[(int)r] = -1;
    }

    /// <summary>The local gets a new value: what a register caches of it is dead (not stored).</summary>
    private void UncacheLocal(int local)
    {
        int r = _cachedIn[local];
        if (r < 0) return;
        _dirty &= ~(1 << r);
        _cacheOf[r] = -1;
        _cachedIn[local] = -1;
    }

    /// <summary>Stores every dirty value (labels, branches, calls and ways out need memory to hold every local). Changes no flags.</summary>
    private void FlushDirty()
    {
        for (int r = 0; _dirty != 0 && r < 16; r++)
        {
            if ((_dirty >> r & 1) == 0) continue;
            _a.Store(LocalSlot(_cacheOf[r]), (Reg)r, 8);
            _dirty &= ~(1 << r);
        }
    }

    /// <summary>Forgets every cache (at a label, after a call): nothing may be dirty there.</summary>
    private void UncacheAll()
    {
        if (_dirty != 0) throw new InvalidOperationException("a dirty cached local at a label");
        Array.Fill(_cacheOf, -1);
        Array.Fill(_cachedIn, -1);
    }

    /// <summary>The code becomes unreachable at a trap: what is cached is dead.</summary>
    private void DropCaches()
    {
        _dirty = 0;
        Array.Fill(_cacheOf, -1);
        Array.Fill(_cachedIn, -1);
    }

    // Cached registers that the current instruction reads (an operand it has been handed): not allocated until it ends
    private int _pinned;

    /// <summary>The register that holds the local's value, if any, pinned for the current instruction (read only).</summary>
    private Reg Cached(int local)
    {
        if (local >= _cachedIn.Length || _cachedIn[local] is not (>= 0 and var r)) return Reg.None;
        Debug.Assert(_gprOwner[r] == Free);
        _pinned |= 1 << r;
        return (Reg)r;
    }

    /// <summary>After a local.set from a free register: remember that it holds the local's value, which memory does not (yet).</summary>
    private void Cache(int local, Reg r)
    {
        UncacheLocal(local);
        Uncache(r);
        _cacheOf[(int)r] = local;
        _cachedIn[local] = (int)r;
        _dirty |= 1 << (int)r;
    }
    private Val[] _stack = new Val[64];
    private int _sp;
    private readonly int[] _gprOwner = new int[16];
    private readonly int[] _xmmOwner = new int[16];
    private int _flagsAt = -1;

    private static bool Wide(ValType t) => t == ValType.I64;

    private static bool IsFloat(ValType t) => t is ValType.F32 or ValType.F64 or ValType.V128;

    private Mem SpillSlot(int index) => new(Frame, _spillBase + 16 * index);

    private Mem LocalSlot(int local) => IsHome(local) ? HomeOf(local) : new(Frame, _localSlot[local]);

    private void Push(Val v)
    {
        if (_sp == _stack.Length) Array.Resize(ref _stack, _sp * 2);
        if (v.Kind == K.Reg) _gprOwner[v.R] = _sp;
        else if (v.Kind == K.Xmm) _xmmOwner[v.R] = _sp;
        else if (v.Kind == K.Flags) _flagsAt = _sp;
        _stack[_sp++] = v;
        if (_sp > _maxDepth) _maxDepth = _sp;
    }

    private Val Pop()
    {
        var v = _stack[--_sp];
        if (v.Kind == K.Reg) _gprOwner[v.R] = Temp;
        else if (v.Kind == K.Xmm) _xmmOwner[v.R] = Temp;
        else if (v.Kind == K.Flags) _flagsAt = -1;
        return v;
    }

    private ref Val Top => ref _stack[_sp - 1];

    /// <summary>Gives back the register of a popped value.</summary>
    private void Release(in Val v)
    {
        if (v.Kind == K.Reg && _gprOwner[v.R] == Temp) _gprOwner[v.R] = Free;
        else if (v.Kind == K.Xmm && _xmmOwner[v.R] == Temp) _xmmOwner[v.R] = Free;
    }

    /// <summary>A free scratch register (spilling the deepest value in one if none is free), owned by the caller until pushed or released.</summary>
    private Reg AllocGpr(Reg avoid = Reg.None)
    {
        foreach (var r in s_scratchOrder)
        {
            if (_gprOwner[(int)r] == Free && r != avoid && _cacheOf[(int)r] < 0)
            {
                _gprOwner[(int)r] = Temp;
                return r;
            }
        }
        foreach (var r in s_scratchOrder)
        {
            if (_gprOwner[(int)r] == Free && r != avoid && (_pinned >> (int)r & 1) == 0)
            {
                Uncache(r);
                _gprOwner[(int)r] = Temp;
                return r;
            }
        }
        for (int i = 0; i < _sp; i++)
        {
            if (_stack[i].Kind == K.Reg && _stack[i].Gpr != avoid)
            {
                var r = _stack[i].Gpr;
                SpillEntry(i);
                _gprOwner[(int)r] = Temp;
                return r;
            }
        }
        throw new InvalidOperationException("out of registers");
    }

    private int AllocXmm(int avoid = -1)
    {
        for (int x = 0; x < 16; x++)
        {
            if (_xmmOwner[x] == Free && x != avoid)
            {
                _xmmOwner[x] = Temp;
                return x;
            }
        }
        for (int i = 0; i < _sp; i++)
        {
            if (_stack[i].Kind == K.Xmm && _stack[i].R != avoid)
            {
                int x = _stack[i].R;
                SpillEntry(i);
                _xmmOwner[x] = Temp;
                return x;
            }
        }
        throw new InvalidOperationException("out of xmm registers");
    }

    /// <summary>Makes a specific register free (for shifts by cl and divisions), moving or spilling the value in it.</summary>
    private void Evict(Reg r)
    {
        Uncache(r);
        int owner = _gprOwner[(int)r];
        if (owner == Free) return;
        if (owner == Temp || owner == Fixed) throw new InvalidOperationException($"{r} cannot be evicted");
        var to = AllocGpr(r);
        _a.Mov(to, r);
        _stack[owner].R = (int)to;
        _gprOwner[(int)to] = owner;
        _gprOwner[(int)r] = Free;
    }

    /// <summary>Moves a stack value to its spill slot (constants stay constants).</summary>
    private void SpillEntry(int i)
    {
        ref var v = ref _stack[i];
        switch (v.Kind)
        {
            case K.Reg:
                _a.Store(SpillSlot(i), v.Gpr, 8);
                _gprOwner[v.R] = Free;
                break;
            case K.Xmm:
                _a.StoreXmm(SpillSlot(i), v.R, v.Type == ValType.V128 ? 16 : 8);
                _xmmOwner[v.R] = Free;
                break;
            case K.Local:
            case K.Flags:
                {
                    var copy = v;
                    if (IsFloat(copy.Type))
                    {
                        int x = ToXmm(ref copy);
                        _a.StoreXmm(SpillSlot(i), x, copy.Type == ValType.V128 ? 16 : 8);
                        _xmmOwner[x] = Free;
                    }
                    else
                    {
                        var r = ToReg(ref copy);
                        _a.Store(SpillSlot(i), r, 8);
                        _gprOwner[(int)r] = Free;
                    }
                    if (v.Kind == K.Flags) _flagsAt = -1;
                    break;
                }
            default:
                return;
        }
        v = new Val { Kind = K.Stack, Type = v.Type, R = i };
    }

    /// <summary>Spills every value below <paramref name="top"/> that is in a register, is a local or is a comparison (flags survive).</summary>
    private void Flush(int top)
    {
        for (int i = 0; i < top; i++)
            if (_stack[i].Kind is K.Reg or K.Xmm or K.Local or K.Flags) SpillEntry(i);
    }

    /// <summary>Turns stack values that read a local into copies, before the local is assigned.</summary>
    private void DetachLocal(int local)
    {
        for (int i = 0; i < _sp; i++)
        {
            if (_stack[i].Kind == K.Local && _stack[i].R == local)
            {
                var copy = _stack[i];
                if (IsFloat(copy.Type))
                {
                    int x = ToXmm(ref copy);
                    _xmmOwner[x] = i;
                }
                else
                {
                    var r = ToReg(ref copy);
                    _gprOwner[(int)r] = i;
                }
                _stack[i] = copy;
            }
        }
    }

    /// <summary>A pending comparison into a register (0 or 1), before anything that changes the flags.</summary>
    private void MaterializeFlags()
    {
        if (_flagsAt < 0) return;
        int i = _flagsAt;
        var copy = _stack[i];
        _flagsAt = -1;
        var r = ToReg(ref copy);
        _gprOwner[(int)r] = i;
        _stack[i] = copy;
    }

    /// <summary>
    /// The value in a scratch register of its own (the caller's until pushed or released), clean (an i32's high half
    /// zero). Changes no flags.
    /// </summary>
    private Reg ToReg(ref Val v, Reg avoid = Reg.None)
    {
        Reg r;
        switch (v.Kind)
        {
            case K.Reg:
                if (v.Gpr == avoid)
                {
                    // A 32-bit move clears the high half of an i32
                    r = AllocGpr(avoid);
                    _a.Mov(r, v.Gpr, w: Wide(v.Type));
                    Release(v);
                    v.R = (int)r;
                    v.Dirty = false;
                    return r;
                }
                if (v.Dirty)
                {
                    _a.Mov(v.Gpr, v.Gpr, w: false);
                    v.Dirty = false;
                }
                return v.Gpr;
            case K.Const:
                r = AllocGpr(avoid);
                _a.MovImm(r, v.Type == ValType.I32 ? (uint)v.Imm : v.Imm);
                break;
            case K.Local:
                {
                    var cached = _localReg[v.R] != Reg.None ? _localReg[v.R] : Cached(v.R);
                    r = AllocGpr(avoid);
                    if (cached != Reg.None) _a.Mov(r, cached, w: Wide(v.Type));
                    else _a.Load(r, LocalSlot(v.R), Wide(v.Type) ? 8 : 4);
                    break;
                }
            case K.Stack:
                r = AllocGpr(avoid);
                _a.Load(r, SpillSlot(v.R), Wide(v.Type) ? 8 : 4);
                break;
            case K.Flags:
                r = AllocGpr(avoid);
                _a.Setcc(v.Cc, r);
                _a.Extend(r, r, 1, signed: false, w: false);
                break;
            default:
                throw new InvalidOperationException($"{v.Kind} is not an integer");
        }
        v = Val.InReg(v.Type, r);
        return r;
    }

    /// <summary>
    /// A register that holds the value, for reading only: a local's own register or its view, the value's register,
    /// or a new one (an i32 high half left as it is, which 32-bit instructions ignore).
    /// </summary>
    private Reg ReadReg(ref Val v)
    {
        if (v.Kind == K.Reg) return v.Gpr;
        if (v.Kind == K.Local && _localReg[v.R] != Reg.None) return _localReg[v.R];
        if (v.Kind == K.Local && Cached(v.R) is var cached and not Reg.None) return cached;
        return ToReg(ref v);
    }

    /// <summary>A register that holds the value zero-extended to 64 bits (for addresses): may be a local's own register, read only.</summary>
    private Reg CleanReg(ref Val v)
    {
        if (v.Kind == K.Local && _localReg[v.R] != Reg.None && (Wide(v.Type) || !v.Dirty)) return _localReg[v.R];
        if (v.Kind == K.Local && (Wide(v.Type) || !v.Dirty) && Cached(v.R) is var cached and not Reg.None) return cached;
        return ToReg(ref v);
    }

    /// <summary>The value as an operand of an instruction: an immediate, a register or memory.</summary>
    private readonly struct Opnd
    {
        public readonly byte Kind; // 0 imm, 1 reg, 2 mem
        public readonly Reg R;
        public readonly Mem M;
        public readonly long Imm;

        public Opnd(long imm) { Kind = 0; Imm = imm; R = Reg.None; M = default; }
        public Opnd(Reg r) { Kind = 1; R = r; M = default; Imm = 0; }
        public Opnd(Mem m) { Kind = 2; M = m; R = Reg.None; Imm = 0; }

        public bool IsImm => Kind == 0;
        public bool IsReg => Kind == 1;
        public bool IsMem => Kind == 2;
    }

    private Opnd Operand(in Val v) => v.Kind switch
    {
        K.Const => new Opnd(v.Imm),
        K.Reg => new Opnd(v.Gpr),
        K.Local => _localReg[v.R] != Reg.None ? new Opnd(_localReg[v.R])
            : Cached(v.R) is var cached and not Reg.None ? new Opnd(cached) : new Opnd(LocalSlot(v.R)),
        K.Stack => new Opnd(SpillSlot(v.R)),
        _ => throw new InvalidOperationException($"{v.Kind} is not an operand"),
    };

    /// <summary>dst = dst op b, where b may be an immediate (if it fits), a register or memory.</summary>
    private void AluWith(Alu op, Reg dst, ref Val b, bool w)
    {
        var o = Operand(b);
        if (o.IsImm)
        {
            long imm = w ? o.Imm : (int)o.Imm;
            if (Fits32(imm)) _a.OpImm(op, dst, (int)imm, w);
            else
            {
                var t = ToReg(ref b, dst);
                _a.Op(op, dst, t, w);
            }
        }
        else if (o.IsReg) _a.Op(op, dst, o.R, w);
        else _a.Op(op, dst, o.M, w);
    }

    // ---- Control ----

    private enum CtrlKind : byte { Function, Block, Loop, If }

    private sealed class Ctrl
    {
        public CtrlKind Kind;
        public required Label Label;     // the branch target: the end, or a loop's head
        public Label? Else;              // an if's false branch
        public bool ElseBound;
        public int Base;                 // the stack height inside it
        public ValType? Result;
        public bool Branched;            // a branch goes to the label (the end of a block or if)
        // kwemu's dispatch loop: the local whose value the br_table at its head dispatches on, and its targets
        public int DispatchLocal = -1;
        public Ctrl[]? DispatchTargets;
        public Ctrl? DispatchDefault;
        // What every branch to the label brings (the caches and constants all of them agree on), and an if's false
        // branch: the state at its start
        public MergeState? Merge;
        public MergeState? ElseState;
    }

    /// <summary>Caches of locals (per register) and constants known of locals, at a branch: what a label may assume.</summary>
    private sealed record MergeState(int[] CacheOf, Dictionary<int, long> Known);

    private MergeState Capture()
    {
        if (_dirty != 0) throw new InvalidOperationException("a dirty cached local at a branch");
        return new([.. _cacheOf], new Dictionary<int, long>(_known));
    }

    /// <summary>What two states agree on (null: no state yet).</summary>
    private static MergeState? Meet(MergeState? a, MergeState? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        var cache = new int[16];
        for (int r = 0; r < 16; r++) cache[r] = a.CacheOf[r] == b.CacheOf[r] ? a.CacheOf[r] : -1;
        var known = new Dictionary<int, long>();
        foreach (var (l, v) in a.Known)
            if (b.Known.TryGetValue(l, out long w) && w == v) known[l] = v;
        return new(cache, known);
    }

    /// <summary>A branch to the label of <paramref name="c"/>, about to be emitted: what the label may assume meets this state.</summary>
    private void RecordBranch(Ctrl c)
    {
        if (c.Kind is CtrlKind.Loop or CtrlKind.Function || !_options.MergeCaches) return;
        c.Merge = Meet(c.Merge, Capture());
    }

    /// <summary>At a label (after ResetRegisters): the caches and constants that hold on every way in.</summary>
    private void Apply(MergeState? state)
    {
        if (state is null || !_options.MergeCaches) return;
        for (int r = 0; r < 16; r++)
        {
            int l = state.CacheOf[r];
            if (l < 0 || _gprOwner[r] != Free) continue;
            _cacheOf[r] = l;
            _cachedIn[l] = r;
        }
        foreach (var (l, v) in state.Known) _known[l] = v;
    }

    private readonly List<Ctrl> _ctrl = [];
    private int _pc;
    private bool _unreachable;
    private int _deadDepth;
    private readonly List<(Label Table, Label[] Targets)> _jumpTables = [];

    // Constants known to be in locals since the last label (for direct branches to dispatch targets)
    private readonly Dictionary<int, long> _known = [];
    // The loop whose head has only blocks so far (a dispatch loop in the making), and the local read there
    private Ctrl? _headLoop;
    private int _headLocal = -1;

    private Label _exit = new();      // pops the saved registers and returns (rax, rdx set)
    private readonly Label[] _traps = new Label[8];

    private Label TrapLabel(int kind) => _traps[kind] ??= new Label();

    private void SkipUnreachable(in Instruction ins)
    {
        switch (ins.Opcode)
        {
            case 0x02 or 0x03 or 0x04:
                _deadDepth++;
                break;
            case 0x05:
                if (_deadDepth == 0) EmitElse();
                break;
            case 0x0B:
                if (_deadDepth > 0) _deadDepth--;
                else EmitEnd();
                break;
        }
    }

    private void EmitPrologue()
    {
        NativeRuntime.EmitPushes(_a);
        EmitCount(NativeRuntime.CountEntries);
        _a.Mov(Frame, Reg.R8);
        Reg[] args = [Reg.Rdi, Reg.Rsi, Reg.Rdx, Reg.Rcx];
        for (int p = 0; p < _nParams; p++) _a.Store(new Mem(Frame, NativeRuntime.FrameParams + 8 * p), args[p], 8);
        _a.MovImm(MemBase, _t.MemoryBase);
        if (_usesXmm && s_avx) _a.Vzeroupper();
        var chained = new Label();
        if (NativeRuntime.Counting) _a.Jmp(chained);
        ChainOffset = _a.Position;
        EmitCount(NativeRuntime.CountChained);
        _a.Bind(chained);
        if (_options.EntryCounter != 0)
        {
            // Every entry, chained or not, counts (a tiered host promotes the modules that run most)
            _a.MovImm(Reg.R11, _options.EntryCounter);
            _a.OpImm(Alu.Add, new Mem(Reg.R11, 0), 1, true);
        }
        LoadLocalRegisters(includeAll: false);
    }

    /// <summary>Diagnostics: increments a counter (r11 is free wherever this is used).</summary>
    private void EmitCount(int counter)
    {
        if (!NativeRuntime.Counting) return;
        _a.MovImm(Reg.R11, NativeRuntime.CounterAddress(counter));
        _a.OpImm(Alu.Add, new Mem(Reg.R11, 0), 1, true);
    }

    /// <summary>
    /// The locals in registers, at a chained entry (the parameters and views from the header; the others zeroed if
    /// they may be read before they are written) or after a call (all of them from their slots).
    /// </summary>
    private void LoadLocalRegisters(bool includeAll)
    {
        for (int l = 0; l < _nAll; l++)
        {
            var r = _localReg[l];
            if (l >= _nLocals)
            {
                int p = _viewParam[l - _nLocals];
                if (r != Reg.None) _a.Load(r, LocalSlot(p), 4);
            }
            else if (l < _nParams || includeAll)
            {
                if (r != Reg.None) _a.Load(r, LocalSlot(l), Wide(_localTypes[l]) ? 8 : 4);
            }
            else if (_needsInit[l] && !IsHome(l))
            {
                if (r != Reg.None) _a.MovImm(r, 0);
                else if (_localTypes[l] == ValType.V128)
                {
                    _a.StoreImm(LocalSlot(l), 0, 8);
                    _a.StoreImm(LocalSlot(l).Offset(8), 0, 8);
                }
                else _a.StoreImm(LocalSlot(l), 0, 8);
            }
        }
    }

    private void SaveLocalRegisters()
    {
        for (int l = 0; l < _nLocals; l++)
            if (_localReg[l] != Reg.None && (l >= _nParams || _assigned[l])) _a.Store(LocalSlot(l), _localReg[l], 8);
    }

    /// <summary>After a label that branches arrive at: the stack is canonical (below the base: spilled values and constants).</summary>
    private void ResetRegisters()
    {
        for (int r = 0; r < 16; r++)
            if (_gprOwner[r] != Fixed) _gprOwner[r] = Free;
        Array.Fill(_xmmOwner, Free);
        _flagsAt = -1;
        for (int i = 0; i < _sp; i++)
        {
            if (_stack[i].Kind == K.Reg) _gprOwner[_stack[i].R] = i;
            else if (_stack[i].Kind == K.Xmm) _xmmOwner[_stack[i].R] = i;
            Debug.Assert(_stack[i].Kind is not K.Flags and not K.Local);
        }
        _known.Clear();
        UncacheAll();
    }

    /// <summary>The result of a block into its register (rax, or xmm0), from the top of the stack.</summary>
    private void MoveResult(ValType? result, bool keep)
    {
        if (result is not { } t) return;
        var v = Pop();
        if (IsFloat(t))
        {
            if (v.Kind != K.Xmm || v.R != 0)
            {
                if (_xmmOwner[0] >= 0) EvictXmm(0);
                LoadXmm(0, ref v);
            }
            Release(v);
            if (keep) Push(Val.InXmm(t, 0));
        }
        else
        {
            if (v.Kind != K.Reg || v.Gpr != Reg.Rax || v.Dirty)
            {
                Uncache(Reg.Rax);
                if (_gprOwner[(int)Reg.Rax] >= 0) Evict(Reg.Rax);
                var o = Operand(v.Kind == K.Flags ? default : v);
                if (v.Kind == K.Flags)
                {
                    _a.Setcc(v.Cc, Reg.Rax);
                    _a.Extend(Reg.Rax, Reg.Rax, 1, false, false);
                }
                else if (o.IsImm) _a.MovImm(Reg.Rax, t == ValType.I32 ? (uint)o.Imm : o.Imm);
                else if (o.IsReg) _a.Mov(Reg.Rax, o.R, w: Wide(t));
                else _a.Load(Reg.Rax, o.M, Wide(t) ? 8 : 4);
                Release(v);
            }
            if (keep)
            {
                _gprOwner[(int)Reg.Rax] = Temp;
                Push(Val.InReg(t, Reg.Rax));
            }
            else if (_gprOwner[(int)Reg.Rax] == Temp) _gprOwner[(int)Reg.Rax] = Free;
        }
    }

    private void EvictXmm(int x)
    {
        int owner = _xmmOwner[x];
        if (owner < 0) return;
        int to = AllocXmm(x);
        _a.MovXmm(to, x);
        _stack[owner].R = to;
        _xmmOwner[to] = owner;
        _xmmOwner[x] = Free;
    }

    private Ctrl Target(long depth) => _ctrl[_ctrl.Count - 1 - (int)depth];

    private static ValType? BlockResult(long blockType) => blockType == -64 ? null : (ValType)(byte)(blockType & 0x7F);

    private void EmitBlock(in Instruction ins, CtrlKind kind)
    {
        MaterializeFlags();
        Flush(_sp);
        var c = new Ctrl { Kind = kind, Label = new Label(), Base = _sp, Result = BlockResult(ins.BlockType) };
        _ctrl.Add(c);
        if (kind == CtrlKind.Loop)
        {
            _a.Bind(c.Label);
            ResetRegisters();
            _headLoop = c;
            _headLocal = -1;
        }
    }

    private void EmitIf(in Instruction ins)
    {
        var cond = Pop();
        // The flags of a pending comparison survive the flush (it moves values, nothing else)
        if (cond.Kind != K.Flags) MaterializeFlags();
        Flush(_sp);
        var c = new Ctrl { Kind = CtrlKind.If, Label = new Label(), Else = new Label(), Base = _sp, Result = BlockResult(ins.BlockType) };
        _ctrl.Add(c);
        BranchUnless(ref cond, c.Else);
        c.ElseState = _options.MergeCaches ? Capture() : null;
    }

    /// <summary>Branches to the label when the condition is zero (false).</summary>
    private void BranchUnless(ref Val cond, Label label)
    {
        if (cond.Kind == K.Flags)
        {
            _a.Jcc(cond.Cc.Negate(), label);
            return;
        }
        var cc = TestCondition(ref cond);
        _a.Jcc(cc.Negate(), label);
    }

    /// <summary>Sets the flags from an i32 condition; the returned condition holds when it is not zero.</summary>
    private Cond TestCondition(ref Val cond)
    {
        if (cond.Kind == K.Flags) return cond.Cc;
        if (cond.IsConst)
        {
            // A constant condition: compare a register with itself, to keep the code uniform
            var t = ToReg(ref cond);
            _a.Test(t, t, false);
            Release(cond);
            return Cond.NE;
        }
        var o = Operand(cond);
        if (o.IsReg) _a.Test(o.R, o.R, false);
        else _a.OpImm(Alu.Cmp, o.M, 0, false);
        Release(cond);
        return Cond.NE;
    }

    private void EmitElse()
    {
        var c = _ctrl[^1];
        if (!_unreachable)
        {
            MoveResult(c.Result, keep: false);
            RecordBranch(c);
            _a.Jmp(c.Label);
            c.Branched = true;
        }
        _a.Bind(c.Else!);
        c.ElseBound = true;
        _sp = c.Base;
        ResetRegisters();
        Apply(c.ElseState); // the false branch starts where the if was
        c.ElseState = null;
        _unreachable = false;
    }

    private void EmitEnd()
    {
        var c = _ctrl[^1];
        _ctrl.RemoveAt(_ctrl.Count - 1);
        if (c.Kind == CtrlKind.Function)
        {
            if (!_unreachable) EmitReturn();
            return;
        }
        if (c == _headLoop) _headLoop = null;
        bool merge = c.Kind != CtrlKind.Loop && (c.Branched || (c.Kind == CtrlKind.If && !c.ElseBound));
        if (!merge)
        {
            // The end is reached by falling through only (or not at all): the state goes on as it is
            return;
        }
        var state = c.Merge;
        if (c.Kind == CtrlKind.If && !c.ElseBound) state = Meet(state, c.ElseState ?? new MergeState(new int[16].Select(_ => -1).ToArray(), []));
        if (!_unreachable)
        {
            MaterializeFlags();
            MoveResult(c.Result, keep: false);
            state = _options.MergeCaches ? Meet(state, Capture()) : null;
        }
        if (c.Kind == CtrlKind.If && !c.ElseBound) _a.Bind(c.Else!);
        _a.Bind(c.Label);
        _sp = c.Base;
        ResetRegisters();
        if (c.Result is { } t)
        {
            if (IsFloat(t))
            {
                _xmmOwner[0] = Temp;
                Push(Val.InXmm(t, 0));
            }
            else
            {
                _gprOwner[(int)Reg.Rax] = Temp;
                Push(Val.InReg(t, Reg.Rax));
            }
        }
        Apply(state);
        _unreachable = false;
    }

    /// <summary>The label a branch to <paramref name="c"/> goes to: a dispatch loop's member when the index is a known constant.</summary>
    private Label BranchLabel(Ctrl c) => BranchTarget(c).Label;

    /// <summary>The block a branch to <paramref name="c"/> goes to (a dispatch loop's member, see <see cref="BranchLabel"/>), marked as branched to.</summary>
    private Ctrl BranchTarget(Ctrl c)
    {
        if (c.Kind == CtrlKind.Loop && c.DispatchLocal >= 0 && _options.DirectDispatch && _known.TryGetValue(c.DispatchLocal, out long index))
            return (uint)index < (uint)c.DispatchTargets!.Length ? c.DispatchTargets[(uint)index] : c.DispatchDefault!;
        if (c.Kind != CtrlKind.Loop) c.Branched = true;
        return c;
    }

    private static ValType? Arity(Ctrl c) => c.Kind == CtrlKind.Loop ? null : c.Result;

    private void EmitBr(long depth)
    {
        MaterializeFlags();
        var c = Target(depth);
        if (c.Kind == CtrlKind.Function)
        {
            EmitReturn();
            return;
        }
        MoveResult(Arity(c), keep: false);
        var target = BranchTarget(c);
        RecordBranch(target);
        _a.Jmp(target.Label);
        _unreachable = true;
    }

    private void EmitBrIf(long depth)
    {
        var cond = Pop();
        if (cond.Kind != K.Flags) MaterializeFlags();
        var c = Target(depth);
        if (c.Kind == CtrlKind.Function)
        {
            // A conditional return
            var skip = new Label();
            BranchUnless(ref cond, skip);
            var saved = SaveState();
            EmitReturn();
            RestoreState(saved);
            _a.Bind(skip);
            return;
        }
        if (Arity(c) is { } t)
        {
            // The value stays on the stack when the branch is not taken: put it into the result register first
            MoveResult(t, keep: true);
        }
        var cc = cond.Kind == K.Flags ? cond.Cc : TestCondition(ref cond);
        var target = BranchTarget(c);
        RecordBranch(target);
        _a.Jcc(cc, target.Label);
    }

    private void EmitBrTable(in Instruction ins)
    {
        var targets = _tables[(int)ins.Imm2];
        var index = Pop();
        MaterializeFlags();

        // kwemu's dispatch loop: a loop whose head is nothing but blocks, the index local and this table
        if (_headLoop is { } loop && _headLocal >= 0 && index.Kind == K.Local && index.R == _headLocal && index.Dirty
            && _ctrl[^1].Kind == CtrlKind.Block)
        {
            loop.DispatchLocal = _headLocal;
            loop.DispatchTargets = new Ctrl[targets.Length - 1];
            for (int k = 0; k < targets.Length - 1; k++) loop.DispatchTargets[k] = Target(targets[k]);
            loop.DispatchDefault = Target(targets[^1]);
        }
        _headLoop = null;

        var first = Target(targets[0]);
        if (Arity(first) is { } t)
        {
            // Keep the index out of the result register
            if (index.Kind == K.Reg && index.Gpr == Reg.Rax)
            {
                var moved = AllocGpr(Reg.Rax);
                _a.Mov(moved, Reg.Rax);
                Release(index);
                index = Val.InReg(index.Type, moved);
            }
            MoveResult(t, keep: false);
            _gprOwner[(int)Reg.Rax] = Temp;
        }
        var labels = new Label[targets.Length];
        var targetCtrls = new Ctrl[targets.Length];
        for (int k = 0; k < targets.Length; k++)
        {
            var c = Target(targets[k]);
            if (c.Kind == CtrlKind.Function) throw Unsupported("a br_table to the function's label");
            targetCtrls[k] = BranchTarget(c);
            labels[k] = targetCtrls[k].Label;
        }
        int n = targets.Length - 1;
        if (index.IsConst)
        {
            _a.Jmp(labels[(ulong)(uint)index.Imm < (ulong)n ? (int)(uint)index.Imm : n]);
        }
        else
        {
            var r = ToReg(ref index);
            _a.OpImm(Alu.Cmp, r, n, false);
            _a.Jcc(Cond.AE, labels[n]);
            var table = new Label();
            var t2 = AllocGpr();
            _a.Lea(t2, Mem.RipRelative(table));
            _a.Load(r, new Mem(t2, r, 2, 0), 4, signed: true);
            _a.Op(Alu.Add, r, t2, true);
            _a.JmpReg(r);
            _gprOwner[(int)t2] = Free;
            _jumpTables.Add((table, labels[..n]));
            Release(index);
        }
        // The state after the registers the jump took (a subset of the one at the default's branch, before them)
        foreach (var target in targetCtrls.Distinct()) RecordBranch(target);
        if (_gprOwner[(int)Reg.Rax] == Temp) _gprOwner[(int)Reg.Rax] = Free;
        _unreachable = true;
    }

    private void EmitReturn()
    {
        MaterializeFlags();
        if (_type.Results.Length > 0) MoveResult(_type.Results[0], keep: false);
        _a.Op(Alu.Xor, Reg.Rdx, Reg.Rdx, false);
        NativeRuntime.EmitPopsAndReturn(_a);
        _unreachable = true;
    }

    private readonly record struct SavedState(Val[] Stack, int Sp, int[] Gpr, int[] Xmm, int FlagsAt);

    private SavedState SaveState() => new([.. _stack.AsSpan(0, _sp)], _sp, [.. _gprOwner], [.. _xmmOwner], _flagsAt);

    private void RestoreState(SavedState s)
    {
        s.Stack.CopyTo(_stack, 0);
        _sp = s.Sp;
        s.Gpr.CopyTo(_gprOwner, 0);
        s.Xmm.CopyTo(_xmmOwner, 0);
        _flagsAt = s.FlagsAt;
        _unreachable = false;
    }

    // ---- Calls ----

    /// <summary>
    /// The table entry of a call_indirect: checks the index and the type and leaves the entry's address in a register
    /// (the caller's, released by it).
    /// </summary>
    private Reg TableEntry(ref Val index, int typeIndex)
    {
        int typeId = _t.TypeId(_module.Types[typeIndex]);
        var trap = TrapLabel(NativeRuntime.TrapIndirectCall);
        Reg entry;
        if (index.IsConst)
        {
            uint i = (uint)index.Imm;
            entry = AllocGpr();
            if (i >= (uint)_t.TableLength)
            {
                _a.Jmp(trap);
                return entry;
            }
            _a.MovImm(entry, _t.Table + (nint)i * FunctionTable.EntrySize);
        }
        else
        {
            var r = ToReg(ref index);
            _a.OpImm(Alu.Cmp, r, _t.TableLength, false);
            _a.Jcc(Cond.AE, trap);
            entry = AllocGpr();
            _a.ShiftImm(Shift.Shl, r, FunctionTable.EntryShift, true);
            _a.MovImm(entry, _t.Table);
            _a.Op(Alu.Add, entry, r, true);
            // Keep the index (scaled) for the native record lookup of a tail call
        }
        _a.OpImm(Alu.Cmp, new Mem(entry, FunctionTable.TypeIdOffset), typeId, false);
        _a.Jcc(Cond.NE, trap);
        return entry;
    }

    private void EmitCallIndirect(in Instruction ins)
    {
        MaterializeFlags();
        var index = Pop();
        // What is below the arguments lives across the call: spill it. The arguments stay on the stack (where they
        // can be spilled if the table lookup needs their registers) until they go to the frame.
        Flush(_sp - 4);
        var entry = TableEntry(ref index, (int)ins.Imm);
        Release(index);
        _a.Load(entry, new Mem(entry, 0), 8);
        _a.Store(new Mem(Frame, NativeRuntime.FrameTarget), entry, 8);
        _gprOwner[(int)entry] = Free;
        var args = new Val[4];
        for (int k = 3; k >= 0; k--) args[k] = Pop();
        for (int k = 0; k < 4; k++)
        {
            StoreTo(new Mem(Frame, NativeRuntime.FrameCallArgs + 8 * k), ref args[k], 8);
            Release(args[k]);
        }
        var resume = new Label();
        var t = AllocGpr();
        _a.Lea(t, Mem.RipRelative(resume));
        _a.Store(new Mem(Frame, NativeRuntime.FrameResume), t, 8);
        _gprOwner[(int)t] = Free;
        _a.Store(new Mem(Frame, NativeRuntime.FrameMemBase), MemBase, 8);
        SaveLocalRegisters();
        _a.MovImm(Reg.Rdx, NativeRuntime.StatusCall);
        _a.Jmp(_exit);
        _calls++;

        // Resumed by NativeRuntime.ResumeStub: the result in rax, every register but rbp and r15 to be reloaded
        _a.Bind(resume);
        UncacheAll();
        // The callee may have written the register file: the constants known of locals that stay there are not
        foreach (int l in _known.Keys.Where(IsHome).ToArray()) _known.Remove(l);
        for (int r = 0; r < 16; r++)
            if (_gprOwner[r] != Fixed) _gprOwner[r] = Free;
        Array.Fill(_xmmOwner, Free);
        LoadLocalRegisters(includeAll: true);
        _gprOwner[(int)Reg.Rax] = Temp;
        Push(Val.InReg(ValType.I64, Reg.Rax));
    }

    private int _calls;

    private void EmitReturnCallIndirect(in Instruction ins)
    {
        MaterializeFlags();
        var index = Pop();
        // The table entry first (the arguments stay on the stack meanwhile, spillable): its function goes to the
        // frame's target, the chained entry of its native code (or 0) to the frame's info word
        var entry = TableEntry(ref index, (int)ins.Imm);
        var chain = AllocGpr();
        if (index.IsConst) _a.MovImm(chain, _t.Records + (nint)(uint)index.Imm * 16 + 8);
        else
        {
            // TableEntry left the index scaled by 16 in its register
            _a.MovImm(chain, _t.Records + 8);
            _a.Op(Alu.Add, chain, index.Gpr, true);
        }
        _a.Load(chain, new Mem(chain, 0), 8);
        _a.Store(new Mem(Frame, NativeRuntime.FrameInfo), chain, 8);
        _a.Load(entry, new Mem(entry, 0), 8);
        _a.Store(new Mem(Frame, NativeRuntime.FrameTarget), entry, 8);
        Release(index);
        _gprOwner[(int)entry] = Free;
        _gprOwner[(int)chain] = Free;

        // The arguments go to the parameters' homes in the header. An argument that reads a parameter's home is
        // loaded into a register first, so that no store overwrites what a later argument still reads; a parameter
        // that is never assigned and passed in its own place needs nothing at all.
        var args = new Val[4];
        for (int k = 3; k >= 0; k--) args[k] = Pop();
        var skip = new bool[4];
        for (int k = 0; k < 4; k++)
        {
            if (args[k].Kind == K.Local && args[k].R == k && k < _nParams && !_assigned[k]) skip[k] = true;
            else if (args[k].Kind == K.Local && args[k].R < _nParams && _localReg[args[k].R] == Reg.None) ToReg(ref args[k]);
        }
        for (int k = 0; k < 4; k++)
        {
            if (!skip[k]) StoreTo(new Mem(Frame, NativeRuntime.FrameParams + 8 * k), ref args[k], 8);
            Release(args[k]);
        }
        // Native code in the slot: jump to its chained entry; otherwise the trampoline makes the call
        var managed = new Label();
        var target = AllocGpr();
        _a.Load(target, new Mem(Frame, NativeRuntime.FrameInfo), 8);
        _a.Test(target, target, true);
        _a.Jcc(Cond.E, managed);
        _a.JmpReg(target);
        _a.Bind(managed);
        _gprOwner[(int)target] = Free;
        _a.MovImm(Reg.Rdx, NativeRuntime.StatusTailCall);
        _a.Jmp(_exit);
        _unreachable = true;
        _tailCalls++;
    }

    private int _tailCalls;

    /// <summary>Stores an integer value to memory (an immediate if it fits).</summary>
    private void StoreTo(Mem m, ref Val v, int size)
    {
        if (v.IsConst && (size < 8 ? true : Fits32(v.Imm)))
        {
            _a.StoreImm(m, (int)v.Imm, size);
            return;
        }
        if (v.Kind == K.Flags)
        {
            ToReg(ref v);
        }
        var r = v.Kind == K.Reg ? v.Gpr : v.Kind == K.Local && _localReg[v.R] != Reg.None ? _localReg[v.R]
            : v.Kind == K.Local && Cached(v.R) is var cached and not Reg.None ? cached : ToReg(ref v);
        if (size == 8 && v.Type == ValType.I32 && v.Dirty) { r = ToReg(ref v); }
        _a.Store(m, r, size);
    }

    private void EmitStubs()
    {
        foreach (var (table, targets) in _jumpTables)
        {
            _a.Align(4);
            _a.Bind(table);
            foreach (var target in targets) _a.TableEntry(target, table);
        }
        for (int kind = 0; kind < _traps.Length; kind++)
        {
            if (_traps[kind] is not { } label) continue;
            _a.Bind(label);
            _a.StoreImm(new Mem(Frame, NativeRuntime.FrameInfo), kind, 8);
            _a.MovImm(Reg.Rdx, NativeRuntime.StatusTrap);
            _a.Jmp(_exit);
        }
        _a.Bind(_exit);
        NativeRuntime.EmitPopsAndReturn(_a);
        EmitConstants();
    }

    // ---- Instructions ----

    private void EmitInstruction(ref Instruction ins)
    {
        ushort op = ins.Opcode;
        _pinned = 0;
        // Labels, branches, calls and ways out: memory holds every local there
        if (op is 0x03 or 0x04 or 0x05 or (>= 0x0B and <= 0x0F) or 0x11 or 0x13) FlushDirty();
        // A pending comparison is consumed by the instruction right after it, or becomes a value
        if (_flagsAt >= 0 && !ConsumesFlags(op)) MaterializeFlags();
        // Tracking kwemu's dispatch head: blocks, the index local's low half, the br_table
        if (_headLoop is not null)
        {
            if (op == 0x20 && _headLocal < 0) _headLocal = (int)ins.Imm;
            else if (op is not 0x02 and not 0xA7 and not 0x0E) _headLoop = null;
        }

        switch (op)
        {
            case 0x00:
                _a.Jmp(TrapLabel(NativeRuntime.TrapUnreachable));
                DropCaches();
                _unreachable = true;
                break;
            case 0x01: break;
            case 0x02: EmitBlock(ins, CtrlKind.Block); break;
            case 0x03: EmitBlock(ins, CtrlKind.Loop); break;
            case 0x04: EmitIf(ins); break;
            case 0x05: EmitElse(); break;
            case 0x0B: EmitEnd(); break;
            case 0x0C: EmitBr(ins.Imm); break;
            case 0x0D: EmitBrIf(ins.Imm); break;
            case 0x0E: EmitBrTable(ins); break;
            case 0x0F: EmitReturn(); break;
            case 0x11: EmitCallIndirect(ins); break;
            case 0x13: EmitReturnCallIndirect(ins); break;
            case 0x1A: Release(Pop()); break;
            case 0x1B or 0x1C: EmitSelect(); break;
            case 0x20: EmitLocalGet((int)ins.Imm); break;
            case 0x21: EmitLocalSet((int)ins.Imm, tee: false); break;
            case 0x22: EmitLocalSet((int)ins.Imm, tee: true); break;
            case >= 0x28 and <= 0x35: EmitLoad(op, ins.Imm); break;
            case >= 0x36 and <= 0x3E: EmitStore(op, ins.Imm); break;
            case 0x3F: Push(Val.Constant(ValType.I32, (int)_t.MemoryPages)); break;
            case 0x41: Push(Val.Constant(ValType.I32, (int)ins.Imm)); break;
            case 0x42: Push(Val.Constant(ValType.I64, ins.Imm)); break;
            case 0x43: Push(Val.Constant(ValType.F32, (uint)ins.Imm)); break;
            case 0x44: Push(Val.Constant(ValType.F64, ins.Imm)); break;
            case 0x45: EmitEqz(ValType.I32); break;
            case >= 0x46 and <= 0x4F: EmitCompare(op - 0x46, ValType.I32); break;
            case 0x50: EmitEqz(ValType.I64); break;
            case >= 0x51 and <= 0x5A: EmitCompare(op - 0x51, ValType.I64); break;
            case >= 0x5B and <= 0x66: EmitFloatCompare(op); break;
            case >= 0x67 and <= 0x78: EmitIntOp(op - 0x67, ValType.I32); break;
            case >= 0x79 and <= 0x8A: EmitIntOp(op - 0x79, ValType.I64); break;
            case >= 0x8B and <= 0xA6: EmitFloatOp(op); break;
            case >= 0xA7 and <= 0xC4: EmitConversion(op); break;
            default:
                if (ins.IsSimd) EmitSimd(ref ins);
                else throw Unsupported(OpcodeInfo.GetName(op));
                break;
        }
    }

    private bool ConsumesFlags(ushort op) => op switch
    {
        0x04 or 0x0D or 0x1B or 0x1C => _flagsAt == _sp - 1, // if, br_if, select: the comparison is their condition
        0x45 => _flagsAt == _sp - 1,                          // i32.eqz: the negated comparison
        0x20 or 0x41 or 0x42 => true,                         // pushes that emit nothing
        _ => false,
    };

    private void EmitLocalGet(int local)
    {
        // A local that holds a known constant (kwemu builds constants with a mov and movks into a register)
        if (_options.ForwardStores && _known.TryGetValue(local, out long constant))
        {
            Push(Val.Constant(_localTypes[local], constant));
            return;
        }
        // A local in memory whose value a register caches is read from that register where it is used (Operand,
        // ReadReg, ToReg), as long as the cache lasts
        Push(Val.OfLocal(_localTypes[local], local));
    }

    private void EmitLocalSet(int local, bool tee)
    {
        var v = Pop();
        var type = _localTypes[local];
        if (v.Kind == K.Flags) { ToReg(ref v); }
        DetachLocal(local);
        UncacheLocal(local);
        if (v.IsConst && type is ValType.I32 or ValType.I64) _known[local] = v.Imm;
        else _known.Remove(local);

        if (v.Kind == K.Local && v.R == local && !v.Dirty)
        {
            // local.set of its own value
            if (tee) Push(v);
            return;
        }
        var home = _localReg[local];
        if (IsFloat(type))
        {
            if (v.Kind == K.Xmm) _a.StoreXmm(LocalSlot(local), v.R, type == ValType.V128 ? 16 : 8);
            else
            {
                var copy = v;
                int x = ToXmm(ref copy);
                _a.StoreXmm(LocalSlot(local), x, type == ValType.V128 ? 16 : 8);
                v = copy;
            }
        }
        else if (home != Reg.None)
        {
            var o = Operand(v);
            if (o.IsImm) _a.MovImm(home, type == ValType.I32 ? (uint)o.Imm : o.Imm);
            else if (o.IsReg) _a.Mov(home, o.R, w: Wide(type));
            else _a.Load(home, o.M, Wide(type) ? 8 : 4);
        }
        else
        {
            if (_options.ForwardStores && v.Kind == K.Reg && _gprOwner[v.R] == Temp)
            {
                if (v.Dirty)
                {
                    _a.Mov(v.Gpr, v.Gpr, w: false);
                    v.Dirty = false;
                }
                if (!tee)
                {
                    Release(v);
                    Cache(local, v.Gpr);
                    return;
                }
                // The value stays on the stack: a copy in a register that nothing else wants, if there is one
                if (FreeUncached() is var copy and not Reg.None)
                {
                    _a.Mov(copy, v.Gpr);
                    Cache(local, copy);
                    Push(v);
                    return;
                }
            }
            StoreTo(LocalSlot(local), ref v, 8);
        }
        if (tee)
        {
            if (v.Kind is K.Reg or K.Xmm) Push(v);
            else
            {
                Release(v);
                Push(Val.OfLocal(type, local));
            }
        }
        else Release(v);
    }

    /// <summary>A free scratch register that caches nothing, or none (nothing is spilled for it).</summary>
    private Reg FreeUncached()
    {
        foreach (var r in s_scratchOrder)
            if (_gprOwner[(int)r] == Free && _cacheOf[(int)r] < 0) return r;
        return Reg.None;
    }

    private void EmitSelect()
    {
        var cond = Pop();
        var b = Pop();
        var a = Pop();
        var type = a.Type;
        if (cond.IsConst)
        {
            Release(cond.Imm != 0 ? b : a);
            Push(cond.Imm != 0 ? a : b);
            return;
        }
        if (IsFloat(type))
        {
            EmitFloatSelect(ref a, ref b, ref cond);
            return;
        }
        bool w = Wide(type);
        // dst = a; if the condition is false, dst = b (cmov leaves the flags alone, and so do the moves before it)
        Reg dst;
        if (a.Kind == K.Reg && _gprOwner[a.R] == Temp) dst = a.Gpr;
        else
        {
            var copy = a;
            dst = ToReg(ref copy, cond.Kind == K.Reg ? cond.Gpr : Reg.None);
            a = copy;
        }
        var bo = Operand(b.Kind == K.Flags ? default : b);
        Reg bReg = Reg.None;
        if (b.Kind == K.Flags || bo.IsImm)
        {
            var copy = b;
            bReg = ToReg(ref copy, cond.Kind == K.Reg ? cond.Gpr : Reg.None);
            b = copy;
        }
        Cond cc = cond.Kind == K.Flags ? cond.Cc : TestCondition(ref cond);
        if (bReg != Reg.None) _a.Cmov(cc.Negate(), dst, bReg, w);
        else if (bo.IsReg) _a.Cmov(cc.Negate(), dst, bo.R, w);
        else _a.Cmov(cc.Negate(), dst, bo.M, w);
        Release(b);
        Release(cond);
        Push(Val.InReg(type, dst));
    }

    // ---- Memory ----

    /// <summary>The memory operand of an access at the address on the stack plus the offset. Releases the address.</summary>
    private Mem Address(ref Val addr, long offset, out Reg reuse)
    {
        reuse = Reg.None;
        if (addr.IsConst)
        {
            long ea = (uint)addr.Imm + offset;
            if (ea <= int.MaxValue) return new Mem(MemBase, (int)ea);
            var r = AllocGpr();
            _a.MovImm(r, ea);
            reuse = r;
            return new Mem(MemBase, r, 0, 0);
        }
        Reg index = CleanReg(ref addr);
        if (addr.Kind == K.Reg) reuse = index;
        if (offset > int.MaxValue)
        {
            if (reuse == Reg.None)
            {
                var t = AllocGpr();
                _a.Mov(t, index);
                index = reuse = t;
            }
            var k = AllocGpr(index);
            _a.MovImm(k, offset);
            _a.Op(Alu.Add, index, k, true);
            _gprOwner[(int)k] = Free;
            return new Mem(MemBase, index, 0, 0);
        }
        return new Mem(MemBase, index, 0, (int)offset);
    }

    private void EmitLoad(ushort op, long offset)
    {
        var addr = Pop();
        var m = Address(ref addr, offset, out var reuse);
        (ValType type, int size, bool signed) = op switch
        {
            0x28 => (ValType.I32, 4, false),
            0x29 => (ValType.I64, 8, false),
            0x2A => (ValType.F32, 4, false),
            0x2B => (ValType.F64, 8, false),
            0x2C => (ValType.I32, 1, true),
            0x2D => (ValType.I32, 1, false),
            0x2E => (ValType.I32, 2, true),
            0x2F => (ValType.I32, 2, false),
            0x30 => (ValType.I64, 1, true),
            0x31 => (ValType.I64, 1, false),
            0x32 => (ValType.I64, 2, true),
            0x33 => (ValType.I64, 2, false),
            0x34 => (ValType.I64, 4, true),
            0x35 => (ValType.I64, 4, false),
            _ => throw new InvalidOperationException(),
        };
        if (IsFloat(type))
        {
            int x = AllocXmm();
            _a.LoadXmm(x, m, size);
            if (reuse != Reg.None) _gprOwner[(int)reuse] = Free;
            Release(addr);
            Push(Val.InXmm(type, x));
            return;
        }
        Reg dst = reuse != Reg.None ? reuse : AllocGpr();
        _a.Load(dst, m, size, signed, w: Wide(type));
        if (addr.Kind == K.Reg && addr.Gpr != dst) Release(addr);
        Push(Val.InReg(type, dst));
    }

    private void EmitStore(ushort op, long offset)
    {
        var value = Pop();
        var addr = Pop();
        (int size, bool fp) = op switch
        {
            0x36 => (4, false),
            0x37 => (8, false),
            0x38 => (4, true),
            0x39 => (8, true),
            0x3A => (1, false),
            0x3B => (2, false),
            0x3C => (1, false),
            0x3D => (2, false),
            0x3E => (4, false),
            _ => throw new InvalidOperationException(),
        };
        if (fp)
        {
            int x = ToXmm(ref value);
            var m = Address(ref addr, offset, out var reuse);
            _a.StoreXmm(m, x, size);
            if (reuse != Reg.None) _gprOwner[(int)reuse] = Free;
        }
        else
        {
            // The value first (it may need a register), then the address
            if (!(value.IsConst && (size < 8 || Fits32(value.Imm))) && value.Kind != K.Reg)
            {
                if (!(value.Kind == K.Local && (_localReg[value.R] != Reg.None || Cached(value.R) != Reg.None))) ToReg(ref value);
            }
            var m = Address(ref addr, offset, out var reuse);
            StoreTo(m, ref value, size);
            if (reuse != Reg.None) _gprOwner[(int)reuse] = Free;
        }
        Release(value);
        Release(addr);
    }

    // ---- Integer operations ----

    private void EmitEqz(ValType type)
    {
        var v = Pop();
        if (v.Kind == K.Flags)
        {
            Push(Val.OfFlags(v.Cc.Negate()));
            return;
        }
        if (v.IsConst)
        {
            Push(Val.Constant(ValType.I32, (Wide(type) ? v.Imm : (int)v.Imm) == 0 ? 1 : 0));
            return;
        }
        var o = Operand(v);
        if (o.IsReg) _a.Test(o.R, o.R, Wide(type));
        else _a.OpImm(Alu.Cmp, o.M, 0, Wide(type));
        Release(v);
        Push(Val.OfFlags(Cond.E));
    }

    // eq, ne, lt_s, lt_u, gt_s, gt_u, le_s, le_u, ge_s, ge_u
    private static readonly Cond[] s_intConds = [Cond.E, Cond.NE, Cond.L, Cond.B, Cond.G, Cond.A, Cond.LE, Cond.BE, Cond.GE, Cond.AE];

    private void EmitCompare(int kind, ValType type)
    {
        var b = Pop();
        var a = Pop();
        bool w = Wide(type);
        var cc = s_intConds[kind];
        if (a.IsConst && b.IsConst)
        {
            long x = w ? a.Imm : (int)a.Imm, y = w ? b.Imm : (int)b.Imm;
            ulong ux = w ? (ulong)x : (uint)x, uy = w ? (ulong)y : (uint)y;
            bool r = kind switch
            {
                0 => x == y, 1 => x != y, 2 => x < y, 3 => ux < uy, 4 => x > y, 5 => ux > uy,
                6 => x <= y, 7 => ux <= uy, 8 => x >= y, _ => ux >= uy,
            };
            Push(Val.Constant(ValType.I32, r ? 1 : 0));
            return;
        }
        if (a.IsConst)
        {
            (a, b) = (b, a);
            cc = cc.Swap();
        }
        CompareOperands(ref a, ref b, w);
        Release(a);
        Release(b);
        Push(Val.OfFlags(cc));
    }

    /// <summary>cmp a, b with a not a constant.</summary>
    private void CompareOperands(ref Val a, ref Val b, bool w)
    {
        var ao = Operand(a);
        var bo = Operand(b);
        if (bo.IsImm && !Fits32(w ? bo.Imm : (int)bo.Imm))
        {
            ToReg(ref b);
            bo = Operand(b);
        }
        if (ao.IsReg)
        {
            if (bo.IsImm) _a.OpImm(Alu.Cmp, ao.R, (int)bo.Imm, w);
            else if (bo.IsReg) _a.Op(Alu.Cmp, ao.R, bo.R, w);
            else _a.Op(Alu.Cmp, ao.R, bo.M, w);
        }
        else
        {
            if (bo.IsImm) _a.OpImm(Alu.Cmp, ao.M, (int)bo.Imm, w);
            else if (bo.IsReg) _a.Op(Alu.Cmp, ao.M, bo.R, w);
            else
            {
                var r = ToReg(ref a);
                _a.Op(Alu.Cmp, r, bo.M, w);
            }
        }
    }

    // clz, ctz, popcnt, add, sub, mul, div_s, div_u, rem_s, rem_u, and, or, xor, shl, shr_s, shr_u, rotl, rotr
    private void EmitIntOp(int kind, ValType type)
    {
        bool w = Wide(type);
        if (kind <= 2)
        {
            var v = Pop();
            if (v.IsConst)
            {
                long x = v.Imm;
                long r = kind switch
                {
                    0 => w ? long.LeadingZeroCount(x) : int.LeadingZeroCount((int)x),
                    1 => w ? long.TrailingZeroCount(x) : int.TrailingZeroCount((int)x),
                    _ => w ? long.PopCount(x) : int.PopCount((int)x),
                };
                Push(Val.Constant(type, r));
                return;
            }
            var src = ReadReg(ref v);
            var dst = v.Kind == K.Reg && _gprOwner[v.R] == Temp ? v.Gpr : AllocGpr();
            switch (kind)
            {
                case 0: _a.Lzcnt(dst, src, w); break;
                case 1: _a.Tzcnt(dst, src, w); break;
                default: _a.Popcnt(dst, src, w); break;
            }
            if (dst != src) Release(v);
            Push(Val.InReg(type, dst));
            return;
        }

        // An i64 operation whose result is masked to its low half (kwemu's 32-bit operations) is a 32-bit operation,
        // which clears the high half itself: the mask's two instructions are taken with it
        bool fused = FusesMask32(kind, type);
        if (fused) _pc += 2;
        var opType = fused ? ValType.I32 : type;
        var b = Pop();
        var a = Pop();
        if (a.IsConst && b.IsConst && kind is not (6 or 7 or 8 or 9))
        {
            long folded = Fold(kind, a.Imm, b.Imm, w && !fused);
            Push(Val.Constant(type, fused ? (uint)folded : folded));
            return;
        }
        switch (kind)
        {
            case 3: EmitAdd(ref a, ref b, opType); break;
            case 4: EmitSimpleAlu(Alu.Sub, ref a, ref b, opType, commutative: false); break;
            case 5: EmitMul(ref a, ref b, opType); break;
            case 6 or 7 or 8 or 9: EmitDivRem(ref a, ref b, type, signed: kind is 6 or 8, rem: kind >= 8); break;
            case 10: EmitSimpleAlu(Alu.And, ref a, ref b, opType, commutative: true); break;
            case 11: EmitSimpleAlu(Alu.Or, ref a, ref b, opType, commutative: true); break;
            case 12: EmitSimpleAlu(Alu.Xor, ref a, ref b, opType, commutative: true); break;
            default: EmitShift(kind, ref a, ref b, opType); break;
        }
        if (fused)
        {
            if (Top.Kind == K.Reg && Top.Type == ValType.I32 && !Top.Dirty) Top.Type = ValType.I64; // computed in 32 bits: clean
            else
            {
                // An operand passed through (x + 0): the mask itself
                var v = Pop();
                v.Type = ValType.I64;
                var mask = Val.Constant(ValType.I64, 0xFFFFFFFF);
                EmitSimpleAlu(Alu.And, ref v, ref mask, ValType.I64, commutative: true);
            }
        }
    }

    /// <summary>Whether the i64 operation is followed by i64.const 0xFFFFFFFF, i64.and (and is one whose low half depends on its operands' low halves only).</summary>
    private bool FusesMask32(int kind, ValType type)
    {
        if (type != ValType.I64 || !_options.Fuse32 || kind is not (3 or 4 or 5 or 10 or 11 or 12 or 13)) return false;
        if (_pc + 2 >= _codeCount || _omit[_pc + 1] || _omit[_pc + 2]) return false;
        ref var c = ref _code[_pc + 1];
        if (c.Opcode != 0x42 || c.Imm != 0xFFFFFFFF || _code[_pc + 2].Opcode != 0x83) return false;
        // A left shift keeps the low half's meaning only by a constant below 32
        return kind != 13 || (Top.IsConst && (Top.Imm & 63) < 32);
    }

    private static long Fold(int kind, long a, long b, bool w)
    {
        if (w)
        {
            return kind switch
            {
                3 => a + b, 4 => a - b, 5 => a * b, 10 => a & b, 11 => a | b, 12 => a ^ b,
                13 => a << (int)(b & 63), 14 => a >> (int)(b & 63), 15 => (long)((ulong)a >> (int)(b & 63)),
                16 => (long)ulong.RotateLeft((ulong)a, (int)(b & 63)), 17 => (long)ulong.RotateRight((ulong)a, (int)(b & 63)),
                _ => throw new InvalidOperationException(),
            };
        }
        int x = (int)a, y = (int)b;
        return kind switch
        {
            3 => x + y, 4 => x - y, 5 => x * y, 10 => x & y, 11 => x | y, 12 => x ^ y,
            13 => x << (y & 31), 14 => x >> (y & 31), 15 => (int)((uint)x >> (y & 31)),
            16 => (int)uint.RotateLeft((uint)x, y & 31), 17 => (int)uint.RotateRight((uint)x, y & 31),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>A destination register that holds a: a's own if it is a scratch value, else a copy.</summary>
    private Reg Destination(ref Val a, Reg avoid = Reg.None)
    {
        if (a.Kind == K.Reg && _gprOwner[a.R] == Temp && a.Gpr != avoid) return a.Gpr;
        var copy = a;
        var r = ToReg(ref copy, avoid);
        a = copy;
        return r;
    }

    private static bool IsScratch(in Val v, int[] owners) => v.Kind == K.Reg && owners[v.R] == Temp;

    private void EmitAdd(ref Val a, ref Val b, ValType type)
    {
        bool w = Wide(type);
        if (a.IsConst) (a, b) = (b, a);
        // reg + constant into a new register: lea
        if (b.IsConst && Fits32(w ? b.Imm : (int)b.Imm) && a.Kind is K.Local && !a.Dirty
            && (_localReg[a.R] != Reg.None ? _localReg[a.R] : Cached(a.R)) is var src and not Reg.None)
        {
            var dst = AllocGpr();
            _a.Lea(dst, new Mem(src, (int)b.Imm), w);
            Push(Val.InReg(type, dst));
            return;
        }
        EmitSimpleAlu(Alu.Add, ref a, ref b, type, commutative: true);
    }

    private void EmitSimpleAlu(Alu op, ref Val a, ref Val b, ValType type, bool commutative)
    {
        bool w = Wide(type);
        if (commutative && (a.IsConst || (!IsScratch(a, _gprOwner) && IsScratch(b, _gprOwner)))) (a, b) = (b, a);
        if (b.IsConst)
        {
            long imm = w ? b.Imm : (int)b.Imm;
            if (op is Alu.Add or Alu.Sub or Alu.Or or Alu.Xor && imm == 0) { Push(a); return; }
            if (op == Alu.And && imm == -1) { Push(a); return; }
            if (op == Alu.And && imm is 0xFF or 0xFFFF or 0xFFFFFFFF && !(a.Dirty && imm == 0xFFFFFFFF && !w))
            {
                // A zero extension: movzx or a 32-bit move, into any register (kwemu's 32-bit operations end so)
                var src = ReadReg(ref a);
                var zx = IsScratch(a, _gprOwner) ? a.Gpr : AllocGpr();
                if (imm == 0xFFFFFFFF) _a.Mov(zx, src, w: false);
                else _a.Extend(zx, src, imm == 0xFF ? 1 : 2, signed: false, w: false);
                if (zx != src) Release(a);
                Push(Val.InReg(type, zx));
                return;
            }
            if (op == Alu.Xor && imm == -1)
            {
                var d = Destination(ref a);
                _a.Not(d, w);
                Push(Val.InReg(type, d, dirty: a.Dirty && !w));
                return;
            }
        }
        var dst = Destination(ref a, b.Kind == K.Reg ? b.Gpr : Reg.None);
        AluWith(op, dst, ref b, w);
        Release(b);
        Push(Val.InReg(type, dst, dirty: a.Dirty && !w));
    }

    private void EmitMul(ref Val a, ref Val b, ValType type)
    {
        bool w = Wide(type);
        if (a.IsConst) (a, b) = (b, a);
        if (b.IsConst && Fits32(w ? b.Imm : (int)b.Imm))
        {
            var src = ReadReg(ref a);
            var dst = IsScratch(a, _gprOwner) ? a.Gpr : AllocGpr();
            _a.ImulImm(dst, src, (int)b.Imm, w);
            if (dst != src) Release(a);
            Push(Val.InReg(type, dst));
            return;
        }
        if (!IsScratch(a, _gprOwner) && IsScratch(b, _gprOwner)) (a, b) = (b, a);
        var d = Destination(ref a, b.Kind == K.Reg ? b.Gpr : Reg.None);
        var bo = Operand(b);
        if (bo.IsImm) { var t = ToReg(ref b, d); _a.Imul(d, t, w); }
        else if (bo.IsReg) _a.Imul(d, bo.R, w);
        else _a.Imul(d, bo.M, w);
        Release(b);
        Push(Val.InReg(type, d));
    }

    private void EmitShift(int kind, ref Val a, ref Val b, ValType type)
    {
        bool w = Wide(type);
        var sh = kind switch { 13 => Shift.Shl, 14 => Shift.Sar, 15 => Shift.Shr, 16 => Shift.Rol, _ => Shift.Ror };
        if (b.IsConst)
        {
            int count = (int)(b.Imm & (w ? 63 : 31));
            if (count == 0) { Push(a); return; }
            var dst = Destination(ref a);
            _a.ShiftImm(sh, dst, count, w);
            Push(Val.InReg(type, dst));
            return;
        }
        // A count in cl
        if (!(b.Kind == K.Reg && b.Gpr == Reg.Rcx))
        {
            if (a.Kind == K.Reg && a.Gpr == Reg.Rcx)
            {
                var moved = AllocGpr(Reg.Rcx);
                _a.Mov(moved, Reg.Rcx);
                _gprOwner[(int)Reg.Rcx] = Free;
                a.R = (int)moved;
            }
            Evict(Reg.Rcx);
            var bo = Operand(b);
            if (bo.IsReg) _a.Mov(Reg.Rcx, bo.R, false);
            else if (bo.IsMem) _a.Load(Reg.Rcx, bo.M, 4);
            Release(b);
            _gprOwner[(int)Reg.Rcx] = Temp;
            b = Val.InReg(ValType.I32, Reg.Rcx);
        }
        var d = Destination(ref a, Reg.Rcx);
        _a.ShiftCl(sh, d, w);
        Release(b);
        Push(Val.InReg(type, d));
    }

    private void EmitDivRem(ref Val a, ref Val b, ValType type, bool signed, bool rem)
    {
        bool w = Wide(type);
        // The divisor in a register other than rax and rdx, the dividend in rax
        if (b.IsConst && b.Imm == 0)
        {
            _a.Jmp(TrapLabel(NativeRuntime.TrapDivideByZero));
            Release(a);
            Push(Val.Constant(type, 0));
            return;
        }
        // Make rax and rdx free, keeping the operands out of them
        Reg div;
        {
            var copy = b;
            if (copy.Kind == K.Reg && copy.Gpr is not Reg.Rax and not Reg.Rdx) div = copy.Gpr;
            else
            {
                div = AllocGpr(Reg.Rax);
                if (div == Reg.Rdx) { var other = AllocGpr(Reg.Rax); _gprOwner[(int)div] = Free; div = other; }
                var o = Operand(copy.Kind == K.Flags ? default : copy);
                if (o.IsImm) _a.MovImm(div, w ? o.Imm : (uint)o.Imm);
                else if (o.IsReg) _a.Mov(div, o.R, w);
                else _a.Load(div, o.M, w ? 8 : 4);
                Release(b);
            }
        }
        Uncache(Reg.Rax);
        Uncache(Reg.Rdx);
        if (!(a.Kind == K.Reg && a.Gpr == Reg.Rax))
        {
            if (_gprOwner[(int)Reg.Rax] >= 0) Evict(Reg.Rax);
            var o = Operand(a);
            if (o.IsImm) _a.MovImm(Reg.Rax, w ? o.Imm : (uint)o.Imm);
            else if (o.IsReg) _a.Mov(Reg.Rax, o.R, w);
            else _a.Load(Reg.Rax, o.M, w ? 8 : 4);
            Release(a);
            _gprOwner[(int)Reg.Rax] = Temp;
        }
        if (_gprOwner[(int)Reg.Rdx] >= 0) Evict(Reg.Rdx);
        _gprOwner[(int)Reg.Rdx] = Temp;

        var t = signed && !rem ? AllocGpr() : Reg.None; // before the branches: an allocation may spill
        _a.Test(div, div, w);
        _a.Jcc(Cond.E, TrapLabel(NativeRuntime.TrapDivideByZero));
        var done = new Label();
        if (signed)
        {
            // INT_MIN / -1 overflows (a trap), INT_MIN % -1 is 0
            var normal = new Label();
            _a.OpImm(Alu.Cmp, div, -1, w);
            _a.Jcc(Cond.NE, normal);
            if (rem)
            {
                _a.MovImm(Reg.Rdx, 0);
                _a.Jmp(done);
            }
            else
            {
                _a.MovImm(t, w ? long.MinValue : int.MinValue);
                _a.Op(Alu.Cmp, Reg.Rax, t, w);
                _a.Jcc(Cond.E, TrapLabel(NativeRuntime.TrapOverflow));
            }
            _a.Bind(normal);
            _a.SignExtendRax(w);
        }
        else _a.MovImm(Reg.Rdx, 0);
        _a.Div(div, signed, w);
        _a.Bind(done);
        if (t != Reg.None) _gprOwner[(int)t] = Free;
        _gprOwner[(int)div] = Free;
        var result = rem ? Reg.Rdx : Reg.Rax;
        _gprOwner[(int)(rem ? Reg.Rax : Reg.Rdx)] = Free;
        Push(Val.InReg(type, result));
    }

    // ---- Conversions between integers (the float ones are in X64Compiler.Float) ----

    private void EmitConversion(ushort op)
    {
        switch (op)
        {
            case 0xA7: // i32.wrap_i64
                {
                    var v = Pop();
                    if (v.IsConst) Push(Val.Constant(ValType.I32, (int)v.Imm));
                    else if (v.Kind == K.Local && v.R < _nParams && _view[v.R] >= 0 && _localReg[_view[v.R]] != Reg.None) Push(Val.OfLocal(ValType.I32, _view[v.R]));
                    else if (v.Kind is K.Reg or K.Local)
                    {
                        v.Type = ValType.I32;
                        v.Dirty = true;
                        Push(v);
                    }
                    else
                    {
                        v.Type = ValType.I32;
                        Push(v);
                    }
                    break;
                }
            case 0xAC: // i64.extend_i32_s
                EmitSignExtend(ValType.I32, ValType.I64, 4);
                break;
            case 0xAD: // i64.extend_i32_u
                {
                    var v = Pop();
                    if (v.IsConst) Push(Val.Constant(ValType.I64, (uint)v.Imm));
                    else if (v.Kind == K.Reg)
                    {
                        if (v.Dirty) _a.Mov(v.Gpr, v.Gpr, w: false);
                        Push(Val.InReg(ValType.I64, v.Gpr));
                    }
                    else if (v.Kind == K.Local && !v.Dirty && _localReg[v.R] != Reg.None)
                    {
                        // An i32 local (or a view) in a register is clean: read it as an i64
                        var r = AllocGpr();
                        _a.Mov(r, _localReg[v.R], w: false);
                        Push(Val.InReg(ValType.I64, r));
                    }
                    else
                    {
                        var r = ToReg(ref v);
                        Push(Val.InReg(ValType.I64, r));
                    }
                    break;
                }
            case 0xC0: EmitSignExtend(ValType.I32, ValType.I32, 1); break;
            case 0xC1: EmitSignExtend(ValType.I32, ValType.I32, 2); break;
            case 0xC2: EmitSignExtend(ValType.I64, ValType.I64, 1); break;
            case 0xC3: EmitSignExtend(ValType.I64, ValType.I64, 2); break;
            case 0xC4: EmitSignExtend(ValType.I64, ValType.I64, 4); break;
            default:
                EmitFloatConversion(op);
                break;
        }
    }

    private void EmitSignExtend(ValType from, ValType to, int size)
    {
        var v = Pop();
        bool w = Wide(to);
        if (v.IsConst)
        {
            long x = size switch { 1 => (sbyte)v.Imm, 2 => (short)v.Imm, _ => (int)v.Imm };
            Push(Val.Constant(to, w ? x : (int)x));
            return;
        }
        var src = ReadReg(ref v);
        var dst = IsScratch(v, _gprOwner) ? v.Gpr : AllocGpr();
        if (size == 4) _a.Movsxd(dst, src);
        else _a.Extend(dst, src, size, signed: true, w);
        if (dst != src) Release(v);
        Push(Val.InReg(to, dst));
    }
}
