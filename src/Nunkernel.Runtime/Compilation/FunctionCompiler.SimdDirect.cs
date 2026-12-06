using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// The SIMD instructions that are calls of <see cref="Vector128"/>'s own APIs in the IL rather than of their
/// <see cref="Execution.SimdOps"/> helper. The JIT expands those APIs as intrinsics wherever they are called, while it
/// inlines nothing into a method that has come close to the locals it tracks (JitMaxLocalsToTrack, 1,024: 90% of
/// them, its own temporaries counted), as kwemu's large modules do: there each helper stayed a call, and a lane access
/// in it, its lane no longer a constant, took the slow path. For the same reason the APIs that only call an operator
/// of <see cref="Vector128{T}"/> (Add, Xor, ShiftLeft, ...) are that operator (<see cref="OperatorOf"/>).
/// A v128 stays a vector of bytes between instructions; an instruction on other lanes reinterprets its operands with
/// <see cref="Vector128.As{TFrom, TTo}"/> (no instruction at all) and its result back. The instructions that no single
/// API matches (the relaxed ones, extended multiplications, pairwise additions and the like) keep their helper.
/// </summary>
internal sealed partial class FunctionCompiler
{
    private delegate void SimdEmitter(FunctionCompiler compiler, in Instruction ins);

    /// <summary>An instruction's direct form and what it emits, in the units of <see cref="Cost"/>.</summary>
    private sealed record SimdDirect(SimdEmitter Emit, int Bytes, int Instructions, int LocalRefs = 0);

    /// <summary>The direct form of each instruction that has one, by sub-opcode; null where the helper is called.</summary>
    private static readonly SimdDirect?[] s_simdDirect = BuildSimdDirect();

    // What the pieces of a direct form emit: a call (of an API, of As), a temporary's stloc or ldloc (taken as the
    // stloc.s form), a lane's ldc.i4 (taken as the ldc.i4.s form) and a v128 constant (ldc.i8, ldc.i8, Create, As)
    private const int CallBytes = 5, LocalBytes = 2, LaneBytes = 2, ConstBytes = 9 + 9 + CallBytes + CallBytes, ConstInstructions = 4;

    private static readonly MethodInfo s_vectorCreate = typeof(Vector128).GetMethod(nameof(Vector128.Create), [typeof(long), typeof(long)])!;
    private static readonly MethodInfo s_vectorShuffle = typeof(Vector128).GetMethod(nameof(Vector128.Shuffle), [typeof(Vector128<byte>), typeof(Vector128<byte>)])!;
    private static readonly MethodInfo s_vectorOr = VectorApi(nameof(Vector128.BitwiseOr), typeof(byte), 2)!;
    private static readonly MethodInfo s_vectorAnd = VectorApi(nameof(Vector128.BitwiseAnd), typeof(byte), 2)!;
    private static readonly MethodInfo s_vectorXor = VectorApi(nameof(Vector128.Xor), typeof(byte), 2)!;
    private static readonly MethodInfo s_vectorAndNot = VectorApi(nameof(Vector128.AndNot), typeof(byte), 2)!;

    /// <summary>Whether <paramref name="sub"/> is emitted as a <see cref="Vector128"/> API rather than a helper call.</summary>
    internal static bool IsSimdDirect(int sub) => (uint)sub < (uint)s_simdDirect.Length && s_simdDirect[sub] is not null
        || SimdInstructions.GetImmediate(sub) is SimdImmediate.Memory or SimdImmediate.MemoryLane && SimdAccessDirect(sub);

    private static SimdDirect?[] BuildSimdDirect()
    {
        var table = new SimdDirect?[SimdInstructions.Count];
        for (int sub = 0; sub < table.Length; sub++)
        {
            if (SimdInstructions.GetName(sub) is not { } name) continue;
            if (SimdInstructions.GetImmediate(sub) is SimdImmediate.Memory or SimdImmediate.MemoryLane) continue;
            table[sub] = DirectSimd(name);
        }
        return table;
    }

