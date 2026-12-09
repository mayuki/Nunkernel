using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Fc = Nunkernel.GuestCpu.Translator.Fc;

namespace Nunkernel.GuestCpu;

/// <summary>
/// AArch64 to CIL, which the runtime's own JIT (RyuJIT) compiles: the engine as it is (its code by page, TLBs,
/// slots, jump cache, the run loop and its ways out), with a block made as a method instead of as machine code
/// (<see cref="CpuEngineOptions.Backend"/>, <c>NUNKERNEL_CPU_BACKEND=il</c>). A block is a <see cref="DynamicMethod"/>
/// <c>int Block(byte* regs, byte* state, long budget)</c>; blocks go on into each other by tail calls through a cell
/// that the engine fills when it links them, which the JIT makes jumps; the method returns why it left generated
/// code, as the machine code's ways out do.
/// </summary>
/// <remarks>
/// Guest registers are locals of the method: each is loaded from the register file where the block first reads it
/// and stored back on every way out of the block where the block has changed it. NZCV is the operands of the
/// instruction that set it, kept in locals, so that a compare and the branch on it are a compare and a branch of
/// the host; it is stored (as four bits, N to V) only on ways out to code that may read it. The block's method
/// calls nothing: a call anywhere in it would have the JIT save registers on every entry. So a TLB miss, as in the
/// machine code, leaves the block, and the engine goes on at the instruction, with a block made from there.
/// </remarks>
internal sealed unsafe partial class IlTranslator
{
    private static readonly Type[] s_sig = [typeof(byte*), typeof(byte*), typeof(long)];
    // (A dynamic method's handle, for its function pointer: the runtime's own, which it does not make public)
    private static readonly Func<DynamicMethod, RuntimeMethodHandle>? s_handle = typeof(DynamicMethod)
        .GetMethod("GetMethodDescriptor", BindingFlags.NonPublic | BindingFlags.Instance)?.CreateDelegate<Func<DynamicMethod, RuntimeMethodHandle>>();

    /// <summary>Whether the runtime gives what blocks made as CIL need (a dynamic method's function pointer).</summary>
    public static bool Available => s_handle is not null;

    // struct kw_regs, from its start (the native code works 128 bytes into it)
    private const int RPc = 256, RFpcr = 268, RFpsr = 272, RTpidr = 280, RV = 288;

    private readonly CpuEngine _e;
    private readonly CpuEngineOptions _opt;
    private readonly Translator _native; // what an instruction does to NZCV and to control: its classification
    private readonly bool _soft, _shared;
    private readonly Dictionary<ulong, bool> _live = [];
    private readonly List<uint> _deps = [];

    // The block being made
    private ILGenerator il = null!;
    private readonly uint[] _insn = new uint[128];
    private int _count;
    private ulong _pc0;
    private byte* _source;
    private CpuEngine.PageCode _page = null!;
    private bool _bounce;
    private int _index;  // of the instruction being emitted
    private ulong _pc;   // and its pc

    private readonly LocalBuilder?[] _x = new LocalBuilder?[32];
    private readonly byte[] _st = new byte[32]; // by guest register: 0 not loaded, 1 loaded, 2 changed
    private FK _fk;
    private bool _f64;
    private LocalBuilder? _fa, _fb, _fr, _fv;
    private readonly List<(Label Label, Action Body, byte[] Loaded)> _cold = [];
    private readonly List<nint> _selfCells = [];
    private readonly List<(nint Cell, CpuEngine.Block Target)> _linked = [];
    private LocalBuilder? _t0, _t1, _t2, _ea, _h, _te, _ti;
    private bool _fused;  // the instruction's code is that of the next one too (RBIT and CLZ)
    // A block that jumps to its own start is a loop of the method: the registers it reads are loaded ahead of it
    private bool _loop;
    private uint _preload;
    private Label _loopHead, _loopStop;

    public long IlBytes, JitTicks, EmitTicks;

    /// <summary>Where NZCV is now: stored (four bits in the engine's state), a value in a local, or the operands of what set it.</summary>
    private enum FK : byte { Stored, Value, Sub, Add, Logic }

    private readonly record struct Snap(uint Dirty, FK Flags, bool F64, int Retired);

    public IlTranslator(CpuEngine e, Translator native)
    {
        _e = e; _opt = e.Opt; _native = native; _soft = !e.Opt.FixedOffset; _shared = e.Opt.Peers is not null;
    }

    // ---- IL ----

    private void E(OpCode o) => il.Emit(o);
    private void E(OpCode o, Label l) => il.Emit(o, l);
    private void Ld(LocalBuilder l) => il.Emit(OpCodes.Ldloc, l);
    private void St(LocalBuilder l) => il.Emit(OpCodes.Stloc, l);
    private void I4(int v) => il.Emit(OpCodes.Ldc_I4, v);
    private void I8(long v) => il.Emit(OpCodes.Ldc_I8, v);
    private void Ptr(nint p) { il.Emit(OpCodes.Ldc_I8, (long)p); E(OpCodes.Conv_I); }
    private void RAddr(int off) { E(OpCodes.Ldarg_0); if (off != 0) { I4(off); E(OpCodes.Add); } }
    private void SAddr(int off) { E(OpCodes.Ldarg_1); if (off != 0) { I4(off); E(OpCodes.Add); } }
    private LocalBuilder U8() => il.DeclareLocal(typeof(ulong));
    private LocalBuilder T0 => _t0 ??= U8();
    private LocalBuilder T1 => _t1 ??= U8();
    private LocalBuilder T2 => _t2 ??= U8();
    private LocalBuilder Ea => _ea ??= U8();
    private LocalBuilder H => _h ??= il.DeclareLocal(typeof(nint));
    private LocalBuilder Te => _te ??= il.DeclareLocal(typeof(nint));
    private LocalBuilder Ti => _ti ??= il.DeclareLocal(typeof(int));

    /// <summary>
    /// Code for what rarely runs, after the block's own: a label to branch to. It is emitted with the registers'
    /// locals as they are here, where the branch is (a register that the block loads later is loaded anew there).
    /// </summary>
    private Label Cold(Action body)
    {
        Label l = il.DefineLabel();
        _cold.Add((l, body, _st.ToArray()));
        return l;
    }

