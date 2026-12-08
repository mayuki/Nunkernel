using System.Runtime.Intrinsics.X86;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Native.X64Assembler;

namespace Nunkernel.Runtime.Native;

internal sealed partial class X64Compiler
{
    // ---- Floating point (scalar f32 and f64 in xmm registers, SSE4.1) ----
    //
    // Float values are never in general-purpose registers and float locals never get registers: they live in their
    // frame slots and are loaded where they are used. Reinterpretations between floats and integers of a local or a
    // spilled value retype the value (the slot holds the bits either way), so kwemu's f64.reinterpret_i64 of a loaded
    // register costs a load at most.

    private static readonly bool s_avx = Avx.IsSupported;

    /// <summary>Whether the code uses xmm registers (then it clears the upper halves at entry: the managed caller may have used AVX).</summary>
    private bool _usesXmm;

    // 16-byte constants after the code, aligned (packed SSE instructions require it of their memory operands)
    private readonly Dictionary<(long, long), Label> _constants = [];

    private Mem Constant(long lo, long hi = 0)
    {
        if (!_constants.TryGetValue((lo, hi), out var label)) _constants[(lo, hi)] = label = new Label();
        return Mem.RipRelative(label);
    }

    private void EmitConstants()
    {
        if (_constants.Count == 0) return;
        _a.Align(16);
        foreach (var ((lo, hi), label) in _constants)
        {
            _a.Bind(label);
            _a.Int64(lo);
            _a.Int64(hi);
        }
    }

    private static bool UsesXmm(ushort op) => op switch
    {
        0x2A or 0x2B or 0x38 or 0x39 or 0x43 or 0x44 => true,
        >= 0x5B and <= 0x66 => true,
        >= 0x8B and <= 0xA6 => true,
        >= 0xA8 and <= 0xBF and not 0xAC and not 0xAD => true,
        >= Instruction.SimdBase and < Instruction.SimdBase + 0x200 => true,
        _ => false,
    };

    private static int XmmSize(ValType t) => t switch { ValType.F32 => 4, ValType.F64 => 8, _ => 16 };

    /// <summary>The value into xmm register <paramref name="x"/> (which the caller made free). Allocates nothing and changes no flags.</summary>
    private void LoadXmm(int x, ref Val v)
    {
        int size = XmmSize(v.Type);
        switch (v.Kind)
        {
            case K.Xmm:
                _a.MovXmm(x, v.R);
                break;
            case K.Const:
                if (v.Imm == 0 && (v.Type != ValType.V128 || v.Imm2 == 0)) _a.Sse(0, 0x0F57, x, x); // xorps
                else _a.LoadXmm(x, Constant(v.Imm, v.Type == ValType.V128 ? v.Imm2 : 0), size);
                break;
            case K.Local:
                if ((_localReg[v.R] != Reg.None ? _localReg[v.R] : Cached(v.R)) is var r and not Reg.None) _a.MovqToXmm(x, r, w: size == 8);
                else _a.LoadXmm(x, LocalSlot(v.R), size);
                break;
            case K.Stack:
                _a.LoadXmm(x, SpillSlot(v.R), size);
                break;
            case K.Reg:
                _a.MovqToXmm(x, v.Gpr, w: size == 8);
                break;
            default:
                throw new InvalidOperationException($"{v.Kind} is not a float");
        }
    }

    /// <summary>The value in an xmm register of its own (the caller's until pushed or released).</summary>
    private int ToXmm(ref Val v, int avoid = -1)
    {
        if (v.Kind == K.Xmm && v.R != avoid) return v.R;
        int x = AllocXmm(avoid);
        LoadXmm(x, ref v);
        Release(v);
        v = Val.InXmm(v.Type, x);
        return x;
    }

    /// <summary>An xmm register that holds the value and may be written: the value's own if it is a scratch value, else a copy.</summary>
    private int WritableXmm(ref Val v, int avoid = -1)
    {
        if (v.Kind == K.Xmm && _xmmOwner[v.R] == Temp && v.R != avoid) return v.R;
        int x = AllocXmm(avoid);
        LoadXmm(x, ref v);
        Release(v);
        v = Val.InXmm(v.Type, x);
        return x;
    }

    private static bool IsScratchXmm(in Val v, int[] owners) => v.Kind == K.Xmm && owners[v.R] == Temp;

