using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// The size of generated IL in the units of the JIT's limits (<see cref="ILCost"/>), and the compact forms the compiler
/// emits so that kwemu's largest modules stay under them: the JIT does not optimize a method past any of the limits.
/// </summary>
public class ILCostTests
{
    private static ILCost Measure(ValType[] parameters, ValType[] results, Action<Code> body, params ValType[] locals)
    {
        var b = new WasmModuleBuilder();
        int f = b.Function(parameters, results, body, locals);
        b.Export("f", f);
        var compiled = WasmCompiler.Compile(WasmModule.Parse(b.Build()), new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Cost{Guid.NewGuid():N}",
            Collectible = true,
        });
        return ILCost.Measure(compiled.GetFunctionMethod(f));
    }

    [Fact]
    public void MeasureCountsWhatTheJitCounts()
    {
        // ldarg.0; ldarg.1; add; ret
        var add = Measure(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add));
        Assert.Equal(new ILCost(Bytes: 4, Instructions: 4, BasicBlocks: 1, LocalReferences: 2, Locals: 2), add);

        // A hand-written method: a loop with a conditional branch, a switch and locals in every encoding
        string name = $"Nunkernel.Test.Cost{Guid.NewGuid():N}";
        var type = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule(name).DefineType("T", TypeAttributes.Public);
        var method = type.DefineMethod("M", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(int)]);
        var il = method.GetILGenerator();
        var locals = Enumerable.Range(0, 300).Select(_ => il.DeclareLocal(typeof(int))).ToArray();
        Label top = il.DefineLabel(), done = il.DefineLabel(), a = il.DefineLabel(), b = il.DefineLabel();
        il.MarkLabel(top);                      // block 1
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, locals[299]);    // block 2; the two-byte opcode with a 16-bit operand
        il.Emit(OpCodes.Stloc, locals[4]);      // stloc.s
        il.Emit(OpCodes.Ldloca, locals[1]);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Switch, [a, b]);
        il.Emit(OpCodes.Br, top);               // block 3
        il.MarkLabel(a);                        // block 4
        il.Emit(OpCodes.Ldc_I8, 5L);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(b);                        // block 5
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Starg_S, (byte)0);
        il.Emit(OpCodes.Br, top);
        il.MarkLabel(done);                     // block 6
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        var cost = ILCost.Measure(type.CreateType().GetMethod("M")!);
        Assert.Equal(18, cost.Instructions);
        Assert.Equal(6, cost.BasicBlocks);
        Assert.Equal(7, cost.LocalReferences);  // ldarg.0 three times, ldloc, stloc.s, ldloca.s, starg.s
        Assert.Equal(301, cost.Locals);
        Assert.Equal(1 + 5 + 4 + 2 + 2 + 1 + 1 + (1 + 4 + 8) + 5 + (9 + 1) + 1 + 1 + 1 + 2 + 5 + 1 + 1, cost.Bytes);
    }

    [Fact]
    public void TheLoadIsTheLargestShareOfALimit()
    {
        Assert.Equal(0.5, new ILCost(30000, 100, 10, 10, 10).Load);
        Assert.Equal(1.5, new ILCost(100, 30000, 10, 10, 10).Load);
        Assert.Equal(2.0, new ILCost(100, 100, 4000, 10, 10).Load);
        Assert.Equal(0.25, new ILCost(100, 100, 10, 2000, 10).Load);
        Assert.Equal(1.0, new ILCost(100, 100, 10, 10, 2000).Load);
    }

    [Fact]
    public void AShiftByAConstantNeedsNoMask()
    {
        // ldarg.0; ldc.i4.3; shl; ret, not the constant as an i64, its truncation and a mask
        Assert.Equal(4, Measure(I64, I64, c => c.Get(0).I64(3).Op(Op.I64Shl)).Instructions);
        Assert.Equal(4, Measure(I64, I64, c => c.Get(0).I64(40).Op(Op.I64ShrU)).Instructions);
        Assert.Equal(4, Measure(I32, I32, c => c.Get(0).I32(7).Op(Op.I32ShrS)).Instructions);
    }

    [Fact]
    public void ACompareThatDecidesABranchIsTheBranch()
    {
        // ldarg.0; ldarg.1; bge.un else; ldc 1; ret; else: ldc 2; ret
        var cost = Measure(I64I64, I32, c => c.Get(0).Get(1).Op(Op.I64LtU).If(ValType.I32).I32(1).Else().I32(2).End());
        Assert.Equal(7, cost.Instructions); // with the br over the else arm
        // ldarg.0; brtrue else; ...
        Assert.Equal(6, Measure(I64, I32, c => c.Get(0).Op(Op.I64Eqz).If(ValType.I32).I32(1).Else().I32(2).End()).Instructions);
        // block: ldarg.0; ldarg.1; beq end; (unreachable: call, throw); end: ret
        Assert.Equal(6, Measure(I32I32, None, c => c.Block().Get(0).Get(1).Op(Op.I32Eq).BrIf(0).Unreachable().End()).Instructions);
    }
}

