using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using V128 = System.Runtime.Intrinsics.Vector128<byte>;

namespace Nunkernel.Runtime.Execution;

/// <summary>
/// The SIMD (v128) instructions, for generated CIL: a v128 is a <see cref="Vector128{T}"/> of bytes, and each
/// instruction without immediates is the method named after it (<c>i16x8.add_sat_s</c>: <c>I16x8AddSatS</c>), with
/// its operands and result (<see cref="Compilation.SimdInstructions"/> finds them by name). A lane index and the
/// bytes of a constant come as the last arguments, constants in the IL, which the JIT folds once the method is
/// inlined. Loads and stores take the effective address.
/// <para>
/// The relaxed instructions take one of the results their specification allows, always the same one: the result
/// of their strict counterpart where they have one, and fused multiply-adds (what kwemu's FMA capability asks for).
/// </para>
/// Public because generated code references it; not meant to be called directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class SimdOps
{
    private const MethodImplOptions Inline = MethodImplOptions.AggressiveInlining;

    // ---- Memory ----

    [MethodImpl(Inline)] public static V128 V128Load(nint p) => Unsafe.ReadUnaligned<V128>((void*)p);
    [MethodImpl(Inline)] public static V128 V128Load8x8S(nint p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>((void*)p)).AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load8x8U(nint p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>((void*)p)).AsByte()).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load16x4S(nint p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>((void*)p)).AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load16x4U(nint p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>((void*)p)).AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load32x2S(nint p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>((void*)p)).AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load32x2U(nint p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>((void*)p)).AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load8Splat(nint p) => Vector128.Create(*(byte*)p);
    [MethodImpl(Inline)] public static V128 V128Load16Splat(nint p) => Vector128.Create(Unsafe.ReadUnaligned<ushort>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load32Splat(nint p) => Vector128.Create(Unsafe.ReadUnaligned<uint>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load64Splat(nint p) => Vector128.Create(Unsafe.ReadUnaligned<ulong>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load32Zero(nint p) => Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load64Zero(nint p) => Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static void V128Store(nint p, V128 v) => Unsafe.WriteUnaligned((void*)p, v);

    [MethodImpl(Inline)] public static V128 V128Load8Lane(nint p, V128 v, int lane) => v.WithElement(lane, *(byte*)p);
    [MethodImpl(Inline)] public static V128 V128Load16Lane(nint p, V128 v, int lane) => v.AsUInt16().WithElement(lane, Unsafe.ReadUnaligned<ushort>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load32Lane(nint p, V128 v, int lane) => v.AsUInt32().WithElement(lane, Unsafe.ReadUnaligned<uint>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static V128 V128Load64Lane(nint p, V128 v, int lane) => v.AsUInt64().WithElement(lane, Unsafe.ReadUnaligned<ulong>((void*)p)).AsByte();
    [MethodImpl(Inline)] public static void V128Store8Lane(nint p, V128 v, int lane) => *(byte*)p = v.GetElement(lane);
    [MethodImpl(Inline)] public static void V128Store16Lane(nint p, V128 v, int lane) => Unsafe.WriteUnaligned((void*)p, v.AsUInt16().GetElement(lane));
    [MethodImpl(Inline)] public static void V128Store32Lane(nint p, V128 v, int lane) => Unsafe.WriteUnaligned((void*)p, v.AsUInt32().GetElement(lane));
    [MethodImpl(Inline)] public static void V128Store64Lane(nint p, V128 v, int lane) => Unsafe.WriteUnaligned((void*)p, v.AsUInt64().GetElement(lane));

    // ---- Constants, shuffles, splats, lanes ----

    /// <summary>v128.const: the low and the high 8 bytes.</summary>
    [MethodImpl(Inline)] public static V128 V128Const(long low, long high) => Vector128.Create(low, high).AsByte();

    /// <summary>i8x16.shuffle: the 16 lane indices (0–31) as the low and the high 8 bytes.</summary>
    [MethodImpl(Inline)]
    public static V128 I8x16Shuffle(V128 a, V128 b, long low, long high)
    {
        var indices = Vector128.Create(low, high).AsByte();
        // Shuffle gives 0 for an index past 15: each source gives the lanes that index it, the other 0
        return Vector128.Shuffle(a, indices) | Vector128.Shuffle(b, indices - Vector128.Create((byte)16));
    }

    [MethodImpl(Inline)] public static V128 I8x16Swizzle(V128 a, V128 s) => Vector128.Shuffle(a, s);
    [MethodImpl(Inline)] public static V128 I8x16Splat(int x) => Vector128.Create((byte)x);
    [MethodImpl(Inline)] public static V128 I16x8Splat(int x) => Vector128.Create((ushort)x).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Splat(int x) => Vector128.Create(x).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Splat(long x) => Vector128.Create(x).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Splat(float x) => Vector128.Create(x).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Splat(double x) => Vector128.Create(x).AsByte();

    [MethodImpl(Inline)] public static int I8x16ExtractLaneS(V128 v, int lane) => v.AsSByte().GetElement(lane);
    [MethodImpl(Inline)] public static int I8x16ExtractLaneU(V128 v, int lane) => v.GetElement(lane);
    [MethodImpl(Inline)] public static V128 I8x16ReplaceLane(V128 v, int x, int lane) => v.WithElement(lane, (byte)x);
    [MethodImpl(Inline)] public static int I16x8ExtractLaneS(V128 v, int lane) => v.AsInt16().GetElement(lane);
    [MethodImpl(Inline)] public static int I16x8ExtractLaneU(V128 v, int lane) => v.AsUInt16().GetElement(lane);
    [MethodImpl(Inline)] public static V128 I16x8ReplaceLane(V128 v, int x, int lane) => v.AsUInt16().WithElement(lane, (ushort)x).AsByte();
    [MethodImpl(Inline)] public static int I32x4ExtractLane(V128 v, int lane) => v.AsInt32().GetElement(lane);
    [MethodImpl(Inline)] public static V128 I32x4ReplaceLane(V128 v, int x, int lane) => v.AsInt32().WithElement(lane, x).AsByte();
    [MethodImpl(Inline)] public static long I64x2ExtractLane(V128 v, int lane) => v.AsInt64().GetElement(lane);
    [MethodImpl(Inline)] public static V128 I64x2ReplaceLane(V128 v, long x, int lane) => v.AsInt64().WithElement(lane, x).AsByte();
    [MethodImpl(Inline)] public static float F32x4ExtractLane(V128 v, int lane) => v.AsSingle().GetElement(lane);
    [MethodImpl(Inline)] public static V128 F32x4ReplaceLane(V128 v, float x, int lane) => v.AsSingle().WithElement(lane, x).AsByte();
    [MethodImpl(Inline)] public static double F64x2ExtractLane(V128 v, int lane) => v.AsDouble().GetElement(lane);
    [MethodImpl(Inline)] public static V128 F64x2ReplaceLane(V128 v, double x, int lane) => v.AsDouble().WithElement(lane, x).AsByte();

    /// <summary>select on v128 (as <see cref="WasmOps.SelectI32"/> on i32).</summary>
    [MethodImpl(Inline)] public static V128 SelectV128(V128 a, V128 b, int c) => c != 0 ? a : b;

    // ---- Compares ----

    [MethodImpl(Inline)] public static V128 I8x16Eq(V128 a, V128 b) => Vector128.Equals(a, b);
    [MethodImpl(Inline)] public static V128 I8x16Ne(V128 a, V128 b) => ~Vector128.Equals(a, b);
    [MethodImpl(Inline)] public static V128 I8x16LtS(V128 a, V128 b) => Vector128.LessThan(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16LtU(V128 a, V128 b) => Vector128.LessThan(a, b);
    [MethodImpl(Inline)] public static V128 I8x16GtS(V128 a, V128 b) => Vector128.GreaterThan(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16GtU(V128 a, V128 b) => Vector128.GreaterThan(a, b);
    [MethodImpl(Inline)] public static V128 I8x16LeS(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16LeU(V128 a, V128 b) => Vector128.LessThanOrEqual(a, b);
    [MethodImpl(Inline)] public static V128 I8x16GeS(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16GeU(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a, b);

    [MethodImpl(Inline)] public static V128 I16x8Eq(V128 a, V128 b) => Vector128.Equals(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8Ne(V128 a, V128 b) => (~Vector128.Equals(a.AsUInt16(), b.AsUInt16())).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8LtS(V128 a, V128 b) => Vector128.LessThan(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8LtU(V128 a, V128 b) => Vector128.LessThan(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8GtS(V128 a, V128 b) => Vector128.GreaterThan(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8GtU(V128 a, V128 b) => Vector128.GreaterThan(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8LeS(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8LeU(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8GeS(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8GeU(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsUInt16(), b.AsUInt16()).AsByte();

    [MethodImpl(Inline)] public static V128 I32x4Eq(V128 a, V128 b) => Vector128.Equals(a.AsUInt32(), b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Ne(V128 a, V128 b) => (~Vector128.Equals(a.AsUInt32(), b.AsUInt32())).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4LtS(V128 a, V128 b) => Vector128.LessThan(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4LtU(V128 a, V128 b) => Vector128.LessThan(a.AsUInt32(), b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4GtS(V128 a, V128 b) => Vector128.GreaterThan(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4GtU(V128 a, V128 b) => Vector128.GreaterThan(a.AsUInt32(), b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4LeS(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4LeU(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsUInt32(), b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4GeS(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4GeU(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsUInt32(), b.AsUInt32()).AsByte();

    [MethodImpl(Inline)] public static V128 I64x2Eq(V128 a, V128 b) => Vector128.Equals(a.AsInt64(), b.AsInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Ne(V128 a, V128 b) => (~Vector128.Equals(a.AsInt64(), b.AsInt64())).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2LtS(V128 a, V128 b) => Vector128.LessThan(a.AsInt64(), b.AsInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2GtS(V128 a, V128 b) => Vector128.GreaterThan(a.AsInt64(), b.AsInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2LeS(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsInt64(), b.AsInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2GeS(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsInt64(), b.AsInt64()).AsByte();

    // Ordered compares (false with a NaN), but ne, which is true with one
    [MethodImpl(Inline)] public static V128 F32x4Eq(V128 a, V128 b) => Vector128.Equals(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Ne(V128 a, V128 b) => (~Vector128.Equals(a.AsSingle(), b.AsSingle())).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Lt(V128 a, V128 b) => Vector128.LessThan(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Gt(V128 a, V128 b) => Vector128.GreaterThan(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Le(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Ge(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Eq(V128 a, V128 b) => Vector128.Equals(a.AsDouble(), b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Ne(V128 a, V128 b) => (~Vector128.Equals(a.AsDouble(), b.AsDouble())).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Lt(V128 a, V128 b) => Vector128.LessThan(a.AsDouble(), b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Gt(V128 a, V128 b) => Vector128.GreaterThan(a.AsDouble(), b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Le(V128 a, V128 b) => Vector128.LessThanOrEqual(a.AsDouble(), b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Ge(V128 a, V128 b) => Vector128.GreaterThanOrEqual(a.AsDouble(), b.AsDouble()).AsByte();

    // ---- Bitwise ----

    [MethodImpl(Inline)] public static V128 V128Not(V128 a) => ~a;
    [MethodImpl(Inline)] public static V128 V128And(V128 a, V128 b) => a & b;
    [MethodImpl(Inline)] public static V128 V128Andnot(V128 a, V128 b) => Vector128.AndNot(a, b);
    [MethodImpl(Inline)] public static V128 V128Or(V128 a, V128 b) => a | b;
    [MethodImpl(Inline)] public static V128 V128Xor(V128 a, V128 b) => a ^ b;
    [MethodImpl(Inline)] public static V128 V128Bitselect(V128 a, V128 b, V128 c) => Vector128.ConditionalSelect(c, a, b);
    [MethodImpl(Inline)] public static int V128AnyTrue(V128 a) => a != V128.Zero ? 1 : 0;

    // ---- Integer lanes ----

    [MethodImpl(Inline)] public static V128 I8x16Abs(V128 a) => Abs(a.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16Neg(V128 a) => (-a.AsSByte()).AsByte();

    [MethodImpl(Inline)]
    public static V128 I8x16Popcnt(V128 a)
    {
        // The bits of each nibble, looked up
        var counts = Vector128.Create((byte)0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4);
        var low = Vector128.Create((byte)0x0F);
        // The indices are below 16: the native shuffle (pshufb, tbl) needs no check for larger ones
        return Vector128.ShuffleNative(counts, a & low) + Vector128.ShuffleNative(counts, Vector128.ShiftRightLogical(a, 4) & low);
    }

    [MethodImpl(Inline)] public static int I8x16AllTrue(V128 a) => Vector128.EqualsAny(a, V128.Zero) ? 0 : 1;
    [MethodImpl(Inline)] public static int I8x16Bitmask(V128 a) => (int)Vector128.ExtractMostSignificantBits(a);
    [MethodImpl(Inline)] public static V128 I8x16NarrowI16x8S(V128 a, V128 b) => Vector128.NarrowWithSaturation(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)]
    public static V128 I8x16NarrowI16x8U(V128 a, V128 b)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16());
        // Negative lanes go to 0, then the narrow is unsigned
        return Vector128.NarrowWithSaturation(Vector128.Max(a.AsInt16(), Vector128<short>.Zero).AsUInt16(),
            Vector128.Max(b.AsInt16(), Vector128<short>.Zero).AsUInt16());
    }

    [MethodImpl(Inline)] public static V128 I8x16Shl(V128 a, int s) => Vector128.ShiftLeft(a, s & 7);
    [MethodImpl(Inline)] public static V128 I8x16ShrS(V128 a, int s) => Vector128.ShiftRightArithmetic(a.AsSByte(), s & 7).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16ShrU(V128 a, int s) => Vector128.ShiftRightLogical(a, s & 7);
    [MethodImpl(Inline)] public static V128 I8x16Add(V128 a, V128 b) => a + b;
    [MethodImpl(Inline)] public static V128 I8x16AddSatS(V128 a, V128 b) => Vector128.AddSaturate(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16AddSatU(V128 a, V128 b) => Vector128.AddSaturate(a, b);
    [MethodImpl(Inline)] public static V128 I8x16Sub(V128 a, V128 b) => a - b;
    [MethodImpl(Inline)] public static V128 I8x16SubSatS(V128 a, V128 b) => Vector128.SubtractSaturate(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16SubSatU(V128 a, V128 b) => Vector128.SubtractSaturate(a, b);
    [MethodImpl(Inline)] public static V128 I8x16MinS(V128 a, V128 b) => Vector128.Min(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16MinU(V128 a, V128 b) => Vector128.Min(a, b);
    [MethodImpl(Inline)] public static V128 I8x16MaxS(V128 a, V128 b) => Vector128.Max(a.AsSByte(), b.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16MaxU(V128 a, V128 b) => Vector128.Max(a, b);
    [MethodImpl(Inline)]
    public static V128 I8x16AvgrU(V128 a, V128 b)
        => Sse2.IsSupported ? Sse2.Average(a, b) : (a | b) - Vector128.ShiftRightLogical(a ^ b, 1);

    [MethodImpl(Inline)]
    public static V128 I16x8ExtaddPairwiseI8x16S(V128 a)
    {
        var x = a.AsInt16();
        return (Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(x, 8), 8) + Vector128.ShiftRightArithmetic(x, 8)).AsByte();
    }

    [MethodImpl(Inline)]
    public static V128 I16x8ExtaddPairwiseI8x16U(V128 a)
    {
        var x = a.AsUInt16();
        return ((x & Vector128.Create((ushort)0xFF)) + Vector128.ShiftRightLogical(x, 8)).AsByte();
    }

    [MethodImpl(Inline)]
    public static V128 I32x4ExtaddPairwiseI16x8S(V128 a)
    {
        var x = a.AsInt32();
        return (Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(x, 16), 16) + Vector128.ShiftRightArithmetic(x, 16)).AsByte();
    }

    [MethodImpl(Inline)]
    public static V128 I32x4ExtaddPairwiseI16x8U(V128 a)
    {
        var x = a.AsUInt32();
        return ((x & Vector128.Create(0xFFFFu)) + Vector128.ShiftRightLogical(x, 16)).AsByte();
    }

    [MethodImpl(Inline)] public static V128 I16x8Abs(V128 a) => Abs(a.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8Neg(V128 a) => (-a.AsInt16()).AsByte();

    [MethodImpl(Inline)]
    public static V128 I16x8Q15mulrSatS(V128 a, V128 b)
    {
        if (Ssse3.IsSupported)
        {
            // pmulhrsw, but for -32768 * -32768, which gives -32768 where the result saturates to 32767
            var r = Ssse3.MultiplyHighRoundScale(a.AsInt16(), b.AsInt16());
            return (r ^ Vector128.Equals(r, Vector128.Create(short.MinValue))).AsByte();
        }
        var (al, ah) = Vector128.Widen(a.AsInt16());
        var (bl, bh) = Vector128.Widen(b.AsInt16());
        var round = Vector128.Create(0x4000);
        return Vector128.NarrowWithSaturation(Vector128.ShiftRightArithmetic(al * bl + round, 15),
            Vector128.ShiftRightArithmetic(ah * bh + round, 15)).AsByte();
    }

    [MethodImpl(Inline)] public static int I16x8AllTrue(V128 a) => Vector128.EqualsAny(a.AsUInt16(), Vector128<ushort>.Zero) ? 0 : 1;
    [MethodImpl(Inline)] public static int I16x8Bitmask(V128 a) => (int)Vector128.ExtractMostSignificantBits(a.AsUInt16());
    [MethodImpl(Inline)] public static V128 I16x8NarrowI32x4S(V128 a, V128 b) => Vector128.NarrowWithSaturation(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)]
    public static V128 I16x8NarrowI32x4U(V128 a, V128 b)
    {
        if (Sse41.IsSupported) return Sse41.PackUnsignedSaturate(a.AsInt32(), b.AsInt32()).AsByte();
        return Vector128.NarrowWithSaturation(Vector128.Max(a.AsInt32(), Vector128<int>.Zero).AsUInt32(),
            Vector128.Max(b.AsInt32(), Vector128<int>.Zero).AsUInt32()).AsByte();
    }

    [MethodImpl(Inline)] public static V128 I16x8ExtendLowI8x16S(V128 a) => Vector128.WidenLower(a.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ExtendHighI8x16S(V128 a) => Vector128.WidenUpper(a.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ExtendLowI8x16U(V128 a) => Vector128.WidenLower(a).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ExtendHighI8x16U(V128 a) => Vector128.WidenUpper(a).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8Shl(V128 a, int s) => Vector128.ShiftLeft(a.AsUInt16(), s & 15).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ShrS(V128 a, int s) => Vector128.ShiftRightArithmetic(a.AsInt16(), s & 15).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ShrU(V128 a, int s) => Vector128.ShiftRightLogical(a.AsUInt16(), s & 15).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8Add(V128 a, V128 b) => (a.AsUInt16() + b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8AddSatS(V128 a, V128 b) => Vector128.AddSaturate(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8AddSatU(V128 a, V128 b) => Vector128.AddSaturate(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8Sub(V128 a, V128 b) => (a.AsUInt16() - b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8SubSatS(V128 a, V128 b) => Vector128.SubtractSaturate(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8SubSatU(V128 a, V128 b) => Vector128.SubtractSaturate(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8Mul(V128 a, V128 b) => (a.AsUInt16() * b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8MinS(V128 a, V128 b) => Vector128.Min(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8MinU(V128 a, V128 b) => Vector128.Min(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8MaxS(V128 a, V128 b) => Vector128.Max(a.AsInt16(), b.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8MaxU(V128 a, V128 b) => Vector128.Max(a.AsUInt16(), b.AsUInt16()).AsByte();
    [MethodImpl(Inline)]
    public static V128 I16x8AvgrU(V128 a, V128 b)
    {
        if (Sse2.IsSupported) return Sse2.Average(a.AsUInt16(), b.AsUInt16()).AsByte();
        var x = a.AsUInt16();
        var y = b.AsUInt16();
        return ((x | y) - Vector128.ShiftRightLogical(x ^ y, 1)).AsByte();
    }

    [MethodImpl(Inline)] public static V128 I16x8ExtmulLowI8x16S(V128 a, V128 b) => (Vector128.WidenLower(a.AsSByte()) * Vector128.WidenLower(b.AsSByte())).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ExtmulHighI8x16S(V128 a, V128 b) => (Vector128.WidenUpper(a.AsSByte()) * Vector128.WidenUpper(b.AsSByte())).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ExtmulLowI8x16U(V128 a, V128 b) => (Vector128.WidenLower(a) * Vector128.WidenLower(b)).AsByte();
    [MethodImpl(Inline)] public static V128 I16x8ExtmulHighI8x16U(V128 a, V128 b) => (Vector128.WidenUpper(a) * Vector128.WidenUpper(b)).AsByte();

    [MethodImpl(Inline)] public static V128 I32x4Abs(V128 a) => Abs(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Neg(V128 a) => (-a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static int I32x4AllTrue(V128 a) => Vector128.EqualsAny(a.AsUInt32(), Vector128<uint>.Zero) ? 0 : 1;
    [MethodImpl(Inline)] public static int I32x4Bitmask(V128 a) => (int)Vector128.ExtractMostSignificantBits(a.AsUInt32());
    [MethodImpl(Inline)] public static V128 I32x4ExtendLowI16x8S(V128 a) => Vector128.WidenLower(a.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ExtendHighI16x8S(V128 a) => Vector128.WidenUpper(a.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ExtendLowI16x8U(V128 a) => Vector128.WidenLower(a.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ExtendHighI16x8U(V128 a) => Vector128.WidenUpper(a.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Shl(V128 a, int s) => Vector128.ShiftLeft(a.AsUInt32(), s & 31).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ShrS(V128 a, int s) => Vector128.ShiftRightArithmetic(a.AsInt32(), s & 31).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ShrU(V128 a, int s) => Vector128.ShiftRightLogical(a.AsUInt32(), s & 31).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Add(V128 a, V128 b) => (a.AsUInt32() + b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Sub(V128 a, V128 b) => (a.AsUInt32() - b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4Mul(V128 a, V128 b) => (a.AsUInt32() * b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4MinS(V128 a, V128 b) => Vector128.Min(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4MinU(V128 a, V128 b) => Vector128.Min(a.AsUInt32(), b.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4MaxS(V128 a, V128 b) => Vector128.Max(a.AsInt32(), b.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4MaxU(V128 a, V128 b) => Vector128.Max(a.AsUInt32(), b.AsUInt32()).AsByte();

    [MethodImpl(Inline)]
    public static V128 I32x4DotI16x8S(V128 a, V128 b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(a.AsInt16(), b.AsInt16()).AsByte();
        var x = a.AsInt32();
        var y = b.AsInt32();
        // The even lanes sign-extended in place, and the odd ones
        var even = Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(x, 16), 16) * Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(y, 16), 16);
        var odd = Vector128.ShiftRightArithmetic(x, 16) * Vector128.ShiftRightArithmetic(y, 16);
        return (even + odd).AsByte();
    }

    [MethodImpl(Inline)] public static V128 I32x4ExtmulLowI16x8S(V128 a, V128 b) => (Vector128.WidenLower(a.AsInt16()) * Vector128.WidenLower(b.AsInt16())).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ExtmulHighI16x8S(V128 a, V128 b) => (Vector128.WidenUpper(a.AsInt16()) * Vector128.WidenUpper(b.AsInt16())).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ExtmulLowI16x8U(V128 a, V128 b) => (Vector128.WidenLower(a.AsUInt16()) * Vector128.WidenLower(b.AsUInt16())).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4ExtmulHighI16x8U(V128 a, V128 b) => (Vector128.WidenUpper(a.AsUInt16()) * Vector128.WidenUpper(b.AsUInt16())).AsByte();

    [MethodImpl(Inline)] public static V128 I64x2Abs(V128 a) => Abs(a.AsInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Neg(V128 a) => (-a.AsInt64()).AsByte();
    [MethodImpl(Inline)] public static int I64x2AllTrue(V128 a) => Vector128.EqualsAny(a.AsUInt64(), Vector128<ulong>.Zero) ? 0 : 1;
    [MethodImpl(Inline)] public static int I64x2Bitmask(V128 a) => (int)Vector128.ExtractMostSignificantBits(a.AsUInt64());
    [MethodImpl(Inline)] public static V128 I64x2ExtendLowI32x4S(V128 a) => Vector128.WidenLower(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtendHighI32x4S(V128 a) => Vector128.WidenUpper(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtendLowI32x4U(V128 a) => Vector128.WidenLower(a.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtendHighI32x4U(V128 a) => Vector128.WidenUpper(a.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Shl(V128 a, int s) => Vector128.ShiftLeft(a.AsUInt64(), s & 63).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ShrS(V128 a, int s) => Vector128.ShiftRightArithmetic(a.AsInt64(), s & 63).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ShrU(V128 a, int s) => Vector128.ShiftRightLogical(a.AsUInt64(), s & 63).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Add(V128 a, V128 b) => (a.AsUInt64() + b.AsUInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Sub(V128 a, V128 b) => (a.AsUInt64() - b.AsUInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2Mul(V128 a, V128 b) => (a.AsUInt64() * b.AsUInt64()).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtmulLowI32x4S(V128 a, V128 b) => (Vector128.WidenLower(a.AsInt32()) * Vector128.WidenLower(b.AsInt32())).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtmulHighI32x4S(V128 a, V128 b) => (Vector128.WidenUpper(a.AsInt32()) * Vector128.WidenUpper(b.AsInt32())).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtmulLowI32x4U(V128 a, V128 b) => (Vector128.WidenLower(a.AsUInt32()) * Vector128.WidenLower(b.AsUInt32())).AsByte();
    [MethodImpl(Inline)] public static V128 I64x2ExtmulHighI32x4U(V128 a, V128 b) => (Vector128.WidenUpper(a.AsUInt32()) * Vector128.WidenUpper(b.AsUInt32())).AsByte();

    /// <summary>The absolute value that wraps (the most negative value stays itself), as Wasm's abs.</summary>
    [MethodImpl(Inline)]
    private static Vector128<T> Abs<T>(Vector128<T> x)
    {
        var negative = Vector128.LessThan(x, Vector128<T>.Zero);
        return (x ^ negative) - negative;
    }

    // ---- Floating point ----

    // abs and neg change the sign bit only, NaNs included
    [MethodImpl(Inline)] public static V128 F32x4Abs(V128 a) => (a.AsUInt32() & Vector128.Create(0x7FFF_FFFFu)).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Neg(V128 a) => (a.AsUInt32() ^ Vector128.Create(0x8000_0000u)).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Sqrt(V128 a) => Vector128.Sqrt(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Add(V128 a, V128 b) => (a.AsSingle() + b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Sub(V128 a, V128 b) => (a.AsSingle() - b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Mul(V128 a, V128 b) => (a.AsSingle() * b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Div(V128 a, V128 b) => (a.AsSingle() / b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Min(V128 a, V128 b) => Min(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Max(V128 a, V128 b) => Max(a.AsSingle(), b.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Pmin(V128 a, V128 b) => Vector128.ConditionalSelect(Vector128.LessThan(b.AsSingle(), a.AsSingle()), b.AsSingle(), a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Pmax(V128 a, V128 b) => Vector128.ConditionalSelect(Vector128.LessThan(a.AsSingle(), b.AsSingle()), b.AsSingle(), a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Ceil(V128 a) => Vector128.Ceiling(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Floor(V128 a) => Vector128.Floor(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Trunc(V128 a) => Vector128.Truncate(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4Nearest(V128 a) => Vector128.Round(a.AsSingle()).AsByte();

    [MethodImpl(Inline)] public static V128 F64x2Abs(V128 a) => (a.AsUInt64() & Vector128.Create(0x7FFF_FFFF_FFFF_FFFFul)).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Neg(V128 a) => (a.AsUInt64() ^ Vector128.Create(0x8000_0000_0000_0000ul)).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Sqrt(V128 a) => Vector128.Sqrt(a.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Add(V128 a, V128 b) => (a.AsDouble() + b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Sub(V128 a, V128 b) => (a.AsDouble() - b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Mul(V128 a, V128 b) => (a.AsDouble() * b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Div(V128 a, V128 b) => (a.AsDouble() / b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Min(V128 a, V128 b) => Min(a.AsDouble(), b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Max(V128 a, V128 b) => Max(a.AsDouble(), b.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Pmin(V128 a, V128 b) => Vector128.ConditionalSelect(Vector128.LessThan(b.AsDouble(), a.AsDouble()), b.AsDouble(), a.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Pmax(V128 a, V128 b) => Vector128.ConditionalSelect(Vector128.LessThan(a.AsDouble(), b.AsDouble()), b.AsDouble(), a.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Ceil(V128 a) => Vector128.Ceiling(a.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Floor(V128 a) => Vector128.Floor(a.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Trunc(V128 a) => Vector128.Truncate(a.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2Nearest(V128 a) => Vector128.Round(a.AsDouble()).AsByte();

    /// <summary>Wasm's min: a NaN if either lane is one, and -0 below +0.</summary>
    [MethodImpl(Inline)]
    private static Vector128<T> Min<T>(Vector128<T> a, Vector128<T> b)
    {
        // Where the lanes are equal (±0 among them) the sign bits are or-ed: -0 wins
        var min = Vector128.ConditionalSelect(Vector128.Equals(a, b), a | b, Vector128.MinNative(a, b));
        return Vector128.ConditionalSelect(Vector128.IsNaN(a) | Vector128.IsNaN(b), a + b, min);
    }

    /// <summary>Wasm's max: a NaN if either lane is one, and +0 above -0.</summary>
    [MethodImpl(Inline)]
    private static Vector128<T> Max<T>(Vector128<T> a, Vector128<T> b)
    {
        var max = Vector128.ConditionalSelect(Vector128.Equals(a, b), a & b, Vector128.MaxNative(a, b));
        return Vector128.ConditionalSelect(Vector128.IsNaN(a) | Vector128.IsNaN(b), a + b, max);
    }

    // ---- Conversions ----

    [MethodImpl(Inline)] public static V128 I32x4TruncSatF32x4S(V128 a) => Vector128.ConvertToInt32(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 I32x4TruncSatF32x4U(V128 a) => Vector128.ConvertToUInt32(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4ConvertI32x4S(V128 a) => Vector128.ConvertToSingle(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4ConvertI32x4U(V128 a) => Vector128.ConvertToSingle(a.AsUInt32()).AsByte();

    [MethodImpl(Inline)]
    public static V128 I32x4TruncSatF64x2SZero(V128 a)
    {
        // Clamped to the range first, so that the narrow cannot overflow; a NaN converts to 0
        var x = Vector128.Min(Vector128.Max(a.AsDouble(), Vector128.Create((double)int.MinValue)), Vector128.Create((double)int.MaxValue));
        return Vector128.Narrow(Vector128.ConvertToInt64(x), Vector128<long>.Zero).AsByte();
    }

    [MethodImpl(Inline)]
    public static V128 I32x4TruncSatF64x2UZero(V128 a)
    {
        var x = Vector128.Min(Vector128.Max(a.AsDouble(), Vector128<double>.Zero), Vector128.Create((double)uint.MaxValue));
        return Vector128.Narrow(Vector128.ConvertToUInt64(x), Vector128<ulong>.Zero).AsByte();
    }

    [MethodImpl(Inline)] public static V128 F64x2ConvertLowI32x4S(V128 a) => Vector128.ConvertToDouble(Vector128.WidenLower(a.AsInt32())).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2ConvertLowI32x4U(V128 a) => Vector128.ConvertToDouble(Vector128.WidenLower(a.AsUInt32())).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4DemoteF64x2Zero(V128 a) => Vector128.Narrow(a.AsDouble(), Vector128<double>.Zero).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2PromoteLowF32x4(V128 a) => Vector128.WidenLower(a.AsSingle()).AsByte();

    // ---- Relaxed SIMD ----

    [MethodImpl(Inline)] public static V128 I8x16RelaxedSwizzle(V128 a, V128 s) => I8x16Swizzle(a, s);
    [MethodImpl(Inline)] public static V128 I32x4RelaxedTruncF32x4S(V128 a) => I32x4TruncSatF32x4S(a);
    [MethodImpl(Inline)] public static V128 I32x4RelaxedTruncF32x4U(V128 a) => I32x4TruncSatF32x4U(a);
    [MethodImpl(Inline)] public static V128 I32x4RelaxedTruncF64x2SZero(V128 a) => I32x4TruncSatF64x2SZero(a);
    [MethodImpl(Inline)] public static V128 I32x4RelaxedTruncF64x2UZero(V128 a) => I32x4TruncSatF64x2UZero(a);
    [MethodImpl(Inline)] public static V128 F32x4RelaxedMadd(V128 a, V128 b, V128 c) => Vector128.FusedMultiplyAdd(a.AsSingle(), b.AsSingle(), c.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F32x4RelaxedNmadd(V128 a, V128 b, V128 c) => Vector128.FusedMultiplyAdd(F32x4Neg(a).AsSingle(), b.AsSingle(), c.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2RelaxedMadd(V128 a, V128 b, V128 c) => Vector128.FusedMultiplyAdd(a.AsDouble(), b.AsDouble(), c.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 F64x2RelaxedNmadd(V128 a, V128 b, V128 c) => Vector128.FusedMultiplyAdd(F64x2Neg(a).AsDouble(), b.AsDouble(), c.AsDouble()).AsByte();
    [MethodImpl(Inline)] public static V128 I8x16RelaxedLaneselect(V128 a, V128 b, V128 m) => V128Bitselect(a, b, m);
    [MethodImpl(Inline)] public static V128 I16x8RelaxedLaneselect(V128 a, V128 b, V128 m) => V128Bitselect(a, b, m);
    [MethodImpl(Inline)] public static V128 I32x4RelaxedLaneselect(V128 a, V128 b, V128 m) => V128Bitselect(a, b, m);
    [MethodImpl(Inline)] public static V128 I64x2RelaxedLaneselect(V128 a, V128 b, V128 m) => V128Bitselect(a, b, m);
    [MethodImpl(Inline)] public static V128 F32x4RelaxedMin(V128 a, V128 b) => F32x4Min(a, b);
    [MethodImpl(Inline)] public static V128 F32x4RelaxedMax(V128 a, V128 b) => F32x4Max(a, b);
    [MethodImpl(Inline)] public static V128 F64x2RelaxedMin(V128 a, V128 b) => F64x2Min(a, b);
    [MethodImpl(Inline)] public static V128 F64x2RelaxedMax(V128 a, V128 b) => F64x2Max(a, b);
    [MethodImpl(Inline)] public static V128 I16x8RelaxedQ15mulrS(V128 a, V128 b) => I16x8Q15mulrSatS(a, b);

    /// <summary>i16x8.relaxed_dot_i8x16_i7x16_s: both operands signed, the sums wrap.</summary>
    [MethodImpl(Inline)]
    public static V128 I16x8RelaxedDotI8x16I7x16S(V128 a, V128 b)
    {
        var x = a.AsInt16();
        var y = b.AsInt16();
        var even = Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(x, 8), 8) * Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(y, 8), 8);
        var odd = Vector128.ShiftRightArithmetic(x, 8) * Vector128.ShiftRightArithmetic(y, 8);
        return (even + odd).AsByte();
    }

    /// <summary>i32x4.relaxed_dot_i8x16_i7x16_add_s: the dot product of each four signed bytes, plus c.</summary>
    [MethodImpl(Inline)]
    public static V128 I32x4RelaxedDotI8x16I7x16AddS(V128 a, V128 b, V128 c)
    {
        var pairs = I16x8RelaxedDotI8x16I7x16S(a, b);
        return (I32x4ExtaddPairwiseI16x8S(pairs).AsInt32() + c.AsInt32()).AsByte();
    }
}