    private void EmitFloatSelect(ref Val a, ref Val b, ref Val cond)
    {
        // dst = a; unless the condition holds, dst = b (moves and loads leave the flags alone)
        int x = WritableXmm(ref a);
        var skip = new Label();
        Cond cc = cond.Kind == K.Flags ? cond.Cc : TestCondition(ref cond);
        _a.Jcc(cc, skip);
        LoadXmm(x, ref b);
        _a.Bind(skip);
        Release(b);
        Release(cond);
        Push(Val.InXmm(a.Type, x));
    }

    // eq, ne, lt, gt, le, ge
    private void EmitFloatCompare(ushort op)
    {
        bool d = op >= 0x61;
        int kind = (op - 0x5B) % 6;
        var b = Pop();
        var a = Pop();
        if (kind <= 1)
        {
            // cmpeqsd / cmpneqsd: an all-ones mask when the comparison holds (neq holds for NaN, as Wasm's ne does)
            int x = WritableXmm(ref a);
            int y = ToXmm(ref b, x);
            _a.SseImm(d ? 0xF2 : 0xF3, 0x0FC2, x, y, kind == 0 ? 0 : 4);
            var r = AllocGpr();
            _a.MovqFromXmm(r, x, w: false);
            _a.OpImm(Alu.And, r, 1, false);
            Release(a);
            Release(b);
            Push(Val.InReg(ValType.I32, r));
            return;
        }
        // ucomisd: unordered sets ZF, PF and CF, so "above" and "above or equal" are false for NaN
        if (kind is 2 or 4) (a, b) = (b, a);
        int xa = ToXmm(ref a);
        int xb = ToXmm(ref b, xa);
        _a.Sse(d ? 0x66 : 0, 0x0F2E, xa, xb);
        Release(a);
        Release(b);
        Push(Val.OfFlags(kind is 2 or 3 ? Cond.A : Cond.AE));
    }

    // abs, neg, ceil, floor, trunc, nearest, sqrt, add, sub, mul, div, min, max, copysign
    private void EmitFloatOp(ushort op)
    {
        bool d = op >= 0x99;
        int kind = op - (d ? 0x99 : 0x8B);
        var type = d ? ValType.F64 : ValType.F32;
        int pre = d ? 0xF2 : 0xF3;
        long sign = d ? long.MinValue : 0x80000000L;
        if (kind <= 6)
        {
            var v = Pop();
            int x = WritableXmm(ref v);
            switch (kind)
            {
                case 0: _a.Sse(0, 0x0F54, x, Constant(~sign & (d ? -1L : 0xFFFFFFFFL))); break; // andps
                case 1: _a.Sse(0, 0x0F57, x, Constant(sign)); break;                            // xorps
                case 6: _a.Sse(pre, 0x0F51, x, x); break;                                       // sqrts?
                default:
                    // rounds? with the rounding mode in the immediate (precision exceptions suppressed)
                    int mode = kind switch { 2 => 2, 3 => 1, 4 => 3, _ => 0 };
                    _a.SseImm(0x66, d ? 0x0F3A0B : 0x0F3A0A, x, x, mode | 8);
                    break;
            }
            Push(Val.InXmm(type, x));
            return;
        }

        var b = Pop();
        var a = Pop();
        if (kind is 7 or 9 && !IsScratchXmm(a, _xmmOwner) && IsScratchXmm(b, _xmmOwner)) (a, b) = (b, a);
        int xd = WritableXmm(ref a);
        int y = ToXmm(ref b, xd);
        switch (kind)
        {
            case 7: _a.Sse(pre, 0x0F58, xd, y); break;
            case 8: _a.Sse(pre, 0x0F5C, xd, y); break;
            case 9: _a.Sse(pre, 0x0F59, xd, y); break;
            case 10: _a.Sse(pre, 0x0F5E, xd, y); break;
            case 11 or 12:
                {
                    // Wasm's min and max: NaN if either is NaN, and -0 below +0 (minsd and maxsd do neither)
                    var nan = new Label();
                    var normal = new Label();
                    var done = new Label();
                    _a.Sse(d ? 0x66 : 0, 0x0F2E, xd, y);
                    _a.Jcc(Cond.P, nan);
                    _a.Jcc(Cond.NE, normal);
                    _a.Sse(0, kind == 11 ? 0x0F56 : 0x0F54, xd, y); // equal: orps (min) or andps (max) of the signs
                    _a.Jmp(done);
                    _a.Bind(nan);
                    _a.Sse(pre, 0x0F58, xd, y);
                    _a.Jmp(done);
                    _a.Bind(normal);
                    _a.Sse(pre, kind == 11 ? 0x0F5D : 0x0F5F, xd, y);
                    _a.Bind(done);
                    break;
                }
            default:
                // copysign: (a & ~sign) | (b & sign); b's register is this instruction's own
                _a.Sse(0, 0x0F54, xd, Constant(~sign & (d ? -1L : 0xFFFFFFFFL)));
                _a.Sse(0, 0x0F54, y, Constant(sign));
                _a.Sse(0, 0x0F56, xd, y);
                break;
        }
        Release(b);
        Push(Val.InXmm(type, xd));
    }

