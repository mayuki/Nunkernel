using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>Maps Wasm types to CLR types (i32 = int, i64 = long, f32 = float, f64 = double, v128 = Vector128&lt;byte&gt;).</summary>
public static class WasmClrTypes
{
    public static Type ClrType(ValType t) => t switch
    {
        ValType.I32 => typeof(int),
        ValType.I64 => typeof(long),
        ValType.F32 => typeof(float),
        ValType.F64 => typeof(double),
        ValType.V128 => typeof(System.Runtime.Intrinsics.Vector128<byte>),
        _ => throw new NotSupportedException($"value type {t.ToShortName()} is not supported by the CIL compiler"),
    };

    public static Type ReturnType(FuncType type) => type.Results.Length switch
    {
        0 => typeof(void),
        1 => ClrType(type.Results[0]),
        _ => throw new NotSupportedException("multi-value function results are not supported yet"),
    };

    public static Type[] ParamTypes(FuncType type) => [.. type.Params.Select(ClrType)];

    public static Type DelegateType(FuncType type)
    {
        var ps = ParamTypes(type);
        var ret = ReturnType(type);
        return ret == typeof(void)
            ? System.Linq.Expressions.Expression.GetActionType(ps)
            : System.Linq.Expressions.Expression.GetFuncType([.. ps, ret]);
    }
}
