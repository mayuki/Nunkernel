using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>call_indirect, imports, globals and the start function.</summary>
public class LinkingTests
{
    [Fact]
    public void CallIndirectDispatchesAndChecksTypes()
    {
        var b = new WasmModuleBuilder().Table(4);
        int binary = b.Type(I32I32, I32);
        int add = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add));
        int sub = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Sub));
        int other = b.Function(I32, I32, c => c.Get(0));
        b.Elements(0, add, sub, other);
        b.Export("dispatch", b.Function([ValType.I32, ValType.I32, ValType.I32], I32, c => c
            .Get(1).Get(2).Get(0).CallIndirect(binary)));
        var instance = Instantiate(b);
        var dispatch = instance.GetFunction<Func<int, int, int, int>>("dispatch");

        Assert.Equal(4, instance.TableSize);
        Assert.Equal(12, dispatch(0, 7, 5));
        Assert.Equal(2, dispatch(1, 7, 5));
        AssertTrap(() => dispatch(2, 7, 5), "type mismatch");  // wrong type
        AssertTrap(() => dispatch(3, 7, 5), "uninitialized"); // uninitialized element
        AssertTrap(() => dispatch(4, 7, 5));                  // outside the table
        AssertTrap(() => dispatch(-1, 7, 5));
    }

    [Fact]
    public void ImportedFunctionsReceiveArgumentsAndReturnValues()
    {
        var calls = new List<(long, double)>();
        var b = new WasmModuleBuilder();
        int log = b.ImportFunction("host", "log", [ValType.I64, ValType.F64], I32);
        int twice = b.ImportFunction("host", "twice", I32, I32);
        b.Export("run", b.Function(I32, I32, c => c
            .Get(0).Op(Op.I64ExtendI32S).F64(0.5).Call(log)
            .Get(0).Call(twice)
            .Op(Op.I32Add)));

        var imports = new WasmImports()
            .AddFunction("host", "log", (Func<long, double, int>)((a, d) => { calls.Add((a, d)); return 1000; }))
            .AddFunction("host", "twice", (Func<int, int>)(x => x * 2));
        var run = Instantiate(b, imports).GetFunction<Func<int, int>>("run");

        Assert.Equal(1000 + (-6), run(-3));
        Assert.Equal((-3L, 0.5), Assert.Single(calls));
    }

    [Fact]
    public void ImportsCanBeDeclaredWithACompatibleDelegateType()
    {
        var b = new WasmModuleBuilder();
        int neg = b.ImportFunction("host", "neg", I32, I32);
        b.Export("f", b.Function(I32, I32, c => c.Get(0).Call(neg)));
        // A delegate type other than Func<int,int> is converted when the signature matches
        var m = Instantiate(b, new WasmImports().AddFunction("host", "neg", new Converter<int, int>(x => -x)));
        Assert.Equal(-5, m.GetFunction<Func<int, int>>("f")(5));
    }

    /// <summary>What the imports of a module bound at compile time are: static methods of the imports' names and signatures.</summary>
    public static class StaticHost
    {
        public static int Calls;
#pragma warning disable IDE1006
        public static int twice(int x) { Calls++; return x * 2; }
        public static long wide(long a, int b) => a + b;
        public static void note(int x) => Calls += x;
#pragma warning restore IDE1006
    }

    [Fact]
    public void AnImportModuleBoundWhenItIsCompiledIsCalledWithNothingBound()
    {
        var b = new WasmModuleBuilder();
        int twice = b.ImportFunction("static", "twice", I32, I32);
        int wide = b.ImportFunction("static", "wide", [ValType.I64, ValType.I32], [ValType.I64]);
        int note = b.ImportFunction("static", "note", I32, None);
        int neg = b.ImportFunction("host", "neg", I32, I32);
        b.Export("run", b.Function(I32, [ValType.I64], c => c
            .I32(3).Call(note)
            .Get(0).Call(twice).Call(neg).Op(Op.I64ExtendI32S).I32(5).Call(wide)));
        var module = WasmModule.Parse(b.Build());
        var options = new Compilation.WasmCompilerOptions
        {
            AssemblyName = "Nunkernel.Test.StaticImports", Collectible = true,
            StaticImports = new Dictionary<string, Type> { ["static"] = typeof(StaticHost) },
        };
        var compiled = Compilation.WasmCompiler.Compile(module, options);
        Assert.Equal(typeof(StaticHost), compiled.StaticImports["static"]);

        // (only the module that is not bound yet is asked for)
        StaticHost.Calls = 0;
        var instance = WasmInstance.Instantiate(compiled, new WasmImports().AddFunction("host", "neg", (Func<int, int>)(x => -x)));
        Assert.Equal(-14L + 5, instance.GetFunction<Func<int, long>>("run")(7));
        Assert.Equal(4, StaticHost.Calls);

        // A type without a method of an import's name and signature is said when the module is compiled
        var wrong = Assert.Throws<InvalidOperationException>(() => Compilation.WasmCompiler.Compile(module,
            options with { AssemblyName = "Nunkernel.Test.StaticImports2", StaticImports = new Dictionary<string, Type> { ["static"] = typeof(LinkingTests) } }));
        Assert.Contains("static.twice", wrong.Message);

        // Saved, the assembly calls a type that it does not hold until somebody puts it there: it does not load
        using var saved = new MemoryStream();
        Compilation.WasmCompiler.Save(module, saved, options with { AssemblyName = "Nunkernel.Test.StaticImports3", Collectible = false });
        var context = new System.Runtime.Loader.AssemblyLoadContext("static imports", isCollectible: true);
        saved.Position = 0;
        var assembly = context.LoadFromStream(saved);
        var refused = Assert.Throws<InvalidDataException>(() => Compilation.WasmCompiler.Load(module, assembly));
        Assert.Contains(typeof(StaticHost).FullName!, refused.Message);
        context.Unload();
    }

    [Fact]
    public void MissingImportsAreReported()
    {
        var b = new WasmModuleBuilder();
        b.ImportFunction("host", "missing", None, None);
        var ex = Assert.Throws<InvalidOperationException>(() => Instantiate(b));
        Assert.Contains("host.missing", ex.Message);
    }

    [Fact]
    public void ExceptionsFromImportsPropagate()
    {
        var b = new WasmModuleBuilder();
        int fail = b.ImportFunction("host", "fail", None, None);
        b.Export("f", b.Function(None, None, c => c.Call(fail)));
        var m = Instantiate(b, new WasmImports().AddFunction("host", "fail", (Action)(() => throw new TimeoutException())));
        Assert.Throws<TimeoutException>(() => m.GetFunction<Action>("f")());
    }

    [Fact]
    public void GlobalsAndStartFunction()
    {
        var b = new WasmModuleBuilder();
        int counter = b.Global(ValType.I64, mutable: true, c => c.I64(40));
        int constant = b.Global(ValType.F64, mutable: false, c => c.F64(1.5));
        int increment = b.Function(None, I64, c => c
            .GlobalGet(counter).I64(1).Op(Op.I64Add).GlobalSet(counter).GlobalGet(counter));
        b.Start(b.Function(None, None, c => c.Call(increment).Drop()));
        b.Export("increment", increment).ExportGlobal("counter", counter).ExportGlobal("constant", constant);
        var m = Instantiate(b);

        Assert.Equal(41L, m.GetGlobal("counter")); // the start function already incremented it once
        Assert.Equal(42L, m.GetFunction<Func<long>>("increment")());
        Assert.Equal(1.5, m.GetGlobal("constant"));
        m.SetGlobal(counter, 100L);
        Assert.Equal(101L, m.GetFunction<Func<long>>("increment")());
    }

    [Fact]
    public void TrapsDoNotCorruptLaterCalls()
    {
        RequireBoundsChecks();
        var b = new WasmModuleBuilder().Memory(1);
        b.Export("f", b.Function(I32, I32, c => c
            .Get(0).I32(1).Op(Op.I32Add)
            .Get(0).Load(Op.I32Load)
            .Op(Op.I32Add)));
        var f = Instantiate(b).GetFunction<Func<int, int>>("f");
        AssertTrap(() => f(70000));
        Assert.Equal(11, f(10));
    }

    [Fact]
    public void ModulesAreIsolated()
    {
        static WasmInstance Make()
        {
            var b = new WasmModuleBuilder();
            int g = b.Global(ValType.I32, mutable: true, c => c.I32(0));
            b.Export("inc", b.Function(None, I32, c => c.GlobalGet(g).I32(1).Op(Op.I32Add).GlobalSet(g).GlobalGet(g)));
            return Instantiate(b);
        }
        var a = Make().GetFunction<Func<int>>("inc");
        var z = Make().GetFunction<Func<int>>("inc");
        a(); a();
        Assert.Equal(3, a());
        Assert.Equal(1, z());
    }
}
