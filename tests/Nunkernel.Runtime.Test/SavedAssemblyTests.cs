using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>Modules compiled to an assembly file (<see cref="WasmCompiler.Save"/>) and loaded back (<see cref="WasmCompiler.Load"/>).</summary>
public class SavedAssemblyTests
{
    [Fact]
    public void SavedModuleRunsWithMemoryGlobalsImportsAndTables()
    {
        var b = new WasmModuleBuilder().Memory(1).Table(2);
        int counter = b.Global(ValType.I64, mutable: true, c => c.I64(40));
        int host = b.ImportFunction("host", "scale", I32, I32);
        int binary = b.Type(I32I32, I32);
        int add = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add));
        int mul = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Mul));
        b.Elements(0, add, mul);
        b.ActiveData(16, [1, 2, 3, 4]);
        // f(i, x) = table[i](x, mem[16..20]) + host(x)
        b.Export("f", b.Function(I32I32, I32, c => c
            .Get(1).I32(16).Load(Op.I32Load).Get(0).CallIndirect(binary)
            .Get(1).Call(host)
            .Op(Op.I32Add)));
        b.Export("bump", b.Function(None, I64, c => c
            .GlobalGet(counter).I64(2).Op(Op.I64Add).GlobalSet(counter).GlobalGet(counter)));
        b.Export("load", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load)));

        var instance = InstantiateSaved(b, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 1000)));

        var f = instance.GetFunction<Func<int, int, int>>("f");
        Assert.Equal(0x04030201 + 5 + 5000, f(0, 5));
        Assert.Equal(0x04030201 * 5 + 5000, f(1, 5));
        AssertTrap(() => f(2, 5));
        Assert.Equal(42, instance.GetFunction<Func<long>>("bump")());
        Assert.Equal(44, instance.GetFunction<Func<long>>("bump")());
        if (!Guarded) AssertTrap(() => instance.GetFunction<Func<int, int>>("load")(65535), "out of bounds");
    }

    [Fact]
    public void SavedAssemblyInfoIsReadWithoutLoadingTheAssembly()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(None, I32, c => c.I32(1)));
        var module = WasmModule.Parse(b.Build());
        string path = Path.Combine(Path.GetTempPath(), $"nunkernel-test-{Guid.NewGuid():N}.dll");
        try
        {
            foreach (bool guarded in (bool[])[false, true])
            {
                using (var file = File.Create(path))
                    WasmCompiler.Save(module, file, new WasmCompilerOptions { AssemblyName = "Nunkernel.Test.Info", GuardedMemory = guarded });
                Assert.Equal(new SavedAssemblyInfo(WasmCompiler.GetCompilationId(module), guarded), WasmCompiler.ReadSavedAssemblyInfo(path));
            }

            // Whether functions were split is recorded: such an assembly is for the JIT, which cannot optimize them whole
            var huge = new WasmModuleBuilder();
            huge.Export("f", huge.Function(I32, I32, c => c.Block().Get(0).I32(1).Op(Op.I32Add).Set(0).End().Get(0)));
            var hugeModule = WasmModule.Parse(huge.Build());
            foreach (var split in (FunctionSplitOptions?[])[null, FunctionSplitOptions.Default, TestModule.Forced])
            {
                using (var file = File.Create(path))
                    WasmCompiler.Save(hugeModule, file, new WasmCompilerOptions { AssemblyName = "Nunkernel.Test.Info", SplitFunctions = split });
                Assert.Equal(new SavedAssemblyInfo(WasmCompiler.GetCompilationId(hugeModule), GuardedMemory: false, SplitFunctions: split == TestModule.Forced),
                    WasmCompiler.ReadSavedAssemblyInfo(path));
            }
            File.WriteAllText(path, "not an assembly");
            Assert.Null(WasmCompiler.ReadSavedAssemblyInfo(path));
            Assert.Null(WasmCompiler.ReadSavedAssemblyInfo(typeof(SavedAssemblyTests).Assembly.Location));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheCompilerSourceHashComesFromTheBuild()
    {
        // Set by the build from the source of Nunkernel.Runtime, so that it is the same on every machine
        Assert.Matches("^[0-9a-f]{64}$", WasmCompiler.CompilerSourceHash);
    }

    [Fact]
    public void LoadRejectsAnAssemblyOfAnotherModule()
    {
        var one = new WasmModuleBuilder();
        one.Export("f", one.Function(None, I32, c => c.I32(1)));
        var two = new WasmModuleBuilder();
        two.Export("f", two.Function(None, I32, c => c.I32(2)));
        var compiled = CompileSaved(WasmModule.Parse(one.Build()), out _);

        var ex = Assert.Throws<InvalidDataException>(() => WasmCompiler.Load(WasmModule.Parse(two.Build()), compiled.StateType.Assembly));
        Assert.Contains("not compiled from this module", ex.Message);
    }

    [Fact]
    public void LoadRejectsAnAssemblyWithoutACompilationId()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(None, I32, c => c.I32(1)));
        var module = WasmModule.Parse(b.Build());
        var dynamic = WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = "Nunkernel.Test.NoId", Collectible = true });

        Assert.Throws<InvalidDataException>(() => WasmCompiler.Load(module, dynamic.StateType.Assembly));
        var empty = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Nunkernel.Test.Empty"), AssemblyBuilderAccess.RunAndCollect);
        Assert.Throws<InvalidDataException>(() => WasmCompiler.Load(module, empty));
    }

    [Fact]
    public void CompilationIdDependsOnTheModule()
    {
        var one = new WasmModuleBuilder();
        one.Export("f", one.Function(None, I32, c => c.I32(1)));
        var two = new WasmModuleBuilder();
        two.Export("f", two.Function(None, I32, c => c.I32(2)));

        string id = WasmCompiler.GetCompilationId(WasmModule.Parse(one.Build()));
        Assert.Equal(id, WasmCompiler.GetCompilationId(WasmModule.Parse(one.Build())));
        Assert.NotEqual(id, WasmCompiler.GetCompilationId(WasmModule.Parse(two.Build())));
        Assert.Matches("^[0-9a-f]{64}$", id);
    }
}
