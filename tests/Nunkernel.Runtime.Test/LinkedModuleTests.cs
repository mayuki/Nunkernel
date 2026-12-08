using System.Runtime.CompilerServices;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>Modules compiled against another module's memory and table (the guest JIT's modules).</summary>
public class LinkedModuleTests
{
    private static readonly ValType[] I64x4 = [ValType.I64, ValType.I64, ValType.I64, ValType.I64];

    /// <summary>
    /// A host like the kernel: a memory, a table whose slot 1 holds a stub and slot 2 a helper (x + 1000), and
    /// run(slot, a) that enters a slot through call_indirect.
    /// </summary>
    private static WasmInstance Host()
    {
        var b = new WasmModuleBuilder().Memory(1).Table(4);
        int type = b.Type(I64x4, I64);
        int stub = b.Function(I64x4, I64, c => c.I64(-1));
        int helper = b.Function(I64x4, I64, c => c.Get(0).I64(1000).Op(Op.I64Add));
        b.Elements(1, stub, helper);
        b.Export("run", b.Function(I64I64, I64, c => c
            .Get(1).I64(0).I64(0).I64(0)
            .Get(0).Op(Op.I32WrapI64).CallIndirect(type)));
        b.Export("load64", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load)));
        return Instantiate(b);
    }

    /// <summary>
    /// A JIT-like module: f(x, ...) stores x at address 64, counts its calls in a global, calls the host's slot 2
    /// through the shared table and returns that result plus the call count.
    /// </summary>
    private static WasmModule JitModule()
    {
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        int type = b.Type(I64x4, I64);
        int count = b.Global(ValType.I64, mutable: true, c => c.I64(0));
        int f = b.Function(I64x4, I64, c => c
            .I32(64).Get(0).Store(Op.I64Store)
            .GlobalGet(count).I64(1).Op(Op.I64Add).GlobalSet(count)
            .Get(0).I64(0).I64(0).I64(0).I32(2).CallIndirect(type)
            .GlobalGet(count).Op(Op.I64Add));
        b.Export("f", f);
        return WasmModule.Parse(b.Build());
    }

    [Fact]
    public void ALinkedModuleSharesTheHostsMemoryAndTable()
    {
        var host = Host();
        var run = host.GetFunction<Func<long, long, long>>("run");
        Assert.Equal(-1, run(1, 5)); // the stub

        var linked = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f");
        linked.Prepare();
        var table = host.Table;
        Assert.Equal(host.Table.TypeId(1), linked.CanonicalTypeId); // same type, same ID: call_indirect accepts it
        nint stub = table[1];
        table[1] = linked.EntryPoint;

        Assert.Equal(5 + 1000 + 1, run(1, 5));
        Assert.Equal(7 + 1000 + 2, run(1, 7));
        Assert.Equal(7, host.GetFunction<Func<int, long>>("load64")(64)); // its store reached the host's memory

        table[1] = stub;
        Assert.Equal(-1, run(1, 5));
    }

    [Fact]
    public void APreparedModulesEntryPointIsWhatTheRuntimeGivesForCompiledCode()
    {
        var host = Host();
        var linked = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f");
        linked.Prepare();
        // Asked before the code exists, the runtime answers with a stub that jumps to it: a second indirect jump at
        // every entry. The entry point must be the answer from after Prepare (the code itself, where the runtime gives it).
        Assert.Equal(linked.Function.MethodHandle.GetFunctionPointer(), linked.EntryPoint);

        host.Table[1] = linked.EntryPoint;
        Assert.Equal(5 + 1000 + 1, host.GetFunction<Func<long, long, long>>("run")(1, 5));
    }

    [Fact]
    public void AnEntryPointTakenBeforePrepareStaysValid()
    {
        var host = Host();
        var linked = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f");
        nint early = linked.EntryPoint;
        linked.Prepare();
        var run = host.GetFunction<Func<long, long, long>>("run");
        host.Table[1] = early;
        Assert.Equal(5 + 1000 + 1, run(1, 5));
        host.Table[1] = linked.EntryPoint;
        Assert.Equal(5 + 1000 + 2, run(1, 5)); // the same code, the same global
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void ALinkedModuleChecksTheHostsTable(bool tail)
    {
        var host = Host();
        // f(slot, ...) calls the host's slot through the shared table
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        int type = b.Type(I64x4, I64);
        b.Export("f", b.Function(I64x4, I64, c =>
        {
            c.I64(5).I64(0).I64(0).I64(0).Get(0).Op(Op.I32WrapI64);
            if (tail) c.ReturnCallIndirect(type); else c.CallIndirect(type);
        }));
        var linked = WasmCompiler.CompileLinked(WasmModule.Parse(b.Build()), host.Compiled, "f");
        var f = linked.Function.CreateDelegate<Func<long, long, long, long, long>>();

        Assert.Equal(5 + 1000, f(2, 0, 0, 0));                                  // the helper
        AssertTrap(() => f(3, 0, 0, 0), "uninitialized element 3");             // an empty entry
        AssertTrap(() => f(4, 0, 0, 0), "undefined element");                   // the table has four
        AssertTrap(() => f(-1, 0, 0, 0), "undefined element");
        host.Table.Set(3, host.Table[2], host.Table.TypeId(2) + 1000);          // code of another type
        AssertTrap(() => f(3, 0, 0, 0), "type mismatch (element 3)");
        host.Table.Set(3, host.Table[2], host.Table.TypeId(2));
        Assert.Equal(5 + 1000, f(3, 0, 0, 0));
    }

    [Fact]
    public void LinkedModulesAreIndependent()
    {
        var host = Host();
        var a = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f");
        var b = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f");
        var run = host.GetFunction<Func<long, long, long>>("run");
        host.Table[1] = a.EntryPoint;
        run(1, 0);
        run(1, 0);
        host.Table[1] = b.EntryPoint;
        Assert.Equal(1000 + 1, run(1, 0)); // b's own global
        GC.KeepAlive(a);
    }

    [Fact]
    public void BadModulesAreRefused()
    {
        var host = Host();
        var withImport = new WasmModuleBuilder();
        withImport.ImportFunction("env", "g", None, None);
        withImport.Export("f", withImport.Function(None, None, c => { }));
        Assert.Throws<NotSupportedException>(() => WasmCompiler.CompileLinked(WasmModule.Parse(withImport.Build()), host.Compiled, "f"));
        Assert.Throws<NotSupportedException>(() => WasmCompiler.CompileLinked(JitModule(), host.Compiled, "missing"));
    }

    [Fact]
    public void ModulesThatShareAnAssemblyKeepGlobalsOfTheirOwn()
    {
        var host = Host();
        var assembly = new LinkedAssembly();
        var a = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f", assembly: assembly);
        var b = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f", assembly: assembly);
        Assert.Equal(2, assembly.Modules);
        Assert.Same(a.Function.Module, b.Function.Module);
        Assert.NotSame(a.Function.DeclaringType, b.Function.DeclaringType);

        var run = host.GetFunction<Func<long, long, long>>("run");
        host.Table[1] = a.EntryPoint;
        run(1, 0);
        Assert.Equal(1000 + 2, run(1, 0));
        host.Table[1] = b.EntryPoint;
        Assert.Equal(1000 + 1, run(1, 0)); // b's own count
        host.Table[1] = a.EntryPoint;
        Assert.Equal(1000 + 3, run(1, 0));
        GC.KeepAlive(a);
        GC.KeepAlive(b);
    }

    [Fact]
    public void AnAssemblyHoldsTheModulesOfOneHost()
    {
        // Refused whatever the hosts are called: when they are assemblies of one name, as the copies of a kernel that
        // two CPUs run, the runtime binds the second module to the first host's memory, table and globals
        var first = Host();
        var second = Host();
        var assembly = new LinkedAssembly();
        WasmCompiler.CompileLinked(JitModule(), first.Compiled, "f", assembly: assembly);
        Assert.Throws<ArgumentException>(() => WasmCompiler.CompileLinked(JitModule(), second.Compiled, "f", assembly: assembly));
        Assert.Equal(1, assembly.Modules);

        // An assembly each: every module stores to its own host's memory
        var a = WasmCompiler.CompileLinked(JitModule(), first.Compiled, "f");
        var b = WasmCompiler.CompileLinked(JitModule(), second.Compiled, "f");
        first.Table[1] = a.EntryPoint;
        second.Table[1] = b.EntryPoint;
        first.GetFunction<Func<long, long, long>>("run")(1, 7);
        second.GetFunction<Func<long, long, long>>("run")(1, 9);
        Assert.Equal(7, first.GetFunction<Func<int, long>>("load64")(64));
        Assert.Equal(9, second.GetFunction<Func<int, long>>("load64")(64));
        GC.KeepAlive(a);
        GC.KeepAlive(b);
    }

    /// <summary>Two modules in one assembly, both run, of which only the second stays referenced (in <paramref name="installed"/>).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference First, WeakReference Second) InstallTwoAndReleaseOne(WasmInstance host, LinkedModule?[] installed)
    {
        var assembly = new LinkedAssembly();
        var first = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f", assembly: assembly);
        var second = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f", assembly: assembly);
        var run = host.GetFunction<Func<long, long, long>>("run");
        host.Table[1] = first.EntryPoint;
        Assert.Equal(1000 + 1, run(1, 0));
        host.Table[1] = second.EntryPoint;
        Assert.Equal(1000 + 1, run(1, 0));
        installed[0] = second;
        return (new WeakReference(first.KeepAlive[^1]), new WeakReference(second.KeepAlive[^1]));
    }

    [Fact]
    public void ModulesThatShareAnAssemblyAreUnloadedTogether()
    {
        var host = Host();
        var run = host.GetFunction<Func<long, long, long>>("run");
        nint stub = host.Table[1];
        var installed = new LinkedModule?[1];
        var (first, second) = InstallTwoAndReleaseOne(host, installed);
        for (int i = 0; i < 5; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.True(first.IsAlive); // released, but the module that is installed holds the assembly
        Assert.Equal(1000 + 2, run(1, 0));

        host.Table[1] = stub;
        installed[0] = null;
        for (int i = 0; i < 20 && (first.IsAlive || second.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(first.IsAlive);
        Assert.False(second.IsAlive);
        Assert.Equal(-1, run(1, 0));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference InstallAndRelease(WasmInstance host)
    {
        var linked = WasmCompiler.CompileLinked(JitModule(), host.Compiled, "f");
        nint stub = host.Table[1];
        host.Table[1] = linked.EntryPoint;
        Assert.Equal(1000 + 1, host.GetFunction<Func<long, long, long>>("run")(1, 0));
        host.Table[1] = stub;
        return new WeakReference(linked.KeepAlive[1]);
    }

    [Fact]
    public void ReleasedModulesAreUnloaded()
    {
        var host = Host();
        var weak = InstallAndRelease(host);
        for (int i = 0; i < 20 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
        Assert.Equal(-1, host.GetFunction<Func<long, long, long>>("run")(1, 0));
    }
}
