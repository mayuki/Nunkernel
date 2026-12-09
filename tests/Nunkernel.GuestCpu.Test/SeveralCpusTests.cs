namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// Several CPUs on one memory: an engine each (<see cref="CpuEngineOptions.Peers"/>), which the tests that say so run
/// in a thread each, as the host does.
/// </summary>
public unsafe class SeveralCpusTests
{
    private const ulong Code = TestMachine.CodeAt, Data = TestMachine.DataAt;

    /// <summary>Two CPUs of one machine.</summary>
    private static (TestMachine A, TestMachine B) NewMachines(int maxBlock = 64)
    {
        Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, for Linux and Windows");
        var peers = new CpuEnginePeers();
        var a = new TestMachine(new CpuEngineOptions { Peers = peers, MaxBlock = maxBlock });
        return (a, new TestMachine(a, new CpuEngineOptions { Peers = peers, MaxBlock = maxBlock }));
    }

    [Fact]
    public void AStoreExclusivePassesOnceAfterItsLoad()
    {
        var (m, other) = NewMachines();
        using var _ = m; using var __ = other;
        *(ulong*)m.At(Data) = 4;
        m.X(2) = Data;
        m.RunToEnd(Programs.Exclusive);
        Assert.Equal(0UL, m.X(0));
        Assert.Equal(1UL, m.X(1));
        Assert.Equal(5UL, *(ulong*)m.At(Data));
        Assert.Null(m.Engine.Monitor);
    }

    [Theory]
    [InlineData(4, 0)] // what the load read is still there
    [InlineData(6, 1)] // another CPU has stored since
    public void AStoreExclusiveNeedsWhatItsLoadRead(ulong there, ulong status)
    {
        var (m, other) = NewMachines(maxBlock: 2);
        using var _ = m; using var __ = other;
        *(ulong*)m.At(Data) = 4;
        m.X(2) = Data;
        // In blocks of two instructions: the load and the add, and a budget of two ends the run there
        m.Pc = Code + Programs.Exclusive;
        Assert.Equal(CpuExit.Stop, m.Run(out long _, budget: 2));
        Assert.Equal((Data, 8), m.Engine.Monitor);
        Assert.Equal(4UL, m.Engine.MonitorValue);
        Assert.Equal(5UL, m.X(3));
        // The memory is anyone's meanwhile; then the two stores
        *(ulong*)m.At(Data) = there;
        Assert.Equal(CpuExit.Unsupported, m.Run(out long _));
        Assert.Equal(status, m.X(0));
        Assert.Equal(1UL, m.X(1));
        Assert.Equal(status == 0 ? 5UL : there, *(ulong*)m.At(Data));
    }

    [Fact]
    public void AtomicsAreReadModifyWrites()
    {
        var (m, other) = NewMachines();
        using var _ = m; using var __ = other;
        *(ulong*)m.At(Data) = 10;
        m.X(2) = Data;
        m.RunToEnd(Programs.Atomics);
        Assert.Equal(10UL, m.X(3));
        Assert.Equal(20UL, m.X(5));
        Assert.Equal(20UL, m.X(8));
        Assert.Equal(50UL, m.X(10));
        Assert.Equal(100UL, *(ulong*)m.At(Data));
    }

    [Fact]
    public void BarriersAndAStoreReleaseLeaveTheFlagsAndTheData()
    {
        var (m, other) = NewMachines();
        using var _ = m; using var __ = other;
        m.X(1) = 0x1234_5678_9ABC_DEF0; m.X(2) = Data;
        m.RunToEnd(Programs.Barriers);
        Assert.Equal(0x1234_5678_9ABC_DEF0UL, m.X(0));
    }

    [Fact]
    public void TwoCpusCountingTogetherLoseNothing()
    {
        var (a, b) = NewMachines();
        using var _ = a; using var __ = b;
        const int Times = 400_000;
        new Span<ulong>(a.At(Data), 4).Clear();

        CpuExit Count(TestMachine cpu, int bit)
        {
            cpu.X(0) = Times; cpu.X(2) = Data; cpu.X(12) = 1UL << bit; cpu.X(13) = 0;
            cpu.Pc = Code + Programs.Counting;
            return cpu.Run(out long _, budget: 100L * Times);
        }

        CpuExit exitA = default, exitB = default;
        var second = new Thread(() => exitB = Count(b, 1));
        second.Start();
        exitA = Count(a, 0);
        second.Join();

        Assert.Equal(CpuExit.Unsupported, exitA);
        Assert.Equal(CpuExit.Unsupported, exitB);
        ulong* data = (ulong*)a.At(Data);
        Assert.Equal(2UL * Times, data[0]); // LDADD
        Assert.Equal(2UL * Times, data[1]); // LDXR and STXR
        Assert.Equal(2UL * Times, data[2]); // CAS
        Assert.Equal(3UL, data[3]);         // LDSET: a bit each, and neither ever found its own gone
        Assert.Equal(1UL, a.X(13));
        Assert.Equal(1UL, b.X(13));
    }

    [Fact]
    public void CodeAnnouncedOnOneCpuIsMadeAgainOnTheOther()
    {
        var (a, b) = NewMachines();
        using var _ = a; using var __ = b;
        a.Map(Code, TestMachine.CodePage, write: true, execute: true);
        b.RunToEnd(Programs.One);
        Assert.Equal(1UL, b.X(0));

        // CPU A stores the first instruction of Two over that of One, and announces it
        a.X(4) = *(uint*)a.At(Code + Programs.Two); a.X(5) = Code + Programs.One;
        a.RunToEnd(Programs.Announce);
        Assert.True(a.Engine.TakeCodeAnnounced());

        // CPU B's code of One is of what the page held: it hears of the announcement before it runs another block
        b.RunToEnd(Programs.One);
        Assert.Equal(2UL, b.X(0));
        Assert.True(b.Engine.TakeCodeAnnounced(), "the other CPU's interpreter is not told");
        Assert.True(b.Engine.Statistics.Invalidated > 0, "no block was invalidated");
    }

    [Fact]
    public void CodeAnnouncedOnOneCpuReachesAnotherThatRunsIt()
    {
        var (a, b) = NewMachines();
        using var _ = a; using var __ = b;
        a.Map(Code, TestMachine.CodePage, write: true, execute: true);

        // CPU B calls a function again and again, for as long as it gives 1: it never leaves generated code by itself
        CpuExit exitB = default;
        var started = new ManualResetEventSlim();
        var second = new Thread(() =>
        {
            b.X(10) = Code + Programs.GiveOne;
            b.Pc = Code + Programs.Watch;
            started.Set();
            exitB = b.Run(out long _, budget: 20_000_000_000);
        });
        second.Start();
        started.Wait();
        Thread.Sleep(50);

        // CPU A makes the function give 2
        a.X(4) = *(uint*)a.At(Code + Programs.Two); a.X(5) = Code + Programs.GiveOne;
        a.RunToEnd(Programs.Announce);
        second.Join();

        Assert.Equal(CpuExit.Unsupported, exitB);
        Assert.Equal(2UL, b.X(0));
        Assert.True(b.X(1) > 1, "the function was not called before it changed");
    }
}
