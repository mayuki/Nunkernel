using Nunkernel.Runtime.Compilation;

namespace Nunkernel.Runtime.Wasm;

/// <summary>
/// One decoded instruction. Instructions with the 0xFC prefix use Opcode = 0xFC00 | sub, those with the 0xFD
/// prefix (SIMD) <see cref="SimdBase"/> | sub, and those with the 0xFE prefix (atomics) <see cref="AtomicBase"/> | sub.
/// </summary>
public struct Instruction
{
    /// <summary>The opcode of SIMD instruction 0 (0xFD 0x00, v128.load); its sub-opcodes go up to 0x113.</summary>
    public const ushort SimdBase = 0xF000;
    /// <summary>The opcode of atomic instruction 0 (0xFE 0x00, memory.atomic.notify); see <see cref="AtomicInstructions"/>.</summary>
    public const ushort AtomicBase = 0xFE00;

    public ushort Opcode;
    /// <summary>The main immediate (constant, index, label depth, offset, ...).</summary>
    public long Imm;
    /// <summary>The second immediate (the call_indirect table, the memarg alignment, ...).</summary>
    public long Imm2;
    /// <summary>Block type: -64 (0x40) is empty, other negative values are value types, non-negative values are type indices.</summary>
    public long BlockType;
    /// <summary>The offset of the instruction within the function body.</summary>
    public int Offset;
    /// <summary>br_table labels (the last one is the default). The buffer is reused by InstructionReader.</summary>
    public ArraySegment<uint> Targets;
    /// <summary>The lane index of a SIMD instruction that has one.</summary>
    public byte Lane;

    /// <summary>Whether this is a SIMD instruction (0xFD prefix).</summary>
    public readonly bool IsSimd => Opcode is >= SimdBase and < SimdBase + 0x200;

    /// <summary>The sub-opcode of a SIMD instruction.</summary>
    public readonly int SimdOpcode => Opcode - SimdBase;

    /// <summary>Whether this is an atomic instruction (0xFE prefix).</summary>
    public readonly bool IsAtomic => Opcode is >= AtomicBase and < AtomicBase + 0x100;

    /// <summary>The sub-opcode of an atomic instruction.</summary>
    public readonly int AtomicOpcode => Opcode - AtomicBase;
}