/// <summary>
/// The compact forms compute what the plain ones do: a compare fused with the branch after it, in every position a
/// branch can take, and a shift by a constant.
/// </summary>
public class CompactFormTests
{
    private static readonly int[] Ints = [0, 1, 2, -1, -2, int.MinValue, int.MaxValue, 0x1234, unchecked((int)0x80001234)];
    private static readonly long[] Longs = [0, 1, 2, -1, -2, long.MinValue, long.MaxValue, 0x1_0000_0000, unchecked((long)0x8000_0000_0000_1234), int.MinValue, uint.MaxValue];

    /// <summary>The compare as a value, and deciding an if, a br_if, a br_if that drops an operand, and a br_if that returns.</summary>
    private static WasmInstance Compares(ValType t, byte op, bool unary)
    {
        var b = new WasmModuleBuilder();
        ValType[] ps = unary ? [t] : [t, t];
        Code Operands(Code c) => unary ? c.Get(0).Op(op) : c.Get(0).Get(1).Op(op);
        b.Export("value", b.Function(ps, I32, c => Operands(c)));
        b.Export("if", b.Function(ps, I32, c => Operands(c).If(ValType.I32).I32(1).Else().I32(0).End()));
        b.Export("br_if", b.Function(ps, I32, c => Operands(c.Block(ValType.I32).I32(1)).BrIf(0).Drop().I32(0).End()));
        b.Export("br_if_drop", b.Function(ps, I32, c => Operands(c.Block(ValType.I32).I64(7).I32(1)).BrIf(0).Drop().Drop().I32(0).End()));
        b.Export("br_if_return", b.Function(ps, I32, c => Operands(c.I32(1)).BrIf(0).Drop().I32(0)));
        // The compare as a value again, with the eqz of it deciding the branch
        b.Export("not_br_if", b.Function(ps, I32, c => Operands(c.Block(ValType.I32).I32(0)).Op(Op.I32Eqz).BrIf(0).Drop().I32(1).End()));
        return Instantiate(b);
    }

    private static readonly string[] Forms = ["if", "br_if", "br_if_drop", "br_if_return", "not_br_if"];

    [Theory]
    [InlineData(0x46), InlineData(0x47), InlineData(0x48), InlineData(0x49), InlineData(0x4A)]
    [InlineData(0x4B), InlineData(0x4C), InlineData(0x4D), InlineData(0x4E), InlineData(0x4F)]
    public void I32ComparesDecideBranches(byte op)
    {
        var m = Compares(ValType.I32, op, unary: false);
        var value = m.GetFunction<Func<int, int, int>>("value");
        foreach (string form in Forms)
        {
            var f = m.GetFunction<Func<int, int, int>>(form);
            foreach (int a in Ints)
                foreach (int b in Ints)
                    Assert.True(value(a, b) == f(a, b), $"{form}: {a} op 0x{op:x} {b}");
        }
    }

    [Theory]
    [InlineData(0x51), InlineData(0x52), InlineData(0x53), InlineData(0x54), InlineData(0x55)]
    [InlineData(0x56), InlineData(0x57), InlineData(0x58), InlineData(0x59), InlineData(0x5A)]
    public void I64ComparesDecideBranches(byte op)
    {
        var m = Compares(ValType.I64, op, unary: false);
        var value = m.GetFunction<Func<long, long, int>>("value");
        foreach (string form in Forms)
        {
            var f = m.GetFunction<Func<long, long, int>>(form);
            foreach (long a in Longs)
                foreach (long b in Longs)
                    Assert.True(value(a, b) == f(a, b), $"{form}: {a} op 0x{op:x} {b}");
        }
    }