    private void TailCall()
    {
        il.Emit(OpCodes.Tailcall);
        il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, typeof(int), s_sig, null);
        E(OpCodes.Ret);
    }

    // ---- guest registers: locals of the method ----

    private void Use(int g)
    {
        if (_st[g] != 0) return;
        _x[g] ??= U8();
        if (_loop)
        {
            // Loaded ahead of the loop, once (see Translate)
            _preload |= 1u << g;
            _st[g] = 1;
            return;
        }
        RAddr(g * 8); E(OpCodes.Ldind_I8); St(_x[g]!);
        _st[g] = 1;
    }

    /// <summary>Pushes Xg (31: XZR, or SP where sp says so) as 64 bits.</summary>
    private void LdX(int g, bool sp = false)
    {
        if (g == 31 && !sp) { I8(0); return; }
        Use(g);
        Ld(_x[g]!);
    }

    /// <summary>Pushes Wg (31: WZR) as 32 bits.</summary>
    private void LdW(int g, bool sp = false) { LdX(g, sp); E(OpCodes.Conv_U4); }

    /// <summary>Pushes the register at the width of the instruction (sf: 64 bits), as 64 bits with the upper half clear for 32.</summary>
    private void LdR(int g, bool sf, bool sp = false)
    {
        LdX(g, sp);
        if (!sf) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
    }

    /// <summary>Pops 64 bits into Xg (31: discarded, or SP).</summary>
    private void StX(int g, bool sp = false)
    {
        if (g == 31 && !sp) { E(OpCodes.Pop); return; }
        _x[g] ??= U8();
        St(_x[g]!);
        if (s_writeBack) { _st[g] = 2; return; }
        // Stored at once: no way out has a register to store then, and the local is free after its last read
        RAddr(g * 8); Ld(_x[g]!); E(OpCodes.Stind_I8);
        _st[g] = 1;
    }

    // (diagnostics: IL_WRITEBACK=1 stores a block's registers on its ways out instead, as many as it changed)
    private static readonly bool s_writeBack = Environment.GetEnvironmentVariable("IL_WRITEBACK") == "1";
    // (diagnostics: IL_NOLOOP=1 has a block's jump to its own start go out and in again, as any other)
    private static readonly bool s_noLoop = Environment.GetEnvironmentVariable("IL_NOLOOP") == "1";
    // (diagnostics: IL_NOCALLS=1 has guest calls and returns be jumps, through cells and the jump cache)
    private static readonly bool s_noCalls = Environment.GetEnvironmentVariable("IL_NOCALLS") == "1";

    /// <summary>Pops a result into Xg: for a 32-bit instruction the low half, the upper cleared.</summary>
    private void StR(int g, bool sf, bool sp = false)
    {
        if (!sf) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
        StX(g, sp);
    }

    private uint Dirty()
    {
        uint m = 0;
        for (int g = 0; g < 32; g++) if (_st[g] == 2) m |= 1u << g;
        return m;
    }

    /// <summary>The state of the block's code here, for a way out with so many of its instructions retired (from its start).</summary>
    private Snap Now(int retired) => new(Dirty(), _fk, _f64, retired - _retiredBase);

    // The instructions before a call that has returned, whose budget the callee's code has charged already
    private int _retiredBase;

    private void WriteBack(uint dirty)
    {
        for (int g = 0; dirty != 0; g++, dirty >>= 1)
            if ((dirty & 1) != 0) { RAddr(g * 8); Ld(_x[g]!); E(OpCodes.Stind_I8); }
    }

    private void SetPc(ulong pc) { RAddr(RPc); I8((long)pc); E(OpCodes.Stind_I8); }

    private void SetBudget(int retired)
    {
        SAddr(CpuEngine.SBudget);
        E(OpCodes.Ldarg_2);
        if (retired != 0) { I8(retired); E(OpCodes.Sub); }
        E(OpCodes.Stind_I8);
    }

    /// <summary>A way out of the block: the registers it changed stored, NZCV where something may read it, pc, the budget left, the reason.</summary>
    private void Exit(int reason, ulong pc, Snap snap, bool flagsLive = true, int? info = null)
    {
        WriteBack(snap.Dirty);
        if (flagsLive && snap.Flags != FK.Stored) StoreFlags(snap.Flags, snap.F64);
        SetPc(pc);
        SetBudget(snap.Retired);
        if (info is int i) { SAddr(CpuEngine.SInfo); I4(i); E(OpCodes.Stind_I4); }
        I4(reason);
        E(OpCodes.Ret);
    }

    /// <summary>The instruction being emitted is the interpreter's (nothing of it has happened): a branch here leaves for it.</summary>
    private Label HandBack()
    {
        Snap snap = Now(_index);
        ulong pc = _pc;
        bool flagsLive = snap.Flags != FK.Stored && FlagsLiveAt(pc);
        return Cold(() => Exit(CpuEngine.ExitHandBack, pc, snap, flagsLive, info: 0));
    }

    // ---- NZCV ----

    private LocalBuilder Fa => _fa ??= U8();
    private LocalBuilder Fb => _fb ??= U8();
    private LocalBuilder Fr => _fr ??= U8();
    private LocalBuilder Fv => _fv ??= il.DeclareLocal(typeof(int));

    // A condition by NZCV as four bits: bit v of the mask is whether it holds for v = N<<3 | Z<<2 | C<<1 | V.
    private static readonly int[] s_condMask = MakeCondMasks();

    private static int[] MakeCondMasks()
    {
        var masks = new int[16];
        for (int cond = 0; cond < 16; cond++)
            for (int v = 0; v < 16; v++)
            {
                bool n = (v & 8) != 0, z = (v & 4) != 0, c = (v & 2) != 0, o = (v & 1) != 0;
                bool r = (cond >> 1) switch
                {
                    0 => z, 1 => c, 2 => n, 3 => o, 4 => c && !z, 5 => n == o, 6 => !z && n == o, _ => true,
                };
                if ((cond & 1) != 0 && cond != 15) r = !r;
                if (r) masks[cond] |= 1 << v;
            }
        return masks;
    }

    /// <summary>Pushes a flag operand at the width of the instruction that set NZCV: 64 bits, or 32 (signed or not).</summary>
    private void LdF(LocalBuilder l, bool f64, bool signed = false)
    {
        Ld(l);
        if (!f64) E(signed ? OpCodes.Conv_I4 : OpCodes.Conv_U4);
    }

    private void Zero(bool f64) { if (f64) I8(0); else I4(0); }

    /// <summary>Pushes the sign bit of the value on the stack (at the width) as a 32-bit 0 or 1.</summary>
    private void SignBit(bool f64)
    {
        I4(f64 ? 63 : 31);
        E(OpCodes.Shr_Un);
        if (f64) E(OpCodes.Conv_I4);
    }

    /// <summary>Pushes NZCV as four bits (N to V), from wherever it is.</summary>
    private void PushNzcv(FK k, bool f64)
    {
        switch (k)
        {
            case FK.Stored:
                SAddr(CpuEngine.SFlags); E(OpCodes.Ldind_U4);
                return;
            case FK.Value:
                Ld(Fv);
                return;
            case FK.Logic:
                LdF(Fr, f64); SignBit(f64); I4(3); E(OpCodes.Shl);
                LdF(Fr, f64); Zero(f64); E(OpCodes.Ceq); I4(2); E(OpCodes.Shl); E(OpCodes.Or);
                return;
            case FK.Sub:
                LdF(Fa, f64); LdF(Fb, f64); E(OpCodes.Sub); SignBit(f64); I4(3); E(OpCodes.Shl);
                LdF(Fa, f64); LdF(Fb, f64); E(OpCodes.Ceq); I4(2); E(OpCodes.Shl); E(OpCodes.Or);
                LdF(Fa, f64); LdF(Fb, f64); E(OpCodes.Clt_Un); I4(1); E(OpCodes.Xor); I4(1); E(OpCodes.Shl); E(OpCodes.Or);
                LdF(Fa, f64); LdF(Fb, f64); E(OpCodes.Xor); LdF(Fa, f64); LdF(Fa, f64); LdF(Fb, f64); E(OpCodes.Sub); E(OpCodes.Xor); E(OpCodes.And);
                SignBit(f64); E(OpCodes.Or);
                return;
            case FK.Add:
                LdF(Fr, f64); SignBit(f64); I4(3); E(OpCodes.Shl);
                LdF(Fr, f64); Zero(f64); E(OpCodes.Ceq); I4(2); E(OpCodes.Shl); E(OpCodes.Or);
                LdF(Fr, f64); LdF(Fa, f64); E(OpCodes.Clt_Un); I4(1); E(OpCodes.Shl); E(OpCodes.Or);
                LdF(Fa, f64); LdF(Fr, f64); E(OpCodes.Xor); LdF(Fb, f64); LdF(Fr, f64); E(OpCodes.Xor); E(OpCodes.And);
                SignBit(f64); E(OpCodes.Or);
                return;
        }
    }

    private void StoreFlags(FK k, bool f64)
    {
        if (k == FK.Stored) return;
        SAddr(CpuEngine.SFlags); PushNzcv(k, f64); E(OpCodes.Stind_I4);
    }

    /// <summary>NZCV from here on is the value in <see cref="Fv"/> (computed now from wherever it is).</summary>
    private void FlagsToValue()
    {
        if (_fk == FK.Value) return;
        PushNzcv(_fk, _f64); St(Fv);
        _fk = FK.Value;
    }

    private enum Cmp { Eq, Ne, LtS, GeS, GtS, LeS, LtU, GeU, GtU, LeU }

    /// <summary>Compares the two values on the stack: a branch to the label when it holds, or (no label) 0 or 1 pushed.</summary>
    private void Compare(Cmp c, Label? target)
    {
        if (target is Label t)
        {
            E(c switch
            {
                Cmp.Eq => OpCodes.Beq, Cmp.Ne => OpCodes.Bne_Un, Cmp.LtS => OpCodes.Blt, Cmp.GeS => OpCodes.Bge, Cmp.GtS => OpCodes.Bgt,
                Cmp.LeS => OpCodes.Ble, Cmp.LtU => OpCodes.Blt_Un, Cmp.GeU => OpCodes.Bge_Un, Cmp.GtU => OpCodes.Bgt_Un, _ => OpCodes.Ble_Un,
            }, t);
            return;
        }
        switch (c)
        {
            case Cmp.Eq: E(OpCodes.Ceq); break;
            case Cmp.Ne: E(OpCodes.Ceq); I4(0); E(OpCodes.Ceq); break;
            case Cmp.LtS: E(OpCodes.Clt); break;
            case Cmp.GeS: E(OpCodes.Clt); I4(0); E(OpCodes.Ceq); break;
            case Cmp.GtS: E(OpCodes.Cgt); break;
            case Cmp.LeS: E(OpCodes.Cgt); I4(0); E(OpCodes.Ceq); break;
            case Cmp.LtU: E(OpCodes.Clt_Un); break;
            case Cmp.GeU: E(OpCodes.Clt_Un); I4(0); E(OpCodes.Ceq); break;
            case Cmp.GtU: E(OpCodes.Cgt_Un); break;
            case Cmp.LeU: E(OpCodes.Cgt_Un); I4(0); E(OpCodes.Ceq); break;
        }
    }

    private void Constant(bool holds, Label? target)
    {
        if (target is Label t) { if (holds) E(OpCodes.Br, t); }
        else I4(holds ? 1 : 0);
    }

    /// <summary>
    /// An A64 condition on NZCV as the block has it here: a branch to the label when it holds, or (no label) 0 or 1
    /// pushed. After a compare that is a compare of its operands.
    /// </summary>
    private void Cond(int cond, Label? target)
    {
        if (cond >= 14) { Constant(true, target); return; }
        bool f = _f64;
        switch (_fk)
        {
            case FK.Sub:
                switch (cond)
                {
                    case 0: LdF(Fa, f); LdF(Fb, f); Compare(Cmp.Eq, target); return;
                    case 1: LdF(Fa, f); LdF(Fb, f); Compare(Cmp.Ne, target); return;
                    case 2: LdF(Fa, f); LdF(Fb, f); Compare(Cmp.GeU, target); return;
                    case 3: LdF(Fa, f); LdF(Fb, f); Compare(Cmp.LtU, target); return;
                    case 4 or 5: LdF(Fa, f, true); LdF(Fb, f, true); E(OpCodes.Sub); Zero(f); Compare(cond == 4 ? Cmp.LtS : Cmp.GeS, target); return;
                    case 6 or 7:
                        LdF(Fa, f, true); LdF(Fb, f, true); E(OpCodes.Xor); LdF(Fa, f, true); LdF(Fa, f, true); LdF(Fb, f, true); E(OpCodes.Sub); E(OpCodes.Xor); E(OpCodes.And);
                        Zero(f); Compare(cond == 6 ? Cmp.LtS : Cmp.GeS, target);
                        return;
                    case 8: LdF(Fa, f); LdF(Fb, f); Compare(Cmp.GtU, target); return;
                    case 9: LdF(Fa, f); LdF(Fb, f); Compare(Cmp.LeU, target); return;
                    case 10: LdF(Fa, f, true); LdF(Fb, f, true); Compare(Cmp.GeS, target); return;
                    case 11: LdF(Fa, f, true); LdF(Fb, f, true); Compare(Cmp.LtS, target); return;
                    case 12: LdF(Fa, f, true); LdF(Fb, f, true); Compare(Cmp.GtS, target); return;
                    case 13: LdF(Fa, f, true); LdF(Fb, f, true); Compare(Cmp.LeS, target); return;
                }
                break;
            case FK.Add:
                switch (cond)
                {
                    case 0 or 1: LdF(Fr, f); Zero(f); Compare(cond == 0 ? Cmp.Eq : Cmp.Ne, target); return;
                    case 2 or 3: LdF(Fr, f); LdF(Fa, f); Compare(cond == 2 ? Cmp.LtU : Cmp.GeU, target); return;
                    case 4 or 5: LdF(Fr, f, true); Zero(f); Compare(cond == 4 ? Cmp.LtS : Cmp.GeS, target); return;
                    case 6 or 7:
                        LdF(Fa, f, true); LdF(Fr, f, true); E(OpCodes.Xor); LdF(Fb, f, true); LdF(Fr, f, true); E(OpCodes.Xor); E(OpCodes.And);
                        Zero(f); Compare(cond == 6 ? Cmp.LtS : Cmp.GeS, target);
                        return;
                }
                break;
            case FK.Logic:
                switch (cond)
                {
                    case 0 or 1: LdF(Fr, f); Zero(f); Compare(cond == 0 ? Cmp.Eq : Cmp.Ne, target); return;
                    case 2 or 6 or 8: Constant(false, target); return;
                    case 3 or 7 or 9: Constant(true, target); return;
                    case 4 or 11: LdF(Fr, f, true); Zero(f); Compare(Cmp.LtS, target); return;
                    case 5 or 10: LdF(Fr, f, true); Zero(f); Compare(Cmp.GeS, target); return;
                    case 12: LdF(Fr, f, true); Zero(f); Compare(Cmp.GtS, target); return;
                    case 13: LdF(Fr, f, true); Zero(f); Compare(Cmp.LeS, target); return;
                }
                break;
        }
        // From the four bits
        I4(s_condMask[cond]); PushNzcv(_fk, f); E(OpCodes.Shr); I4(1); E(OpCodes.And);
        if (target is Label l) E(OpCodes.Brtrue, l);
    }

    // ---- the block ----

    /// <summary>An instruction of the block's page; elsewhere 0, which no reader takes for more than "unknown".</summary>
    private uint Word(ulong pc)
    {
        if (pc >> 12 != _pc0 >> 12) return 0;
        uint w = *(uint*)(_source + (pc & 0xFFF));
        if (pc < _pc0 || pc >= _pc0 + (ulong)_count * 4) { _deps.Add((uint)(pc & 0xFFF)); _deps.Add(w); }
        return w;
    }

    /// <summary>Whether NZCV as it is on arrival at pc can be read before something sets it (the machine code's look-ahead).</summary>
    private bool FlagsLiveAt(ulong pc, int depth = 0)
    {
        if (_opt.AlwaysSaveFlags) return true;
        if (depth == 0 && _live.TryGetValue(pc, out bool known)) return known;
        bool live = Scan(pc, depth);
        if (depth == 0) _live[pc] = live;
        return live;

        bool Scan(ulong p, int d)
        {
            for (int k = 0; k < 24; k++, p += 4)
            {
                uint w = Word(p);
                Fc c = _native.ClassOf(w);
                if ((c & Fc.Reads) != 0) return true;
                if ((c & Fc.Sets) != 0) return false;
                if ((c & Fc.Unknown) != 0) return true;
                if ((c & Fc.End) != 0) return !_opt.AbiFlags || (w & 0xFFE0001F) == 0xD4000001;
                if ((c & Fc.Jump) != 0)
                {
                    if (_opt.AbiFlags && (w >> 31) != 0) return false; // BL
                    p = Translator.TargetOf(p, w) - 4;
                    continue;
                }
                if ((c & Fc.CondBr) != 0)
                {
                    if (d >= 3) return true;
                    if (FlagsLiveAt(Translator.TargetOf(p, w), d + 1)) return true;
                }
            }
            return true;
        }
    }

    /// <summary>What an instruction is to the block: Unknown where this translator has none for it.</summary>
    private Fc Classify(uint w)
    {
        Fc c = _native.ClassOf(w);
        if ((c & Fc.Unknown) != 0 || !Insn(w, emit: false)) return Fc.Unknown;
        return c;
    }

    public bool Supported(uint w) => (Classify(w) & Fc.Unknown) == 0;

    /// <summary>The JIT's compile of a block's method: its code. Any thread.</summary>
    public nint Compile(DynamicMethod dm)
    {
        long t = Stopwatch.GetTimestamp();
        RuntimeMethodHandle handle = s_handle!(dm);
        RuntimeHelpers.PrepareMethod(handle);
        nint entry = handle.GetFunctionPointer();
        Interlocked.Add(ref JitTicks, Stopwatch.GetTimestamp() - t);
        return entry;
    }

    /// <summary>
    /// Makes the block that starts at pc from the page's words: its method, compiled, or, when its first
    /// instruction has no translation, how many instructions in a row are the interpreter's.
    /// </summary>
    /// <param name="compile">
    /// Compile the method now; false: the block is pending (<see cref="CpuEngine.Block.Pending"/>), to be compiled by
    /// <see cref="Compile"/>, on any thread.
    /// </param>
    public CpuEngine.Block Translate(ulong pc, CpuEngine.PageCode page, CpuEngine.Form form, bool compile = true)
    {
        long t0 = Stopwatch.GetTimestamp();
        _pc0 = pc; _page = page; _source = page.Source; _bounce = form == CpuEngine.Form.Bounced;
        int most = _bounce ? 1 : Math.Min(_opt.MaxBlock, _insn.Length);
        _count = 0;
        _deps.Clear(); _live.Clear();
        _calls = !s_writeBack && !s_noCalls && !_opt.NoChain && !_bounce;
        _retiredBase = 0;
        bool ended = false, unsupported = false;
        ulong pageEnd = (pc | 0xFFF) + 1;
        for (ulong p = pc; p < pageEnd && _count < most; p += 4)
        {
            uint w = *(uint*)(_source + (p & 0xFFF));
            Fc c = Classify(w);
            if ((c & Fc.Unknown) != 0) { unsupported = true; break; }
            _insn[_count++] = w;
            if ((c & (Fc.Jump | Fc.End)) != 0) { ended = true; break; }
        }
        if (_count == 0)
        {
            int run = 1;
            for (ulong p = pc + 4; p < pageEnd && run < most; p += 4, run++)
            {
                uint w = *(uint*)(_source + (p & 0xFFF));
                if ((Classify(w) & Fc.Unknown) == 0 || Translator.HostSees(w)) break;
            }
            return new CpuEngine.Block
            {
                InterpCount = run, FirstWord = *(uint*)(_source + (pc & 0xFFF)),
                SourceAt = _e.ArenaAdd(new ReadOnlySpan<uint>(_source + (pc & 0xFFF), run)),
            };
        }

        var dm = new DynamicMethod($"b_{pc:x}", typeof(int), s_sig, typeof(IlTranslator).Module, skipVisibility: true);
        il = dm.GetILGenerator(256 + _count * 64);
        Array.Clear(_x); Array.Clear(_st);
        _fa = _fb = _fr = _fv = null; _t0 = _t1 = _t2 = _ea = _h = _te = _ti = _h2 = _ea2 = null;
        _fk = FK.Stored; _f64 = true;
        _cold.Clear(); _selfCells.Clear(); _linked.Clear();

        // Entry: the budget covers the whole block (and no interrupt is pending, nor anything from another CPU)
        Label stop = Cold(() => Exit(CpuEngine.ExitBudget, pc, new Snap(0, FK.Stored, true, 0)));
        StopUnless(stop);
        _loop = !s_writeBack && !s_noLoop && !_opt.NoChain && !_bounce && JumpsTo(pc) && !HasCalls();
        _preload = 0;
        Label preload = default;
        if (_loop)
        {
            // Entry, the registers loaded (at the method's end, where the loop's body has said which), the loop
            preload = il.DefineLabel();
            _loopHead = il.DefineLabel();
            _loopStop = stop;
            E(OpCodes.Br, preload);
            il.MarkLabel(_loopHead);
        }

        for (int i = 0; i < _count; i++)
        {
            _index = i;
            _pc = pc + (ulong)i * 4;
            if (!Insn(_insn[i], emit: true)) throw new InvalidOperationException($"the IL translator took {_insn[i]:x8} and has no code for it");
            if (_fused) { _fused = false; i++; }
        }
        if (!ended)
        {
            ulong next = pc + (ulong)_count * 4;
            if (unsupported) Exit(CpuEngine.ExitUnsupported, next, Now(_count));
            else if (_bounce) Exit(CpuEngine.ExitBounce, next, Now(_count));
            else Jump(next, Now(_count));
        }
        for (int k = 0; k < _cold.Count; k++)
        {
            il.MarkLabel(_cold[k].Label);
            _cold[k].Loaded.CopyTo(_st, 0);
            _cold[k].Body();
        }
        if (_loop)
        {
            il.MarkLabel(preload);
            for (int g = 0; g < 32; g++)
                if ((_preload >> g & 1) != 0) { RAddr(g * 8); E(OpCodes.Ldind_I8); St(_x[g]!); }
            E(OpCodes.Br, _loopHead);
            _loop = false;
        }
        IlBytes += il.ILOffset;
        EmitTicks += Stopwatch.GetTimestamp() - t0;

        var block = new CpuEngine.Block { Count = _count, FirstWord = _insn[0], Method = dm };
        if (compile)
        {
            nint entry = block.Entry = Compile(dm);
            foreach (nint cell in _selfCells) { *(nint*)cell = entry; (block.Incoming ??= []).Add(cell); }
        }
        else
        {
            block.Pending = true;
            block.InterpCount = _count; // (what the interpreter runs from its start meanwhile)
            if (_selfCells.Count != 0) block.SelfCells = [.. _selfCells];
        }
        foreach (var (cell, target) in _linked) (target.Incoming ??= []).Add(cell);
        block.SourceAt = _e.ArenaAdd(_insn.AsSpan(0, _count));
        block.DepsCount = _deps.Count / 2;
        block.DepsAt = _e.ArenaAdd(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_deps));
        return block;
    }

    // ---- transfers ----

    /// <summary>
    /// To the block at a guest pc: through a cell that the engine fills when it links the jump (and, into another
    /// page, only while that page's slot holds the page it was linked for). Emitted where it is called.
    /// </summary>
    private void Jump(ulong target, Snap snap)
    {
        if (_loop && target == _pc0) { BackEdge(snap); return; }
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored && FlagsLiveAt(target)) StoreFlags(snap.Flags, snap.F64);
        bool across = target >> 12 != _pc0 >> 12;
        var (site, cell) = _e.NewIlSite(target, across);
        Label link = il.DefineLabel();
        if (!_opt.NoChain)
        {
            LocalBuilder fn = Linked(target, across, cell, link);
            E(OpCodes.Ldarg_0); E(OpCodes.Ldarg_1); E(OpCodes.Ldarg_2);
            if (snap.Retired != 0) { I8(snap.Retired); E(OpCodes.Sub); }
            Ld(fn);
            TailCall();
        }
        il.MarkLabel(link);
        LinkExit(site, target, snap.Retired);
    }

    /// <summary>
    /// The code at a jump's cell, in a local (with a branch to link where the cell is empty, or, into another page,
    /// where that page's slot holds another page than the cell was linked for). The cell is linked now where the
    /// target's block is there already.
    /// </summary>
    private LocalBuilder Linked(ulong target, bool across, nint cell, Label link)
    {
        if (across)
        {
            if (_e.BlockAcross(target, out uint pageId) is { } there)
            {
                *(uint*)(cell + 8) = pageId;
                *(nint*)cell = there.Entry;
                _linked.Add((cell, there));
            }
        }
        else if (target == _pc0) _selfCells.Add(cell);
        else if (_e.BlockInPage(_page, target) is { Entry: not 0 } here)
        {
            *(nint*)cell = here.Entry;
            _linked.Add((cell, here));
        }
        if (across)
        {
            SAddr(CpuEngine.SSlots + (int)((target >> 12) & (CpuEngine.SlotCount - 1)) * 4); E(OpCodes.Ldind_U4);
            Ptr(cell + 8); E(OpCodes.Ldind_U4);
            E(OpCodes.Bne_Un, link);
        }
        LocalBuilder fn = Te;
        Ptr(cell); E(OpCodes.Ldind_I); St(fn);
        Ld(fn); E(OpCodes.Brfalse, link);
        return fn;
    }

    /// <summary>The way out of a jump whose cell is not linked (yet): the site, for the engine to link it.</summary>
    private void LinkExit(int site, ulong target, int retired)
    {
        SAddr(CpuEngine.SInfo); I4(site); E(OpCodes.Stind_I4);
        SetPc(target);
        SetBudget(retired);
        I4(CpuEngine.ExitLink);
        E(OpCodes.Ret);
    }

    // ---- guest calls as calls of the host: its returns predicted ----
    //
    // BL and BLR call the target's block (not a tail call), with the return address pushed on a stack of the
    // engine's (CpuEngine.SRetStack); a RET to the address on top of it pops it and returns from the method. The
    // block that called goes on after the call, with every register read anew: a frame of the host is only "the
    // code from that pc on", so a return to whichever frame waits for that pc is right, and one to another
    // (longjmp) is a jump as before. With the stack full a call is a jump, as any; the engine empties it whenever
    // generated code comes back to it, which every frame does on the way.

    private bool _calls;

    private static bool IsCall(uint w) => (w & 0xFC000000) == 0x94000000 || (w & 0xFFFFFC1F) == 0xD63F0000;

    /// <summary>BL: the block at target called through the jump's cell.</summary>
    private void CallTo(ulong target, Snap snap, ulong ret)
    {
        if (snap.Flags != FK.Stored && FlagsLiveAt(target)) StoreFlags(snap.Flags, snap.F64);
        bool across = target >> 12 != _pc0 >> 12;
        var (site, cell) = _e.NewIlSite(target, across);
        Label link = il.DefineLabel(), plain = il.DefineLabel(), after = il.DefineLabel();
        LocalBuilder fn = Linked(target, across, cell, link);
        CallThrough(fn, snap.Retired, ret, plain, after);
        il.MarkLabel(plain);
        E(OpCodes.Ldarg_0); E(OpCodes.Ldarg_1); E(OpCodes.Ldarg_2);
        if (snap.Retired != 0) { I8(snap.Retired); E(OpCodes.Sub); }
        Ld(fn);
        TailCall();
        il.MarkLabel(link);
        LinkExit(site, target, snap.Retired);
        il.MarkLabel(after);
        AfterCall();
    }

    /// <summary>
    /// Back from a call: on into the block of the instruction behind it. (The block ends at the call, so that only
    /// its arguments live across it: going on in the same method would keep more of the host's registers busy, which
    /// every entry of the method then saves.)
    /// </summary>
    private void AfterCall()
    {
        _retiredBase = _index + 1;
        Array.Clear(_st);
        _fk = FK.Stored;
        _f64 = true;
        Jump(_pc + 4, Now(_index + 1));
    }

    /// <summary>BLR: the block at the pc in the local called, through the jump cache.</summary>
    private void CallIndirect(LocalBuilder target, Snap snap, ulong ret)
    {
        if (snap.Flags != FK.Stored) StoreFlags(snap.Flags, snap.F64);
        Label miss = il.DefineLabel(), plain = il.DefineLabel(), after = il.DefineLabel();
        LocalBuilder fn = Cached(target, miss);
        CallThrough(fn, snap.Retired, ret, plain, after);
        il.MarkLabel(plain);
        E(OpCodes.Ldarg_0); E(OpCodes.Ldarg_1); E(OpCodes.Ldarg_2);
        if (snap.Retired != 0) { I8(snap.Retired); E(OpCodes.Sub); }
        Ld(fn);
        TailCall();
        il.MarkLabel(miss);
        IndirectExit(target, snap.Retired);
        il.MarkLabel(after);
        AfterCall();
    }


    /// <summary>
    /// With room on the stack of returns: the return address pushed and the code at fn called. Back with a return,
    /// on at after (the budget as the callee left it); back with anything else, out with it.
    /// </summary>
    private void CallThrough(LocalBuilder fn, int retired, ulong ret, Label plain, Label after)
    {
        SAddr(CpuEngine.SRetDepth); E(OpCodes.Ldind_I4); St(Ti);
        Ld(Ti); I4(CpuEngine.RetDepth); E(OpCodes.Bge, plain);
        SAddr(CpuEngine.SRetStack); Ld(Ti); I4(3); E(OpCodes.Shl); E(OpCodes.Add); I8((long)ret); E(OpCodes.Stind_I8);
        SAddr(CpuEngine.SRetDepth); Ld(Ti); I4(1); E(OpCodes.Add); E(OpCodes.Stind_I4);
        E(OpCodes.Ldarg_0); E(OpCodes.Ldarg_1); E(OpCodes.Ldarg_2);
        if (retired != 0) { I8(retired); E(OpCodes.Sub); }
        Ld(fn);
        il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, typeof(int), s_sig, null);
        St(Ti);
        Ld(Ti); I4(CpuEngine.ExitReturn); E(OpCodes.Bne_Un, Cold(() => { Ld(Ti); E(OpCodes.Ret); }));
        SAddr(CpuEngine.SBudget); E(OpCodes.Ldind_I8); il.Emit(OpCodes.Starg_S, (byte)2);
        E(OpCodes.Br, after);
    }

    /// <summary>RET: a return from the method where the target is the return address on top of the stack, else a jump.</summary>
    private void Return(LocalBuilder target, Snap snap)
    {
        if (snap.Flags != FK.Stored) StoreFlags(snap.Flags, snap.F64);
        Label other = il.DefineLabel();
        SAddr(CpuEngine.SRetDepth); E(OpCodes.Ldind_I4); St(Ti);
        Ld(Ti); E(OpCodes.Brfalse, other);
        SAddr(CpuEngine.SRetStack); Ld(Ti); I4(1); E(OpCodes.Sub); I4(3); E(OpCodes.Shl); E(OpCodes.Add); E(OpCodes.Ldind_I8);
        Ld(target); E(OpCodes.Bne_Un, other);
        SAddr(CpuEngine.SRetDepth); Ld(Ti); I4(1); E(OpCodes.Sub); E(OpCodes.Stind_I4);
        RAddr(RPc); Ld(target); E(OpCodes.Stind_I8);
        SetBudget(snap.Retired);
        I4(CpuEngine.ExitReturn);
        E(OpCodes.Ret);
        il.MarkLabel(other);
        Indirect(target, snap with { Flags = FK.Stored });
    }

    /// <summary>A way out unless the budget covers the block (and no interrupt is pending, nor anything from another CPU).</summary>
    private void StopUnless(Label stop)
    {
        E(OpCodes.Ldarg_2); I8(_count); E(OpCodes.Blt, stop);
        if (_opt.PollInterrupts) { SAddr(CpuEngine.SIrq); E(OpCodes.Ldind_I); E(OpCodes.Ldind_U4); E(OpCodes.Brtrue, stop); }
        if (_shared) { SAddr(CpuEngine.SPoll); E(OpCodes.Ldind_I4); E(OpCodes.Brtrue, stop); }
    }

    private bool HasCalls()
    {
        if (!_calls) return false;
        for (int i = 0; i < _count; i++) if (IsCall(_insn[i])) return true;
        return false;
    }

    /// <summary>Whether a direct branch of the block leads to pc.</summary>
    private bool JumpsTo(ulong pc)
    {
        for (int i = 0; i < _count; i++)
        {
            uint w = _insn[i];
            bool direct = (w & 0x7C000000) == 0x14000000 || (w & 0xFF000010) == 0x54000000 || (w & 0x7E000000) is 0x34000000 or 0x36000000;
            if (direct && Translator.TargetOf(_pc0 + (ulong)i * 4, w) == pc) return true;
        }
        return false;
    }

    /// <summary>
    /// The jump of a loop block to its start: the budget charged with what ran, NZCV stored if what follows may read
    /// it (the loop starts with it stored), and on, as the block's entry does.
    /// </summary>
    private void BackEdge(Snap snap)
    {
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored && FlagsLiveAt(_pc0)) StoreFlags(snap.Flags, snap.F64);
        E(OpCodes.Ldarg_2); I8(snap.Retired); E(OpCodes.Sub); il.Emit(OpCodes.Starg_S, (byte)2);
        StopUnless(_loopStop);
        E(OpCodes.Br, _loopHead);
    }

    /// <summary>To the guest pc in the local: through the jump cache, if it has the pc and the pc's page is still the one it had.</summary>
    private void Indirect(LocalBuilder target, Snap snap)
    {
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored) StoreFlags(snap.Flags, snap.F64);
        Label miss = il.DefineLabel();
        if (!_opt.NoChain)
        {
            LocalBuilder fn = Cached(target, miss);
            E(OpCodes.Ldarg_0); E(OpCodes.Ldarg_1); E(OpCodes.Ldarg_2);
            if (snap.Retired != 0) { I8(snap.Retired); E(OpCodes.Sub); }
            Ld(fn);
            TailCall();
        }
        il.MarkLabel(miss);
        IndirectExit(target, snap.Retired);
    }

    /// <summary>The code for the guest pc in the local that the jump cache has, in a local; a branch to miss where it has none.</summary>
    private LocalBuilder Cached(LocalBuilder target, Label miss)
    {
        LocalBuilder e = Te;
        E(OpCodes.Ldarg_1); Ld(target); I4(2); E(OpCodes.Shr_Un); I8(CpuEngine.JcSize - 1); E(OpCodes.And); I4(5); E(OpCodes.Shl); E(OpCodes.Conv_I); E(OpCodes.Add);
        I4(CpuEngine.SJc); E(OpCodes.Add); St(e);
        Ld(e); E(OpCodes.Ldind_I8); Ld(target); E(OpCodes.Bne_Un, miss);
        E(OpCodes.Ldarg_1); Ld(target); I4(12); E(OpCodes.Shr_Un); I8(CpuEngine.SlotCount - 1); E(OpCodes.And); I4(2); E(OpCodes.Shl); E(OpCodes.Conv_I); E(OpCodes.Add);
        I4(CpuEngine.SSlots); E(OpCodes.Add); E(OpCodes.Ldind_U4);
        Ld(e); I4(16); E(OpCodes.Add); E(OpCodes.Ldind_U4);
        E(OpCodes.Bne_Un, miss);
        Ld(e); I4(8); E(OpCodes.Add); E(OpCodes.Ldind_I); St(e);
        return e;
    }

    private void IndirectExit(LocalBuilder target, int retired)
    {
        RAddr(RPc); Ld(target); E(OpCodes.Stind_I8);
        SetBudget(retired);
        I4(CpuEngine.ExitIndirect);
        E(OpCodes.Ret);
    }

    /// <summary>A conditional branch's side exit: the jump when the condition (branched on by the caller) holds.</summary>
    private Label SideExit(ulong target)
    {
        Snap snap = Now(_index + 1);
        return Cold(() => Jump(target, snap));
    }

    // ---- instructions ----

    private static long Sext(uint v, int bits) => (long)((ulong)v << (64 - bits)) >> (64 - bits);

    /// <summary>Whether there is a translation for the word; with emit, its code too.</summary>
    private bool Insn(uint w, bool emit)
    {
        uint op0 = (w >> 25) & 0xF;
        switch (op0)
        {
            case 8 or 9:
                switch ((w >> 23) & 7)
                {
                    case 0 or 1: return Adr(w, emit);
                    case 2: return AddSubImm(w, emit);
                    case 4: return LogicalImm(w, emit);
                    case 5: return MoveWide(w, emit);
                    case 6: return Bitfield(w, emit);
                    case 7: return Extr(w, emit);
                    default: return false;
                }
            case 10 or 11: return Branch(w, emit);
            case 7 or 15: return Vector(w, emit);
            case 4 or 6 or 12 or 14: return LoadStore(w, emit);
            case 5 or 13:
                if (((w >> 28) & 1) == 0)
                {
                    if (((w >> 24) & 1) == 0) return LogicalShifted(w, emit);
                    if (((w >> 21) & 1) == 0) return AddSubShifted(w, emit);
                    return AddSubExtended(w, emit);
                }
                switch ((w >> 21) & 0xF)
                {
                    case 0: return AdcSbc(w, emit);
                    case 2: return Ccmp(w, emit);
                    case 4: return Csel(w, emit);
                    case 6: return ((w >> 30) & 1) != 0 ? Dp1(w, emit) : Dp2(w, emit);
                    case >= 8: return Dp3(w, emit);
                    default: return false;
                }
            default: return false;
        }
    }

    // ---- branches and system ----

    private bool Branch(uint w, bool emit)
    {
        int rt = (int)w & 31;
        if ((w & 0x7C000000) == 0x14000000)
        {
            // B, BL
            if (!emit) return true;
            ulong target = Translator.TargetOf(_pc, w);
            if ((w >> 31) != 0)
            {
                I8((long)(_pc + 4)); StX(30);
                if (_calls) { CallTo(target, Now(_index + 1), _pc + 4); return true; }
            }
            Jump(target, Now(_index + 1));
            return true;
        }
        if ((w & 0xFF000010) == 0x54000000)
        {
            // B.cond
            if (!emit) return true;
            Cond((int)w & 15, SideExit(Translator.TargetOf(_pc, w)));
            return true;
        }
        if ((w & 0x7E000000) == 0x34000000)
        {
            // CBZ, CBNZ
            if (!emit) return true;
            bool sf = (w >> 31) != 0;
            Label side = SideExit(Translator.TargetOf(_pc, w));
            if (sf) LdX(rt); else LdW(rt);
            E(((w >> 24) & 1) != 0 ? OpCodes.Brtrue : OpCodes.Brfalse, side);
            return true;
        }
        if ((w & 0x7E000000) == 0x36000000)
        {
            // TBZ, TBNZ
            if (!emit) return true;
            int bit = (int)((w >> 31) << 5 | (w >> 19) & 31);
            Label side = SideExit(Translator.TargetOf(_pc, w));
            LdX(rt); I8(1L << bit); E(OpCodes.And);
            E(((w >> 24) & 1) != 0 ? OpCodes.Brtrue : OpCodes.Brfalse, side);
            return true;
        }
        if ((w & 0xFF9FFC1F) == 0xD61F0000 && ((w >> 21) & 3) != 3)
        {
            // BR, BLR, RET
            if (!emit) return true;
            int rn = (int)(w >> 5) & 31, kind = (int)(w >> 21) & 3;
            LdX(rn); St(T0);
            if (kind == 1)
            {
                I8((long)(_pc + 4)); StX(30);
                if (_calls) { CallIndirect(T0, Now(_index + 1), _pc + 4); return true; }
            }
            if (kind == 2 && _calls) { Return(T0, Now(_index + 1)); return true; }
            Indirect(T0, Now(_index + 1));
            return true;
        }
        if ((w & 0xFFE0001F) == 0xD4000001)
        {
            // SVC: retired, pc behind it
            if (!_opt.SvcExits) return false;
            if (emit) Exit(CpuEngine.ExitSyscall, _pc + 4, Now(_index + 1));
            return true;
        }
        if ((w & 0xFFFFFFE0) == 0xD50B7520)
        {
            // IC IVAU: the engine sees the address
            if (emit)
            {
                SAddr(CpuEngine.SInfo2); LdX(rt); E(OpCodes.Stind_I8);
                Exit(CpuEngine.ExitCode, _pc + 4, Now(_index + 1));
            }
            return true;
        }
        return SystemOp(w, emit);
    }

    private bool SystemOp(uint w, bool emit)
    {
        int rt = (int)w & 31;
        if ((w & 0xFFFFF01F) == 0xD503201F) return true; // hints
        if ((w & 0xFFFFF01F) == 0xD503301F)
        {
            int op2 = (int)(w >> 5) & 7;
            if (op2 is not (4 or 5 or 6)) return false;
            // DSB, DMB, ISB: nothing for one CPU; with several, a full barrier but for the kinds x64 keeps by itself
            // (on another host than x64, which keeps no order of its own, every barrier is one)
            if (emit && _shared && (!System.Runtime.Intrinsics.X86.X86Base.IsSupported || op2 == 4 || (op2 == 5 && ((w >> 8) & 3) is not (1 or 2))))
                il.Emit(OpCodes.Call, typeof(Interlocked).GetMethod(nameof(Interlocked.MemoryBarrier))!);
            return true;
        }
        if ((w & 0xFFDFFFE0) == 0xD51BD040)
        {
            // MRS, MSR of TPIDR_EL0
            if (!emit) return true;
            if (((w >> 21) & 1) != 0) { RAddr(RTpidr); E(OpCodes.Ldind_I8); StX(rt); }
            else { RAddr(RTpidr); LdX(rt); E(OpCodes.Stind_I8); }
            return true;
        }
        switch (w & 0xFFFFFFE0)
        {
            case 0xD53B4400 or 0xD53B4420:
                // MRS of FPCR, FPSR: no FP of the host's runs here, so the register file has them
                if (emit) { RAddr((w & 0xFFFFFFE0) == 0xD53B4400 ? RFpcr : RFpsr); E(OpCodes.Ldind_U4); E(OpCodes.Conv_U8); StX(rt); }
                return true;
            case 0xD51B4420:
                if (emit) { RAddr(RFpsr); LdX(rt); E(OpCodes.Conv_U4); I4(CpuEngine.FpsrMask); E(OpCodes.And); E(OpCodes.Stind_I4); }
                return true;
            case 0xD51B4400:
                if (emit) { RAddr(RFpcr); LdX(rt); E(OpCodes.Conv_U4); I4(CpuEngine.FpcrMask); E(OpCodes.And); E(OpCodes.Stind_I4); }
                return true;
            case 0xD53B00E0 or 0xD53B0020:
                // What kwemu's CPU says of itself: DC ZVA of 64 bytes; cache lines of 64 bytes, IC IVAU needed
                if (emit) { I8((w & 0xFFFFFFE0) == 0xD53B00E0 ? 4L : 0x8444C004L); StX(rt); }
                return true;
            case 0xD53B4200:
                // MRS of NZCV
                if (emit) { PushNzcv(_fk, _f64); E(OpCodes.Conv_U8); I4(28); E(OpCodes.Shl); StX(rt); }
                return true;
            case 0xD51B4200:
                // MSR of NZCV
                if (emit) { LdX(rt); I4(28); E(OpCodes.Shr_Un); E(OpCodes.Conv_I4); I4(15); E(OpCodes.And); St(Fv); _fk = FK.Value; }
                return true;
            case 0xD50B7420:
                {
                    // DC ZVA: the 64 bytes around the address, which no page boundary divides
                    if (!emit) return true;
                    LdX(rt); I8(-64); E(OpCodes.And); St(Ea);
                    Access(Ea, 64, write: true);
                    Ld(H); I4(0); I4(64); E(OpCodes.Initblk);
                    return true;
                }
            case 0xD50B7A20 or 0xD50B7B20 or 0xD50B7E20:
                // DC CVAC, CVAU, CIVAC: no cache to clean, but the address must be one the guest may read
                if (!emit) return true;
                if (_soft) { LdX(rt); St(Ea); Access(Ea, 1, write: false); }
                return true;
        }
        return false;
    }
}