    private static SimdDirect? DirectSimd(string name)
    {
        int dot = name.IndexOf('.');
        string shape = name[..dot], op = name[(dot + 1)..];
        if (op.StartsWith("relaxed_", StringComparison.Ordinal)) return null;
        var s = LaneType(shape, unsigned: false);
        var u = LaneType(shape, unsigned: true);
        bool f = shape[0] == 'f';
        return op switch
        {
            "const" => new(static (c, in ins) => c.EmitV128Const(ins.Imm, ins.Imm2), ConstBytes, ConstInstructions),
            "shuffle" => new(static (c, in ins) => c.EmitShuffle(ins.Imm, ins.Imm2), 0, 0), // see ShuffleCost
            "not" => Unary(typeof(byte), nameof(Vector128.OnesComplement)),
            "and" => Binary(typeof(byte), nameof(Vector128.BitwiseAnd)),
            "or" => Binary(typeof(byte), nameof(Vector128.BitwiseOr)),
            "xor" => Binary(typeof(byte), nameof(Vector128.Xor)),
            "andnot" => Binary(typeof(byte), nameof(Vector128.AndNot)),
            "bitselect" => new(static (c, in _) => c.EmitBitselect(), 5 * LocalBytes + 3 * CallBytes, 8, 5),
            "any_true" => new(static (c, in _) => c.EmitAnyTrue(), 2 * CallBytes + 2, 4),
            _ when s is null => null,
            "splat" => Splat(s),
            "extract_lane" or "extract_lane_s" => ExtractLane(s),
            "extract_lane_u" => ExtractLane(u!),
            "replace_lane" => ReplaceLane(s),
            "eq" => Binary(s, nameof(Vector128.Equals)),
            "ne" => Binary(s, nameof(Vector128.Equals), not: true),
            "lt" or "lt_s" => Binary(s, nameof(Vector128.LessThan)),
            "lt_u" => Binary(u!, nameof(Vector128.LessThan)),
            "gt" or "gt_s" => Binary(s, nameof(Vector128.GreaterThan)),
            "gt_u" => Binary(u!, nameof(Vector128.GreaterThan)),
            "le" or "le_s" => Binary(s, nameof(Vector128.LessThanOrEqual)),
            "le_u" => Binary(u!, nameof(Vector128.LessThanOrEqual)),
            "ge" or "ge_s" => Binary(s, nameof(Vector128.GreaterThanOrEqual)),
            "ge_u" => Binary(u!, nameof(Vector128.GreaterThanOrEqual)),
            "add" => Binary(s, nameof(Vector128.Add)),
            "sub" => Binary(s, nameof(Vector128.Subtract)),
            "mul" => Binary(s, nameof(Vector128.Multiply)),
            "div" => Binary(s, nameof(Vector128.Divide)),
            // Integers only: Vector128's float minimum and maximum treat NaN and -0 otherwise
            "min_s" => Binary(s, nameof(Vector128.Min)),
            "min_u" => Binary(u!, nameof(Vector128.Min)),
            "max_s" => Binary(s, nameof(Vector128.Max)),
            "max_u" => Binary(u!, nameof(Vector128.Max)),
            "add_sat_s" => Binary(s, "AddSaturate"),
            "add_sat_u" => Binary(u!, "AddSaturate"),
            "sub_sat_s" => Binary(s, "SubtractSaturate"),
            "sub_sat_u" => Binary(u!, "SubtractSaturate"),
            "shl" => Shift(s, nameof(Vector128.ShiftLeft)),
            "shr_s" => Shift(s, nameof(Vector128.ShiftRightArithmetic)),
            "shr_u" => Shift(u!, nameof(Vector128.ShiftRightLogical)),
            // A float's sign flips or clears, NaN included, which Negate (0 - x) would not do for zero
            "neg" when f => SignBit(f32: s == typeof(float), clear: false),
            "abs" when f => SignBit(f32: s == typeof(float), clear: true),
            "neg" => Unary(s, nameof(Vector128.Negate)),
            "abs" => Unary(s, nameof(Vector128.Abs)),
            "sqrt" => Unary(s, nameof(Vector128.Sqrt)),
            "ceil" => Unary(s, nameof(Vector128.Ceiling)),
            "floor" => Unary(s, nameof(Vector128.Floor)),
            "trunc" => Unary(s, "Truncate"),
            "nearest" => Unary(s, "Round"),
            "all_true" => AllTrue(s),
            "bitmask" => Bitmask(s),
            "extend_low_i8x16_s" or "extend_low_i16x8_s" or "extend_low_i32x4_s" => Unary(LaneType(op[11..16], false)!, nameof(Vector128.WidenLower)),
            "extend_low_i8x16_u" or "extend_low_i16x8_u" or "extend_low_i32x4_u" => Unary(LaneType(op[11..16], true)!, nameof(Vector128.WidenLower)),
            "extend_high_i8x16_s" or "extend_high_i16x8_s" or "extend_high_i32x4_s" => Unary(LaneType(op[12..17], false)!, nameof(Vector128.WidenUpper)),
            "extend_high_i8x16_u" or "extend_high_i16x8_u" or "extend_high_i32x4_u" => Unary(LaneType(op[12..17], true)!, nameof(Vector128.WidenUpper)),
            "narrow_i16x8_s" or "narrow_i32x4_s" => Binary(LaneType(op[7..12], false)!, "NarrowWithSaturation"),
            "convert_i32x4_s" when s == typeof(float) => Unary(typeof(int), nameof(Vector128.ConvertToSingle)),
            "trunc_sat_f32x4_s" => Unary(typeof(float), nameof(Vector128.ConvertToInt32)),
            "trunc_sat_f32x4_u" => Unary(typeof(float), nameof(Vector128.ConvertToUInt32)),
            _ => null,
        };
    }

