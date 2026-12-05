using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// return_call and return_call_indirect (the tail call proposal): the callee replaces the caller's frame. kwemu's
/// compiled modules enter one another this way ("chaining"), any number of times in a row.
/// </summary>
public class TailCallTests
{
    // Deep enough to overflow any thread's stack if a tail call kept its caller's frame
    private const long Deep = 5_000_000;

    [Fact]
    public void ReturnCallReplacesTheFrame()
    {
        // even(n, acc) = n == 0 ? acc : odd(n - 1, acc + n); odd likewise
        var b = new WasmModuleBuilder();
        int even = 0, odd = 0;
        even = b.Function(I64I64, I64, c => c
            .Get(0).Op(Op.I64Eqz).If().Get(1).Return().End()
            .Get(0).I64(1).Op(Op.I64Sub).Get(1).Get(0).Op(Op.I64Add).ReturnCall(odd));
        odd = b.Function(I64I64, I64, c => c
            .Get(0).Op(Op.I64Eqz).If().Get(1).Return().End()
            .Get(0).I64(1).Op(Op.I64Sub).Get(1).Get(0).Op(Op.I64Add).ReturnCall(even));
        b.Export("f", even);
        var f = Instantiate(b).GetFunction<Func<long, long, long>>("f");
        Assert.Equal(Deep * (Deep + 1) / 2, f(Deep, 0));
    }

    [Fact]
    public void ReturnCallIndirectReplacesTheFrame()
    {
        // f(n, acc) = n == 0 ? acc : table[1 + n % 2](n - 1, acc + n), both entries being f
        var b = new WasmModuleBuilder().Table(3);
        int type = b.Type(I64I64, I64);
        int f = b.Function(I64I64, I64, c => c
            .Get(0).Op(Op.I64Eqz).If().Get(1).Return().End()
            .Get(0).I64(1).Op(Op.I64Sub).Get(1).Get(0).Op(Op.I64Add)
            .Get(0).I64(2).Op(Op.I64RemU).Op(Op.I32WrapI64).I32(1).Op(Op.I32Add).ReturnCallIndirect(type));
        b.Elements(1, f, f);
        b.Export("f", f);
        var run = Instantiate(b).GetFunction<Func<long, long, long>>("f");
        Assert.Equal(Deep * (Deep + 1) / 2, run(Deep, 0));
    }

    [Fact]
    public void ReturnCallIndirectChecksTheEntry()
    {
        var b = new WasmModuleBuilder().Table(4);
        int type = b.Type(I32, I32);
        int twice = b.Function(I32, I32, c => c.Get(0).I32(2).Op(Op.I32Mul));
        int other = b.Function(I64, I64, c => c.Get(0));
        b.Elements(1, twice, other);
        b.Export("f", b.Function(I32I32, I32, c => c.Get(1).Get(0).ReturnCallIndirect(type)));
        var f = Instantiate(b).GetFunction<Func<int, int, int>>("f");
        Assert.Equal(42, f(1, 21));
        AssertTrap(() => f(2, 21), "type mismatch");
        AssertTrap(() => f(3, 21), "uninitialized element");
        AssertTrap(() => f(4, 21));
    }

