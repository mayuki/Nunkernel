using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>モジュール全体のコンパイルで共有する情報 (型ビルダー、フィールド、メソッド)。</summary>
internal sealed class CompilationContext
{
    public required WasmModule Module { get; init; }
    public required TypeBuilder StateType { get; init; }
    public required FieldBuilder MemField { get; init; }
    public required FieldBuilder MemSizeField { get; init; }
    public required FieldBuilder[] MemLimitFields { get; init; } // index: log2(size)
    public required FieldBuilder TableFuncsField { get; init; }
    public required FieldBuilder TableTypesField { get; init; }
    public required FieldBuilder PassiveDataField { get; init; }
    public required FieldBuilder[] GlobalFields { get; init; }
    /// <summary>関数インデックス空間 (インポートを含む) のメソッド。</summary>
    public required MethodBuilder[] Functions { get; init; }
    /// <summary>型インデックスから正規化された型 ID への対応。</summary>
    public required int[] CanonicalTypeIds { get; init; }

    public static Type ClrType(ValType t) => WasmClrTypes.ClrType(t);
    public static Type ReturnType(FuncType type) => WasmClrTypes.ReturnType(type);
    public static Type[] ParamTypes(FuncType type) => WasmClrTypes.ParamTypes(type);
    public static Type DelegateType(FuncType type) => WasmClrTypes.DelegateType(type);

    // 生成コードが呼び出すヘルパーのキャッシュ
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