    private static Type? LaneType(string shape, bool unsigned) => shape switch
    {
        "i8x16" => unsigned ? typeof(byte) : typeof(sbyte),
        "i16x8" => unsigned ? typeof(ushort) : typeof(short),
        "i32x4" => unsigned ? typeof(uint) : typeof(int),
        "i64x2" => unsigned ? typeof(ulong) : typeof(long),
        "f32x4" => typeof(float),
        "f64x2" => typeof(double),
        _ => null,
    };

    // ---- Vector128's APIs ----

    /// <summary><c>Vector128.<paramref name="name"/>&lt;T&gt;</c> of <paramref name="arity"/> vectors of T.</summary>
    private static MethodInfo? Generic(string name, Type lane, int arity)
    {
        var vector = typeof(Vector128<>).MakeGenericType(Type.MakeGenericMethodParameter(0));
        var method = typeof(Vector128).GetMethod(name, 1, [.. Enumerable.Repeat(vector, arity)]);
        return method?.MakeGenericMethod(lane);
    }

    /// <summary>
    /// A <c>Vector128.<paramref name="name"/></c> of exactly these parameters, or else its generic form; for the APIs
    /// that only call an operator of <see cref="Vector128{T}"/>, that operator. The JIT knows the operators as
    /// intrinsics but expands such an API only by inlining it, and it inlines nothing more into a method that has
    /// come close to the locals it tracks (JitMaxLocalsToTrack, 1,024), as kwemu's large modules do: there an Add
    /// stayed a call.
    /// </summary>
    private static MethodInfo? VectorApi(string name, Type lane, int arity)
    {
        var vector = typeof(Vector128<>).MakeGenericType(lane);
        if (OperatorOf(name) is { } op && vector.GetMethod(op, [.. Enumerable.Repeat(vector, arity)]) is { } method) return method;
        return typeof(Vector128).GetMethod(name, 0, [.. Enumerable.Repeat(vector, arity)]) ?? Generic(name, lane, arity);
    }