/// <summary>Decodes the instructions of a function body in order.</summary>
public ref struct InstructionReader
{
    private WasmReader _r;
    private uint[] _targets = new uint[16];

    public InstructionReader(ReadOnlySpan<byte> code)
    {
        _r = new WasmReader(code);
    }

    public readonly bool EndOfCode => _r.EndOfData;
    public readonly int Position => _r.Position;

    public bool Read(out Instruction ins)
    {
        ins = default;
        if (_r.EndOfData) return false;
        ins.Offset = _r.Position;
        byte op = _r.ReadByte();
        ins.Opcode = op;
        switch (op)
        {
            case 0x02 or 0x03 or 0x04:
                ins.BlockType = _r.ReadS33();
                break;
            case 0x0C or 0x0D: // br, br_if
            case 0x10: // call
            case 0x12: // return_call
            case 0x20 or 0x21 or 0x22: // local.*
            case 0x23 or 0x24: // global.*
            case 0x25 or 0x26: // table.get/set
            case 0xD2: // ref.func
                ins.Imm = _r.ReadU32();
                break;
            case 0x0E:
                {
                    uint n = _r.ReadU32();
                    if (_targets.Length < n + 1) _targets = new uint[Math.Max(n + 1, (uint)_targets.Length * 2)];
                    for (uint i = 0; i <= n; i++) _targets[i] = _r.ReadU32();
                    ins.Targets = new ArraySegment<uint>(_targets, 0, (int)n + 1);
                    break;
                }
            case 0x11 or 0x13: // call_indirect typeidx tableidx
                ins.Imm = _r.ReadU32();
                ins.Imm2 = _r.ReadU32();
                break;
            case 0x1C: // select t*
                {
                    uint n = _r.ReadU32();
                    if (n != 1) throw new WasmFormatException("typed select with multiple types", _r.Position);
                    ins.Imm = (byte)_r.ReadValType();
                    break;
                }
            case >= 0x28 and <= 0x3E:
                ReadMemArg(ref ins);
                break;
            case 0x3F or 0x40: // memory.size/grow memidx
                if (_r.ReadU32() != 0) throw new WasmFormatException("multi-memory is not supported", _r.Position);
                break;
            case 0x41: ins.Imm = _r.ReadS32(); break;
            case 0x42: ins.Imm = _r.ReadS64(); break;
            case 0x43: ins.Imm = _r.ReadFixedU32(); break;
            case 0x44: ins.Imm = (long)_r.ReadFixedU64(); break;
            case 0xD0: ins.Imm = _r.ReadByte(); break; // ref.null t
            case 0xFC:
                {
                    uint sub = _r.ReadU32();
                    ins.Opcode = (ushort)(0xFC00 | sub);
                    switch (sub)
                    {
                        case <= 7: break;
                        case 8: // memory.init dataidx memidx
                            ins.Imm = _r.ReadU32();
                            _r.ReadU32();
                            break;
                        case 9: ins.Imm = _r.ReadU32(); break; // data.drop
                        case 10: _r.ReadU32(); _r.ReadU32(); break; // memory.copy
                        case 11: _r.ReadU32(); break; // memory.fill
                        case 12: ins.Imm = _r.ReadU32(); ins.Imm2 = _r.ReadU32(); break; // table.init elem table
                        case 13: ins.Imm = _r.ReadU32(); break; // elem.drop
                        case 14: ins.Imm = _r.ReadU32(); ins.Imm2 = _r.ReadU32(); break; // table.copy dst src
                        case 15 or 16 or 17: ins.Imm = _r.ReadU32(); break; // table.grow/size/fill
                        default: throw new WasmFormatException($"unsupported 0xFC sub-opcode {sub}", ins.Offset);
                    }
                    break;
                }
            case 0xFD:
                {
                    uint sub = _r.ReadU32();
                    if (SimdInstructions.GetName((int)sub) is null) throw new WasmFormatException($"unknown SIMD (0xFD) sub-opcode 0x{sub:x}", ins.Offset);
                    ins.Opcode = (ushort)(Instruction.SimdBase + sub);
                    switch (SimdInstructions.GetImmediate((int)sub))
                    {
                        case SimdImmediate.Memory:
                            ReadMemArg(ref ins);
                            break;
                        case SimdImmediate.MemoryLane:
                            ReadMemArg(ref ins);
                            ins.Lane = ReadLane((int)sub);
                            break;
                        case SimdImmediate.Lane:
                            ins.Lane = ReadLane((int)sub);
                            break;
                        case SimdImmediate.Bytes16:
                            ins.Imm = (long)_r.ReadFixedU64();
                            ins.Imm2 = (long)_r.ReadFixedU64();
                            if (sub == 0x0D)
                            {
                                // i8x16.shuffle: every lane index selects one of the 32 lanes of the two operands
                                ulong lo = (ulong)ins.Imm, hi = (ulong)ins.Imm2;
                                if (((lo | hi) & 0xE0E0E0E0E0E0E0E0) != 0) throw new WasmFormatException("i8x16.shuffle lane index out of range", ins.Offset);
                            }
                            break;
                    }
                    break;
                }
            case 0xFE:
                {
                    uint sub = _r.ReadU32();
                    if (!AtomicInstructions.IsValid((int)sub)) throw new WasmFormatException($"unknown atomic (0xFE) sub-opcode 0x{sub:x}", ins.Offset);
                    ins.Opcode = (ushort)(Instruction.AtomicBase + sub);
                    if (sub == 3)
                    {
                        // atomic.fence: a reserved byte
                        if (_r.ReadByte() != 0) throw new WasmFormatException("atomic.fence with a non-zero byte", ins.Offset);
                        break;
                    }
                    ReadMemArg(ref ins);
                    // Unlike a plain access's, an atomic access's alignment is no hint: it has to be the natural one
                    if (1L << (int)ins.Imm2 != AtomicInstructions.Size((int)sub))
                        throw new WasmFormatException($"{AtomicInstructions.Name((int)sub)} with an alignment that is not its size", ins.Offset);
                    break;
                }
            default:
                if (!OpcodeInfo.IsKnownSimple(op))
                    throw new WasmFormatException($"unknown opcode 0x{op:x2}", ins.Offset);
                break;
        }
        return true;
    }

    private void ReadMemArg(ref Instruction ins)
    {
        uint align = _r.ReadU32();
        if ((align & 0x40) != 0)
        {
            uint mem = _r.ReadU32();
            if (mem != 0) throw new WasmFormatException("multi-memory is not supported", _r.Position);
            align &= ~0x40u;
        }
        ins.Imm2 = align;
        ins.Imm = (long)_r.ReadU64();
    }

    private byte ReadLane(int sub)
    {
        byte lane = _r.ReadByte();
        if (lane >= SimdInstructions.LaneCount(sub)) throw new WasmFormatException($"lane index {lane} out of range", _r.Position - 1);
        return lane;
    }
}

public static class OpcodeInfo
{
    /// <summary>Whether the opcode is a known single-byte instruction without immediates.</summary>
    public static bool IsKnownSimple(byte op) => op switch
    {
        0x00 or 0x01 or 0x05 or 0x0B or 0x0F or 0x1A or 0x1B => true,
        >= 0x45 and <= 0xC4 => true,
        0xD1 => true,
        _ => false,
    };

    private static readonly string[] s_names = BuildNames();

