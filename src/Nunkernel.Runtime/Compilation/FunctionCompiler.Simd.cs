using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// SIMD (v128). A v128 is a <see cref="System.Runtime.Intrinsics.Vector128{T}"/> of bytes on the evaluation stack and
/// in locals, and every instruction is a call of its <see cref="SimdOps"/> helper, which the JIT inlines: what is left
/// is the vector instructions themselves. Immediates are constants in the IL (a lane index; the two halves of a
/// v128.const or of a shuffle's indices), which the JIT folds. Loads and stores form their address as the scalar
/// ones do (through a parameter's address base too) and hand the helper the pointer.
/// </summary>
internal sealed partial class FunctionCompiler
{
    private static readonly MethodInfo SimdSelect = typeof(SimdOps).GetMethod(nameof(SimdOps.SelectV128))!;

    /// <summary>Whether <paramref name="ins"/> is a SIMD load or store (its first operand is an address).</summary>
    private static bool IsSimdAccess(in Instruction ins)
        => ins.IsSimd && SimdInstructions.GetImmediate(ins.SimdOpcode) is SimdImmediate.Memory or SimdImmediate.MemoryLane;

    /// <summary>
    /// Whether a SIMD load or store takes its address from under <paramref name="above"/> operands pushed after it:
    /// a load from the top, a store and a lane load or store from under their vector.
    /// </summary>
    private static bool IsSimdAddress(in Instruction ins, int above)
        => IsSimdAccess(in ins) && SimdInstructions.Get(ins.SimdOpcode).Params.Length - 1 == above;

    private void EmitSimd(in Instruction ins)
    {
        int sub = ins.SimdOpcode;
        var info = SimdInstructions.Get(sub);
        switch (info.Immediate)
        {
            case SimdImmediate.None:
                for (int i = info.Params.Length - 1; i >= 0; i--) Pop(info.Params[i]);
                _il.Emit(OpCodes.Call, info.Method);
                break;
            case SimdImmediate.Lane:
                for (int i = info.Params.Length - 1; i >= 0; i--) Pop(info.Params[i]);
                EmitI32Const(ins.Lane);
                _il.Emit(OpCodes.Call, info.Method);
                break;
            case SimdImmediate.Bytes16:
                for (int i = info.Params.Length - 1; i >= 0; i--) Pop(info.Params[i]);
                _il.Emit(OpCodes.Ldc_I8, ins.Imm);
                _il.Emit(OpCodes.Ldc_I8, ins.Imm2);
                _il.Emit(OpCodes.Call, info.Method);
                break;
            case SimdImmediate.Memory or SimdImmediate.MemoryLane:
                {
                    // The address, then (a store, a lane access) the vector, kept in a temporary while the address is formed
                    LocalBuilder? vector = null;
                    if (info.Params.Length == 2)
                    {
                        Pop(ValType.V128);
                        vector = Temp(ValType.V128, 0);
                        _il.Emit(OpCodes.Stloc, vector);
                    }
                    Pop(ValType.I32);
                    if (AddressBaseOf(ins.Offset) is >= 0 and var parameter) EmitBasedAddress(parameter, ins.Imm);
                    else EmitAddress(ins.Imm, SimdInstructions.AccessSize(sub));
                    if (vector is not null) _il.Emit(OpCodes.Ldloc, vector);
                    if (info.Immediate == SimdImmediate.MemoryLane) EmitI32Const(ins.Lane);
                    _il.Emit(OpCodes.Call, info.Method);
                    break;
                }
        }
        foreach (var r in info.Results) Push(r);
    }

    /// <summary>
    /// What <see cref="EmitSimd"/> emits for <paramref name="ins"/>, in the units of <see cref="Cost"/>, and false for
    /// an instruction that is no SIMD instruction.
    /// </summary>
    private static bool AddSimdCost(ref Cost cost, in Instruction ins, bool guarded, byte mark)
    {
        if (!ins.IsSimd) return false;
        int sub = ins.SimdOpcode;
        var info = SimdInstructions.Get(sub);
        int offset = ins.Imm == 0 ? 0 : ins.Imm <= sbyte.MaxValue ? 3 : ins.Imm <= int.MaxValue ? 6 : 11;
        int offsetInstructions = ins.Imm == 0 ? 0 : 2;
        bool vector = info.Params.Length == 2; // a store or lane access keeps its vector in a temporary
        int lane = info.Immediate is SimdImmediate.Lane or SimdImmediate.MemoryLane ? 1 : 0;
        switch (info.Immediate)
        {
            case SimdImmediate.None: cost.Add(5, 1); break;
            case SimdImmediate.Lane: cost.Add(6, 2); break;
            case SimdImmediate.Bytes16: cost.Add(23, 3); break;
            // Through a parameter's address base, on a guarded memory, checked (as Cost.Add counts the scalar ones)
            case var _ when mark != 0: cost.Add(7 + offset + lane + (vector ? 4 : 0), 2 + offsetInstructions + lane + (vector ? 2 : 0), 0, 1 + (vector ? 2 : 0)); break;
            case var _ when guarded: cost.Add(9 + offset + lane + (vector ? 4 : 0), 4 + offsetInstructions + lane + (vector ? 2 : 0), 0, 1 + (vector ? 2 : 0)); break;
            default: cost.Add(41 + offset + lane + (vector ? 4 : 0), 17 + offsetInstructions + lane + (vector ? 2 : 0), 2, 4 + (vector ? 2 : 0)); break;
        }
        return true;
    }

    /// <summary>What a SIMD instruction pops and pushes.</summary>
    private static bool TryGetSimdStackUse(in Instruction ins, out int pops, out int pushes)
    {
        (pops, pushes) = (0, 0);
        if (!ins.IsSimd) return false;
        var info = SimdInstructions.Get(ins.SimdOpcode);
        (pops, pushes) = (info.Params.Length, info.Results.Length);
        return true;
    }
}