    /// <summary>The operator of <see cref="Vector128{T}"/> that the API <paramref name="name"/> is a call of.</summary>
    private static string? OperatorOf(string name) => name switch
    {
        nameof(Vector128.Add) => "op_Addition",
        nameof(Vector128.Subtract) => "op_Subtraction",
        nameof(Vector128.Multiply) => "op_Multiply",
        nameof(Vector128.Divide) => "op_Division",
        nameof(Vector128.BitwiseAnd) => "op_BitwiseAnd",
        nameof(Vector128.BitwiseOr) => "op_BitwiseOr",
        nameof(Vector128.Xor) => "op_ExclusiveOr",
        nameof(Vector128.OnesComplement) => "op_OnesComplement",
        nameof(Vector128.Negate) => "op_UnaryNegation",
        nameof(Vector128.ShiftLeft) => "op_LeftShift",
        nameof(Vector128.ShiftRightArithmetic) => "op_RightShift",
        nameof(Vector128.ShiftRightLogical) => "op_UnsignedRightShift",
        _ => null,
    };

    private static MethodInfo VectorAs(Type from, Type to) => typeof(Vector128).GetMethod(nameof(Vector128.As))!.MakeGenericMethod(from, to);

    /// <summary>The lane type of a method's <see cref="Vector128{T}"/> result.</summary>
    private static Type ResultLane(MethodInfo method) => method.ReturnType.GetGenericArguments()[0];

    /// <summary>What <see cref="EmitAs"/> emits: one call, or nothing.</summary>
    private static int AsCount(Type from, Type to) => from == to ? 0 : 1;

    private void EmitAs(Type from, Type to)
    {
        if (from != to) _il.Emit(OpCodes.Call, VectorAs(from, to));
    }

    // ---- Emitters ----

    private static SimdDirect? Unary(Type lane, string name)
    {
        if (VectorApi(name, lane, 1) is not { } method) return null;
        var result = ResultLane(method);
        int calls = 1 + AsCount(typeof(byte), lane) + AsCount(result, typeof(byte));
        return new((c, in _) =>
        {
            c.EmitAs(typeof(byte), lane);
            c._il.Emit(OpCodes.Call, method);
            c.EmitAs(result, typeof(byte));
        }, calls * CallBytes, calls);
    }

    private static SimdDirect? Binary(Type lane, string name, bool not = false)
    {
        if (VectorApi(name, lane, 2) is not { } method) return null;
        var result = ResultLane(method);
        var complement = not ? VectorApi(nameof(Vector128.OnesComplement), result, 1) : null;
        int calls = 1 + (not ? 1 : 0) + 2 * AsCount(typeof(byte), lane) + AsCount(result, typeof(byte));
        int locals = lane == typeof(byte) ? 0 : 2; // the top operand kept while the other is reinterpreted
        return new((c, in _) =>
        {
            c.EmitReinterpretOperands(lane, 2);
            c._il.Emit(OpCodes.Call, method);
            if (complement is not null) c._il.Emit(OpCodes.Call, complement);
            c.EmitAs(result, typeof(byte));
        }, calls * CallBytes + locals * LocalBytes, calls + locals, locals);
    }

    /// <summary>Reinterprets the top <paramref name="count"/> (one or two) vectors as vectors of <paramref name="lane"/>.</summary>
    private void EmitReinterpretOperands(Type lane, int count)
    {
        if (lane == typeof(byte)) return;
        if (count == 1)
        {
            EmitAs(typeof(byte), lane);
            return;
        }
        var top = Temp(ValType.V128, 0);
        _il.Emit(OpCodes.Stloc, top);
        EmitAs(typeof(byte), lane);
        _il.Emit(OpCodes.Ldloc, top);
        EmitAs(typeof(byte), lane);
    }

