using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>State shared while compiling a whole module (type builders, fields, methods).</summary>
internal sealed class CompilationContext
{
    public required WasmModule Module { get; init; }
    public required FieldInfo MemField { get; init; }
    public required FieldInfo MemSizeField { get; init; }
    public required FieldInfo[] MemLimitFields { get; init; } // index: log2(size)
    /// <summary>The address of the function table's first entry (<see cref="FunctionTable.Address"/>).</summary>
    public required FieldInfo TableField { get; init; }
    /// <summary>The table's length, which never changes: indirect calls check their index against the constant.</summary>
    public required int TableSize { get; init; }
    public required FieldInfo PassiveDataField { get; init; }
    public required FieldInfo[] GlobalFields { get; init; }
    /// <summary>Methods for the function index space (including imports).</summary>
    public required MethodInfo[] Functions { get; init; }
    /// <summary>Maps type indices to canonical type IDs.</summary>
    public required int[] CanonicalTypeIds { get; init; }
    /// <summary>How huge functions are split into several methods; null: never.</summary>
    public FunctionSplitOptions? Split { get; init; }
    /// <summary>The memory has guard pages behind it: accesses are not bounds-checked.</summary>
    public bool GuardedMemory { get; init; }
    /// <summary>The module's memory is a shared one (the threads proposal): only such a memory can be waited on.</summary>
    public bool SharedMemory => _sharedMemory ??=
        Module.Imports.FirstOrDefault(i => i.Memory is not null)?.Memory!.Limits.Shared ?? (Module.Memories.Count > 0 && Module.Memories[0].Limits.Shared);
    private bool? _sharedMemory;
    public static Type ClrType(ValType t) => WasmClrTypes.ClrType(t);
    public static Type ReturnType(FuncType type) => WasmClrTypes.ReturnType(type);
    public static Type[] ParamTypes(FuncType type) => WasmClrTypes.ParamTypes(type);
    public static Type DelegateType(FuncType type) => WasmClrTypes.DelegateType(type);

    // Cache of the helpers that generated code calls
    private static readonly Dictionary<string, MethodInfo> s_ops = typeof(WasmOps)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .ToDictionary(m => m.Name);

    public static MethodInfo Op(string name) => s_ops[name];

    public static readonly MethodInfo MathAbs = typeof(Math).GetMethod(nameof(Math.Abs), [typeof(double)])!;
    public static readonly MethodInfo MathFAbs = typeof(MathF).GetMethod(nameof(MathF.Abs), [typeof(float)])!;
    public static readonly MethodInfo MathCeiling = typeof(Math).GetMethod(nameof(Math.Ceiling), [typeof(double)])!;
    public static readonly MethodInfo MathFCeiling = typeof(MathF).GetMethod(nameof(MathF.Ceiling), [typeof(float)])!;
    public static readonly MethodInfo MathFloor = typeof(Math).GetMethod(nameof(Math.Floor), [typeof(double)])!;
    public static readonly MethodInfo MathFFloor = typeof(MathF).GetMethod(nameof(MathF.Floor), [typeof(float)])!;
    public static readonly MethodInfo MathTruncate = typeof(Math).GetMethod(nameof(Math.Truncate), [typeof(double)])!;
    public static readonly MethodInfo MathFTruncate = typeof(MathF).GetMethod(nameof(MathF.Truncate), [typeof(float)])!;
    public static readonly MethodInfo MathSqrt = typeof(Math).GetMethod(nameof(Math.Sqrt), [typeof(double)])!;
    public static readonly MethodInfo MathFSqrt = typeof(MathF).GetMethod(nameof(MathF.Sqrt), [typeof(float)])!;
    public static readonly MethodInfo MathCopySign = typeof(Math).GetMethod(nameof(Math.CopySign), [typeof(double), typeof(double)])!;
    public static readonly MethodInfo MathFCopySign = typeof(MathF).GetMethod(nameof(MathF.CopySign), [typeof(float), typeof(float)])!;
}