    [Fact]
    public void ComparesHaveWasmsMeaning()
    {
        // The values themselves, against C#'s operators (the fused forms are compared with these above)
        (byte Op, Func<long, long, bool> Expected)[] ops =
        [
            (0x51, (a, b) => a == b), (0x52, (a, b) => a != b), (0x53, (a, b) => a < b), (0x54, (a, b) => (ulong)a < (ulong)b),
            (0x55, (a, b) => a > b), (0x56, (a, b) => (ulong)a > (ulong)b), (0x57, (a, b) => a <= b), (0x58, (a, b) => (ulong)a <= (ulong)b),
            (0x59, (a, b) => a >= b), (0x5A, (a, b) => (ulong)a >= (ulong)b),
        ];
        foreach (var (op, expected) in ops)
        {
            var value64 = Function<Func<long, long, int>>(I64I64, I32, c => c.Get(0).Get(1).Op(op));
            foreach (long a in Longs)
                foreach (long b in Longs)
                    Assert.True((expected(a, b) ? 1 : 0) == value64(a, b), $"i64 0x{op:x}: {a}, {b}");
            // The i32 opcodes are 0x0B lower; unsigned compares of ints are those of the zero-extended values
            var value32 = Function<Func<int, int, int>>(I32I32, I32, c => c.Get(0).Get(1).Op((byte)(op - 0x0B)));
            bool unsigned = op is 0x54 or 0x56 or 0x58 or 0x5A;
            foreach (int a in Ints)
                foreach (int b in Ints)
                    Assert.True((expected(unsigned ? (uint)a : a, unsigned ? (uint)b : b) ? 1 : 0) == value32(a, b), $"i32 0x{op - 0x0B:x}: {a}, {b}");
        }
    }

    [Fact]
    public void EqzDecidesBranches()
    {
        var m32 = Compares(ValType.I32, Op.I32Eqz, unary: true);
        var m64 = Compares(ValType.I64, Op.I64Eqz, unary: true);
        foreach (string form in Forms.Prepend("value"))
        {
            foreach (int a in Ints) Assert.True((a == 0 ? 1 : 0) == m32.GetFunction<Func<int, int>>(form)(a), $"i32 {form}: {a}");
            foreach (long a in Longs) Assert.True((a == 0 ? 1 : 0) == m64.GetFunction<Func<long, int>>(form)(a), $"i64 {form}: {a}");
        }
    }

    [Theory]
    [InlineData(Op.I32Shl), InlineData(Op.I32ShrS), InlineData(Op.I32ShrU)]
    public void I32ShiftsByAConstantWrapTheAmount(byte op)
    {
        var variable = Function<Func<int, int, int>>(I32I32, I32, c => c.Get(0).Get(1).Op(op));
        foreach (int amount in new[] { 0, 1, 7, 31, 32, 33, 63, 64, -1, int.MinValue, 0x1005 })
        {
            var constant = Function<Func<int, int>>(I32, I32, c => c.Get(0).I32(amount).Op(op));
            foreach (int a in Ints) Assert.True(variable(a, amount) == constant(a), $"{a} shifted by {amount}");
        }
    }

    [Theory]
    [InlineData(Op.I64Shl), InlineData(Op.I64ShrS), InlineData(Op.I64ShrU)]
    public void I64ShiftsByAConstantWrapTheAmount(byte op)
    {
        var variable = Function<Func<long, long, long>>(I64I64, I64, c => c.Get(0).Get(1).Op(op));
        foreach (long amount in new[] { 0, 1, 31, 32, 33, 63, 64, 65, -1, long.MinValue, 0x1_0000_0005 })
        {
            var constant = Function<Func<long, long>>(I64, I64, c => c.Get(0).I64(amount).Op(op));
            foreach (long a in Longs) Assert.True(variable(a, amount) == constant(a), $"{a} shifted by {amount}");
        }
        // A constant that is not a shift's amount is still a constant
        Assert.Equal(5 + 3, Function<Func<long, long>>(I64, I64, c => c.Get(0).I64(3).Op(Op.I64Add))(5));
        Assert.Equal(8L << 3, Function<Func<long>>(None, I64, c => c.I64(8).I64(3).Op(Op.I64Shl))());
    }
}

/// <summary>
/// Functions of the size and shape of kwemu's largest regions (<see cref="KwemuLikeModule"/>) against the JIT's
/// limits: what the split planner estimates, what the compiler emits, and what happens past the limits.
/// </summary>
public class LargeFunctionTests
{
    private static readonly int[] Seeds = [1, 2, 3];

    private static WasmInstance Host(bool guarded)
    {
        var b = new WasmModuleBuilder().Memory(1).Table(4);
        int stub = b.Function(KwemuLikeModule.Signature, I64, c => c.I64(-1));
        b.Elements(1, stub, stub);
        return Instantiate(b, guarded: guarded && LinearMemory.IsGuardSupported);
    }

