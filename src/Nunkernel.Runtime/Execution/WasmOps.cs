using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nunkernel.Runtime.Execution;

/// <summary>
/// Helpers called from generated CIL for operations whose Wasm semantics differ from the plain CIL instructions.
/// Public because generated code references it; not meant to be called directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class WasmOps
{
    // ---- Traps (return the exception; generated code throws it) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Exception OutOfBounds(ulong address) => new WasmTrapException($"out of bounds memory access (address 0x{address:x})");

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Exception Unreachable() => new WasmTrapException("unreachable executed");

    /// <summary>
    /// Why an indirect call found no callee: the index is outside the table, or the entry is empty or holds a
    /// function of another type. <paramref name="table"/> is the address of the table's first entry
    /// (<see cref="FunctionTable.Address"/>) and <paramref name="size"/> its length.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static unsafe Exception IndirectCallTrap(int index, nint table, int size)
    {
        if ((uint)index >= (uint)size) return new WasmTrapException($"undefined element {index} (table index out of bounds)");
        int actualType = *(int*)(table + (nint)index * FunctionTable.EntrySize + FunctionTable.TypeIdOffset);
        return actualType == FunctionTable.NoType
            ? new WasmTrapException($"uninitialized element {index} (call_indirect)")
            : new WasmTrapException($"indirect call type mismatch (element {index})");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception InvalidConversion(double value)
        => double.IsNaN(value) ? new WasmTrapException("invalid conversion to integer") : new WasmTrapException("integer overflow");

    // ---- Integers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32RemS(int a, int b) => b == -1 ? 0 : a % b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64RemS(long a, long b) => b == -1 ? 0 : a % b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32Rotl(int a, int b) => (int)BitOperations.RotateLeft((uint)a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32Rotr(int a, int b) => (int)BitOperations.RotateRight((uint)a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64Rotl(long a, long b) => (long)BitOperations.RotateLeft((ulong)a, (int)b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64Rotr(long a, long b) => (long)BitOperations.RotateRight((ulong)a, (int)b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32Clz(int a) => BitOperations.LeadingZeroCount((uint)a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32Ctz(int a) => BitOperations.TrailingZeroCount(a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32Popcnt(int a) => BitOperations.PopCount((uint)a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64Clz(long a) => BitOperations.LeadingZeroCount((ulong)a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64Ctz(long a) => BitOperations.TrailingZeroCount(a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64Popcnt(long a) => BitOperations.PopCount((ulong)a);

    // ---- select ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SelectI32(int a, int b, int c) => c != 0 ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SelectI64(long a, long b, int c) => c != 0 ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SelectF32(float a, float b, int c) => c != 0 ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double SelectF64(double a, double b, int c) => c != 0 ? a : b;

    // ---- Floating point ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F32Nearest(float x) => MathF.Round(x, MidpointRounding.ToEven);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double F64Nearest(double x) => Math.Round(x, MidpointRounding.ToEven);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F32Min(float a, float b) => float.IsNaN(a) || float.IsNaN(b) ? float.NaN : MathF.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F32Max(float a, float b) => float.IsNaN(a) || float.IsNaN(b) ? float.NaN : MathF.Max(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double F64Min(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double F64Max(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Max(a, b);

    // ---- Conversions (trapping) ----

    public static int I32TruncF32S(float x)
    {
        if (!(x >= -2147483648f && x < 2147483648f)) throw InvalidConversion(x);
        return (int)x;
    }

    public static int I32TruncF32U(float x)
    {
        if (!(x > -1f && x < 4294967296f)) throw InvalidConversion(x);
        return (int)(uint)x;
    }

    public static int I32TruncF64S(double x)
    {
        if (!(x > -2147483649.0 && x < 2147483648.0)) throw InvalidConversion(x);
        return (int)x;
    }

    public static int I32TruncF64U(double x)
    {
        if (!(x > -1.0 && x < 4294967296.0)) throw InvalidConversion(x);
        return (int)(uint)x;
    }

    public static long I64TruncF32S(float x)
    {
        if (!(x >= -9223372036854775808f && x < 9223372036854775808f)) throw InvalidConversion(x);
        return (long)x;
    }

    public static long I64TruncF32U(float x)
    {
        if (!(x > -1f && x < 18446744073709551616f)) throw InvalidConversion(x);
        return (long)(ulong)x;
    }

    public static long I64TruncF64S(double x)
    {
        if (!(x >= -9223372036854775808.0 && x < 9223372036854775808.0)) throw InvalidConversion(x);
        return (long)x;
    }

    public static long I64TruncF64U(double x)
    {
        if (!(x > -1.0 && x < 18446744073709551616.0)) throw InvalidConversion(x);
        return (long)(ulong)x;
    }

    // ---- Conversions (saturating) ----

    public static int I32TruncSatF32S(float x)
        => float.IsNaN(x) ? 0 : x <= -2147483648f ? int.MinValue : x >= 2147483648f ? int.MaxValue : (int)x;

    public static int I32TruncSatF32U(float x)
        => float.IsNaN(x) || x <= -1f ? 0 : x >= 4294967296f ? -1 : (int)(uint)x;

    public static int I32TruncSatF64S(double x)
        => double.IsNaN(x) ? 0 : x <= -2147483648.0 ? int.MinValue : x >= 2147483647.0 ? int.MaxValue : (int)x;

    public static int I32TruncSatF64U(double x)
        => double.IsNaN(x) || x <= -1.0 ? 0 : x >= 4294967295.0 ? -1 : (int)(uint)x;

    public static long I64TruncSatF32S(float x)
        => float.IsNaN(x) ? 0 : x <= -9223372036854775808f ? long.MinValue : x >= 9223372036854775808f ? long.MaxValue : (long)x;

    public static long I64TruncSatF32U(float x)
        => float.IsNaN(x) || x <= -1f ? 0 : x >= 18446744073709551616f ? -1 : (long)(ulong)x;

    public static long I64TruncSatF64S(double x)
        => double.IsNaN(x) ? 0 : x <= -9223372036854775808.0 ? long.MinValue : x >= 9223372036854775808.0 ? long.MaxValue : (long)x;

    public static long I64TruncSatF64U(double x)
        => double.IsNaN(x) || x <= -1.0 ? 0 : x >= 18446744073709551616.0 ? -1 : (long)(ulong)x;

    // ---- Conversions from unsigned 64-bit integers to floating point (without double rounding) ----

    public static float F32ConvertI64U(long x)
    {
        if (x >= 0) return x;
        ulong v = (ulong)x;
        ulong half = (v >> 1) | (v & 1);
        return (float)(long)half * 2f;
    }

    public static double F64ConvertI64U(long x)
    {
        if (x >= 0) return x;
        ulong v = (ulong)x;
        ulong half = (v >> 1) | (v & 1);
        return (double)(long)half * 2.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F32ConvertI32U(int x) => (float)(uint)x;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double F64ConvertI32U(int x) => (uint)x;

    // ---- Reinterpretation ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I32ReinterpretF32(float x) => BitConverter.SingleToInt32Bits(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long I64ReinterpretF64(double x) => BitConverter.DoubleToInt64Bits(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F32ReinterpretI32(int x) => BitConverter.Int32BitsToSingle(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double F64ReinterpretI64(long x) => BitConverter.Int64BitsToDouble(x);

    // ---- Memory ----

    public static int MemoryGrow(int delta, ulong size)
    {
        // The upstream host gives the kernel a fixed-size memory. Only a grow by 0 pages succeeds.
        return delta == 0 ? (int)(size >> 16) : -1;
    }

    public static void MemoryFill(int dest, int value, int count, byte* mem, ulong size)
    {
        ulong d = (uint)dest, n = (uint)count;
        if (d + n > size) throw OutOfBounds(d + n);
        if (n != 0) NativeMemory.Fill(mem + d, (nuint)n, (byte)value);
    }

    public static void MemoryCopy(int dest, int src, int count, byte* mem, ulong size)
    {
        ulong d = (uint)dest, s = (uint)src, n = (uint)count;
        if (d + n > size || s + n > size) throw OutOfBounds(Math.Max(d, s) + n);
        if (n != 0) Buffer.MemoryCopy(mem + s, mem + d, (long)(size - d), (long)n);
    }

    public static void MemoryInit(int dest, int src, int count, byte[]? segment, byte* mem, ulong size)
    {
        ulong d = (uint)dest, s = (uint)src, n = (uint)count;
        ulong segLen = (ulong)(segment?.Length ?? 0);
        if (d + n > size || s + n > segLen) throw OutOfBounds(d + n);
        if (n != 0) segment.AsSpan((int)s, (int)n).CopyTo(new Span<byte>(mem + d, (int)n));
    }
}
