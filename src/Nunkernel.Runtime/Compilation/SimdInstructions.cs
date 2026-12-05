using System.Collections.Frozen;
using System.Reflection;
using System.Runtime.Intrinsics;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>What follows a SIMD instruction's opcode.</summary>
public enum SimdImmediate : byte
{
    None,
    /// <summary>A memarg (loads and stores).</summary>
    Memory,
    /// <summary>A memarg and a lane index (v128.load*_lane, v128.store*_lane).</summary>
    MemoryLane,
    /// <summary>A lane index (extract_lane, replace_lane).</summary>
    Lane,
    /// <summary>16 bytes (v128.const, i8x16.shuffle).</summary>
    Bytes16,
}

/// <summary>
/// The SIMD instructions (0xFD prefix): the fixed-width SIMD proposal and relaxed SIMD. Their opcodes are
/// <see cref="Instruction.SimdBase"/> | the sub-opcode. Each has a <see cref="SimdOps"/> method named after it, whose
/// parameters and result are the instruction's operands and result (plus its immediates): the compiler calls it for
/// the instructions it does not emit as Vector128's own APIs (<see cref="IsDirect"/>), and takes every signature from it.
/// </summary>
public static class SimdInstructions
{
    private static readonly string?[] s_names = BuildNames();
    private static readonly FrozenDictionary<string, MethodInfo> s_methods = typeof(SimdOps)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .ToFrozenDictionary(m => m.Name);

    /// <summary>The number of sub-opcodes (some of them unassigned).</summary>
    public static int Count => s_names.Length;

    /// <summary>The instruction's name (i8x16.add), or null for an unassigned sub-opcode.</summary>
    public static string? GetName(int sub) => (uint)sub < (uint)s_names.Length ? s_names[sub] : null;

    /// <summary>
    /// Whether the compiler emits <paramref name="sub"/> as calls of <see cref="System.Runtime.Intrinsics.Vector128"/>'s
    /// own APIs, which the JIT expands wherever they are, rather than as a call of its helper.
    /// </summary>
    public static bool IsDirect(int sub) => FunctionCompiler.IsSimdDirect(sub);

    public static SimdImmediate GetImmediate(int sub) => sub switch
    {
        <= 0x0B or 0x5C or 0x5D => SimdImmediate.Memory,
        0x0C or 0x0D => SimdImmediate.Bytes16,
        >= 0x15 and <= 0x22 => SimdImmediate.Lane,
        >= 0x54 and <= 0x5B => SimdImmediate.MemoryLane,
        _ => SimdImmediate.None,
    };

    /// <summary>The bytes a load or store accesses in memory.</summary>
    public static int AccessSize(int sub) => sub switch
    {
        0x00 or 0x0B => 16,
        >= 0x01 and <= 0x06 => 8,
        0x07 or 0x54 or 0x58 => 1,
        0x08 or 0x55 or 0x59 => 2,
        0x09 or 0x56 or 0x5A or 0x5C => 4,
        0x0A or 0x57 or 0x5B or 0x5D => 8,
        _ => 0,
    };

    /// <summary>The number of lanes of a lane index's vector (extract_lane, replace_lane, the *_lane loads and stores).</summary>
    public static int LaneCount(int sub) => sub switch
    {
        0x15 or 0x16 or 0x17 or 0x54 or 0x58 => 16,
        0x18 or 0x19 or 0x1A or 0x55 or 0x59 => 8,
        0x1B or 0x1C or 0x1F or 0x20 or 0x56 or 0x5A => 4,
        _ => 2,
    };

    /// <summary>The helper of an instruction: <c>i16x8.add_sat_s</c> is <c>I16x8AddSatS</c>.</summary>
    public static MethodInfo GetMethod(int sub)
    {
        string name = GetName(sub) ?? throw new ArgumentOutOfRangeException(nameof(sub), $"no SIMD instruction 0x{sub:x}");
        return s_methods[MethodName(name)];
    }

    /// <summary>An instruction's helper and its operands and results, for the compiler.</summary>
    internal readonly record struct Info(MethodInfo Method, ValType[] Params, ValType[] Results, SimdImmediate Immediate);

    private static readonly Info?[] s_infos = new Info?[0x114];

    internal static Info Get(int sub)
    {
        if ((uint)sub < (uint)s_infos.Length && s_infos[sub] is { } info) return info;
        var (ps, rs) = GetSignature(sub);
        info = new Info(GetMethod(sub), ps, rs, GetImmediate(sub));
        s_infos[sub] = info;
        return info;
    }

