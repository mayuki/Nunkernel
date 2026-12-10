namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// Blocks made as CIL of code that is hot only (<see cref="CpuEngineOptions.IlHot"/>): until then, and while the
/// JIT has a block, the engine interprets the code itself (CpuEngine.Interpreter.cs). The programs of Programs.s
/// that are integer code, which nobody else has to run a part of.
/// </summary>
public unsafe class FirstTierTests
{
    private static TestMachine NewMachine(int hot, bool noChain = false)
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        return new TestMachine(new CpuEngineOptions { Backend = CpuBackend.Il, IlHot = hot, NoChain = noChain });
    }

    /// <summary>Runs a program to the undefined word it ends in, which is nobody's here; the instructions that took.</summary>
    private static long RunToEnd(TestMachine m, int program, long budget = 1_000_000)
    {
        m.Pc = TestMachine.CodeAt + (ulong)program;
        long used = 0;
        CpuExit exit;
        do
        {
            // (a block or a stretch at a time, where the engine is asked for that)
            exit = m.Run(out long ran, budget - used);
            used += ran;
        } while (exit == CpuExit.Block);
        // (the interpreter's as the engine's own leaves it, or as a block that could not be made says it)
        Assert.True(exit is CpuExit.Interpret or CpuExit.Unsupported, $"the engine came back with {exit} at {m.Pc:x}");
        Assert.Equal(0u, m.Engine.ExitWord);
        return used;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeIsTheEnginesToInterpretUntilItIsHot(bool noChain)
    {
        using var m = NewMachine(hot: 16, noChain);
        m.X(1) = 10;
        long used = RunToEnd(m, Programs.Sum);
        Assert.Equal(55UL, m.X(0));
        Assert.Equal(1 + 3 * 10, used);
        Assert.Equal(TestMachine.CodeAt + Programs.Sum + 0x10, m.Pc);
        CpuEngineStatistics s = m.Engine.Statistics;
        Assert.Equal(0, s.Blocks);
        Assert.Equal(31, s.OwnInstructions);
        Assert.Equal(10, s.OwnStretches); // from the start, and nine times round: each a branch taken
        Assert.Equal(1, s.OwnLeftOver);   // the undefined word
    }

    [Fact]
    public void TheFlagsAreAsBlocksLeaveThem()
    {
        using var m = NewMachine(hot: 16);
        m.X(1) = 3;
        RunToEnd(m, Programs.Sum);
        Assert.Equal(0x6u, m.Nzcv); // SUBS to zero: Z and C
    }

    [Fact]
    public void HotCodeIsABlocksOnceTheJitHasCompiledIt()
    {
        using var m = NewMachine(hot: 16);
        // (interpreted to its end the loop would take seconds; the JIT has its block in a few milliseconds)
        const long N = 100_000_000;
        m.X(1) = N;
        long used = RunToEnd(m, Programs.Sum, budget: 4 * N);
        Assert.Equal((ulong)(N * (N + 1) / 2), m.X(0));
        Assert.Equal(1 + 3 * N, used);
        CpuEngineStatistics s = m.Engine.Statistics;
        Assert.True(s.Blocks >= 1, "no block was made of the loop");
        Assert.True(s.OwnInstructions is >= 3 * 15 and < 3 * N, $"{s.OwnInstructions:N0} of {used:N0} instructions were the engine's interpreter's");
    }

    [Theory]
    [InlineData(2)]      // blocks nearly at once, and the interpreter while the JIT has them
    [InlineData(60000)]  // never hot
    public void CallsAndReturnsNestWhoeverRunsThem(int hot)
    {
        using var m = NewMachine(hot);
        m.X(0) = 15;
        m.X(19) = 0x1234;
        RunToEnd(m, Programs.Fib);
        Assert.Equal(610UL, m.X(0));
        Assert.Equal(TestMachine.StackTop, m.X(31));
        Assert.Equal(TestMachine.StackTop, m.X(9));
        Assert.Equal(0x1234UL, m.X(19));
        if (hot > 1000) Assert.Equal(0, m.Engine.Statistics.Blocks);
    }

    [Fact]
    public void ASliceEndsWhereItsBudgetDoes()
    {
        using var m = NewMachine(hot: 60000);
        m.X(1) = 1000;
        m.Pc = TestMachine.CodeAt + Programs.Sum;
        // (the engine's interpreter runs what the budget has, to the instruction; with none left it is the caller's
        // to end the slice)
        long left = 100;
        Assert.Equal(CpuExit.Interpret, m.Engine.Run(m.Regs, ref left));
        Assert.Equal(0, left);
        Assert.Equal(100, m.Engine.Statistics.OwnInstructions);
        long used = 100 + RunToEnd(m, (int)(m.Pc - TestMachine.CodeAt));
        Assert.Equal(500500UL, m.X(0));
        Assert.Equal(3001, used);
    }
}
