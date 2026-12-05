using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// The size of a method's IL in the units of the limits past which CoreCLR's JIT gives up optimizing it (it compiles
/// the method with MinOpts, AggressiveOptimization or not): the bytes of IL, its instructions, its basic blocks, its
/// references to locals and arguments, and the locals and arguments themselves.
/// </summary>
/// <param name="Bytes">The size of the IL.</param>
/// <param name="Instructions">IL instructions (a two-byte opcode is one, and so is a prefix).</param>
/// <param name="BasicBlocks">The blocks the IL's branches cut it into.</param>
/// <param name="LocalReferences">Instructions that load, store or take the address of a local or an argument.</param>
/// <param name="Locals">Local variables and parameters.</param>
public readonly record struct ILCost(int Bytes, int Instructions, int BasicBlocks, int LocalReferences, int Locals)
{
    // DEFAULT_MIN_OPTS_CODE_SIZE, _INSTR_COUNT, _BB_COUNT, _LV_REF_COUNT and _LV_NUM_COUNT of the JIT (jitconfigvalues.h);
    // a release build of the runtime does not let them be configured
    public const int MaxBytes = 60000, MaxInstructions = 20000, MaxBasicBlocks = 2000, MaxLocalReferences = 8000, MaxLocals = 2000;

    private static readonly OperandType?[] s_oneByte = new OperandType?[256], s_twoByte = new OperandType?[256];
    private static readonly bool[] s_endsBlock = new bool[512];

    static ILCost()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op) continue;
            int value = (ushort)op.Value;
            bool two = op.Size == 2;
            (two ? s_twoByte : s_oneByte)[value & 0xFF] = op.OperandType;
            s_endsBlock[(two ? 256 : 0) + (value & 0xFF)] = op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw;
        }
    }

    /// <summary>The largest share of a limit: above 1, the JIT does not optimize the method.</summary>
    public double Load => Math.Max(
        Math.Max((double)Bytes / MaxBytes, (double)Instructions / MaxInstructions),
        Math.Max(Math.Max((double)BasicBlocks / MaxBasicBlocks, (double)LocalReferences / MaxLocalReferences), (double)Locals / MaxLocals));

    /// <summary>Measures a method that has IL (of a created type; not a <see cref="MethodBuilder"/> or a <see cref="DynamicMethod"/>).</summary>
    public static ILCost Measure(MethodBase method)
    {
        var body = method.GetMethodBody() ?? throw new ArgumentException($"{method.Name} has no IL", nameof(method));
        int locals = body.LocalVariables.Count + method.GetParameters().Length + (method.IsStatic ? 0 : 1);
        return Measure(body.GetILAsByteArray() ?? [], locals);
    }

    /// <summary>Measures IL, as the JIT's first pass over it counts.</summary>
    /// <exception cref="InvalidDataException">The IL is malformed.</exception>
    public static ILCost Measure(ReadOnlySpan<byte> il, int locals)
    {
        int instructions = 0, localReferences = 0;
        // A block starts at the IL's start, at every branch target and after every instruction that ends one
        var leaders = new HashSet<int> { 0 };
        int offset = 0;
        while (offset < il.Length)
        {
            int opcode = il[offset++];
            OperandType? operand;
            bool two = opcode == 0xFE;
            if (two)
            {
                if (offset >= il.Length) throw new InvalidDataException("a truncated two-byte opcode");
                opcode = il[offset++];
                operand = s_twoByte[opcode];
                if (opcode is >= 0x09 and <= 0x0E) localReferences++; // ldarg, ldarga, starg, ldloc, ldloca, stloc
            }
            else
            {
                operand = s_oneByte[opcode];
                if (opcode is >= 0x02 and <= 0x13) localReferences++; // ldarg.0 … stloc.s
            }
            if (operand is null) throw new InvalidDataException($"unknown opcode 0x{(two ? "fe" : "")}{opcode:x2} at IL offset {offset - (two ? 2 : 1)}");
            instructions++;

            switch (operand.Value)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                    leaders.Add(offset + 1 + (sbyte)il[offset]);
                    offset += 1;
                    break;
                case OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    offset += 1;
                    break;
                case OperandType.InlineVar:
                    offset += 2;
                    break;
                case OperandType.InlineBrTarget:
                    leaders.Add(offset + 4 + BinaryPrimitives.ReadInt32LittleEndian(il[offset..]));
                    offset += 4;
                    break;
                case OperandType.InlineSwitch:
                    {
                        int n = BinaryPrimitives.ReadInt32LittleEndian(il[offset..]);
                        int next = offset + 4 + 4 * n;
                        for (int i = 0; i < n; i++) leaders.Add(next + BinaryPrimitives.ReadInt32LittleEndian(il[(offset + 4 + 4 * i)..]));
                        offset = next;
                        leaders.Add(offset); // the fall-through
                        break;
                    }
                case OperandType.InlineI8 or OperandType.InlineR:
                    offset += 8;
                    break;
                default: // the 32-bit operands: constants and metadata tokens
                    offset += 4;
                    break;
            }
            if (s_endsBlock[(two ? 256 : 0) + opcode]) leaders.Add(offset);
        }
        if (offset != il.Length) throw new InvalidDataException("a truncated operand");
        int size = il.Length;
        leaders.RemoveWhere(l => l < 0 || l >= size);
        return new ILCost(size, instructions, leaders.Count, localReferences, locals);
    }
}