    public static string GetName(ushort opcode)
    {
        if (opcode is >= Instruction.SimdBase and < Instruction.SimdBase + 0x200)
            return SimdInstructions.GetName(opcode - Instruction.SimdBase) ?? $"0xfd {opcode - Instruction.SimdBase}";
        if (opcode >= Instruction.AtomicBase) return AtomicInstructions.Name(opcode - Instruction.AtomicBase);
        if (opcode >= 0xFC00)
        {
            return (opcode & 0xFF) switch
            {
                0 => "i32.trunc_sat_f32_s",
                1 => "i32.trunc_sat_f32_u",
                2 => "i32.trunc_sat_f64_s",
                3 => "i32.trunc_sat_f64_u",
                4 => "i64.trunc_sat_f32_s",
                5 => "i64.trunc_sat_f32_u",
                6 => "i64.trunc_sat_f64_s",
                7 => "i64.trunc_sat_f64_u",
                8 => "memory.init",
                9 => "data.drop",
                10 => "memory.copy",
                11 => "memory.fill",
                12 => "table.init",
                13 => "elem.drop",
                14 => "table.copy",
                15 => "table.grow",
                16 => "table.size",
                17 => "table.fill",
                var s => $"0xfc {s}",
            };
        }
        return opcode < s_names.Length && s_names[opcode] is { } n ? n : $"0x{opcode:x2}";
    }

    private static string[] BuildNames()
    {
        var n = new string[256];
        void Set(int op, string name) => n[op] = name;
        Set(0x00, "unreachable"); Set(0x01, "nop"); Set(0x02, "block"); Set(0x03, "loop"); Set(0x04, "if"); Set(0x05, "else");
        Set(0x0B, "end"); Set(0x0C, "br"); Set(0x0D, "br_if"); Set(0x0E, "br_table"); Set(0x0F, "return"); Set(0x10, "call");
        Set(0x11, "call_indirect"); Set(0x12, "return_call"); Set(0x13, "return_call_indirect");
        Set(0x1A, "drop"); Set(0x1B, "select"); Set(0x1C, "select_t");
        Set(0x20, "local.get"); Set(0x21, "local.set"); Set(0x22, "local.tee"); Set(0x23, "global.get"); Set(0x24, "global.set");
        Set(0x25, "table.get"); Set(0x26, "table.set");
        string[] mem = ["i32.load", "i64.load", "f32.load", "f64.load", "i32.load8_s", "i32.load8_u", "i32.load16_s", "i32.load16_u",
            "i64.load8_s", "i64.load8_u", "i64.load16_s", "i64.load16_u", "i64.load32_s", "i64.load32_u",
            "i32.store", "i64.store", "f32.store", "f64.store", "i32.store8", "i32.store16", "i64.store8", "i64.store16", "i64.store32",
            "memory.size", "memory.grow", "i32.const", "i64.const", "f32.const", "f64.const"];
        for (int i = 0; i < mem.Length; i++) Set(0x28 + i, mem[i]);
        string[] cmp = ["eq", "ne", "lt_s", "lt_u", "gt_s", "gt_u", "le_s", "le_u", "ge_s", "ge_u"];
        Set(0x45, "i32.eqz");
        for (int i = 0; i < cmp.Length; i++) Set(0x46 + i, "i32." + cmp[i]);
        Set(0x50, "i64.eqz");
        for (int i = 0; i < cmp.Length; i++) Set(0x51 + i, "i64." + cmp[i]);
        string[] fcmp = ["eq", "ne", "lt", "gt", "le", "ge"];
        for (int i = 0; i < fcmp.Length; i++) { Set(0x5B + i, "f32." + fcmp[i]); Set(0x61 + i, "f64." + fcmp[i]); }
        string[] iar = ["clz", "ctz", "popcnt", "add", "sub", "mul", "div_s", "div_u", "rem_s", "rem_u", "and", "or", "xor", "shl", "shr_s", "shr_u", "rotl", "rotr"];
        for (int i = 0; i < iar.Length; i++) { Set(0x67 + i, "i32." + iar[i]); Set(0x79 + i, "i64." + iar[i]); }
        string[] far = ["abs", "neg", "ceil", "floor", "trunc", "nearest", "sqrt", "add", "sub", "mul", "div", "min", "max", "copysign"];
        for (int i = 0; i < far.Length; i++) { Set(0x8B + i, "f32." + far[i]); Set(0x99 + i, "f64." + far[i]); }
        string[] conv = ["i32.wrap_i64", "i32.trunc_f32_s", "i32.trunc_f32_u", "i32.trunc_f64_s", "i32.trunc_f64_u", "i64.extend_i32_s", "i64.extend_i32_u",
            "i64.trunc_f32_s", "i64.trunc_f32_u", "i64.trunc_f64_s", "i64.trunc_f64_u", "f32.convert_i32_s", "f32.convert_i32_u", "f32.convert_i64_s",
            "f32.convert_i64_u", "f32.demote_f64", "f64.convert_i32_s", "f64.convert_i32_u", "f64.convert_i64_s", "f64.convert_i64_u", "f64.promote_f32",
            "i32.reinterpret_f32", "i64.reinterpret_f64", "f32.reinterpret_i32", "f64.reinterpret_i64",
            "i32.extend8_s", "i32.extend16_s", "i64.extend8_s", "i64.extend16_s", "i64.extend32_s"];
        for (int i = 0; i < conv.Length; i++) Set(0xA7 + i, conv[i]);
        Set(0xD0, "ref.null"); Set(0xD1, "ref.is_null"); Set(0xD2, "ref.func");
        return n;
    }
}
