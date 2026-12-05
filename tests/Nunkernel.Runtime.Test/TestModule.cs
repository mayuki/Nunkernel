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

    /// <summary>Splits every block, loop and sequence that can move into a method of its own, whatever the size.</summary>
    public static readonly FunctionSplitOptions Forced = new() { Threshold = 0, Target = 0, MinRegion = 0, MaxRegion = double.PositiveInfinity };

    /// <summary>
    /// NUNKERNEL_TEST_SPLIT=1 compiles every test module with <see cref="Forced"/> splitting, =seq into sequences of a
    /// few instructions (to check the splitter on all tests).
    /// </summary>
    private static readonly FunctionSplitOptions? s_split = Environment.GetEnvironmentVariable("NUNKERNEL_TEST_SPLIT") switch
    {
        "1" => Forced,
        "seq" => new() { Threshold = 0, Target = 0, MinRegion = 0, MaxRegion = 0.0004 },
        _ => null,
    };

    /// <summary>
    /// NUNKERNEL_TEST_GUARDED=1 compiles every test module for a guarded memory (no bounds checks in the generated
    /// code), to check that emitter on all tests; the tests of the checks themselves are skipped then.
    /// </summary>
    public static bool Guarded { get; } = Environment.GetEnvironmentVariable("NUNKERNEL_TEST_GUARDED") == "1" && LinearMemory.IsGuardSupported;

    /// <summary>A memory for a test module to import: guarded when the test modules are compiled for that.</summary>
    public static LinearMemory AllocateMemory(ulong pages)
        => Guarded ? LinearMemory.TryAllocateGuarded(pages) ?? throw new InvalidOperationException("cannot allocate a guarded memory") : LinearMemory.Allocate(pages);

    /// <summary>Skips a test that makes generated code access memory out of bounds when that would stop the process.</summary>
    public static void RequireBoundsChecks() => Assert.SkipWhen(Guarded, "NUNKERNEL_TEST_GUARDED: generated code does not check bounds");

    /// <summary>
    /// Compiles and instantiates a module (a new generated assembly every time). The module is also compiled to an
    /// assembly file (<see cref="WasmCompiler.Save"/>), which is loaded and has every method JIT-compiled: the code of
    /// both paths comes from the same emitter, so this checks that the saved one is valid.
    /// </summary>
    /// <param name="guarded">Compile for a guarded memory or with bounds checks; null: as NUNKERNEL_TEST_GUARDED says.</param>
    public static WasmInstance Instantiate(WasmModuleBuilder builder, WasmImports? imports = null, bool? guarded = null)
    {
        var module = WasmModule.Parse(builder.Build());
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Generated{Interlocked.Increment(ref s_counter)}",
            Collectible = true,
            SplitFunctions = s_split,
            GuardedMemory = guarded ?? Guarded,
        });
        VerifySaved(module, guarded ?? Guarded);
        return WasmInstance.Instantiate(compiled, imports ?? new WasmImports());
    }

    /// <summary>Compiles a module with <see cref="WasmCompiler.Save"/> and loads the assembly into a collectible context.</summary>
    public static CompiledModule CompileSaved(WasmModule module, out AssemblyLoadContext context, bool? guarded = null)
    {
        string name = $"Nunkernel.Test.Saved{Interlocked.Increment(ref s_counter)}";
        using var stream = new MemoryStream();
        WasmCompiler.Save(module, stream, new WasmCompilerOptions { AssemblyName = name, SplitFunctions = s_split, GuardedMemory = guarded ?? Guarded });
        stream.Position = 0;
        context = new AssemblyLoadContext(name, isCollectible: true);
        return WasmCompiler.Load(module, context.LoadFromStream(stream));
    }

    /// <summary>Compiles and instantiates a module through an assembly file (<see cref="WasmCompiler.Save"/>).</summary>
    public static WasmInstance InstantiateSaved(WasmModuleBuilder builder, WasmImports? imports = null)
        => WasmInstance.Instantiate(CompileSaved(WasmModule.Parse(builder.Build()), out _), imports ?? new WasmImports());

    private static void VerifySaved(WasmModule module, bool guarded)
    {
        var compiled = CompileSaved(module, out var context, guarded);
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
