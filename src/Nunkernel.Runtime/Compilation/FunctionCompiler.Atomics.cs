using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// The atomic instructions (the threads proposal, 0xFE). Each is the address as a plain access forms it (checked, or
/// unchecked on a guarded memory) and a call of its helper in <see cref="Execution.WasmOps"/>, which checks the
/// alignment and does the access with <see cref="Interlocked"/> or <see cref="Volatile"/>. An i64 instruction
/// narrower than its value passes and gets the value as an int.
/// </summary>
internal sealed partial class FunctionCompiler
{
    private static readonly MethodInfo MemoryBarrier = typeof(Interlocked).GetMethod(nameof(Interlocked.MemoryBarrier))!;

    /// <summary>Whether the instruction is an atomic one with an address (all but atomic.fence).</summary>
    private static bool IsAtomicAccess(in Instruction ins) => ins.IsAtomic && ins.AtomicOpcode != 3;

    private void EmitAtomic(in Instruction ins)
    {
        int sub = ins.AtomicOpcode;
        var kind = AtomicInstructions.Kind(sub);
        if (kind == AtomicKind.Fence)
        {
            _il.Emit(OpCodes.Call, MemoryBarrier);
            return;
        }
        int size = AtomicInstructions.Size(sub);
        var type = AtomicInstructions.Type(sub);
        // The helpers of the narrow instructions have an int for the value
        bool narrow = type == ValType.I64 && size < 8;
        string bits = (size * 8).ToString();
        switch (kind)
        {
            case AtomicKind.Load:
                Pop(ValType.I32);
                EmitAddress(ins.Imm, size);
                _il.Emit(OpCodes.Call, CompilationContext.Op("AtomicLoad" + bits));
                if (narrow) _il.Emit(OpCodes.Conv_U8);
                Push(type);
                break;
            case AtomicKind.Store:
                {
                    Pop(type);
                    Pop(ValType.I32);
                    var value = Temp(type, 0);
                    _il.Emit(OpCodes.Stloc, value);
                    EmitAddress(ins.Imm, size);
                    _il.Emit(OpCodes.Ldloc, value);
                    if (narrow) _il.Emit(OpCodes.Conv_I4);
                    _il.Emit(OpCodes.Call, CompilationContext.Op("AtomicStore" + bits));
                    break;
                }
            case AtomicKind.CompareExchange:
                {
                    Pop(type);
                    Pop(type);
                    Pop(ValType.I32);
                    LocalBuilder expected = Temp(type, 0), replacement = Temp(type, 1);
                    _il.Emit(OpCodes.Stloc, replacement);
                    _il.Emit(OpCodes.Stloc, expected);
                    EmitAddress(ins.Imm, size);
                    _il.Emit(OpCodes.Ldloc, expected);
                    if (narrow) _il.Emit(OpCodes.Conv_I4);
                    _il.Emit(OpCodes.Ldloc, replacement);
                    if (narrow) _il.Emit(OpCodes.Conv_I4);
                    _il.Emit(OpCodes.Call, CompilationContext.Op("AtomicCompareExchange" + bits));
                    if (narrow) _il.Emit(OpCodes.Conv_U8);
                    Push(type);
                    break;
                }
            case AtomicKind.Notify:
                {
                    Pop(ValType.I32);
                    Pop(ValType.I32);
                    var count = Temp(ValType.I32, 0);
                    _il.Emit(OpCodes.Stloc, count);
                    EmitAddress(ins.Imm, size);
                    _il.Emit(OpCodes.Ldloc, count);
                    _il.Emit(OpCodes.Call, CompilationContext.Op("AtomicNotify"));
                    Push(ValType.I32);
                    break;
                }
            case AtomicKind.Wait:
                {
                    Pop(ValType.I64);
                    Pop(type);
                    Pop(ValType.I32);
                    LocalBuilder expected = Temp(type, 0), timeout = Temp(ValType.I64, 1);
                    _il.Emit(OpCodes.Stloc, timeout);
                    _il.Emit(OpCodes.Stloc, expected);
                    EmitAddress(ins.Imm, size);
                    _il.Emit(OpCodes.Ldloc, expected);
                    _il.Emit(OpCodes.Ldloc, timeout);
                    // Only a shared memory can be waited on: nobody else could ever notify
                    _il.Emit(OpCodes.Call, CompilationContext.Op("AtomicWait" + bits + (_ctx.SharedMemory ? "" : "NotShared")));
                    Push(ValType.I32);
                    break;
                }
            default:
                {
                    // The read-modify-writes: the old value comes back
                    Pop(type);
                    Pop(ValType.I32);
                    var value = Temp(type, 0);
                    _il.Emit(OpCodes.Stloc, value);
                    EmitAddress(ins.Imm, size);
                    _il.Emit(OpCodes.Ldloc, value);
                    if (narrow) _il.Emit(OpCodes.Conv_I4);
                    string name = kind switch
                    {
                        AtomicKind.Add or AtomicKind.Sub => "AtomicAdd",
                        AtomicKind.And => "AtomicAnd",
                        AtomicKind.Or => "AtomicOr",
                        AtomicKind.Xor => "AtomicXor",
                        _ => "AtomicExchange",
                    };
                    if (kind == AtomicKind.Sub) _il.Emit(OpCodes.Neg);
                    _il.Emit(OpCodes.Call, CompilationContext.Op(name + bits));
                    if (narrow) _il.Emit(OpCodes.Conv_U8);
                    Push(type);
                    break;
                }
        }
    }

    /// <summary>What an atomic instruction pops and pushes; false for an instruction that is none.</summary>
    private static bool TryGetAtomicStackUse(in Instruction ins, out int pops, out int pushes)
    {
        pops = pushes = 0;
        if (!ins.IsAtomic) return false;
        (pops, pushes) = AtomicInstructions.Kind(ins.AtomicOpcode) switch
        {
            AtomicKind.Fence => (0, 0),
            AtomicKind.Load => (1, 1),
            AtomicKind.Store => (2, 0),
            AtomicKind.CompareExchange or AtomicKind.Wait => (3, 1),
            _ => (2, 1),
        };
        return true;
    }

    /// <summary>
    /// What <see cref="EmitAtomic"/> emits for <paramref name="ins"/>, in the units of <see cref="Cost"/>: the
    /// address as a load's, its operands through temporaries, the helper's call and the conversions of a narrow
    /// i64 instruction (rounded up: these instructions are few). False for an instruction that is none.
    /// </summary>
    private static bool AddAtomicCost(ref Cost cost, in Instruction ins, bool guarded)
    {
        if (!ins.IsAtomic) return false;
        var kind = AtomicInstructions.Kind(ins.AtomicOpcode);
        if (kind == AtomicKind.Fence)
        {
            cost.Add(5, 1);
            return true;
        }
        int offset = ins.Imm == 0 ? 0 : ins.Imm <= sbyte.MaxValue ? 3 : ins.Imm <= int.MaxValue ? 6 : 11;
        int offsetInstructions = ins.Imm == 0 ? 0 : 2;
        if (guarded) cost.Add(3 + offset, 3 + offsetInstructions, 0, 1);
        else cost.Add(42 + offset, 12 + offsetInstructions, 2, 4);
        int operands = kind switch
        {
            AtomicKind.Load => 0,
            AtomicKind.CompareExchange or AtomicKind.Wait => 2,
            _ => 1,
        };
        // Per operand: stloc, ldloc and a conversion; the call, a negation and the result's conversion
        cost.Add(operands * 9 + 7, operands * 3 + 3, 0, operands * 2);
        return true;
    }
}
