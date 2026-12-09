namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// Address spaces that take turns on the CPU (<see cref="CpuEngine.SwitchSpace"/>): what one had in use comes back
/// with it, as its page tables have it then. The test plays the kernel: it changes the machine's mappings to
/// those of the address space, and says which one is the CPU's.
/// </summary>
public unsafe class AddressSpaceTests
{
    private const ulong Code = TestMachine.CodeAt, Data = TestMachine.DataAt, Elsewhere = 0x50_0000;

    private static TestMachine NewMachine(CpuEngineOptions? options = null)
    {
        Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI), for Linux and Windows");
        return new TestMachine(options);
    }

    private static ulong Load(TestMachine m)
    {
        m.X(1) = Data;
        m.RunToEnd(Programs.Load);
        return m.X(2);
    }

    private static ulong CallFar(TestMachine m)
    {
        m.RunToEnd(Programs.CallFar);
        return m.X(0);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(0)]
    public void WhatAnAddressSpaceHadInUseComesBackWithIt(int spaces)
    {
        using var m = NewMachine(new CpuEngineOptions { Spaces = spaces });
        *(ulong*)m.Page(TestMachine.DataPage) = 111;
        *(ulong*)m.Page(TestMachine.SparePage) = 222;
        m.Engine.SwitchSpace(1);
        Assert.Equal(111UL, Load(m));
        Assert.Equal(1011UL, CallFar(m));

        // Another address space has another page of data at the address
        m.Map(Data, TestMachine.SparePage, write: true);
        m.Engine.SwitchSpace(2);
        Assert.Equal(222UL, Load(m));

        // The first again: its own data, and (when it is remembered) nothing asked for a second time
        m.Map(Data, TestMachine.DataPage, write: true);
        m.Engine.SwitchSpace(1);
        var before = m.Engine.Statistics;
        Assert.Equal(111UL, Load(m));
        Assert.Equal(1011UL, CallFar(m));
        var after = m.Engine.Statistics;
        Assert.Equal(3, after.Switches);
        if (spaces == 0)
        {
            Assert.Equal(0, after.BroughtBack);
            Assert.True(after.TlbFills > before.TlbFills && after.PageRefills > before.PageRefills);
        }
        else
        {
            Assert.True(after.BroughtBack >= 3, $"{after.BroughtBack} entries brought back");
            Assert.Equal(before.TlbFills, after.TlbFills);
            Assert.Equal(before.PageRefills, after.PageRefills);
        }
        m.Map(Data, TestMachine.SparePage, write: true);
        m.Engine.SwitchSpace(2);
        Assert.Equal(222UL, Load(m));
    }

    [Fact]
    public void AMappingThatChangedWhileItsSpaceWasAwayIsFollowed()
    {
        using var m = NewMachine();
        *(ulong*)m.Page(TestMachine.DataPage) = 111;
        *(ulong*)m.Page(TestMachine.SparePage) = 333;
        m.Engine.SwitchSpace(1);
        Assert.Equal(111UL, Load(m));
        Assert.Equal(1011UL, CallFar(m));
        m.Engine.SwitchSpace(2);

        // The kernel gives the first one's addresses other pages meanwhile, data and code, and tells the CPU
        // nothing: that address space is not the CPU's
        m.Map(Data, TestMachine.SparePage, write: true);
        new Span<byte>(m.Page(TestMachine.CodePage + 1), 4096).CopyTo(new Span<byte>(m.Page(TestMachine.SparePage + 1), 4096));
        *(uint*)(m.Page(TestMachine.SparePage + 1) + (Programs.Far & 0xFFF)) = 0xD28002C0; // mov x0, #22
        m.Map(Code + 4096, TestMachine.SparePage + 1, execute: true);
        m.Engine.SwitchSpace(1);
        Assert.Equal(333UL, Load(m));
        Assert.Equal(1022UL, CallFar(m));

        // And a page that is gone from it is not there
        m.Engine.SwitchSpace(2);
        m.Unmap(Data);
        m.Engine.SwitchSpace(1);
        m.X(1) = Data;
        m.Pc = Code + Programs.Load;
        Assert.Equal(CpuExit.Fault, m.Run(out _));
        Assert.Equal(Data, m.Engine.FaultAddress);
    }

    [Fact]
    public void CodeStoredIntoFromAnotherSpaceIsComparedAgain()
    {
        using var m = NewMachine();
        m.Engine.SwitchSpace(1);
        Assert.Equal(1011UL, CallFar(m));
        Assert.Equal(1011UL, CallFar(m));

        // Another address space has the far function's page as data, and stores into it (no IC IVAU): its last
        // store leaves 100 where the function began
        var run = Programs.Runs[0];
        new Span<uint>(run.Words, (Programs.Atomics - run.At) / 4, (Programs.Float - Programs.Atomics) / 4).CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), 64));
        m.Map(Elsewhere, TestMachine.SparePage, execute: true);
        m.Map(Data, TestMachine.CodePage + 1, write: true);
        m.Engine.SwitchSpace(2);
        m.X(2) = Data + (Programs.Far & 0xFFF);
        m.Pc = Elsewhere;
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(100UL, *(ulong*)(m.Page(TestMachine.CodePage + 1) + (Programs.Far & 0xFFF)));

        // The first again: the call arrives at what the page holds now, which is no instruction
        m.Map(Data, TestMachine.DataPage, write: true);
        m.Engine.SwitchSpace(1);
        m.Pc = Code + Programs.CallFar;
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(100u, m.Engine.ExitWord);
        Assert.Equal(Code + Programs.Far, m.Pc);
    }

    [Fact]
    public void AFlushOfARangeReachesTheCodeOfSpacesThatAreAway()
    {
        using var m = NewMachine();
        m.Engine.SwitchSpace(1);
        Assert.Equal(1011UL, CallFar(m));
        m.Engine.SwitchSpace(2);
        // The kernel writes into the first one's page of code (a debugger's doing), and flushes the range on the
        // CPU at hand, whose address space is another
        *(uint*)(m.Page(TestMachine.CodePage + 1) + (Programs.Far & 0xFFF)) = 0xD28002C0; // mov x0, #22
        m.Engine.FlushRange(Code + 4096, Code + 8192);
        m.Engine.SwitchSpace(1);
        Assert.Equal(1022UL, CallFar(m));
    }

    [Fact]
    public void APageNotAskedForInManyTurnsIsForgotten()
    {
        using var m = NewMachine();
        *(ulong*)m.Page(TestMachine.DataPage) = 111;
        m.Engine.SwitchSpace(1);
        Assert.Equal(111UL, Load(m));
        long fills = m.Engine.Statistics.TlbFills;
        // Turn after turn in which the page is brought back and (as far as the engine can tell) not used
        for (int turn = 0; turn < 40; turn++)
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
            Assert.Equal(1UL, One(m));
        }
        Assert.Equal(fills, m.Engine.Statistics.TlbFills);
        long broughtBack = m.Engine.Statistics.BroughtBack;
        m.Engine.SwitchSpace(2);
        m.Engine.SwitchSpace(1);
        // (the page of the code that ran every turn is asked for again now and then, and comes back; the data's does not)
        Assert.True(m.Engine.Statistics.BroughtBack - broughtBack <= 2);
        Assert.Equal(111UL, Load(m));
        Assert.True(m.Engine.Statistics.TlbFills > fills, "the page was still in the TLB");

        static ulong One(TestMachine m)
        {
            m.RunToEnd(Programs.One);
            return m.X(0);
        }
    }
}
