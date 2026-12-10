// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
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
    // (A dynamic method's handle, for its function pointer: the runtime's own, which it does not make public)
    private static readonly Func<DynamicMethod, RuntimeMethodHandle>? s_handle = typeof(DynamicMethod)
        .GetMethod("GetMethodDescriptor", BindingFlags.NonPublic | BindingFlags.Instance)?.CreateDelegate<Func<DynamicMethod, RuntimeMethodHandle>>();

    /// <summary>Whether the runtime gives what blocks made as CIL need (a dynamic method's function pointer).</summary>
    public static bool Available => s_handle is not null;

    // ---- guest registers as arguments (NUNKERNEL_CPU_IL_ARGS, none by default) ----
    //
    // An experiment: guest registers that cross from block to block in the host's registers, as arguments of every
    // block's method after its three, handed on by every tail call and call. Within generated code such an argument
    // is the register: read and written as the argument, its place in the register file stale until a way out to
    // the engine, which stores it; after a guest call the callee has stored it on its way back, and the caller reads
    // it anew. With SP, X0 and X1 (or X8) the shell's workloads took what they take without, and Node.js longer
    // (46 to 52 s for 37 to 44): every way out stores them, every tail call hands them on, and the registers a block
    // reads first are as often others. (NUNKERNEL_CPU_IL_ARGS: which, as numbers, 31 for SP; at most five, as many as
    // x64's convention passes in registers but Windows', which passes one, and arm64's.)

    /// <summary>The guest registers passed as the block methods' arguments from the fourth on (31: SP).</summary>
    internal static readonly int[] PassedRegs = ChoosePassed();
    private static readonly int[] s_argOf = MakeArgOf();
    // (a block's method: regs, state, the budget, and the passed registers; after PassedRegs, which it needs)
    private static readonly Type[] s_sig = [typeof(byte*), typeof(byte*), typeof(long), .. PassedRegs.Select(_ => typeof(ulong))];

    private static int[] ChoosePassed()
    {
        string? env = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_IL_ARGS");
        if (env is null or "none") return [];
        int most = RuntimeInformation.ProcessArchitecture == Architecture.X64 && OperatingSystem.IsWindows() ? 1 : 5;
        return [.. env.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).Where(r => r is >= 0 and <= 31).Distinct().Take(most)];
    }

    private static int[] MakeArgOf()
    {
        var of = new int[32];
        Array.Fill(of, -1);
        for (int k = 0; k < PassedRegs.Length; k++) of[PassedRegs[k]] = k;
        return of;
    }

    /// <summary>Pushes a block method's arguments for a call or tail call: with what ran charged, and the passed registers as they are.</summary>
    private void PushArgs(int retired)
    {
        E(OpCodes.Ldarg_0); E(OpCodes.Ldarg_1); E(OpCodes.Ldarg_2);
        if (retired != 0) { I8(retired); E(OpCodes.Sub); }
        for (int k = 0; k < PassedRegs.Length; k++) il.Emit(OpCodes.Ldarg_S, (byte)(3 + k));
    }

    /// <summary>The passed registers to the register file (on a way out to the engine, or back from a guest call).</summary>
    private void StorePassed()
    {
        for (int k = 0; k < PassedRegs.Length; k++) { RAddr(PassedRegs[k] * 8); il.Emit(OpCodes.Ldarg_S, (byte)(3 + k)); E(OpCodes.Stind_I8); }
    }

    /// <summary>The passed registers read anew from the register file (after a guest call, which stored them).</summary>
    private void ReloadPassed()
    {
        for (int k = 0; k < PassedRegs.Length; k++) { RAddr(PassedRegs[k] * 8); E(OpCodes.Ldind_I8); il.Emit(OpCodes.Starg_S, (byte)(3 + k)); }
    }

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
    private readonly List<(Label Label, Action Body, byte[] Loaded, string Kind)> _cold = [];
    private readonly List<nint> _selfCells = [];
    private readonly List<(nint Cell, CpuEngine.Block Target)> _linked = [];
    private LocalBuilder? _t0, _t1, _t2, _ea, _h, _te, _ti, _depth, _left;
    private bool _fused;  // the instruction's code is that of the next one too (RBIT and CLZ)
    // A region: the block and others of its page that it leads to by direct branches, in one method whose branches
    // between them are branches of the method (a block that jumps to its own start is the smallest). The registers
    // that any of them reads are loaded once, ahead of them all, and are locals throughout.
    private bool _region;
    private uint _preload;
    private int _headCount;
    private readonly List<Body> _bodies = [];

    /// <summary>A block of a region: its words, as far as the scan went, and its labels in the method.</summary>
    private sealed class Body
    {
        public CpuEngine.PageCode Page = null!; // (another page than the head's: a region across pages)
        public ulong Start;
        public uint[] Words = [];
        public int Count;
        public bool Ended, Unsupported;
        public Label Label, Stop, StopAfterCall, Reload;
        public bool HasStop, HasStopAfterCall, HasReload;
    }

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
    private LocalBuilder Depth => _depth ??= il.DeclareLocal(typeof(nint));
    private LocalBuilder Left => _left ??= il.DeclareLocal(typeof(int));

    /// <summary>
    /// Code for what rarely runs, after the block's own: a label to branch to. It is emitted with the registers'
    /// locals as they are here, where the branch is (a register that the block loads later is loaded anew there).
    /// </summary>
    private Label Cold(Action body, string kind = "other")
    {
        Label l = il.DefineLabel();
        _cold.Add((l, body, _st.ToArray(), kind));
        return l;
    }

    // (diagnostics: IL_SIZES=1 prints at the process's end how many bytes of CIL went to what)
    private static readonly Dictionary<string, (long Bytes, long Count)>? s_sizes = Environment.GetEnvironmentVariable("IL_SIZES") == "1" ? MakeSizes() : null;

    private static Dictionary<string, (long, long)> MakeSizes()
    {
        var sizes = new Dictionary<string, (long, long)>();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (sizes)
            {
                long all = sizes.Values.Sum(v => v.Item1);
                foreach (var (k, (b, n)) in sizes.OrderByDescending(p => p.Value.Item1))
                    Console.Error.WriteLine($"[il] {k,-12} {b,14:N0} bytes {100.0 * b / Math.Max(1, all),5:F1}% in {n,10:N0}, {(double)b / Math.Max(1, n),6:F1} each");
            }
        };
        return sizes;
    }

    private static void Size(string kind, long bytes, long count = 1)
    {
        if (s_sizes is null) return;
        lock (s_sizes) { var (b, n) = s_sizes.GetValueOrDefault(kind); s_sizes[kind] = (b + bytes, n + count); }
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
        if (_st[g] != 0 || s_argOf[g] >= 0) return;
        _x[g] ??= U8();
        if (_region)
        {
            // Loaded ahead of the region, once (see Translate)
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
        if (s_argOf[g] is int k and >= 0) { il.Emit(OpCodes.Ldarg_S, (byte)(3 + k)); return; }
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
        if (s_argOf[g] is int k and >= 0) { il.Emit(OpCodes.Starg_S, (byte)(3 + k)); return; }
        _x[g] ??= U8();
        St(_x[g]!);
        if (s_writeBack) { _st[g] = 2; return; }
        // Stored at once: no way out has a register to store then, and the local is free after its last read
        RAddr(g * 8); Ld(_x[g]!); E(OpCodes.Stind_I8);
        _st[g] = 1;
    }

    // (diagnostics: IL_WRITEBACK=1 stores a block's registers on its ways out instead, as many as it changed, in a
    // region all it writes: under the kernel a fifth slower, its changed registers live up to every way out)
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
        StorePassed();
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
        return Cold(() => Exit(CpuEngine.ExitHandBack, pc, snap, flagsLive, info: 0), "handback");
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
        if (pc < _pc0 || pc >= _pc0 + (ulong)_headCount * 4) { _deps.Add((uint)(pc & 0xFFF)); _deps.Add(w); }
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
                Fc c = ((w >> 25) & 7) == 7 && Insn(w, emit: false) ? Classify(w) : _native.ClassOf(w);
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
        if (_e.LeftOut(w)) return Fc.Unknown;
        // FP and SIMD: this translator's own say, for the machine code's depends on the host's vector extensions
        // (none on arm64). What it has of them ends no block; FCMP sets NZCV,
        // FCSEL reads NZCV, FCCMP reads and sets it.
        if (((w >> 25) & 7) == 7)
            return !Insn(w, emit: false) ? Fc.Unknown
                : (w & 0xFFA0FC07) == 0x1E202000 ? Fc.Sets
                : (w & 0xFFA00C00) == 0x1E200C00 ? Fc.Reads
                : (w & 0xFFA00C00) == 0x1E200400 ? Fc.Reads | Fc.Sets
                : Fc.None;
        Fc c = _native.ClassOf(w);
        // (CRC32, which the machine code has not)
        if ((c & Fc.Unknown) != 0) return IsCrc32(w) && Crc32(w, emit: false) ? Fc.None : Fc.Unknown;
        if (!Insn(w, emit: false)) return Fc.Unknown;
        return c;
    }

    public bool Supported(uint w) => (Classify(w) & Fc.Unknown) == 0;

    // (diagnostics: IL_JIT_LOG=file writes at the process's end, for every method the JIT compiled, its bytes of
    // CIL, the microseconds the JIT took and whether it was compiled without optimizations)
    private static readonly ConcurrentQueue<(int Size, long Ticks, bool Unoptimized)>? s_jitLog = JitLog();

    private static ConcurrentQueue<(int Size, long Ticks, bool Unoptimized)>? JitLog()
    {
        if (Environment.GetEnvironmentVariable("IL_JIT_LOG") is not { Length: > 0 } file) return null;
        ConcurrentQueue<(int Size, long Ticks, bool Unoptimized)> log = new();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            File.WriteAllLines(file, log.Select(e => FormattableString.Invariant($"{e.Size},{e.Ticks * 1e6 / Stopwatch.Frequency:F1},{(e.Unoptimized ? 1 : 0)}")));
        return log;
    }

    /// <summary>The JIT's compile of a block's method: its code. Any thread.</summary>
    public nint Compile(DynamicMethod dm)
    {
        long t = Stopwatch.GetTimestamp();
        RuntimeMethodHandle handle = s_handle!(dm);
        RuntimeHelpers.PrepareMethod(handle);
        nint entry = handle.GetFunctionPointer();
        long took = Stopwatch.GetTimestamp() - t;
        Interlocked.Add(ref JitTicks, took);
        s_jitLog?.Enqueue((dm.GetILGenerator().ILOffset, took, dm.Module != typeof(IlTranslator).Module));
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
    /// <param name="counter">
    /// Where the method counts its entries down, to leave with <see cref="CpuEngine.ExitPromote"/> at zero (0: it
    /// counts nothing); a block that counts is made without a region but the loop to its own start.
    /// </param>
    /// <param name="promote">Made as a region (of the blocks the head leads to); null where that is no more than the block.</param>
    public CpuEngine.Block? Translate(ulong pc, CpuEngine.PageCode page, CpuEngine.Form form, bool compile = true, nint counter = 0, bool promote = false)
    {
        long t0 = Stopwatch.GetTimestamp();
        _pc0 = pc; _page = page; _source = page.Source; _bounce = form == CpuEngine.Form.Bounced;
        _deps.Clear(); _live.Clear();
        _calls = !s_noCalls && !_opt.NoChain && !_bounce;
        _retiredBase = 0;
        Body head = Scan(pc);
        _headCount = head.Count;
        if (head.Count == 0)
        {
            ulong pageEnd = (pc | 0xFFF) + 1;
            int most = _bounce ? 1 : Math.Min(_opt.MaxBlock, _insn.Length), run = 1;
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
        _bodies.Clear();
        _bodies.Add(head);
        bool preloads = !_opt.NoChain && !_bounce;
        _regionMost = promote ? s_regionForced ?? 256 : counter != 0 ? 0 : RegionMost;
        _promoting = promote;
        if (preloads && _regionMost > 0) { Grow(); if (s_regionLoops) KeepLoops(); }
        if (promote && _bodies.Count < 2 && !UnoptimizedFirst) return null;
        _region = preloads && (_bodies.Count > 1 || (!s_noLoop && Leads(head, pc)));
        FindInlineCalls();
        if (!_region && _bodies.Count > 1) _bodies.RemoveRange(1, _bodies.Count - 1);
        // (what the region rests on beyond the head's words: the others', of its page and of others)
        _others.Clear();
        for (int b = 1; b < _bodies.Count; b++)
        {
            List<uint> deps = _deps;
            if (_bodies[b].Page != _page && !_others.TryGetValue(_bodies[b].Page, out deps!)) _others[_bodies[b].Page] = deps = [];
            for (int i = 0; i < _bodies[b].Count; i++) { deps.Add((uint)((_bodies[b].Start + (ulong)i * 4) & 0xFFF)); deps.Add(_bodies[b].Words[i]); }
        }
        _crossRegion = _others.Count != 0;

        int instructions = 0;
        foreach (Body b in _bodies) instructions += b.Count;
        _regionWrites = _region && s_writeBack ? RegionWrites() : 0;
        Module module = counter != 0 && UnoptimizedFirst ? s_unoptimized.Value : typeof(IlTranslator).Module;
        var dm = new DynamicMethod($"b_{pc:x}", typeof(int), s_sig, module, skipVisibility: true);
        il = dm.GetILGenerator(256 + instructions * 64);
        Array.Clear(_x); Array.Clear(_st);
        _fa = _fb = _fr = _fv = null; _t0 = _t1 = _t2 = _ea = _h = _te = _ti = _h2 = _ea2 = _depth = _left = null;
        Array.Clear(_gAdd); Array.Clear(_gOk);
        _cold.Clear(); _selfCells.Clear(); _linked.Clear(); _vtemps.Clear();
        _preload = 0;
        foreach (Body b in _bodies) { b.Label = il.DefineLabel(); b.HasStop = b.HasStopAfterCall = b.HasReload = false; }

        // Entry: the budget covers the whole block (and no interrupt is pending, nor anything from another CPU)
        Label stop = Cold(() => Exit(CpuEngine.ExitBudget, pc, new Snap(0, FK.Stored, true, 0)), "budget");
        StopUnless(stop, head.Count);
        if (counter != 0)
        {
            Label promoteExit = Cold(() => Exit(CpuEngine.ExitPromote, pc, new Snap(0, FK.Stored, true, 0)));
            Ptr(counter); Ptr(counter); E(OpCodes.Ldind_I4); I4(1); E(OpCodes.Sub); E(OpCodes.Dup); St(Ti); E(OpCodes.Stind_I4);
            Ld(Ti); E(OpCodes.Brfalse, promoteExit);
        }
        if (s_countEntries) { SAddr(CpuEngine.SHost); SAddr(CpuEngine.SHost); E(OpCodes.Ldind_I8); I8(1); E(OpCodes.Add); E(OpCodes.Stind_I8); }
        Label preload = il.DefineLabel();
        // A region: entry, the registers loaded (at the method's end, where its code has said which), its blocks
        if (_region) E(OpCodes.Br, preload);
        foreach (Body b in _bodies)
        {
            il.MarkLabel(b.Label);
            _fk = FK.Stored; _f64 = true;
            _retiredBase = 0;
            // (a block of a region is reached by more than one way: what an earlier block wrote is not on all of
            // them, so a register it reads is one loaded at the entry, which every write keeps the local of)
            Array.Clear(_st);
            BodyEntry();
            b.Words.AsSpan(0, b.Count).CopyTo(_insn);
            _count = b.Count;
            FindGroups();
            for (int i = 0; i < _count; i++)
            {
                _index = i;
                _pc = b.Start + (ulong)i * 4;
                if (!Insn(_insn[i], emit: true)) throw new InvalidOperationException($"the IL translator took {_insn[i]:x8} and has no code for it");
                if (_fused) { _fused = false; i++; }
            }
            if (!b.Ended)
            {
                ulong next = b.Start + (ulong)_count * 4;
                if (b.Unsupported) Exit(CpuEngine.ExitUnsupported, next, Now(_count));
                else if (_bounce) Exit(CpuEngine.ExitBounce, next, Now(_count));
                else Jump(next, Now(_count));
            }
        }
        int hotEnd = il.ILOffset;
        for (int k = 0; k < _cold.Count; k++)
        {
            il.MarkLabel(_cold[k].Label);
            _cold[k].Loaded.CopyTo(_st, 0);
            int at = il.ILOffset;
            _cold[k].Body();
            Size(_cold[k].Kind, il.ILOffset - at);
        }
        Size("main", hotEnd, instructions);
        if (_region)
        {
            il.MarkLabel(preload);
            LoadPreloaded();
            E(OpCodes.Br, head.Label);
            // (after a call, which may have changed any register, its successor in the region reads them anew)
            foreach (Body b in _bodies)
                if (b.HasReload) { il.MarkLabel(b.Reload); LoadPreloaded(); E(OpCodes.Br, b.Label); }
            _region = false;
        }
        IlBytes += il.ILOffset;
        EmitTicks += Stopwatch.GetTimestamp() - t0;
        RegionBodies += _bodies.Count;

        var block = new CpuEngine.Block { Count = head.Count, FirstWord = head.Words[0], Method = dm };
        if (compile)
        {
            nint entry = block.Entry = Compile(dm);
            foreach (nint cell in _selfCells) { *(nint*)cell = entry; (block.Incoming ??= []).Add(cell); }
        }
        else
        {
            block.Pending = true;
            block.InterpCount = head.Count; // (what the interpreter runs from its start meanwhile)
            if (_selfCells.Count != 0) block.SelfCells = [.. _selfCells];
        }
        foreach (var (cell, target) in _linked) (target.Incoming ??= []).Add(cell);
        block.SourceAt = _e.ArenaAdd(head.Words.AsSpan(0, head.Count));
        block.DepsCount = _deps.Count / 2;
        block.DepsAt = _e.ArenaAdd(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_deps));
        foreach (var (other, deps) in _others)
            (block.Others ??= []).Add((other, _e.ArenaAdd(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(deps)), deps.Count / 2));
        return block;
    }

    // (diagnostics: IL_COUNT=1 has every method count its entries, in the state's count of host instructions)
    private static readonly bool s_countEntries = Environment.GetEnvironmentVariable("IL_COUNT") == "1";

    /// <summary>Diagnostics: the blocks of the methods made, which regions make more than one each.</summary>
    public long RegionBodies;

    // A region of 256 instructions at most, where blocks are made when they are hot (CpuEngineOptions.IlHot): made
    // the first time, a region would be all the code a block leads to, much of it never run, at a JIT's price.
    // (diagnostics: IL_REGION=n has regions of n instructions at most either way; 0: none, a block a method)
    private static readonly int? s_regionForced = int.TryParse(Environment.GetEnvironmentVariable("IL_REGION"), out int most) ? most : null;
    private int RegionMost => s_regionForced ?? (_opt.IlHot > 0 ? 256 : 0);
    private int _regionMost;

    /// <summary>
    /// Whether blocks made in the background are made first without regions, which they get once entered
    /// <see cref="PromoteAfter"/> times (not with IL_REGION=n, nor NUNKERNEL_CPU_IL_PROMOTE=0).
    /// </summary>
    public static bool Promotes => s_regionForced is null && PromoteAfter > 0;
    public static readonly int PromoteAfter = int.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_CPU_IL_PROMOTE"), out int after) ? after : 8192;

    /// <summary>
    /// Whether a block that counts its entries (<see cref="Promotes"/>) is compiled without the JIT's optimizations
    /// and compiled again with them when it is promoted, region or not (NUNKERNEL_CPU_IL_UNOPT=1). Off: such a
    /// compile takes two thirds of the time and its code runs at less than half the speed, which costs a session
    /// more than the JIT's threads save unless there is one of them only (docs/guest-cpu-engine.md).
    /// </summary>
    public static readonly bool UnoptimizedFirst = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_IL_UNOPT") == "1";

    // A dynamic method is compiled with the flags of the module it is made in, and a dynamic assembly marked for
    // debugging with optimizations disabled (DebuggableAttribute, set before its module is defined) has its
    // methods compiled without them: no type is made for it, as a MethodBuilder's NoOptimization would ask.
    private static readonly Lazy<Module> s_unoptimized = new(() =>
    {
        var debuggable = new CustomAttributeBuilder(
            typeof(DebuggableAttribute).GetConstructor([typeof(DebuggableAttribute.DebuggingModes)])!,
            [DebuggableAttribute.DebuggingModes.Default | DebuggableAttribute.DebuggingModes.DisableOptimizations]);
        return AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Nunkernel.GuestCpu.Unoptimized"), AssemblyBuilderAccess.Run, [debuggable])
            .DefineDynamicModule("Nunkernel.GuestCpu.Unoptimized");
    });

    // Registers stored on the ways out, not as written (IL_WRITEBACK=1): in a region, those that any of its blocks
    // writes are loaded at its entry and taken as changed at the start of each block, so that a branch between its
    // blocks stores nothing and every way out stores them all.
    private uint _regionWrites;

    /// <summary>The general registers (bit 31: SP) that the region's instructions may write.</summary>
    private uint RegionWrites()
    {
        uint m = 0;
        foreach (Body b in _bodies)
            for (int i = 0; i < b.Count; i++)
            {
                uint w = b.Words[i];
                m |= Translator.Writes(w);
                if (Translator.GroupAccess(w, out int rn, out _, out _, out _, out int writeBack) && writeBack != 0) m |= 1u << rn;
            }
        // (the passed registers are arguments, stored on every way out as they are)
        foreach (int g in PassedRegs) m &= ~(1u << g);
        return m;
    }

    /// <summary>A block of a region begins: with write-back, the region's written registers as changed.</summary>
    private void BodyEntry()
    {
        for (uint m = _regionWrites; m != 0; m &= m - 1)
        {
            int g = System.Numerics.BitOperations.TrailingZeroCount(m);
            if (s_argOf[g] >= 0) continue;
            _x[g] ??= U8();
            _preload |= 1u << g;
            _st[g] = 2;
        }
    }

    private void LoadPreloaded()
    {
        for (int g = 0; g < 32; g++)
            if ((_preload >> g & 1) != 0) { RAddr(g * 8); E(OpCodes.Ldind_I8); St(_x[g]!); }
    }

    /// <summary>The instructions of a block from pc: to the first jump, an instruction without a translation, the page's end or the most a block has.</summary>
    private Body Scan(ulong pc, CpuEngine.PageCode? page = null)
    {
        int most = _bounce ? 1 : Math.Min(_opt.MaxBlock, _insn.Length);
        var b = new Body { Start = pc, Words = new uint[most], Page = page ?? _page };
        byte* source = b.Page.Source;
        for (ulong p = pc, pageEnd = (pc | 0xFFF) + 1; p < pageEnd && b.Count < most; p += 4)
        {
            uint w = *(uint*)(source + (p & 0xFFF));
            Fc c = Classify(w);
            if ((c & Fc.Unknown) != 0) { b.Unsupported = true; break; }
            b.Words[b.Count++] = w;
            if ((c & (Fc.Jump | Fc.End)) != 0) { b.Ended = true; break; }
        }
        return b;
    }

    /// <summary>Whether a direct branch of the block leads to target (a call does not).</summary>
    private bool Leads(Body b, ulong target)
    {
        foreach (ulong t in Successors(b)) if (t == target) return true;
        return false;
    }

    /// <summary>Where a block goes on by direct branches, and behind it (behind a call: where the call returns to).</summary>
    private IEnumerable<ulong> Successors(Body b) => Successors(b, null);

    /// <summary>The successors; callees, where asked, the BL targets among them.</summary>
    private IEnumerable<ulong> Successors(Body b, HashSet<ulong>? callees)
    {
        for (int i = 0; i < b.Count; i++)
        {
            uint w = b.Words[i];
            ulong at = b.Start + (ulong)i * 4;
            bool branch = (w & 0xFC000000) == 0x14000000 || (w & 0xFF000010) == 0x54000000 || (w & 0x7E000000) is 0x34000000 or 0x36000000;
            if (branch) yield return Translator.TargetOf(at, w);
            if (_calls && IsCall(w)) yield return at + 4;
            if (_calls && !s_noInline && (w & 0xFC000000) == 0x94000000)
            {
                // (BL: the callee)
                ulong callee = Translator.TargetOf(at, w);
                callees?.Add(callee);
                yield return callee;
            }
        }
        if (!b.Ended && !b.Unsupported) yield return b.Start + (ulong)b.Count * 4;
    }

    // ---- calls within a region ----
    //
    // A region takes in the callees of its BLs as it does the targets of branches (where they are warm), and a BL whose
    // callee and return address are both its blocks is a branch of the method: X30 set, no host call, the registers
    // kept in locals across it. A RET of the region whose target is such a return address branches to it (whatever
    // RET it is: the code at the address is the block's either way); any other is a return as before.
    // (diagnostics: IL_INLINE_CALLS=0, no callees in regions)

    private static readonly bool s_noInline = Environment.GetEnvironmentVariable("IL_INLINE_CALLS") == "0";
    // (IL_CROSS_PAGE=1: regions across pages, off: see CpuEngine.Install)
    private static readonly bool s_noCrossPage = Environment.GetEnvironmentVariable("IL_CROSS_PAGE") != "1";
    // (and IL_CROSS_MOST=n, the most instructions of other pages in a region)
    private static readonly int s_crossMost = int.TryParse(Environment.GetEnvironmentVariable("IL_CROSS_MOST"), out int crossMost) ? crossMost : 32;
    private bool _promoting, _crossRegion;
    private readonly Dictionary<CpuEngine.PageCode, List<uint>> _others = [];
    private readonly HashSet<ulong> _inlineCalls = [], _inlineReturns = [];

    /// <summary>The region's BLs that are branches of the method, and their return addresses.</summary>
    private void FindInlineCalls()
    {
        _inlineCalls.Clear(); _inlineReturns.Clear();
        if (!_region || s_noInline || !_calls) return;
        foreach (Body b in _bodies)
            for (int i = 0; i < b.Count; i++)
            {
                uint w = b.Words[i];
                if ((w & 0xFC000000) != 0x94000000) continue;
                ulong at = b.Start + (ulong)i * 4, target = Translator.TargetOf(at, w);
                if (_bodies.Exists(x => x.Start == target) && _bodies.Exists(x => x.Start == at + 4)) { _inlineCalls.Add(at); _inlineReturns.Add(at + 4); }
            }
    }

    // (diagnostics: IL_REGION_LOOPS=1 keeps in a region only the blocks of its loops through the head: in a session
    // of Node.js the JIT's time a half of all blocks', but awk lost most of what its regions gave)
    private static readonly bool s_regionLoops = Environment.GetEnvironmentVariable("IL_REGION_LOOPS") == "1";

    /// <summary>Keeps of the region only the blocks of a loop through the head: those that lead back to it.</summary>
    private void KeepLoops()
    {
        if (_bodies.Count < 2) return;
        var back = new bool[_bodies.Count];
        back[0] = true;
        for (bool more = true; more;)
        {
            more = false;
            for (int k = 1; k < _bodies.Count; k++)
            {
                if (back[k]) continue;
                foreach (ulong t in Successors(_bodies[k]))
                    if (_bodies.FindIndex(b => b.Start == t) is int j and >= 0 && back[j]) { back[k] = more = true; break; }
            }
        }
        for (int k = _bodies.Count - 1; k >= 1; k--) if (!back[k]) _bodies.RemoveAt(k);
    }

    /// <summary>
    /// The region of the head (the first body): the blocks of its page that it leads to, and they to, by direct
    /// branches, as far as the engine says each is worth it (<see cref="CpuEngine.Warm"/>) and the region's most.
    /// </summary>
    private void Grow()
    {
        int instructions = _bodies[0].Count, elsewhere = 0;
        var callees = new HashSet<ulong>();
        for (int k = 0; k < _bodies.Count && _bodies.Count < 32; k++)
            foreach (ulong t in Successors(_bodies[k], callees))
            {
                if (_bodies.Exists(b => b.Start == t)) continue;
                // (a callee of another page where the region is made as a second tier, of a page in its slot now, and
                // the blocks of its page that it leads to; not other blocks of other pages, which made regions a
                // whole page's code again at the JIT's price)
                bool other = t >> 12 != _pc0 >> 12;
                CpuEngine.PageCode? page = !other ? _page
                    : _promoting && !s_noCrossPage && (callees.Contains(t) || _bodies[k].Page.Vpage == t >> 12) ? _e.CurrentPage(t >> 12) : null;
                if (page is null || !_e.Warm(page, t)) continue;
                Body next = Scan(t, page);
                if (next.Count == 0 || instructions + next.Count > _regionMost || (other && elsewhere + next.Count > s_crossMost)) continue;
                instructions += next.Count;
                if (other) elsewhere += next.Count;
                _bodies.Add(next);
            }
    }

    // ---- transfers ----

    /// <summary>
    /// To the block at a guest pc: through a cell that the engine fills when it links the jump (and, into another
    /// page, only while that page's slot holds the page it was linked for). Emitted where it is called.
    /// </summary>
    private void Jump(ulong target, Snap snap, bool afterCall = false, bool forceOut = false)
    {
        if (!forceOut && _region && _bodies.Find(b => b.Start == target) is { } there) { BranchIn(there, snap, afterCall); return; }
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored && FlagsLiveAt(target)) StoreFlags(snap.Flags, snap.F64);
        bool across = target >> 12 != _pc0 >> 12;
        var (site, cell) = _e.NewIlSite(target, across);
        Label link = il.DefineLabel();
        if (!_opt.NoChain)
        {
            LocalBuilder fn = Linked(target, across, cell, link);
            PushArgs(snap.Retired);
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
        // (pc is the site's target, which the engine takes from the site)
        StorePassed();
        SAddr(CpuEngine.SInfo); I4(site); E(OpCodes.Stind_I4);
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
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored && FlagsLiveAt(target)) StoreFlags(snap.Flags, snap.F64);
        bool across = target >> 12 != _pc0 >> 12;
        var (site, cell) = _e.NewIlSite(target, across);
        Label link = il.DefineLabel(), plain = il.DefineLabel(), after = il.DefineLabel();
        LocalBuilder fn = Linked(target, across, cell, link);
        CallThrough(fn, snap.Retired, ret, plain, after);
        il.MarkLabel(plain);
        PushArgs(snap.Retired);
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
        ReloadPassed();
        _retiredBase = _index + 1;
        Array.Clear(_st);
        _fk = FK.Stored;
        _f64 = true;
        Jump(_pc + 4, Now(_index + 1), afterCall: true);
    }

    /// <summary>BLR: the block at the pc in the local called, through the jump cache.</summary>
    private void CallIndirect(LocalBuilder target, Snap snap, ulong ret)
    {
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored) StoreFlags(snap.Flags, snap.F64);
        Label miss = il.DefineLabel(), plain = il.DefineLabel(), after = il.DefineLabel();
        LocalBuilder fn = Cached(target, miss);
        CallThrough(fn, snap.Retired, ret, plain, after);
        il.MarkLabel(plain);
        PushArgs(snap.Retired);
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
        // (the depth a native integer, so that it indexes as it is, and loaded twice: once for the limit, its lower
        // half, and once more where it is used, since a local set ahead of a branch and read after it, in the block
        // of the call, is given a register that the method saves. What the callee returns has a local of its own
        // for the same reason: one for both would live across the call)
        LocalBuilder depth = Depth, left = Left;
        SAddr(CpuEngine.SRetDepth); E(OpCodes.Ldind_I4); I4(CpuEngine.RetDepth); E(OpCodes.Bge, plain);
        SAddr(CpuEngine.SRetDepth); E(OpCodes.Ldind_I); St(depth);
        E(OpCodes.Ldarg_1); Ld(depth); I4(3); E(OpCodes.Shl); E(OpCodes.Add); I4(CpuEngine.SRetStack); E(OpCodes.Add); I8((long)ret); E(OpCodes.Stind_I8);
        SAddr(CpuEngine.SRetDepth); Ld(depth); I4(1); E(OpCodes.Conv_I); E(OpCodes.Add); E(OpCodes.Stind_I);
        PushArgs(retired);
        Ld(fn);
        il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, typeof(int), s_sig, null);
        St(left);
        Ld(left); I4(CpuEngine.ExitReturn); E(OpCodes.Bne_Un, Cold(() => { Ld(left); E(OpCodes.Ret); }));
        // The method's arguments anew, the pointers too (the state's a constant of this engine's code, the register
        // file's from the state): so nothing lives across the call, which then costs the method no register that it
        // would save on every entry.
        Ptr((nint)_e.State); il.Emit(OpCodes.Starg_S, (byte)1);
        SAddr(CpuEngine.SRegs); E(OpCodes.Ldind_I); il.Emit(OpCodes.Starg_S, (byte)0);
        SAddr(CpuEngine.SBudget); E(OpCodes.Ldind_I8); il.Emit(OpCodes.Starg_S, (byte)2);
        E(OpCodes.Br, after);
    }

    /// <summary>RET: a return from the method where the target is the return address on top of the stack, else a jump.</summary>
    private void Return(LocalBuilder target, Snap snap)
    {
        WriteBack(snap.Dirty);
        if (snap.Flags != FK.Stored) StoreFlags(snap.Flags, snap.F64);
        Label other = il.DefineLabel();
        LocalBuilder depth = Depth;
        SAddr(CpuEngine.SRetDepth); E(OpCodes.Ldind_I); St(depth);
        Ld(depth); E(OpCodes.Brfalse, other);
        // (the address on top: the stack starts right after its depth)
        E(OpCodes.Ldarg_1); Ld(depth); I4(3); E(OpCodes.Shl); E(OpCodes.Add); I4(CpuEngine.SRetStack - 8); E(OpCodes.Add); E(OpCodes.Ldind_I8);
        Ld(target); E(OpCodes.Bne_Un, other);
        SAddr(CpuEngine.SRetDepth); Ld(depth); I4(1); E(OpCodes.Conv_I); E(OpCodes.Sub); E(OpCodes.Stind_I);
        RAddr(RPc); Ld(target); E(OpCodes.Stind_I8);
        StorePassed();
        SetBudget(snap.Retired);
        I4(CpuEngine.ExitReturn);
        E(OpCodes.Ret);
        il.MarkLabel(other);
        Indirect(target, snap with { Flags = FK.Stored, Dirty = 0 });
    }

    /// <summary>A way out unless the budget covers the block (and no interrupt is pending, nor anything from another CPU).</summary>
    private void StopUnless(Label stop, int count)
    {
        E(OpCodes.Ldarg_2); I8(count); E(OpCodes.Blt, stop);
        if (_opt.PollInterrupts) { SAddr(CpuEngine.SIrq); E(OpCodes.Ldind_I); E(OpCodes.Ldind_U4); E(OpCodes.Brtrue, stop); }
        if (_shared) { SAddr(CpuEngine.SPoll); E(OpCodes.Ldind_I4); E(OpCodes.Brtrue, stop); }
    }

    /// <summary>
    /// A branch to a block of the region: the budget charged with what ran, NZCV stored if what follows may read it
    /// (every block of the region starts with it stored), and on, as the method's entry does. After a call the
    /// registers are read anew first.
    /// </summary>
    private void BranchIn(Body b, Snap snap, bool afterCall)
    {
        // (a region across pages: into any of its blocks only while that block's page is in its slot as the page
        // it was made from; else out by a jump as from another method, whose way in fills the slot and checks the
        // page's blocks, of which one is this region's shadow there: CpuEngine.Install)
        if (_crossRegion)
        {
            ulong into = b.Start;
            SAddr(CpuEngine.SSlots + (int)((into >> 12) & (CpuEngine.SlotCount - 1)) * 4); E(OpCodes.Ldind_U4); I4((int)b.Page.Id);
            E(OpCodes.Bne_Un, Cold(() => Jump(into, snap, afterCall, forceOut: true), "guard"));
        }
        // (nothing to store: in a region what is changed stays so across its blocks, with write-back)
        if (snap.Flags != FK.Stored && FlagsLiveAt(b.Start)) StoreFlags(snap.Flags, snap.F64);
        if (snap.Retired != 0) { E(OpCodes.Ldarg_2); I8(snap.Retired); E(OpCodes.Sub); il.Emit(OpCodes.Starg_S, (byte)2); }
        // (out of budget the registers are stored as the block has them, with write-back the region's written ones;
        // after a call none: the callee has stored them, and the locals are not read anew yet)
        ulong start = b.Start;
        if (afterCall && !b.HasStopAfterCall)
        {
            b.StopAfterCall = Cold(() => Exit(CpuEngine.ExitBudget, start, new Snap(0, FK.Stored, true, 0)), "budget");
            b.HasStopAfterCall = true;
        }
        else if (!afterCall && !b.HasStop)
        {
            uint dirty = _regionWrites;
            b.Stop = Cold(() => Exit(CpuEngine.ExitBudget, start, new Snap(dirty, FK.Stored, true, 0)), "budget");
            b.HasStop = true;
        }
        StopUnless(afterCall ? b.StopAfterCall : b.Stop, b.Count);
        if (afterCall)
        {
            if (!b.HasReload) { b.Reload = il.DefineLabel(); b.HasReload = true; }
            E(OpCodes.Br, b.Reload);
        }
        else E(OpCodes.Br, b.Label);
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
            PushArgs(snap.Retired);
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
        StorePassed();
        SetBudget(retired);
        I4(CpuEngine.ExitIndirect);
        E(OpCodes.Ret);
    }

    /// <summary>A conditional branch's side exit: the jump when the condition (branched on by the caller) holds.</summary>
    private Label SideExit(ulong target)
    {
        Snap snap = Now(_index + 1);
        return Cold(() => Jump(target, snap), "side");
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
                if (_region && _inlineCalls.Contains(_pc)) { BranchIn(_bodies.Find(b => b.Start == target)!, Now(_index + 1), afterCall: false); return true; }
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
            if (kind == 2 && _calls)
            {
                Snap snap = Now(_index + 1);
                if (_region)
                    foreach (ulong r in _inlineReturns)
                    {
                        Body there = _bodies.Find(b => b.Start == r)!;
                        Ld(T0); I8((long)r); E(OpCodes.Beq, Cold(() => BranchIn(there, snap, afterCall: false), "inret"));
                    }
                Return(T0, snap);
                return true;
            }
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
