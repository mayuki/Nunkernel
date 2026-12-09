using System.Runtime.Intrinsics.X86;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Native;

internal sealed partial class X64Compiler
{
    // ---- SIMD: the instructions kwemu emits (vector registers, lane moves, a few integer operations and the fused
    // multiply-add of FMADD), with SSE4.1 and FMA. A module with any other SIMD instruction is left to the CIL backend.
    //
    // v128 values in the frame (locals, spill slots) are only 8-byte aligned, so packed instructions never take them as
    // memory operands: they are loaded with movdqu first. Constants are aligned.

    private static readonly bool s_fma = Fma.IsSupported;

    private static bool SimdSupported(ushort op)
    {
        if (op is < Instruction.SimdBase or >= Instruction.SimdBase + 0x200) return false;
        return (op - Instruction.SimdBase) switch
        {
            0x00 or 0x0B or 0x0C or 0x0D or 0x0E => true,    // v128.load, v128.store, v128.const, i8x16.shuffle, i8x16.swizzle
            0x12 or 0x1D or 0x1E => true,                    // i64x2.splat, extract_lane, replace_lane
            0x37 => true,                                    // i32x4.eq
            >= 0x4D and <= 0x51 => true,                     // v128.not, and, andnot, or, xor
            0x5C or 0x5D => true,                            // v128.load32_zero, v128.load64_zero
            0xB9 => true,                                    // i32x4.max_u
            0xCE or 0xD1 => true,                            // i64x2.add, i64x2.sub
            0x105 or 0x107 => s_fma,                         // f32x4.relaxed_madd, f64x2.relaxed_madd (fused, as the CIL backend's)
            _ => false,
        };
    }

    private void EmitSimd(ref Instruction ins)
    {
        int sub = ins.SimdOpcode;
        switch (sub)
        {
            case 0x00 or 0x5C or 0x5D:
                {
                    // v128.load (movdqu), v128.load32_zero (movss), v128.load64_zero (movsd): the loads clear the rest
                    var addr = Pop();
                    var m = Address(ref addr, ins.Imm, out var reuse);
                    int x = AllocXmm();
                    _a.LoadXmm(x, m, sub == 0x00 ? 16 : sub == 0x5C ? 4 : 8);
                    if (reuse != Reg.None) _gprOwner[(int)reuse] = Free;
                    Release(addr);
                    Push(Val.InXmm(ValType.V128, x));
                    break;
                }
            case 0x0B:
                {
                    var value = Pop();
                    var addr = Pop();
                    int x = ToXmm(ref value);
                    var m = Address(ref addr, ins.Imm, out var reuse);
                    _a.StoreXmm(m, x, 16);
                    if (reuse != Reg.None) _gprOwner[(int)reuse] = Free;
                    Release(value);
                    Release(addr);
                    break;
                }
            case 0x0C:
                Push(Val.Constant(ValType.V128, ins.Imm, ins.Imm2));
                break;
            case 0x0D:
                EmitShuffle((ulong)ins.Imm, (ulong)ins.Imm2);
                break;
            case 0x0E:
                {
                    // i8x16.swizzle: pshufb zeroes the lanes whose index has the top bit set; a saturating add of
                    // 0x70 sets it for every index of 16 and more and keeps the low four bits of the others
                    var s = Pop();
                    var a = Pop();
                    int y = WritableXmm(ref s);
                    _a.Sse(0x66, 0x0FDC, y, Constant(0x7070707070707070, 0x7070707070707070)); // paddusb
                    int x = WritableXmm(ref a, y);
                    _a.Sse(0x66, 0x0F3800, x, y); // pshufb
                    Release(s);
                    Push(Val.InXmm(ValType.V128, x));
                    break;
                }
            case 0x12:
                {
                    // i64x2.splat
                    var v = Pop();
                    if (v.IsConst)
                    {
                        Push(Val.Constant(ValType.V128, v.Imm, v.Imm));
                        break;
                    }
                    int x = AllocXmm();
                    var o = Operand(v);
                    if (o.IsMem) _a.LoadXmm(x, o.M, 8);
                    else _a.MovqToXmm(x, o.R, w: true);
                    _a.Sse(0x66, 0x0F6C, x, x); // punpcklqdq
                    Release(v);
                    Push(Val.InXmm(ValType.V128, x));
                    break;
                }
            case 0x1D:
                {
                    // i64x2.extract_lane: a vector in the frame is read in place
                    var v = Pop();
                    int lane = ins.Lane;
                    if (v.IsConst)
                    {
                        Push(Val.Constant(ValType.I64, lane == 0 ? v.Imm : v.Imm2));
                        break;
                    }
                    var r = AllocGpr();
                    if (v.Kind == K.Local) _a.Load(r, LocalSlot(v.R).Offset(8 * lane), 8);
                    else if (v.Kind == K.Stack) _a.Load(r, SpillSlot(v.R).Offset(8 * lane), 8);
                    else if (lane == 0) _a.MovqFromXmm(r, v.R, w: true);
                    else _a.SseImm(0x66, 0x0F3A16, v.R, (int)r, lane, w: true); // pextrq
                    Release(v);
                    Push(Val.InReg(ValType.I64, r));
                    break;
                }
            case 0x1E:
                {
                    // i64x2.replace_lane (pinsrq)
                    var value = Pop();
                    var v = Pop();
                    int lane = ins.Lane;
                    if (v.IsConst && value.IsConst)
                    {
                        Push(Val.Constant(ValType.V128, lane == 0 ? value.Imm : v.Imm, lane == 1 ? value.Imm : v.Imm2));
                        break;
                    }
                    int x = WritableXmm(ref v);
                    var o = Operand(value.Kind == K.Flags ? default : value);
                    if (o.IsMem) _a.SseImm(0x66, 0x0F3A22, x, o.M, lane, w: true);
                    else
                    {
                        var r = o.IsReg ? o.R : ToReg(ref value);
                        _a.SseImm(0x66, 0x0F3A22, x, (int)r, lane, w: true);
                    }
                    Release(value);
                    Push(Val.InXmm(ValType.V128, x));
                    break;
                }
            case 0x37: EmitPacked(0x0F76, commutative: true); break;    // pcmpeqd
            case 0x4D:
                {
                    var v = Pop();
                    int x = WritableXmm(ref v);
                    _a.Sse(0x66, 0x0FEF, x, Constant(-1, -1)); // pxor with all ones
                    Push(Val.InXmm(ValType.V128, x));
                    break;
                }
            case 0x4E: EmitPacked(0x0FDB, commutative: true); break;    // pand
            case 0x4F:
                {
                    // v128.andnot a b = a & ~b: pandn computes ~dst & src
                    var b = Pop();
                    var a = Pop();
                    int y = WritableXmm(ref b);
                    int x = ToXmm(ref a, y);
                    _a.Sse(0x66, 0x0FDF, y, x);
                    Release(a);
                    Push(Val.InXmm(ValType.V128, y));
                    break;
                }
            case 0x50: EmitPacked(0x0FEB, commutative: true); break;    // por
            case 0x51: EmitPacked(0x0FEF, commutative: true); break;    // pxor
            case 0xB9: EmitPacked(0x0F383F, commutative: true); break;  // pmaxud
            case 0xCE: EmitPacked(0x0FD4, commutative: true); break;    // paddq
            case 0xD1: EmitPacked(0x0FFB, commutative: false); break;   // psubq
            case 0x105 or 0x107:
                {
                    // relaxed_madd a b c = a * b + c, fused: vfmadd213p? x, b, c computes x = b * x + c
                    var c = Pop();
                    var b = Pop();
                    var a = Pop();
                    int x = WritableXmm(ref a);
                    int yb = ToXmm(ref b, x);
                    int yc = ToXmm(ref c, x);
                    _a.Vex(map: 2, pp: 1, w: sub == 0x107, op: 0xA8, reg: x, vvvv: yb, rm: yc);
                    Release(b);
                    Release(c);
                    Push(Val.InXmm(ValType.V128, x));
                    break;
                }
            default:
                throw Unsupported(SimdInstructions.GetName(sub) ?? $"SIMD instruction 0x{sub:x}");
        }
    }