    [Fact]
    public void ATailCallDropsTheOperandsBelowItsArguments()
    {
        var b = new WasmModuleBuilder().Table(2);
        int type = b.Type(I32I32, I32);
        int sub = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Sub));
        b.Elements(1, sub);
        // Operands a return leaves behind are valid Wasm: only the callee's arguments go along
        b.Export("direct", b.Function(I32I32, I32, c => c.I32(7).F64(1.5).Get(0).Get(1).ReturnCall(sub)));
        b.Export("indirect", b.Function(I32I32, I32, c => c.I64(7).Get(0).Get(1).I32(1).ReturnCallIndirect(type)));
        var m = Instantiate(b);
        Assert.Equal(30, m.GetFunction<Func<int, int, int>>("direct")(40, 10));
        Assert.Equal(30, m.GetFunction<Func<int, int, int>>("indirect")(40, 10));
    }

    [Fact]
    public void ATailCallOfAnImportCallsTheHost()
    {
        var b = new WasmModuleBuilder();
        int host = b.ImportFunction("host", "scale", I32, I32);
        b.Export("f", b.Function(I32, I32, c => c.Get(0).I32(1).Op(Op.I32Add).ReturnCall(host)));
        var f = Instantiate(b, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 10))).GetFunction<Func<int, int>>("f");
        Assert.Equal(50, f(4));
    }

    [Fact]
    public void TailCallsStayTailCallsInASplitFunction()
    {
        // f(n, acc): a loop and a block that splitting moves into methods of their own, then the tail call, which
        // must stay in f: a region method could only call and return
        var b = new WasmModuleBuilder().Table(2);
        int type = b.Type(I64I64, I64);
        int f = b.Function(I64I64, I64, c => c
            .Block()
                .Get(0).Op(Op.I64Eqz).Op(Op.I32Eqz).BrIf(0)
                .Get(1).Return()
            .End()
            .I64(3).Set(2)
            .Block().Loop()
                .Get(2).Op(Op.I64Eqz).BrIf(1)
                .Get(1).I64(1).Op(Op.I64Add).Set(1)
                .Get(2).I64(1).Op(Op.I64Sub).Set(2)
                .Br(0)
            .End().End()
            .Block()
                .Get(0).I64(1).Op(Op.I64Sub).Get(1).I32(1).ReturnCallIndirect(type)
            .End()
            .Unreachable(), ValType.I64);
        b.Elements(1, f);
        b.Export("f", f);
        var compiled = WasmCompiler.Compile(WasmModule.Parse(b.Build()), new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.SplitTail{Guid.NewGuid():N}",
            Collectible = true,
            SplitFunctions = Forced,
        });
        Assert.True(compiled.SplitRegions > 0, "nothing was split");
        var run = WasmInstance.Instantiate(compiled, new WasmImports()).GetFunction<Func<long, long, long>>("f");
        Assert.Equal(3 * 1_000_000, run(1_000_000, 0));
    }

    [Fact]
    public void LinkedModulesChainThroughTheHostsTable()
    {
        ValType[] i64x4 = [ValType.I64, ValType.I64, ValType.I64, ValType.I64];
        var hb = new WasmModuleBuilder().Memory(1).Table(4);
        int type = hb.Type(i64x4, I64);
        int stub = hb.Function(i64x4, I64, c => c.I64(-1));
        hb.Elements(1, stub, stub);
        hb.Export("run", hb.Function(I64I64, I64, c => c.Get(1).I64(0).I64(0).I64(0).Get(0).Op(Op.I32WrapI64).CallIndirect(type)));
        var host = Instantiate(hb);

        // Each module counts x down by one and enters the other slot's module, as kwemu's chained exit does; at zero
        // it returns its own number
        LinkedModule Module(int self, int next)
        {
            var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
            int t = b.Type(i64x4, I64);
            b.Export("f", b.Function(i64x4, I64, c => c
                .Get(0).Op(Op.I64Eqz).If().I64(self).Return().End()
                .Get(0).I64(1).Op(Op.I64Sub).Get(1).Get(2).Get(3).I32(next).ReturnCallIndirect(t)));
            return WasmCompiler.CompileLinked(WasmModule.Parse(b.Build()), host.Compiled, "f");
        }
        var one = Module(1, 2);
        var two = Module(2, 1);
        host.TableFunctions[1] = one.EntryPoint;
        host.TableFunctions[2] = two.EntryPoint;

        var run = host.GetFunction<Func<long, long, long>>("run");
        Assert.Equal(1, run(1, 0));
        Assert.Equal(2, run(1, 1));
        Assert.Equal(1, run(1, Deep)); // an even number of transfers ends in the module it started in
        Assert.Equal(1, run(2, Deep + 1));
        GC.KeepAlive(one);
        GC.KeepAlive(two);
    }
}
