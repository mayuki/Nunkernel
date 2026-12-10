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
        Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, for Linux and Windows");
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
    public void CodeMadeFromAPageAfterAStoreDoesNotVouchForItsOtherCode()
    {
        using var m = NewMachine();
        // The far function's page has more code, further on
        var run = Programs.Runs[0];
        new Span<uint>(run.Words, (Programs.One - run.At) / 4, 2).CopyTo(new Span<uint>(m.Page(TestMachine.CodePage + 1) + 0x200, 2));
        m.Engine.SwitchSpace(1);
        Assert.Equal(1011UL, CallFar(m));

        // Another address space stores into the page (no IC IVAU), as in the test before, and then runs the page's
        // other code, at an address of its own: that code is made from the page as it is, and the page is one
        // that stores come by the engine for again
        new Span<uint>(run.Words, (Programs.Atomics - run.At) / 4, (Programs.Float - Programs.Atomics) / 4).CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), 64));
        m.Map(Elsewhere, TestMachine.SparePage, execute: true);
        m.Map(Data, TestMachine.CodePage + 1, write: true);
        m.Map(Elsewhere + 0x10_0000, TestMachine.CodePage + 1, execute: true);
        m.Engine.SwitchSpace(2);
        m.X(2) = Data + (Programs.Far & 0xFFF);
        m.Pc = Elsewhere;
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        m.Pc = Elsewhere + 0x10_0000 + 0x200;
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(1UL, m.X(0));

        // The first again: its code of the page was made before the store, and has not been compared since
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
    public void APageAskedForAgainIsBroughtBackForLonger()
    {
        // All the engine sees of a page's use is that it is asked for. A page in use every turn is asked for again
        // when it has been let go, and is then brought back for twice as many turns as before: 2, 4, 8, ... 64
        using var m = NewMachine();
        *(ulong*)m.Page(TestMachine.DataPage) = 111;
        m.Engine.SwitchSpace(1);
        Assert.Equal(111UL, Load(m));
        List<int> asked = [];
        for (int turn = 1; turn <= 100; turn++)
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
            long fills = m.Engine.Statistics.TlbFills;
            Assert.Equal(111UL, Load(m));
            if (m.Engine.Statistics.TlbFills != fills) asked.Add(turn);
        }
        Assert.Equal([3, 8, 17, 34, 67], asked);
    }

    [Fact]
    public void APageUsedNowAndThenIsNotBroughtBackEveryTurn()
    {
        // Used every eighth turn: bringing it back the seven turns between costs more than asking for it when it
        // is used, and it is asked for long after it was let go. It keeps the few turns of a page that is new.
        using var m = NewMachine();
        *(ulong*)m.Page(TestMachine.DataPage) = 111;
        m.Engine.SwitchSpace(1);
        Assert.Equal(111UL, Load(m));
        long fills = m.Engine.Statistics.TlbFills, broughtBack = m.Engine.Statistics.BroughtBack;
        for (int turn = 1; turn <= 96; turn++)
        {
            m.Engine.SwitchSpace(2);
            m.Engine.SwitchSpace(1);
            if (turn % 8 == 0) Assert.Equal(111UL, Load(m));
        }
        Assert.Equal(12, m.Engine.Statistics.TlbFills - fills);
        // (the page's two entries for two turns after each use, and the slot of the code that used it for four)
        Assert.InRange(m.Engine.Statistics.BroughtBack - broughtBack, 12 * 4, 13 * 8);
    }

    [Fact]
    public void ANewAddressSpaceTakesTheRegistersOfThoseThatRanItsPages()
    {
        // The first address space runs long enough to have its register map chosen by what it runs. The second
        // runs the same page of memory at another address (a program started again): it takes that map as soon
        // as a block of the page is made for it, long before it has run enough to be looked at itself
        using var m = NewMachine(new CpuEngineOptions { AdaptRegisters = true, AdaptInstructions = 2000, AdaptBlocks = 1 });
        m.Engine.SwitchSpace(1);
        Assert.Equal(Others(m, 20_000, Code), Others(m, 20_000, Code));
        Assert.Equal(1, m.Engine.Statistics.MapChanges);

        m.Map(Elsewhere, TestMachine.CodePage, execute: true);
        m.Engine.SwitchSpace(2);
        ulong sum = Others(m, 100, Elsewhere);
        Assert.Equal(2, m.Engine.Statistics.MapChanges);
        Assert.Equal(2, m.Engine.Statistics.RegisterMaps);
        m.Engine.SwitchSpace(1);
        Assert.Equal(sum, Others(m, 100, Code));
        Assert.Equal(2, m.Engine.Statistics.MapChanges);

        static ulong Others(TestMachine m, ulong times, ulong at)
        {
            for (int r = 21; r <= 27; r++) m.X(r) = 0;
            m.X(0) = times;
            m.Pc = at + Programs.Others;
            CpuExit exit;
            while ((exit = m.Run(out _, budget: 500)) == CpuExit.Stop) { }
            Assert.Equal(CpuExit.Unsupported, exit);
            return m.X(1);
        }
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
