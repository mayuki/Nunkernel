using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Test;

internal static class TestModule
{
    private static int s_counter;

    public static readonly ValType[] None = [];
    public static readonly ValType[] I32 = [ValType.I32];
    public static readonly ValType[] I64 = [ValType.I64];
    public static readonly ValType[] F32 = [ValType.F32];
    public static readonly ValType[] F64 = [ValType.F64];
    public static readonly ValType[] I32I32 = [ValType.I32, ValType.I32];
    public static readonly ValType[] I64I64 = [ValType.I64, ValType.I64];
    public static readonly ValType[] F32F32 = [ValType.F32, ValType.F32];
    public static readonly ValType[] F64F64 = [ValType.F64, ValType.F64];

    /// <summary>モジュールをコンパイルしてインスタンス化する (生成アセンブリーは毎回新しく作る)。</summary>
    public static WasmInstance Instantiate(WasmModuleBuilder builder, WasmImports? imports = null)
    {
        var module = WasmModule.Parse(builder.Build());
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Generated{Interlocked.Increment(ref s_counter)}",
            Collectible = true,
        });
        return WasmInstance.Instantiate(compiled, imports ?? new WasmImports());
    }

    /// <summary>関数 1 つだけのモジュールを作り、その関数をデリゲートとして返す。</summary>
    public static TDelegate Function<TDelegate>(ValType[] parameters, ValType[] results, Action<Code> body, params ValType[] locals)
        where TDelegate : Delegate
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(parameters, results, body, locals));
        return Instantiate(b).GetFunction<TDelegate>("f");
    }

    /// <summary>トラップ (または生成コードでトラップとして扱われる CLR 例外) が発生することを確認する。</summary>
    public static WasmTrapException AssertTrap(Action action, string? messageContains = null)
    {
        var ex = Record.Exception(action);
        Assert.NotNull(ex);
        Assert.True(WasmTrapException.TryTranslate(ex, out var trap), $"not a trap: {ex}");
        if (messageContains is not null) Assert.Contains(messageContains, trap.Message);
        return trap;
    }
}
