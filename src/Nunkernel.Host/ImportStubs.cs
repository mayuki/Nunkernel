using System.Linq.Expressions;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Host;

/// <summary>Creates stubs for imports of any function type.</summary>
internal static class ImportStubs
{
    /// <summary>A stub returning a constant (e.g. a probe answering that there is no device).</summary>
    public static Delegate Constant(FuncType type, long value)
    {
        var ps = type.Params.Select(p => Expression.Parameter(ClrType(p))).ToArray();
        Expression body = type.Results.Length switch
        {
            0 => Expression.Empty(),
            1 => Expression.Constant(System.Convert.ChangeType(value, ClrType(type.Results[0])), ClrType(type.Results[0])),
            _ => throw new NotSupportedException("multi-value import"),
        };
        return Expression.Lambda(DelegateType(type), body, ps).Compile();
    }

    /// <summary>A stub that traps when called.</summary>
    public static Delegate Throwing(FuncType type, string name)
    {
        var ps = type.Params.Select(p => Expression.Parameter(ClrType(p))).ToArray();
        var ex = Expression.New(typeof(Nunkernel.Runtime.Execution.WasmTrapException).GetConstructor([typeof(string)])!,
            Expression.Constant($"unimplemented import {name} called"));
        var ret = type.Results.Length == 0 ? typeof(void) : ClrType(type.Results[0]);
        return Expression.Lambda(DelegateType(type), Expression.Throw(ex, ret), ps).Compile();
    }

    private static Type ClrType(ValType t) => WasmClrTypes.ClrType(t);

    private static Type DelegateType(FuncType t) => WasmClrTypes.DelegateType(t);
}
