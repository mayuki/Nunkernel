using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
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

    /// <summary>
    /// Compiles and instantiates a module (a new generated assembly every time). The module is also compiled to an
    /// assembly file (<see cref="WasmCompiler.Save"/>), which is loaded and has every method JIT-compiled: the code of
    /// both paths comes from the same emitter, so this checks that the saved one is valid.
    /// </summary>
    public static WasmInstance Instantiate(WasmModuleBuilder builder, WasmImports? imports = null)
    {
        var module = WasmModule.Parse(builder.Build());
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Generated{Interlocked.Increment(ref s_counter)}",
            Collectible = true,
        });
        VerifySaved(module);
        return WasmInstance.Instantiate(compiled, imports ?? new WasmImports());
    }

    /// <summary>Compiles a module with <see cref="WasmCompiler.Save"/> and loads the assembly into a collectible context.</summary>
    public static CompiledModule CompileSaved(WasmModule module, out AssemblyLoadContext context)
    {
        string name = $"Nunkernel.Test.Saved{Interlocked.Increment(ref s_counter)}";
        using var stream = new MemoryStream();
        WasmCompiler.Save(module, stream, new WasmCompilerOptions { AssemblyName = name });
        stream.Position = 0;
        context = new AssemblyLoadContext(name, isCollectible: true);
        return WasmCompiler.Load(module, context.LoadFromStream(stream));
    }

    /// <summary>Compiles and instantiates a module through an assembly file (<see cref="WasmCompiler.Save"/>).</summary>
    public static WasmInstance InstantiateSaved(WasmModuleBuilder builder, WasmImports? imports = null)
        => WasmInstance.Instantiate(CompileSaved(WasmModule.Parse(builder.Build()), out _), imports ?? new WasmImports());

    private static void VerifySaved(WasmModule module)
    {
        var compiled = CompileSaved(module, out var context);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in compiled.FunctionClasses.Prepend(compiled.StateType))
            foreach (var method in type.GetMethods(flags))
                RuntimeHelpers.PrepareMethod(method.MethodHandle); // throws InvalidProgramException on bad IL or tokens
        context.Unload();
    }

    /// <summary>Builds a module with a single function and returns it as a delegate.</summary>
    public static TDelegate Function<TDelegate>(ValType[] parameters, ValType[] results, Action<Code> body, params ValType[] locals)
        where TDelegate : Delegate
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(parameters, results, body, locals));
        return Instantiate(b).GetFunction<TDelegate>("f");
    }

    /// <summary>Asserts that a trap (or a CLR exception that generated code treats as a trap) occurs.</summary>
    public static WasmTrapException AssertTrap(Action action, string? messageContains = null)
    {
        var ex = Record.Exception(action);
        Assert.NotNull(ex);
        Assert.True(WasmTrapException.TryTranslate(ex, out var trap), $"not a trap: {ex}");
        if (messageContains is not null) Assert.Contains(messageContains, trap.Message);
        return trap;
    }
}