    private static SimdDirect? Shift(Type lane, string name)
    {
        var vector = typeof(Vector128<>).MakeGenericType(lane);
        var method = (OperatorOf(name) is { } op ? vector.GetMethod(op, [vector, typeof(int)]) : null) ?? typeof(Vector128).GetMethod(name, 0, [vector, typeof(int)]);
        if (method is null) return null;
        int mask = System.Runtime.InteropServices.Marshal.SizeOf(lane) * 8 - 1;
        int calls = 1 + 2 * AsCount(typeof(byte), lane);
        int locals = lane == typeof(byte) ? 0 : 2;
        return new((c, in _) =>
        {
            // The count is taken modulo the lane's width
            c.EmitI32Const(mask);
            c._il.Emit(OpCodes.And);
            if (lane != typeof(byte))
            {
                var count = c.Temp(ValType.I32, 0);
                c._il.Emit(OpCodes.Stloc, count);
                c.EmitAs(typeof(byte), lane);
                c._il.Emit(OpCodes.Ldloc, count);
            }
            c._il.Emit(OpCodes.Call, method);
            c.EmitAs(lane, typeof(byte));
        }, LaneBytes + 1 + calls * CallBytes + locals * LocalBytes, 2 + calls + locals, locals);
    }

    private static SimdDirect? Splat(Type lane)
    {
        if (typeof(Vector128).GetMethod(nameof(Vector128.Create), [lane]) is not { } method) return null;
        int calls = 1 + AsCount(lane, typeof(byte));
        return new((c, in _) =>
        {
            c._il.Emit(OpCodes.Call, method);
            c.EmitAs(lane, typeof(byte));
        }, calls * CallBytes, calls);
    }

    private static SimdDirect? ExtractLane(Type lane)
    {
        if (Generic1(nameof(Vector128.GetElement), lane) is not { } method) return null;
        int calls = 1 + AsCount(typeof(byte), lane);
        return new((c, in ins) =>
        {
            c.EmitAs(typeof(byte), lane);
            c.EmitI32Const(ins.Lane);
            c._il.Emit(OpCodes.Call, method);
        }, LaneBytes + calls * CallBytes, 1 + calls);
    }

    private static SimdDirect? ReplaceLane(Type lane)
    {
        if (Generic1(nameof(Vector128.WithElement), lane) is not { } method) return null;
        int calls = 1 + 2 * AsCount(typeof(byte), lane);
        var scalar = lane == typeof(float) ? ValType.F32 : lane == typeof(double) ? ValType.F64 : lane == typeof(long) ? ValType.I64 : ValType.I32;
        return new((c, in ins) =>
        {
            var x = c.Temp(scalar, 0);
            c._il.Emit(OpCodes.Stloc, x);
            c.EmitAs(typeof(byte), lane);
            c.EmitI32Const(ins.Lane);
            c._il.Emit(OpCodes.Ldloc, x);
            c._il.Emit(OpCodes.Call, method);
            c.EmitAs(lane, typeof(byte));
        }, 2 * LocalBytes + LaneBytes + calls * CallBytes, 3 + calls, 2);
    }

