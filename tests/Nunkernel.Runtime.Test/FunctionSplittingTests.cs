using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// Huge functions split into several methods (<see cref="FunctionSplitOptions"/>). Most tests force splitting on small
/// functions (every block, loop and sequence that can move does) and compare with the same module compiled whole.
/// </summary>
public class FunctionSplittingTests
{
    private static readonly ValType[] I32I32I32 = [ValType.I32, ValType.I32, ValType.I32];

    /// <summary>Sequences of two or three statements: bodies are larger than that, so they are cut into sequences.</summary>
    private static readonly FunctionSplitOptions Sequences = new() { Threshold = 0, Target = 0, MinRegion = 0, MaxRegion = 0.0006 };

    /// <summary>Compiles the module whole and split; fails unless something was split.</summary>
    private static (WasmInstance Whole, WasmInstance Split) Both(WasmModuleBuilder b, FunctionSplitOptions? split = null, Func<WasmImports>? imports = null)
    {
        var module = WasmModule.Parse(b.Build());
        var whole = WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = $"Nunkernel.Test.Whole{Guid.NewGuid():N}", Collectible = true });
        var parts = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Split{Guid.NewGuid():N}",
            Collectible = true,
            SplitFunctions = split ?? Forced,
        });
        Assert.True(parts.SplitRegions > 0, "nothing was split");
        return (WasmInstance.Instantiate(whole, imports?.Invoke() ?? new WasmImports()),
                WasmInstance.Instantiate(parts, imports?.Invoke() ?? new WasmImports()));
    }

    /// <summary>Calls f in both instances with each argument and checks that they agree (results or traps).</summary>
    private static void Agree<T, TResult>((WasmInstance Whole, WasmInstance Split) m, params T[] arguments)
    {
        var whole = m.Whole.GetFunction<Func<T, TResult>>("f");
        var split = m.Split.GetFunction<Func<T, TResult>>("f");
        foreach (var a in arguments)
        {
            var expected = Record(() => whole(a));
            var actual = Record(() => split(a));
            Assert.Equal(expected, actual);
        }

        static string Record(Func<TResult> f)
        {
            try { return $"= {f()}"; }
            catch (Exception ex) when (WasmTrapException.TryTranslate(ex, out var trap)) { return $"trap {trap.Message}"; }
        }
    }

    [Fact]
    public void BranchesOutOfARegionCarryTheirValues()
    {
        var b = new WasmModuleBuilder();
        // block (result i32) [ block (result i32) [ x; br_if 1 when x > 10; x + 100 ] * 2 ]
        b.Export("f", b.Function(I32, I32, c => c
            .Block(ValType.I32)
                .Block(ValType.I32)
                    .Get(0)
                    .Get(0).I32(10).Op(Op.I32GtS).BrIf(1)
                    .I32(100).Op(Op.I32Add)
                .End()
                .I32(2).Op(Op.I32Mul)
            .End()));
        var m = Both(b);
        Agree<int, int>(m, -5, 0, 10, 11, 1000);
        Assert.Equal(42, m.Split.GetFunction<Func<int, int>>("f")(42));
        Assert.Equal(210, m.Split.GetFunction<Func<int, int>>("f")(5));
    }

    [Fact]
    public void LocalsAndParametersFlowThroughRegions()
    {
        var b = new WasmModuleBuilder();
        // acc = sum(0..n-1) in a loop, then n += 1 in a block: returns acc * 1000 + n
        b.Export("f", b.Function(I32, I32, c => c
            .Loop()
                .Get(1).Get(2).Op(Op.I32Add).Set(1)
                .Get(2).I32(1).Op(Op.I32Add).Tee(2)
                .Get(0).Op(Op.I32LtS).BrIf(0)
            .End()
            .Block()
                .Get(0).I32(1).Op(Op.I32Add).Set(0)
            .End()
            .Get(1).I32(1000).Op(Op.I32Mul).Get(0).Op(Op.I32Add), ValType.I32, ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 1, 5, 100);
        Assert.Equal(10 * 1000 + 6, m.Split.GetFunction<Func<int, int>>("f")(5));
    }

    [Fact]
    public void ValuesBelowARegionStayOnTheStack()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(I32, I32, c => c
            .I32(7)
            .Block(ValType.I32)
                .Get(0).I32(3).Op(Op.I32Mul)
            .End()
            .Op(Op.I32Add)
            .I32(1000)
            .Loop(ValType.I32)
                .Get(0)
            .End()
            .Op(Op.I32Sub)
            .Op(Op.I32Add)));
        var m = Both(b);
        Agree<int, int>(m, 0, 4, -9);
        Assert.Equal(7 + 12 + 1000 - 4, m.Split.GetFunction<Func<int, int>>("f")(4));
    }

    [Fact]
    public void BrTableLeavesARegionForSeveralLabels()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(I32, I32, c => c
            .Block()
                .Block()
                    .Block()
                        .Block()
                            .Get(0).BrTable([0, 1, 2], 3)
                        .End()
                        .I32(10).Return()
                    .End()
                    .I32(20).Return()
                .End()
                .I32(30).Return()
            .End()
            .I32(40)));
        var m = Both(b);
        Agree<int, int>(m, 0, 1, 2, 3, 99, -1);
        Assert.Equal(20, m.Split.GetFunction<Func<int, int>>("f")(1));
    }

    [Fact]
    public void ReturnFromInsideARegion()
    {
        var b = new WasmModuleBuilder();
        // Counts down from x; returns 1000 + i once i reaches 3, else -1 when it reaches 0 first
        b.Export("f", b.Function(I32, I32, c => c
            .Loop()
                .Get(0).I32(3).Op(Op.I32Eq)
                .If()
                    .Get(0).I32(1000).Op(Op.I32Add).Return()
                .End()
                .Get(0).Op(Op.I32Eqz)
                .If()
                    .I32(-1).Return()
                .End()
                .Get(0).I32(1).Op(Op.I32Sub).Set(0)
                .Br(0)
            .End()
            .Unreachable()));
        var m = Both(b);
        Agree<int, int>(m, 0, 1, 3, 10);
        Assert.Equal(1003, m.Split.GetFunction<Func<int, int>>("f")(10));
    }

    [Fact]
    public void TrapsInsideARegionPropagate()
    {
        var b = new WasmModuleBuilder().Memory(1);
        b.Export("f", b.Function(I32, I32, c => c
            .Block(ValType.I32)
                .Get(0).Load(Op.I32Load)
                .Get(0).I32(-1).Op(Op.I32Eq).BrIf(0)
                .Drop()
                .I32(1).Get(0).Op(Op.I32DivS)
            .End()));
        var m = Both(b);
        Agree<int, int>(m, 0, 4, 65536, -1);
        AssertTrap(() => m.Split.GetFunction<Func<int, int>>("f")(65536), "out of bounds");
        AssertTrap(() => m.Split.GetFunction<Func<int, int>>("f")(0));
    }

    [Fact]
    public void FloatValuesLeaveRegions()
    {
        var b = new WasmModuleBuilder();
        // f(x) = block f64 [ y = f32(x) * 0.5; br_if 0 (x as f64) when x < 0; y as f64 + 0.25 ]
        b.Export("f", b.Function(F64, F64, c => c
            .Block(ValType.F64)
                .Get(0).Op(Op.F32DemoteF64).F32(0.5f).Op(Op.F32Mul).Set(1)
                .Get(0)
                .Get(0).F64(0).Op(Op.F64Lt).BrIf(0)
                .Drop()
                .Get(1).Op(Op.F64PromoteF32).F64(0.25).Op(Op.F64Add)
            .End(), ValType.F32));
        var m = Both(b);
        Agree<double, double>(m, -2.5, 0, 3, 1e10, double.NaN);
        Assert.Equal(1.75, m.Split.GetFunction<Func<double, double>>("f")(3));
    }

    [Fact]
    public void SequencesOfABodyMoveOut()
    {
        var b = new WasmModuleBuilder();
        // Straight-line code without blocks: only sequences can move; one leaves the function (br_if 0 = return)
        b.Export("f", b.Function(I32, I32, c => c
            .Get(0).I32(3).Op(Op.I32Mul).Set(1)
            .Get(1).I32(7).Op(Op.I32Add).Set(1)
            .Get(1).Get(0).I32(100).Op(Op.I32GtU).BrIf(0).Drop()
            .Get(1).I32(5).Op(Op.I32Xor).Set(1)
            .Get(1).I32(2).Op(Op.I32Shl).Set(1)
            .Get(1), ValType.I32));
        var m = Both(b, Sequences);
        Agree<int, int>(m, 0, 1, 50, 101, -7);
        Assert.Equal((((50 * 3 + 7) ^ 5) << 2), m.Split.GetFunction<Func<int, int>>("f")(50));
        Assert.Equal(101 * 3 + 7, m.Split.GetFunction<Func<int, int>>("f")(101));
    }

    [Fact]
    public void BothArmsOfAnIfSplitApart()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(I32, I32, c => c
            .Get(0).I32(0).Op(Op.I32LtS)
            .If(ValType.I32)
                .Get(0).I32(-1).Op(Op.I32Mul).Set(1)
                .Get(1).I32(10).Op(Op.I32Add).Set(1)
                .Get(1)
            .Else()
                .Get(0).I32(2).Op(Op.I32Mul).Set(1)
                .Get(1).I32(20).Op(Op.I32Add).Set(1)
                .Get(1)
            .End(), ValType.I32));
        var m = Both(b, Sequences);
        Agree<int, int>(m, -5, 0, 5);
        Assert.Equal(15, m.Split.GetFunction<Func<int, int>>("f")(-5));
        Assert.Equal(30, m.Split.GetFunction<Func<int, int>>("f")(5));
    }

    [Fact]
    public void CallsAndIndirectCallsInsideRegions()
    {
        var b = new WasmModuleBuilder().Table(2);
        int binary = b.Type(I32I32, I32);
        int host = b.ImportFunction("host", "twice", I32, I32);
        int add = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add));
        b.Elements(0, add);
        b.Export("f", b.Function(I32, I32, c => c
            .Block(ValType.I32)
                .Get(0).Call(host)
                .Get(0).I32(0).CallIndirect(binary)
            .End()
            .Loop(ValType.I32)
                .Get(0).Get(0).Call(add)
            .End()
            .Op(Op.I32Add)));
        var m = Both(b, imports: () => new WasmImports().AddFunction("host", "twice", (Func<int, int>)(x => x * 2)));
        Agree<int, int>(m, 0, 3, -8);
        Assert.Equal(3 * 2 + 3 + 3 + 3, m.Split.GetFunction<Func<int, int>>("f")(3));
    }

    [Fact]
    public void AHugeFunctionIsSplitByDefaultAndComputesTheSame()
    {
        // A loop over 1,200 read-modify-write statements: far past the JIT's limits as one method
        var b = new WasmModuleBuilder().Memory(1);
        b.Export("f", b.Function(I32, I64, c =>
        {
            c.Loop();
            for (int k = 0; k < 1200; k++)
            {
                int address = (k % 64) * 8;
                c.I32(address).I32(address).Load(Op.I64Load).Get(0).Op(Op.I64ExtendI32U).I64(k).Op(Op.I64Add).Op(Op.I64Add).Store(Op.I64Store);
            }
            c.Get(0).I32(1).Op(Op.I32Sub).Tee(0).BrIf(0);
            c.End();
            c.I32(0).Load(Op.I64Load).I32(504).Load(Op.I64Load).Op(Op.I64Add);
        }));
        var m = Both(b, FunctionSplitOptions.Default);
        Agree<int, long>(m, 3);
    }

    [Fact]
    public void SmallFunctionsAreNotSplit()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(I32, I32, c => c.Block(ValType.I32).Get(0).End()));
        var module = WasmModule.Parse(b.Build());
        Assert.Equal(0, WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = "Nunkernel.Test.Small", Collectible = true, SplitFunctions = FunctionSplitOptions.Default }).SplitRegions);
        Assert.Equal(0, WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = "Nunkernel.Test.Never", Collectible = true, SplitFunctions = FunctionSplitOptions.Never }).SplitRegions);
    }

    [Fact]
    public void LinkedModulesAreSplit()
    {
        var host = new WasmModuleBuilder().Memory(1).Table(2);
        var compiledHost = WasmInstance.Instantiate(WasmCompiler.Compile(WasmModule.Parse(host.Build()),
            new WasmCompilerOptions { AssemblyName = "Nunkernel.Test.SplitHost", Collectible = true }), new WasmImports());

        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        b.Export("f", b.Function(I32I32I32, I32, c => c
            .Block(ValType.I32)
                .Get(0).I32(8).Op(Op.I32Mul).Get(1).Store(Op.I32Store)
                .Get(0).I32(8).Op(Op.I32Mul).Load(Op.I32Load).Get(2).Op(Op.I32Add)
            .End()));
        var linked = WasmCompiler.CompileLinked(WasmModule.Parse(b.Build()), compiledHost.Compiled, "f", split: Forced);
        Assert.True(linked.SplitRegions > 0);
        var f = (Func<int, int, int, int>)linked.Function.CreateDelegate(typeof(Func<int, int, int, int>));
        Assert.Equal(55, f(3, 50, 5));
    }
}