    /// <summary>The operands an instruction pops and the values it pushes, as its helper takes them (immediates excluded).</summary>
    public static (ValType[] Params, ValType[] Results) GetSignature(int sub)
    {
        var m = GetMethod(sub);
        var ps = m.GetParameters();
        int n = ps.Length;
        // A lane index or the constant's bytes come last, and the address of a memory access first: neither is an operand
        var imm = GetImmediate(sub);
        if (imm is SimdImmediate.Lane or SimdImmediate.MemoryLane) n--;
        if (imm is SimdImmediate.Bytes16) n -= 2;
        int first = imm is SimdImmediate.Memory or SimdImmediate.MemoryLane ? 1 : 0;
        var operands = new List<ValType>();
        if (first == 1) operands.Add(ValType.I32);
        for (int i = first; i < n; i++) operands.Add(ValTypeOf(ps[i].ParameterType));
        return ([.. operands], m.ReturnType == typeof(void) ? [] : [ValTypeOf(m.ReturnType)]);
    }

    internal static string MethodName(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var part in name.Split('.', '_'))
        {
            if (part.Length == 0) continue;
            sb.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        }
        return sb.ToString();
    }

    private static ValType ValTypeOf(Type t)
        => t == typeof(int) ? ValType.I32
        : t == typeof(long) ? ValType.I64
        : t == typeof(float) ? ValType.F32
        : t == typeof(double) ? ValType.F64
        : t == typeof(Vector128<byte>) ? ValType.V128
        : throw new NotSupportedException($"no Wasm type for {t}");

    private static string?[] BuildNames()
    {
        var n = new string?[0x114];
        void Set(int sub, string name) => n[sub] = name;
        string[] memory = ["v128.load", "v128.load8x8_s", "v128.load8x8_u", "v128.load16x4_s", "v128.load16x4_u", "v128.load32x2_s",
            "v128.load32x2_u", "v128.load8_splat", "v128.load16_splat", "v128.load32_splat", "v128.load64_splat", "v128.store",
            "v128.const", "i8x16.shuffle", "i8x16.swizzle", "i8x16.splat", "i16x8.splat", "i32x4.splat", "i64x2.splat", "f32x4.splat",
            "f64x2.splat", "i8x16.extract_lane_s", "i8x16.extract_lane_u", "i8x16.replace_lane", "i16x8.extract_lane_s",
            "i16x8.extract_lane_u", "i16x8.replace_lane", "i32x4.extract_lane", "i32x4.replace_lane", "i64x2.extract_lane",
            "i64x2.replace_lane", "f32x4.extract_lane", "f32x4.replace_lane", "f64x2.extract_lane", "f64x2.replace_lane"];
        for (int i = 0; i < memory.Length; i++) Set(i, memory[i]);
        string[] icmp = ["eq", "ne", "lt_s", "lt_u", "gt_s", "gt_u", "le_s", "le_u", "ge_s", "ge_u"];
        for (int i = 0; i < icmp.Length; i++)
        {
            Set(0x23 + i, "i8x16." + icmp[i]);
            Set(0x2D + i, "i16x8." + icmp[i]);
            Set(0x37 + i, "i32x4." + icmp[i]);
        }
        string[] fcmp = ["eq", "ne", "lt", "gt", "le", "ge"];
        for (int i = 0; i < fcmp.Length; i++)
        {
            Set(0x41 + i, "f32x4." + fcmp[i]);
            Set(0x47 + i, "f64x2." + fcmp[i]);
        }
        string[] bitwise = ["v128.not", "v128.and", "v128.andnot", "v128.or", "v128.xor", "v128.bitselect", "v128.any_true",
            "v128.load8_lane", "v128.load16_lane", "v128.load32_lane", "v128.load64_lane",
            "v128.store8_lane", "v128.store16_lane", "v128.store32_lane", "v128.store64_lane",
            "v128.load32_zero", "v128.load64_zero", "f32x4.demote_f64x2_zero", "f64x2.promote_low_f32x4"];
        for (int i = 0; i < bitwise.Length; i++) Set(0x4D + i, bitwise[i]);

        // 0x60–0xFF, by sub-opcode (null: unassigned)
        string?[] rest =
        [
            "i8x16.abs", "i8x16.neg", "i8x16.popcnt", "i8x16.all_true", "i8x16.bitmask", "i8x16.narrow_i16x8_s", "i8x16.narrow_i16x8_u",
            "f32x4.ceil", "f32x4.floor", "f32x4.trunc", "f32x4.nearest",
            "i8x16.shl", "i8x16.shr_s", "i8x16.shr_u", "i8x16.add", "i8x16.add_sat_s", "i8x16.add_sat_u", "i8x16.sub", "i8x16.sub_sat_s", "i8x16.sub_sat_u",
            "f64x2.ceil", "f64x2.floor",
            "i8x16.min_s", "i8x16.min_u", "i8x16.max_s", "i8x16.max_u",
            "f64x2.trunc", "i8x16.avgr_u",
            "i16x8.extadd_pairwise_i8x16_s", "i16x8.extadd_pairwise_i8x16_u", "i32x4.extadd_pairwise_i16x8_s", "i32x4.extadd_pairwise_i16x8_u",
            // 0x80
            "i16x8.abs", "i16x8.neg", "i16x8.q15mulr_sat_s", "i16x8.all_true", "i16x8.bitmask", "i16x8.narrow_i32x4_s", "i16x8.narrow_i32x4_u",
            "i16x8.extend_low_i8x16_s", "i16x8.extend_high_i8x16_s", "i16x8.extend_low_i8x16_u", "i16x8.extend_high_i8x16_u",
            "i16x8.shl", "i16x8.shr_s", "i16x8.shr_u", "i16x8.add", "i16x8.add_sat_s", "i16x8.add_sat_u", "i16x8.sub", "i16x8.sub_sat_s", "i16x8.sub_sat_u",
            "f64x2.nearest",
            "i16x8.mul", "i16x8.min_s", "i16x8.min_u", "i16x8.max_s", "i16x8.max_u", null, "i16x8.avgr_u",
            "i16x8.extmul_low_i8x16_s", "i16x8.extmul_high_i8x16_s", "i16x8.extmul_low_i8x16_u", "i16x8.extmul_high_i8x16_u",
            // 0xA0
            "i32x4.abs", "i32x4.neg", null, "i32x4.all_true", "i32x4.bitmask", null, null,
            "i32x4.extend_low_i16x8_s", "i32x4.extend_high_i16x8_s", "i32x4.extend_low_i16x8_u", "i32x4.extend_high_i16x8_u",
            "i32x4.shl", "i32x4.shr_s", "i32x4.shr_u", "i32x4.add", null, null, "i32x4.sub", null, null, null,
            "i32x4.mul", "i32x4.min_s", "i32x4.min_u", "i32x4.max_s", "i32x4.max_u", "i32x4.dot_i16x8_s", null,
            "i32x4.extmul_low_i16x8_s", "i32x4.extmul_high_i16x8_s", "i32x4.extmul_low_i16x8_u", "i32x4.extmul_high_i16x8_u",
            // 0xC0
            "i64x2.abs", "i64x2.neg", null, "i64x2.all_true", "i64x2.bitmask", null, null,
            "i64x2.extend_low_i32x4_s", "i64x2.extend_high_i32x4_s", "i64x2.extend_low_i32x4_u", "i64x2.extend_high_i32x4_u",
            "i64x2.shl", "i64x2.shr_s", "i64x2.shr_u", "i64x2.add", null, null, "i64x2.sub", null, null, null, "i64x2.mul",
            "i64x2.eq", "i64x2.ne", "i64x2.lt_s", "i64x2.gt_s", "i64x2.le_s", "i64x2.ge_s",
            "i64x2.extmul_low_i32x4_s", "i64x2.extmul_high_i32x4_s", "i64x2.extmul_low_i32x4_u", "i64x2.extmul_high_i32x4_u",
            // 0xE0
            "f32x4.abs", "f32x4.neg", null, "f32x4.sqrt", "f32x4.add", "f32x4.sub", "f32x4.mul", "f32x4.div",
            "f32x4.min", "f32x4.max", "f32x4.pmin", "f32x4.pmax",
            "f64x2.abs", "f64x2.neg", null, "f64x2.sqrt", "f64x2.add", "f64x2.sub", "f64x2.mul", "f64x2.div",
            "f64x2.min", "f64x2.max", "f64x2.pmin", "f64x2.pmax",
            "i32x4.trunc_sat_f32x4_s", "i32x4.trunc_sat_f32x4_u", "f32x4.convert_i32x4_s", "f32x4.convert_i32x4_u",
            "i32x4.trunc_sat_f64x2_s_zero", "i32x4.trunc_sat_f64x2_u_zero", "f64x2.convert_low_i32x4_s", "f64x2.convert_low_i32x4_u",
            // 0x100: relaxed SIMD
            "i8x16.relaxed_swizzle", "i32x4.relaxed_trunc_f32x4_s", "i32x4.relaxed_trunc_f32x4_u",
            "i32x4.relaxed_trunc_f64x2_s_zero", "i32x4.relaxed_trunc_f64x2_u_zero",
            "f32x4.relaxed_madd", "f32x4.relaxed_nmadd", "f64x2.relaxed_madd", "f64x2.relaxed_nmadd",
            "i8x16.relaxed_laneselect", "i16x8.relaxed_laneselect", "i32x4.relaxed_laneselect", "i64x2.relaxed_laneselect",
            "f32x4.relaxed_min", "f32x4.relaxed_max", "f64x2.relaxed_min", "f64x2.relaxed_max",
            "i16x8.relaxed_q15mulr_s", "i16x8.relaxed_dot_i8x16_i7x16_s", "i32x4.relaxed_dot_i8x16_i7x16_add_s",
        ];
        if (0x60 + rest.Length != n.Length) throw new InvalidOperationException("the SIMD opcode table is misaligned");
        for (int i = 0; i < rest.Length; i++) n[0x60 + i] = rest[i];
        return n;
    }
}
