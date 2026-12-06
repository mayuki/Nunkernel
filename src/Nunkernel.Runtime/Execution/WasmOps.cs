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

    // ---- Atomics (the threads proposal) ----
    // The address is the native one; every access is sequentially consistent. A store is an exchange (a volatile
    // write is no barrier for the reads that follow it), and what Interlocked lacks is a loop of compare-exchanges.
    // The narrow ones take and return their value in an int, zero-extended.

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Exception UnalignedAtomic() => new WasmTrapException("unaligned atomic access");

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Exception WaitNotShared() => new WasmTrapException("atomic wait on a memory that is not shared");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Aligned(byte* p, nint mask)
    {
        if (((nint)p & mask) != 0) throw UnalignedAtomic();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicLoad8(byte* p) => Volatile.Read(ref *p);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicLoad16(byte* p)
    {
        Aligned(p, 1);
        return Volatile.Read(ref *(ushort*)p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicLoad32(byte* p)
    {
        Aligned(p, 3);
        return Volatile.Read(ref *(int*)p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicLoad64(byte* p)
    {
        Aligned(p, 7);
        return Volatile.Read(ref *(long*)p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AtomicStore8(byte* p, int value) => Interlocked.Exchange(ref *p, (byte)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AtomicStore16(byte* p, int value)
    {
        Aligned(p, 1);
        Interlocked.Exchange(ref *(ushort*)p, (ushort)value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AtomicStore32(byte* p, int value)
    {
        Aligned(p, 3);
        Interlocked.Exchange(ref *(int*)p, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AtomicStore64(byte* p, long value)
    {
        Aligned(p, 7);
        Interlocked.Exchange(ref *(long*)p, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicExchange8(byte* p, int value) => Interlocked.Exchange(ref *p, (byte)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicExchange16(byte* p, int value)
    {
        Aligned(p, 1);
        return Interlocked.Exchange(ref *(ushort*)p, (ushort)value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicExchange32(byte* p, int value)
    {
        Aligned(p, 3);
        return Interlocked.Exchange(ref *(int*)p, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicExchange64(byte* p, long value)
    {
        Aligned(p, 7);
        return Interlocked.Exchange(ref *(long*)p, value);
    }

    /// <summary>Stores <paramref name="replacement"/> if the value is <paramref name="expected"/> (cut to the width); returns the value found.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicCompareExchange8(byte* p, int expected, int replacement) => Interlocked.CompareExchange(ref *p, (byte)replacement, (byte)expected);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicCompareExchange16(byte* p, int expected, int replacement)
    {
        Aligned(p, 1);
        return Interlocked.CompareExchange(ref *(ushort*)p, (ushort)replacement, (ushort)expected);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicCompareExchange32(byte* p, int expected, int replacement)
    {
        Aligned(p, 3);
        return Interlocked.CompareExchange(ref *(int*)p, replacement, expected);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicCompareExchange64(byte* p, long expected, long replacement)
    {
        Aligned(p, 7);
        return Interlocked.CompareExchange(ref *(long*)p, replacement, expected);
    }

    // Add returns the old value, as the instruction does (Interlocked.Add returns the new one); a subtraction is the
    // addition of the negated operand
    public static int AtomicAdd8(byte* p, int value)
    {
        byte old = Volatile.Read(ref *p);
        while (true)
        {
            byte seen = Interlocked.CompareExchange(ref *p, (byte)(old + value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    public static int AtomicAdd16(byte* p, int value)
    {
        Aligned(p, 1);
        ref ushort location = ref *(ushort*)p;
        ushort old = Volatile.Read(ref location);
        while (true)
        {
            ushort seen = Interlocked.CompareExchange(ref location, (ushort)(old + value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicAdd32(byte* p, int value)
    {
        Aligned(p, 3);
        return Interlocked.Add(ref *(int*)p, value) - value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicAdd64(byte* p, long value)
    {
        Aligned(p, 7);
        return Interlocked.Add(ref *(long*)p, value) - value;
    }

    public static int AtomicAnd8(byte* p, int value)
    {
        byte old = Volatile.Read(ref *p);
        while (true)
        {
            byte seen = Interlocked.CompareExchange(ref *p, (byte)(old & value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    public static int AtomicAnd16(byte* p, int value)
    {
        Aligned(p, 1);
        ref ushort location = ref *(ushort*)p;
        ushort old = Volatile.Read(ref location);
        while (true)
        {
            ushort seen = Interlocked.CompareExchange(ref location, (ushort)(old & value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicAnd32(byte* p, int value)
    {
        Aligned(p, 3);
        return Interlocked.And(ref *(int*)p, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicAnd64(byte* p, long value)
    {
        Aligned(p, 7);
        return Interlocked.And(ref *(long*)p, value);
    }

    public static int AtomicOr8(byte* p, int value)
    {
        byte old = Volatile.Read(ref *p);
        while (true)
        {
            byte seen = Interlocked.CompareExchange(ref *p, (byte)(old | value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    public static int AtomicOr16(byte* p, int value)
    {
        Aligned(p, 1);
        ref ushort location = ref *(ushort*)p;
        ushort old = Volatile.Read(ref location);
        while (true)
        {
            ushort seen = Interlocked.CompareExchange(ref location, (ushort)(old | value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicOr32(byte* p, int value)
    {
        Aligned(p, 3);
        return Interlocked.Or(ref *(int*)p, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicOr64(byte* p, long value)
    {
        Aligned(p, 7);
        return Interlocked.Or(ref *(long*)p, value);
    }

    public static int AtomicXor8(byte* p, int value)
    {
        byte old = Volatile.Read(ref *p);
        while (true)
        {
            byte seen = Interlocked.CompareExchange(ref *p, (byte)(old ^ value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    public static int AtomicXor16(byte* p, int value)
    {
        Aligned(p, 1);
        ref ushort location = ref *(ushort*)p;
        ushort old = Volatile.Read(ref location);
        while (true)
        {
            ushort seen = Interlocked.CompareExchange(ref location, (ushort)(old ^ value), old);
            if (seen == old) return old;
            old = seen;
        }
    }

    public static int AtomicXor32(byte* p, int value)
    {
        Aligned(p, 3);
        ref int location = ref *(int*)p;
        int old = Volatile.Read(ref location);
        while (true)
        {
            int seen = Interlocked.CompareExchange(ref location, old ^ value, old);
            if (seen == old) return old;
            old = seen;
        }
    }

    public static long AtomicXor64(byte* p, long value)
    {
        Aligned(p, 7);
        ref long location = ref *(long*)p;
        long old = Volatile.Read(ref location);
        while (true)
        {
            long seen = Interlocked.CompareExchange(ref location, old ^ value, old);
            if (seen == old) return old;
            old = seen;
        }
    }

    /// <summary>memory.atomic.wait32: 0 when notified, 1 when the value is not the expected one, 2 after the timeout (nanoseconds; negative: none).</summary>
    public static int AtomicWait32(byte* p, int expected, long timeout)
    {
        Aligned(p, 3);
        return AtomicWaiters.Wait32((int*)p, expected, timeout);
    }

    public static int AtomicWait64(byte* p, long expected, long timeout)
    {
        Aligned(p, 7);
        return AtomicWaiters.Wait64((long*)p, expected, timeout);
    }

    /// <summary>A wait on a memory that is not shared traps (once its address has passed the checks).</summary>
    public static int AtomicWait32NotShared(byte* p, int expected, long timeout)
    {
        Aligned(p, 3);
        throw WaitNotShared();
    }

    public static int AtomicWait64NotShared(byte* p, long expected, long timeout)
    {
        Aligned(p, 7);
        throw WaitNotShared();
    }

    /// <summary>memory.atomic.notify: wakes up to <paramref name="count"/> (unsigned) waiters at the address; returns how many.</summary>
    public static int AtomicNotify(byte* p, int count)
    {
        Aligned(p, 3);
        return AtomicWaiters.Notify(p, count);
    }
}