    private static void Fill(WasmInstance host, int seed)
    {
        var bytes = new byte[KwemuLikeModule.CpuSize];
        new Random(seed).NextBytes(bytes);
        host.Memory.Write(1024, bytes);
    }

    private static long Run(LinkedModule module, long member, long passes)
        => module.Function.CreateDelegate<Func<long, long, long, long, long>>()(member, 1024, 0, passes);

    [Theory]
    [InlineData(true), InlineData(false)]
    public void ThePlannersEstimateIsCloseAboveTheILEmitted(bool guarded)
    {
        var host = Host(guarded);
        foreach (int seed in Seeds)
        {
            var module = WasmModule.Parse(KwemuLikeModule.Build(members: 12, statements: 60, seed).Build());
            var whole = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never);
            var (estimated, measured) = (whole.Estimated, whole.Measured);
            // Never below (a function the planner passes must be one the JIT optimizes), and not far above (it would
            // split functions that fit)
            Close(measured.Bytes, estimated.Bytes, "bytes");
            Close(measured.Instructions, estimated.Instructions, "instructions");
            Close(measured.BasicBlocks, estimated.BasicBlocks, "basic blocks");
            Close(measured.LocalReferences, estimated.LocalReferences, "local references");
        }

        static void Close(int measured, int estimated, string what)
            => Assert.True(estimated >= measured && estimated <= measured * 1.1 + 16, $"{what}: estimated {estimated}, measured {measured}");
    }

    [Fact]
    public void AFunctionPastTheLimitsIsSplitIntoMethodsWithinThem()
    {
        var host = Host(guarded: true);
        var module = WasmModule.Parse(KwemuLikeModule.Build(members: 16, statements: 160, seed: 7).Build());
        var whole = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never);
        Assert.True(whole.Measured.Load > 1, $"the function fits the limits ({whole.Measured})");
        Assert.Equal(0, whole.SplitRegions);

        var split = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        Assert.True(split.SplitRegions > 0);
        Assert.True(split.Measured.Load <= 1, $"a method is past the limits ({split.Measured})");

        // Both compute the same, registers and memory
        foreach (long member in new long[] { 0, 5, 15 })
        {
            Fill(host, seed: 42);
            long expected = Run(whole, member, passes: 300);
            var memory = host.Memory.GetSpan(1024, KwemuLikeModule.CpuSize).ToArray();
            Fill(host, seed: 42);
            Assert.Equal(expected, Run(split, member, passes: 300));
            Assert.Equal(memory, host.Memory.GetSpan(1024, KwemuLikeModule.CpuSize).ToArray());
        }
    }

    [Fact]
    public void AFunctionThatFitsIsNotSplit()
    {
        var host = Host(guarded: true);
        // Most of the way to the limits: splitting would only cost
        var module = WasmModule.Parse(KwemuLikeModule.Build(members: 16, statements: 120, seed: 3).Build());
        var linked = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        Assert.True(linked.Measured.Load is > 0.8 and <= 1, $"{linked.Measured}");
        Assert.Equal(0, linked.SplitRegions);
        Assert.Equal(1, linked.Attempts);
    }

    [Fact]
    public void AnEstimateThatWasTooLowIsCorrectedByCompilingAgain()
    {
        var host = Host(guarded: true);
        var module = WasmModule.Parse(KwemuLikeModule.Build(members: 16, statements: 160, seed: 7).Build());
        // A planner that believes everything fits: the measured IL says otherwise
        var linked = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Default with { Threshold = 3, Target = 2.5 });
        Assert.True(linked.Attempts > 1);
        Assert.True(linked.SplitRegions > 0);
        Assert.True(linked.Measured.Load <= 1, $"a method is past the limits ({linked.Measured})");

        Fill(host, seed: 9);
        long expected = Run(WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never), 3, 200);
        Fill(host, seed: 9);
        Assert.Equal(expected, Run(linked, 3, 200));
    }

    [Fact]
    public void ChainedRegionsRunInOneFrame()
    {
        var host = Host(guarded: true);
        // A module past the limits whose exit tail-calls its own slot: split, and still a chain in constant stack space
        var module = WasmModule.Parse(KwemuLikeModule.Build(members: 16, statements: 160, seed: 7, chainSlot: 1).Build());
        var linked = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        Assert.True(linked.SplitRegions > 0);
        Assert.Equal(1, linked.TailCalls);
        linked.Prepare();
        host.TableFunctions[1] = linked.EntryPoint;
        Fill(host, seed: 5);
        Run(linked, member: 200_000, passes: 3); // x counts the chained entries down
        GC.KeepAlive(linked);
    }
}