    /// <summary>GetElement or WithElement of <paramref name="lane"/>, generic over the lane type with a vector first.</summary>
    private static MethodInfo? Generic1(string name, Type lane)
        => typeof(Vector128).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == name && m.IsGenericMethodDefinition && m.GetParameters()[0].ParameterType.IsGenericType)
            ?.MakeGenericMethod(lane);

    private static SimdDirect? AllTrue(Type lane)
    {
        if (Generic(nameof(Vector128.EqualsAny), lane, 2) is not { } method) return null;
        var zero = typeof(Vector128<>).MakeGenericType(lane).GetProperty(nameof(Vector128<byte>.Zero))!.GetMethod!;
        int calls = 2 + AsCount(typeof(byte), lane);
        return new((c, in _) =>
        {
            // No lane is zero
            c.EmitAs(typeof(byte), lane);
            c._il.Emit(OpCodes.Call, zero);
            c._il.Emit(OpCodes.Call, method);
            c._il.Emit(OpCodes.Ldc_I4_0);
            c._il.Emit(OpCodes.Ceq);
        }, calls * CallBytes + 2, calls + 2);
    }

    private static SimdDirect? Bitmask(Type lane)
    {
        if (typeof(Vector128).GetMethod(nameof(Vector128.ExtractMostSignificantBits)) is not { } method) return null;
        var instance = method.MakeGenericMethod(lane);
        int calls = 1 + AsCount(typeof(byte), lane);
        return new((c, in _) =>
        {
            c.EmitAs(typeof(byte), lane);
            c._il.Emit(OpCodes.Call, instance);
        }, calls * CallBytes, calls);
    }

    private static SimdDirect SignBit(bool f32, bool clear)
    {
        long sign = f32 ? unchecked((long)0x8000_0000_8000_0000) : long.MinValue;
        return new((c, in _) =>
        {
            c.EmitV128Const(sign, sign);
            c._il.Emit(OpCodes.Call, clear ? s_vectorAndNot : s_vectorXor);
        }, ConstBytes + CallBytes, ConstInstructions + 1);
    }

    /// <summary>What <see cref="EmitShuffle"/> emits for these indices.</summary>
    private static (int Bytes, int Instructions, int LocalRefs) ShuffleCost(long low, long high)
    {
        Span<byte> indices = stackalloc byte[16];
        BitConverter.TryWriteBytes(indices, low);
        BitConverter.TryWriteBytes(indices[8..], high);
        bool fromA = indices.IndexOfAnyInRange((byte)0, (byte)15) >= 0, fromB = indices.IndexOfAnyExceptInRange((byte)0, (byte)15) >= 0;
        // The second operand to a temporary; per operand used, a constant and a Shuffle; an OR, or a pop and a reload
        int shuffle = ConstBytes + CallBytes, shuffleInstructions = ConstInstructions + 1;
        return (fromA, fromB) switch
        {
            (true, true) => (2 * LocalBytes + 2 * shuffle + CallBytes, 3 + 2 * shuffleInstructions, 2),
            (true, false) => (LocalBytes + shuffle, 1 + shuffleInstructions, 1),
            _ => (2 * LocalBytes + 1 + shuffle, 3 + shuffleInstructions, 2),
        };
    }

    private void EmitV128Const(long low, long high)
    {
        _il.Emit(OpCodes.Ldc_I8, low);
        _il.Emit(OpCodes.Ldc_I8, high);
        _il.Emit(OpCodes.Call, s_vectorCreate);
        EmitAs(typeof(long), typeof(byte));
    }

    /// <summary>
    /// i8x16.shuffle as Vector128.Shuffle of constant indices, which the JIT turns into a byte shuffle (or better):
    /// one when every lane comes from the same operand, else one of each, an index out of range giving zero, ORed.
    /// </summary>
    private void EmitShuffle(long low, long high)
    {
        Span<byte> indices = stackalloc byte[16];
        BitConverter.TryWriteBytes(indices, low);
        BitConverter.TryWriteBytes(indices[8..], high);
        bool fromA = false, fromB = false;
        foreach (byte i in indices)
        {
            if (i < 16) fromA = true;
            else fromB = true;
        }
        (long Low, long High) Select(ReadOnlySpan<byte> indices, int first)
        {
            Span<byte> control = stackalloc byte[16];
            for (int i = 0; i < 16; i++) control[i] = indices[i] - first is >= 0 and < 16 and var j ? (byte)j : (byte)0xFF;
            return (BitConverter.ToInt64(control), BitConverter.ToInt64(control[8..]));
        }
        var b = Temp(ValType.V128, 0);
        _il.Emit(OpCodes.Stloc, b);
        if (!fromA) _il.Emit(OpCodes.Pop);
        if (fromA)
        {
            var (l, h) = Select(indices, 0);
            EmitV128Const(l, h);
            _il.Emit(OpCodes.Call, s_vectorShuffle);
        }
        if (fromB)
        {
            _il.Emit(OpCodes.Ldloc, b);
            var (l, h) = Select(indices, 16);
            EmitV128Const(l, h);
            _il.Emit(OpCodes.Call, s_vectorShuffle);
            if (fromA) _il.Emit(OpCodes.Call, s_vectorOr);
        }
    }

    /// <summary>v128.bitselect(a, b, c) = ((a ^ b) &amp; c) ^ b.</summary>
    private void EmitBitselect()
    {
        LocalBuilder c = Temp(ValType.V128, 0), b = Temp(ValType.V128, 1);
        _il.Emit(OpCodes.Stloc, c);
        _il.Emit(OpCodes.Stloc, b);
        _il.Emit(OpCodes.Ldloc, b);
        _il.Emit(OpCodes.Call, s_vectorXor);
        _il.Emit(OpCodes.Ldloc, c);
        _il.Emit(OpCodes.Call, s_vectorAnd);
        _il.Emit(OpCodes.Ldloc, b);
        _il.Emit(OpCodes.Call, s_vectorXor);
    }

    private static readonly MethodInfo s_vectorEqualsAll = typeof(Vector128<byte>).GetMethod("op_Equality", [typeof(Vector128<byte>), typeof(Vector128<byte>)])!; // what EqualsAll calls
    private static readonly MethodInfo s_vectorZero = typeof(Vector128<byte>).GetProperty(nameof(Vector128<byte>.Zero))!.GetMethod!;

    private void EmitAnyTrue()
    {
        _il.Emit(OpCodes.Call, s_vectorZero);
        _il.Emit(OpCodes.Call, s_vectorEqualsAll);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ceq);
    }

    // ---- Loads and stores ----

    /// <summary>Whether the load or store <paramref name="sub"/> is emitted by <see cref="EmitSimdAccessDirect"/>.</summary>
    private static bool SimdAccessDirect(int sub) => sub is (>= 0x00 and <= 0x0B) or (>= 0x54 and <= 0x5D);

    private static readonly MethodInfo s_vectorCreateScalarInt = typeof(Vector128).GetMethod(nameof(Vector128.CreateScalar), [typeof(int)])!;
    private static readonly MethodInfo s_vectorCreateScalarLong = typeof(Vector128).GetMethod(nameof(Vector128.CreateScalar), [typeof(long)])!;

    /// <summary>
    /// A load or store, its address on the stack, its vector (a store, a lane access) in <paramref name="vector"/>.
    /// </summary>
    private void EmitSimdAccessDirect(int sub, LocalBuilder? vector, byte lane)
    {
        switch (sub)
        {
            case 0x00: // v128.load
                _il.Emit(OpCodes.Unaligned, (byte)1);
                _il.Emit(OpCodes.Ldobj, typeof(Vector128<byte>));
                break;
            case >= 0x01 and <= 0x06: // v128.load8x8_s and the other extending loads: 8 bytes, widened
                {
                    var from = (sub - 1) switch { 0 => typeof(sbyte), 1 => typeof(byte), 2 => typeof(short), 3 => typeof(ushort), 4 => typeof(int), _ => typeof(uint) };
                    _il.Emit(OpCodes.Ldind_I8);
                    _il.Emit(OpCodes.Call, s_vectorCreateScalarLong);
                    EmitAs(typeof(long), from);
                    var widen = VectorApi(nameof(Vector128.WidenLower), from, 1)!;
                    _il.Emit(OpCodes.Call, widen);
                    EmitAs(ResultLane(widen), typeof(byte));
                    break;
                }
            case >= 0x07 and <= 0x0A: // v128.load8_splat and the others
                {
                    var (load, type) = (sub - 7) switch
                    {
                        0 => (OpCodes.Ldind_U1, typeof(byte)),
                        1 => (OpCodes.Ldind_U2, typeof(ushort)),
                        2 => (OpCodes.Ldind_I4, typeof(int)),
                        _ => (OpCodes.Ldind_I8, typeof(long)),
                    };
                    _il.Emit(load);
                    _il.Emit(OpCodes.Call, typeof(Vector128).GetMethod(nameof(Vector128.Create), [type])!);
                    EmitAs(type, typeof(byte));
                    break;
                }
            case 0x0B: // v128.store
                _il.Emit(OpCodes.Ldloc, vector!);
                _il.Emit(OpCodes.Unaligned, (byte)1);
                _il.Emit(OpCodes.Stobj, typeof(Vector128<byte>));
                break;
            case >= 0x54 and <= 0x57: // v128.load8_lane and the others
                {
                    var (load, type, scalar) = AccessLane(sub - 0x54);
                    _il.Emit(load.Load);
                    var x = Temp(scalar, 0);
                    _il.Emit(OpCodes.Stloc, x);
                    _il.Emit(OpCodes.Ldloc, vector!);
                    EmitAs(typeof(byte), type);
                    EmitI32Const(lane);
                    _il.Emit(OpCodes.Ldloc, x);
                    _il.Emit(OpCodes.Call, Generic1(nameof(Vector128.WithElement), type)!);
                    EmitAs(type, typeof(byte));
                    break;
                }
            case >= 0x58 and <= 0x5B: // v128.store8_lane and the others
                {
                    var (store, type, _) = AccessLane(sub - 0x58);
                    _il.Emit(OpCodes.Ldloc, vector!);
                    EmitAs(typeof(byte), type);
                    EmitI32Const(lane);
                    _il.Emit(OpCodes.Call, Generic1(nameof(Vector128.GetElement), type)!);
                    _il.Emit(store.Store);
                    break;
                }
            case 0x5C: // v128.load32_zero
                _il.Emit(OpCodes.Ldind_I4);
                _il.Emit(OpCodes.Call, s_vectorCreateScalarInt);
                EmitAs(typeof(int), typeof(byte));
                break;
            case 0x5D: // v128.load64_zero
                _il.Emit(OpCodes.Ldind_I8);
                _il.Emit(OpCodes.Call, s_vectorCreateScalarLong);
                EmitAs(typeof(long), typeof(byte));
                break;
        }
    }

    /// <summary>
    /// What <see cref="EmitSimdAccessDirect"/> emits for <paramref name="sub"/>, but for the vector's ldloc and the
    /// lane's constant, which the helper's call takes too.
    /// </summary>
    private static (int Bytes, int Instructions, int LocalRefs) SimdAccessCost(int sub) => sub switch
    {
        0x00 or 0x0B => (3 + CallBytes, 2, 0),                               // unaligned. ldobj (stobj)
        >= 0x01 and <= 0x06 => (1 + 4 * CallBytes, 5, 0),                    // ldind.i8, CreateScalar, As, WidenLower, As
        0x07 => (1 + CallBytes, 2, 0),                                       // ldind.u1, Create
        >= 0x08 and <= 0x0A or 0x5C or 0x5D => (1 + 2 * CallBytes, 3, 0),    // ldind, Create(Scalar), As
        0x54 => (1 + 2 * LocalBytes + CallBytes, 4, 2),                      // ldind, stloc, ldloc, WithElement
        >= 0x55 and <= 0x57 => (1 + 2 * LocalBytes + 3 * CallBytes, 6, 2),   // As before and after
        0x58 => (1 + CallBytes, 2, 0),                                       // GetElement, stind
        _ => (1 + 2 * CallBytes, 3, 0),                                      // As before
    };

    private static ((OpCode Load, OpCode Store), Type Type, ValType Scalar) AccessLane(int size) => size switch
    {
        0 => ((OpCodes.Ldind_U1, OpCodes.Stind_I1), typeof(byte), ValType.I32),
        1 => ((OpCodes.Ldind_U2, OpCodes.Stind_I2), typeof(ushort), ValType.I32),
        2 => ((OpCodes.Ldind_I4, OpCodes.Stind_I4), typeof(int), ValType.I32),
        _ => ((OpCodes.Ldind_I8, OpCodes.Stind_I8), typeof(long), ValType.I64),
    };
}