    /// <summary>A packed operation (66-prefixed) of two vectors into the first one's register.</summary>
    private void EmitPacked(int op, bool commutative)
    {
        var b = Pop();
        var a = Pop();
        if (commutative && !IsScratchXmm(a, _xmmOwner) && IsScratchXmm(b, _xmmOwner)) (a, b) = (b, a);
        int x = WritableXmm(ref a);
        int y = ToXmm(ref b, x);
        _a.Sse(0x66, op, x, y);
        Release(b);
        Push(Val.InXmm(ValType.V128, x));
    }

    /// <summary>i8x16.shuffle: pshufb of each operand with a constant mask (0x80 zeroes a lane), and their or.</summary>
    private void EmitShuffle(ulong lo, ulong hi)
    {
        var b = Pop();
        var a = Pop();
        Span<byte> lanes = stackalloc byte[16];
        BitConverter.TryWriteBytes(lanes, lo);
        BitConverter.TryWriteBytes(lanes[8..], hi);
        Span<byte> maskA = stackalloc byte[16], maskB = stackalloc byte[16];
        bool useA = false, useB = false;
        for (int i = 0; i < 16; i++)
        {
            byte l = lanes[i];
            maskA[i] = l < 16 ? l : (byte)0x80;
            maskB[i] = l >= 16 ? (byte)(l - 16) : (byte)0x80;
            useA |= l < 16;
            useB |= l >= 16;
        }
        int x = -1;
        if (useA)
        {
            x = WritableXmm(ref a);
            _a.Sse(0x66, 0x0F3800, x, Constant(BitConverter.ToInt64(maskA), BitConverter.ToInt64(maskA[8..])));
        }
        if (useB)
        {
            int y = WritableXmm(ref b, x);
            _a.Sse(0x66, 0x0F3800, y, Constant(BitConverter.ToInt64(maskB), BitConverter.ToInt64(maskB[8..])));
            if (useA)
            {
                _a.Sse(0x66, 0x0FEB, x, y); // por
                Release(b);
            }
            else
            {
                x = y;
                Release(a);
            }
        }
        else Release(b);
        Push(Val.InXmm(ValType.V128, x));
    }
}