    private void EmitFloatConversion(ushort op)
    {
        switch (op)
        {
            case 0xA8 or 0xA9 or 0xAA or 0xAB:
                {
                    // i32.trunc_f32_s/u, i32.trunc_f64_s/u: a 64-bit truncation, then a check that the result fits
                    bool d = op >= 0xAA, signed = op is 0xA8 or 0xAA;
                    var v = Pop();
                    int x = ToXmm(ref v);
                    var r = AllocGpr();
                    var t = AllocGpr();
                    _a.Sse(d ? 0xF2 : 0xF3, 0x0F2C, (int)r, x, w: true);
                    if (signed) _a.Movsxd(t, r);
                    else _a.Mov(t, r, w: false);
                    _a.Op(Alu.Cmp, t, r, true);
                    _gprOwner[(int)t] = Free;
                    var ok = new Label();
                    _a.Jcc(Cond.E, ok);
                    EmitTruncationTrap(x, d);
                    _a.Bind(ok);
                    Release(v);
                    Push(Val.InReg(ValType.I32, r, dirty: signed));
                    break;
                }
            case 0xAE or 0xB0:
                {
                    // i64.trunc_f32_s, i64.trunc_f64_s: the "integer indefinite" result (INT64_MIN) is also the
                    // result of exactly -2^63
                    bool d = op == 0xB0;
                    var v = Pop();
                    int x = ToXmm(ref v);
                    var r = AllocGpr();
                    _a.Sse(d ? 0xF2 : 0xF3, 0x0F2C, (int)r, x, w: true);
                    var ok = new Label();
                    _a.OpImm(Alu.Cmp, r, 1, true);
                    _a.Jcc(Cond.NO, ok);
                    _a.Sse(d ? 0x66 : 0, 0x0F2E, x, x);
                    _a.Jcc(Cond.P, TrapLabel(NativeRuntime.TrapConversion));
                    _a.Sse(d ? 0x66 : 0, 0x0F2E, x, Constant(d ? unchecked((long)0xC3E0000000000000UL) : 0xDF000000L));
                    _a.Jcc(Cond.NE, TrapLabel(NativeRuntime.TrapOverflow));
                    _a.Bind(ok);
                    Release(v);
                    Push(Val.InReg(ValType.I64, r));
                    break;
                }
            case 0xAF or 0xB1:
                throw Unsupported(OpcodeInfo.GetName(op));
            case 0xB2 or 0xB7 or 0xB4 or 0xB9:
                {
                    // f32/f64.convert_i32_s, f32/f64.convert_i64_s (cvtsi2s? merges into the register: clear it first)
                    bool d = op >= 0xB7, w = op is 0xB4 or 0xB9;
                    var v = Pop();
                    var src = ReadReg(ref v);
                    int x = AllocXmm();
                    _a.Sse(0, 0x0F57, x, x);
                    _a.Sse(d ? 0xF2 : 0xF3, 0x0F2A, x, (int)src, w);
                    Release(v);
                    Push(Val.InXmm(d ? ValType.F64 : ValType.F32, x));
                    break;
                }
            case 0xB3 or 0xB8:
                {
                    // f32/f64.convert_i32_u: the zero-extended value converted as an i64
                    bool d = op == 0xB8;
                    var v = Pop();
                    var src = CleanReg(ref v);
                    int x = AllocXmm();
                    _a.Sse(0, 0x0F57, x, x);
                    _a.Sse(d ? 0xF2 : 0xF3, 0x0F2A, x, (int)src, w: true);
                    Release(v);
                    Push(Val.InXmm(d ? ValType.F64 : ValType.F32, x));
                    break;
                }
            case 0xB5 or 0xBA:
                {
                    // f32/f64.convert_i64_u: values with the top bit set are halved (keeping the lowest bit, for the
                    // rounding), converted and doubled
                    bool d = op == 0xBA;
                    int pre = d ? 0xF2 : 0xF3;
                    var v = Pop();
                    var src = ToReg(ref v);
                    var t = AllocGpr();
                    int x = AllocXmm();
                    var big = new Label();
                    var done = new Label();
                    _a.Sse(0, 0x0F57, x, x);
                    _a.Test(src, src, true);
                    _a.Jcc(Cond.S, big);
                    _a.Sse(pre, 0x0F2A, x, (int)src, w: true);
                    _a.Jmp(done);
                    _a.Bind(big);
                    _a.Mov(t, src);
                    _a.ShiftImm(Shift.Shr, t, 1, true);
                    _a.OpImm(Alu.And, src, 1, true);
                    _a.Op(Alu.Or, t, src, true);
                    _a.Sse(pre, 0x0F2A, x, (int)t, w: true);
                    _a.Sse(pre, 0x0F58, x, x);
                    _a.Bind(done);
                    _gprOwner[(int)t] = Free;
                    Release(v);
                    Push(Val.InXmm(d ? ValType.F64 : ValType.F32, x));
                    break;
                }
            case 0xB6 or 0xBB:
                {
                    // f32.demote_f64 (cvtsd2ss), f64.promote_f32 (cvtss2sd)
                    var v = Pop();
                    int x = WritableXmm(ref v);
                    _a.Sse(op == 0xB6 ? 0xF2 : 0xF3, 0x0F5A, x, x);
                    Push(Val.InXmm(op == 0xB6 ? ValType.F32 : ValType.F64, x));
                    break;
                }
            case 0xBC or 0xBD:
                {
                    // i32.reinterpret_f32, i64.reinterpret_f64
                    var type = op == 0xBC ? ValType.I32 : ValType.I64;
                    var v = Pop();
                    switch (v.Kind)
                    {
                        case K.Const:
                            Push(Val.Constant(type, op == 0xBC ? (int)v.Imm : v.Imm));
                            break;
                        case K.Local or K.Stack:
                            v.Type = type;
                            v.Dirty = false;
                            Push(v);
                            break;
                        default:
                            {
                                var r = AllocGpr();
                                _a.MovqFromXmm(r, v.R, w: type == ValType.I64);
                                Release(v);
                                Push(Val.InReg(type, r));
                                break;
                            }
                    }
                    break;
                }
            case 0xBE or 0xBF:
                {
                    // f32.reinterpret_i32, f64.reinterpret_i64
                    var type = op == 0xBE ? ValType.F32 : ValType.F64;
                    var v = Pop();
                    if (v.Kind == K.Flags) ToReg(ref v);
                    switch (v.Kind)
                    {
                        case K.Const:
                            Push(Val.Constant(type, op == 0xBE ? (uint)v.Imm : v.Imm));
                            break;
                        case K.Local when _localReg[v.R] == Reg.None:
                        case K.Stack:
                            v.Type = type;
                            v.Dirty = false;
                            Push(v);
                            break;
                        default:
                            {
                                int x = AllocXmm();
                                var r = ReadReg(ref v);
                                _a.MovqToXmm(x, r, w: type == ValType.F64);
                                Release(v);
                                Push(Val.InXmm(type, x));
                                break;
                            }
                    }
                    break;
                }
            default:
                throw Unsupported(OpcodeInfo.GetName(op));
        }
    }

    /// <summary>A failed truncation: NaN is an invalid conversion, anything else an overflow.</summary>
    private void EmitTruncationTrap(int x, bool d)
    {
        _a.Sse(d ? 0x66 : 0, 0x0F2E, x, x);
        _a.Jcc(Cond.P, TrapLabel(NativeRuntime.TrapConversion));
        _a.Jmp(TrapLabel(NativeRuntime.TrapOverflow));
    }
}
