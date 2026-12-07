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

    /// <summary>The parameters of the region methods split off f: "int" for a value, "int&amp;" for a reference.</summary>
    private static string[][] RegionParameters(WasmInstance split)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        return [.. split.Compiled.FunctionClasses.SelectMany(t => t.GetMethods(flags)).Where(m => m.Name.Contains("$region")).OrderBy(m => m.Name)
            .Select(m => m.GetParameters().Select(p => p.ParameterType.IsByRef ? p.ParameterType.GetElementType()!.Name + "&" : p.ParameterType.Name).ToArray())];
    }

    [Fact]
    public void ARegionTakesWhatIsLiveAndGivesBackWhatIsReadAfterIt()
    {
        var b = new WasmModuleBuilder();
        // block [ t1 = x * 3; t2 = t1 + 7; t3 = t2 ^ t1; r = t3 ]; t1 = 5; r + t1 + x
        // x is read in the block: passed by value. r is read after it: passed by reference. t2 and t3 live in the
        // block only, and t1 is assigned again before it is read: they are the region method's own
        b.Export("f", b.Function(I32, I32, c => c
            .Block()
                .Get(0).I32(3).Op(Op.I32Mul).Set(1)
                .Get(1).I32(7).Op(Op.I32Add).Set(2)
                .Get(2).Get(1).Op(Op.I32Xor).Set(3)
                .Get(3).Set(4)
            .End()
            .I32(5).Set(1)
            .Get(4).Get(1).Op(Op.I32Add).Get(0).Op(Op.I32Add),
            ValType.I32, ValType.I32, ValType.I32, ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 1, -4, 1000);
        Assert.Equal([["Int32", "Int32&"]], RegionParameters(m.Split));
    }

    [Fact]
    public void ALocalThatGoesRoundALoopIsPassedBothWays()
    {
        var b = new WasmModuleBuilder();
        // acc = 0; i = 0; loop [ block [ acc = acc + i * x ]; i = i + 1; br_if (i < 10) ]; acc
        b.Export("f", b.Function(I32, I32, c => c
            .Loop()
                .Block()
                    .Get(1).Get(2).Get(0).Op(Op.I32Mul).Op(Op.I32Add).Set(1)
                .End()
                .Get(2).I32(1).Op(Op.I32Add).Tee(2).I32(10).Op(Op.I32LtS).BrIf(0)
            .End()
            .Get(1),
            ValType.I32, ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 1, 7, -3);
        Assert.Equal(45 * 7, m.Split.GetFunction<Func<int, int>>("f")(7));
        // The block: x and i by value, acc by reference
        Assert.Contains(RegionParameters(m.Split), p => p.SequenceEqual(["Int32", "Int32", "Int32&"]));
    }

    [Fact]
    public void ALocalAssignedOnOnePathOfARegionKeepsItsValueOnTheOthers()
    {
        var b = new WasmModuleBuilder();
        // r = 100; block [ br_if (x == 0) 0; r = x * 2 ]; r
        b.Export("f", b.Function(I32, I32, c => c
            .I32(100).Set(1)
            .Block()
                .Get(0).Op(Op.I32Eqz).BrIf(0)
                .Get(0).I32(2).Op(Op.I32Mul).Set(1)
            .End()
            .Get(1),
            ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 5, -1);
        Assert.Equal(100, m.Split.GetFunction<Func<int, int>>("f")(0));
        Assert.Equal(10, m.Split.GetFunction<Func<int, int>>("f")(5));
    }

    [Fact]
    public void ALocalReadOnlyWhereABranchOutOfARegionGoesComesBack()
    {
        var b = new WasmModuleBuilder();
        // block [ block [ r = x * 2; br_if (x & 1) 1 ]; r = 7 ]; r: after the inner block r is assigned before it is
        // read, but not where its branch goes
        b.Export("f", b.Function(I32, I32, c => c
            .Block()
                .Block()
                    .Get(0).I32(2).Op(Op.I32Mul).Set(1)
                    .Get(0).I32(1).Op(Op.I32And).BrIf(1)
                .End()
                .I32(7).Set(1)
            .End()
            .Get(1),
            ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 1, 4, 5);
        Assert.Equal(7, m.Split.GetFunction<Func<int, int>>("f")(4));
        Assert.Equal(10, m.Split.GetFunction<Func<int, int>>("f")(5));
        Assert.Equal([["Int32", "Int32&"]], RegionParameters(m.Split));
    }

    [Fact]
    public void ALocalNeverAssignedIsZeroInARegion()
    {
        var b = new WasmModuleBuilder();
        // block [ r = t + x ] with t never assigned; then loops and branches that leave t alone: r + t
        b.Export("f", b.Function(I32, I32, c => c
            .Block()
                .Get(2).Get(0).Op(Op.I32Add).Set(1)
            .End()
            .Get(1).Get(2).Op(Op.I32Add),
            ValType.I32, ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 9);
        Assert.Equal(9, m.Split.GetFunction<Func<int, int>>("f")(9));
    }

    [Fact]
    public void WhatARegionAssignsBeforeItReturnsFromTheFunctionIsNotStoredBack()
    {
        var b = new WasmModuleBuilder();
        // block [ t = x + 1; if (t > 10) return t * 2; r = t ]; r + 1: the return needs nothing of the caller's locals
        b.Export("f", b.Function(I32, I32, c => c
            .Block()
                .Get(0).I32(1).Op(Op.I32Add).Set(1)
                .Get(1).I32(10).Op(Op.I32GtS).If().Get(1).I32(2).Op(Op.I32Mul).Return().End()
                .Get(1).Set(2)
            .End()
            .Get(2).I32(1).Op(Op.I32Add),
            ValType.I32, ValType.I32));
        var m = Both(b);
        Agree<int, int>(m, 0, 9, 10, 50);
        // x by value, r by reference, and the slot of the value the return carries
        Assert.Equal([["Int32", "Int32&", "Int32&"]], RegionParameters(m.Split));
    }

    [Fact]
    public void OutsideLoopsFirstMovesALoopWholeWhereLeavesFirstMovesTheBlockInIt()
    {
        var b = new WasmModuleBuilder();
        // loop [ block [ r = r + x ]; i = i + 1; br_if (i < 4) ]; r
        b.Export("f", b.Function(I32, I32, c => c
            .Loop()
                .Block()
                    .Get(1).Get(0).Op(Op.I32Add).Set(1)
                .End()
                .Get(2).I32(1).Op(Op.I32Add).Tee(2).I32(4).Op(Op.I32LtS).BrIf(0)
            .End()
            .Get(1),
            ValType.I32, ValType.I32));
        // The block in the loop: x, and r by reference
        var leaves = Both(b, Forced);
        Agree<int, int>(leaves, 0, 1, -9);
        Assert.Equal([["Int32", "Int32&"]], RegionParameters(leaves.Split));
        // The loop: x and i, and r by reference
        var loops = Both(b, Forced with { Order = SplitOrder.OutsideLoopsFirst });
        Agree<int, int>(loops, 0, 1, -9);
        Assert.Equal([["Int32", "Int32", "Int32&"]], RegionParameters(loops.Split));
    }

    /// <summary>
    /// Random functions of nested blocks, loops and ifs over a few locals, with branches to the labels around them and
    /// returns: whatever moves into methods of its own, what is live has to reach it and come back.
    /// </summary>
    [Theory]
    [InlineData(0), InlineData(1), InlineData(2)]
    public void RandomFunctionsComputeTheSameSplit(int how)
    {
        var options = how switch
        {
            0 => Forced,
            1 => Sequences,
            _ => Forced with { MaxRegion = 0.004, Order = SplitOrder.OutsideLoopsFirst },
        };
        int split = 0;
        for (int seed = 1; seed <= 150; seed++)
        {
            var b = new WasmModuleBuilder();
            b.Export("f", b.Function(I32, I32, c => RandomBody.Emit(c, new Random(seed)), [.. Enumerable.Repeat(ValType.I32, RandomBody.Locals)]));
            var module = WasmModule.Parse(b.Build());
            var whole = WasmInstance.Instantiate(WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = $"Nunkernel.Test.Whole{Guid.NewGuid():N}", Collectible = true }), new WasmImports());
            var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions { AssemblyName = $"Nunkernel.Test.Split{Guid.NewGuid():N}", Collectible = true, SplitFunctions = options });
            split += compiled.SplitRegions;
            var parts = WasmInstance.Instantiate(compiled, new WasmImports());
            var f = whole.GetFunction<Func<int, int>>("f");
            var g = parts.GetFunction<Func<int, int>>("f");
            foreach (int x in (int[])[0, 1, 2, 3, 7, -5, 1000])
                Assert.True(f(x) == g(x), $"seed {seed}, x = {x}: {f(x)} whole, {g(x)} split");
        }
        Assert.True(split >= 300, $"{split} regions");
    }

    private static class RandomBody
    {
        /// <summary>The locals after the parameter x: six values and the count of loop iterations left.</summary>
        public const int Locals = 7;
        private const int Values = 7, Fuel = 7;

        public static void Emit(Code c, Random rng)
        {
            c.I32(60).Set(Fuel);
            Statements(c, rng, labels: 0, depth: 0, count: 6);
            // Every local counts
            c.Get(0);
            for (int l = 1; l < Values; l++) c.I32(31).Op(Op.I32Mul).Get(l).Op(Op.I32Add);
        }

        private static void Statements(Code c, Random rng, int labels, int depth, int count)
        {
            for (int i = 0; i < count; i++)
            {
                int kind = rng.Next(100);
                if (kind < 45 || depth >= 4)
                {
                    Assign(c, rng);
                }
                else if (kind < 57)
                {
                    c.Block();
                    Statements(c, rng, labels + 1, depth + 1, rng.Next(1, 5));
                    c.End();
                }
                else if (kind < 67)
                {
                    // Every way round the loop passes the count at its head; without any left, the loop is left
                    c.Block().Loop();
                    c.Get(Fuel).I32(1).Op(Op.I32Sub).Tee(Fuel).I32(0).Op(Op.I32LeS).BrIf(1);
                    Statements(c, rng, labels + 2, depth + 1, rng.Next(1, 5));
                    if (rng.Next(2) == 0) Condition(c, rng).BrIf(0);
                    c.End().End();
                }
                else if (kind < 79)
                {
                    Condition(c, rng).If();
                    Statements(c, rng, labels + 1, depth + 1, rng.Next(1, 4));
                    if (rng.Next(2) == 0)
                    {
                        c.Else();
                        Statements(c, rng, labels + 1, depth + 1, rng.Next(1, 4));
                    }
                    c.End();
                }
                else if (kind < 89 && labels > 0)
                {
                    Condition(c, rng).BrIf(rng.Next(labels));
                }
                else if (kind < 93 && labels > 0)
                {
                    c.Get(rng.Next(Values)).I32(3).Op(Op.I32And).BrTable([rng.Next(labels), rng.Next(labels), rng.Next(labels)], rng.Next(labels));
                    return; // what would follow is never reached
                }
                else if (kind < 96 && labels > 0)
                {
                    c.Br(rng.Next(labels));
                    return;
                }
                else if (kind < 98)
                {
                    Condition(c, rng).If().Get(rng.Next(Values)).Return().End();
                }
                else
                {
                    Assign(c, rng);
                }
            }
        }

        private static void Assign(Code c, Random rng)
        {
            c.Get(rng.Next(Values));
            if (rng.Next(2) == 0) c.Get(rng.Next(Values));
            else c.I32(rng.Next(-3, 40));
            c.Op(rng.Next(4) switch { 0 => Op.I32Add, 1 => Op.I32Sub, 2 => Op.I32Xor, _ => Op.I32Mul });
            // The parameter is assigned as well, now and then; a tee leaves the value for another local
            if (rng.Next(6) == 0) c.Tee(rng.Next(Values));
            c.Set(rng.Next(8) == 0 ? 0 : rng.Next(1, Values));
        }

        private static Code Condition(Code c, Random rng)
            => c.Get(rng.Next(Values)).I32(rng.Next(1, 8)).Op(Op.I32And).Op(rng.Next(2) == 0 ? Op.I32Eqz : Op.I32Popcnt);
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
    public void ASplitFunctionsMethodsAreOptimizedAtTheirFirstCall()
    {
        var b = new WasmModuleBuilder();
        // Past the limits whole, the JIT would not have optimized f at any tier: split, it does not wait for one.
        // g fits, and goes through the tiers as usual
        b.Export("f", b.Function(I32, I32, c =>
        {
            c.Block();
            for (int i = 0; i < 2500; i++) c.Get(0).I32(i).Op(Op.I32Add).I32(3).Op(Op.I32Mul).Set(0);
            c.End();
            for (int i = 0; i < 2500; i++) c.Get(0).I32(i).Op(Op.I32Xor).I32(5).Op(Op.I32Add).Set(0);
            c.Get(0);
        }));
        b.Export("g", b.Function(I32, I32, c => c.Get(0).I32(1).Op(Op.I32Add)));
        var compiled = WasmCompiler.Compile(WasmModule.Parse(b.Build()), new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Split{Guid.NewGuid():N}",
            Collectible = true,
            SplitFunctions = FunctionSplitOptions.OutsideLoops,
        });
        Assert.True(compiled.SplitRegions > 0, "nothing was split");

        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        var methods = compiled.FunctionClasses.SelectMany(t => t.GetMethods(flags)).ToArray();
        static bool Optimized(System.Reflection.MethodInfo m) => m.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.AggressiveOptimization);
        // Without a name section the functions are func0 (f) and func1 (g)
        var parts = methods.Where(m => m.Name == "func0" || m.Name.StartsWith("func0$region", StringComparison.Ordinal)).ToArray();
        Assert.True(parts.Length >= 2);
        Assert.Equal([], parts.Where(m => !Optimized(m)).Select(m => m.Name));
        Assert.False(Optimized(methods.Single(m => m.Name == "func1")));
        Assert.All(parts, m => Assert.True(ILCost.Measure(m).Load <= 1, m.Name));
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
