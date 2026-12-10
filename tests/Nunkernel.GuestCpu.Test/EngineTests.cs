using System.Runtime.InteropServices;
using System.Numerics;
namespace Nunkernel.GuestCpu.Test;

/// <summary>The engine on small programs (Programs.s): what they compute, and what the engine says where it stops.</summary>
public unsafe class EngineTests
{
    private const ulong Code = TestMachine.CodeAt, Data = TestMachine.DataAt;

    private static TestMachine NewMachine(CpuEngineOptions? options = null)
    {
        Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, for Linux and Windows");
        return new TestMachine(options);
    }

    [Fact]
    public void ALoopRunsAndItsInstructionsAreCounted()
    {
        using var m = NewMachine();
        m.X(1) = 1000;
        long used = m.RunToEnd(Programs.Sum);
        Assert.Equal(500500UL, m.X(0));
        Assert.Equal(1 + 3 * 1000, used);
        Assert.Equal(Code + Programs.Sum + 0x10, m.Pc);
    }

    [Fact]
    public void TheBudgetEndsARunBetweenBlocks()
    {
        using var m = NewMachine();
        m.X(1) = 1000;
        m.Pc = Code + Programs.Sum;
        Assert.Equal(CpuExit.Stop, m.Run(out long first, budget: 100));
        Assert.True(first is > 90 and <= 100, $"{first} instructions within a budget of 100");
        Assert.Equal(CpuExit.Stop, m.Run(out long none, budget: 1)); // the loop's block is three instructions
        Assert.Equal(0, none);
        Assert.Equal(CpuExit.Unsupported, m.Run(out long rest));
        Assert.Equal(500500UL, m.X(0));
        Assert.Equal(3001, first + rest);
    }

    [Fact]
    public void CallsAndReturnsNest()
    {
        using var m = NewMachine();
        m.X(0) = 15;
        m.X(19) = 0x1234;
        m.RunToEnd(Programs.Fib);
        Assert.Equal(610UL, m.X(0));
        Assert.Equal(TestMachine.StackTop, m.X(31));
        Assert.Equal(TestMachine.StackTop, m.X(9));
        Assert.Equal(0x1234UL, m.X(19));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallsAndReturnsNestWithoutHostCalls(bool noChain)
    {
        // Guest returns through the jump cache; or no block entered from another at all
        using var m = NewMachine(new CpuEngineOptions { CallRet = false, NoChain = noChain });
        m.X(0) = 12;
        m.Pc = Code + Programs.Fib;
        CpuExit exit;
        while ((exit = m.Run(out _)) == CpuExit.Block) { }
        Assert.Equal(CpuExit.Unsupported, exit);
        Assert.Equal(144UL, m.X(0));
    }

    [Fact]
    public void AJumpToCodeNotMadeYetLeavesOnceAndIsLinked()
    {
        // Jumps to blocks that are made when the jumps first arrive: each leaves generated code once, for the block
        // and the link at the same time, and never again
        using var m = NewMachine();
        m.X(1) = 1; m.X(2) = 2;
        m.RunToEnd(Programs.Flags);
        var first = m.Engine.Statistics;
        Assert.InRange(first.LinkExits, 2, first.Blocks - 1);
        m.X(1) = 1; m.X(2) = 2;
        m.RunToEnd(Programs.Flags);
        Assert.Equal(1UL, m.X(0));
        var second = m.Engine.Statistics;
        Assert.Equal(first.LinkExits, second.LinkExits);
        Assert.Equal(first.Blocks, second.Blocks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutHostCallsNoBlockHasACallOrAReturnOfTheHosts(bool hostCalls)
    {
        // Where the host checks returns against a shadow stack, the only return left is the one that leaves the
        // engine, which meets the call that entered it: calls, returns, loads and stores that miss, atomics,
        // vectors, a call into another page
        using var m = NewMachine(new CpuEngineOptions { CallRet = hostCalls });
        *(ulong*)m.At(Data) = 4;
        foreach (int program in (ReadOnlySpan<int>)[Programs.Fib, Programs.Kept, Programs.Deep, Programs.Exclusive, Programs.Vectors, Programs.CallFar])
        {
            m.X(0) = 12; m.X(1) = 20; m.X(2) = Data; m.X(5) = Data; m.X(31) = TestMachine.StackTop;
            m.RunToEnd(program);
        }
        var (calls, returns) = m.Engine.HostCallsInBlocks;
        if (hostCalls && !CpuEngine.ReturnsAreChecked) Assert.True(calls > 0 && returns > 0, $"{calls} calls and {returns} returns");
        else Assert.Equal((0, 0), (calls, returns));
    }

    [Fact]
    public void GeneratedCodeCountsItsHostInstructionsTheSameEveryTime()
    {
        // The measure for a change to the translator: a number that depends on the guest's code and its path
        // alone. A thousand turns of a loop of three instructions, each a stretch of its own, and what leads there
        static (long Host, ulong Sum, uint Nzcv) Run(bool count)
        {
            using var m = NewMachine(new CpuEngineOptions { CountHostInstructions = count });
            m.X(1) = 1000;
            m.RunToEnd(Programs.Sum);
            return (m.Engine.Statistics.HostInstructions, m.X(0), m.Nzcv);
        }

        var counted = Run(count: true);
        Assert.Equal(counted, Run(count: true));
        Assert.InRange(counted.Host, 3 * 1000, 20 * 1000);
        Assert.Equal((0L, counted.Sum, counted.Nzcv), Run(count: false));
    }

    [Fact]
    public void TheRegistersThatHostRegistersHoldFollowWhatRuns()
    {
        // A loop over registers that the engine's first choice leaves in the register file. With the choice left
        // to what runs, it is looked at after some thousand instructions, by the blocks that slices ended at; the
        // loop's code is made again for the registers it uses, computes the same, and takes fewer host instructions.
        static (ulong Sum, CpuEngineStatistics Statistics) Loop(bool adapt)
        {
            // (an arm64 host has host registers for twenty-two: there the first choice is one that leaves the
            // loop's seven out)
            int[]? first = CpuEngine.DefaultHost == Architecture.Arm64 ? [31, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 19, 20, 30] : null;
            using var m = NewMachine(new CpuEngineOptions { AdaptRegisters = adapt, AdaptInstructions = 2000, CountHostInstructions = true, Mapped = first });
            m.X(0) = 20_000;
            m.Pc = Code + Programs.Others;
            CpuExit exit;
            while ((exit = m.Run(out _, budget: 500)) == CpuExit.Stop) { }
            Assert.Equal(CpuExit.Unsupported, exit);
            return (m.X(1), m.Engine.Statistics);
        }

        var (sum, first) = Loop(adapt: false);
        var (same, adapted) = Loop(adapt: true);
        Assert.Equal(sum, same);
        Assert.Equal(0, first.MapChanges);
        Assert.Equal(1, adapted.MapChanges);
        Assert.Equal(2, adapted.RegisterMaps);
        Assert.True(adapted.HostInstructions * 10 < first.HostInstructions * 7, $"{adapted.HostInstructions:N0} host instructions for {first.HostInstructions:N0}");
    }

    // A page of sixteen runs of 63 additions to X0, each run ending in a jump to the next and the last one in a
    // jump into the page behind: mapped at one address after another it is as much code as a test wants, every
    // run a block of its own for each address.
    private const ulong Runs = 0x1000_0000;
    private const int RunBytes = 256, RunAdds = 63;

    private static TestMachine RunsMachine(int pages, CpuEngineOptions options)
    {
        var m = NewMachine(options);
        uint* code = (uint*)m.Page(TestMachine.SparePage);
        for (int i = 0; i < 1024; i++) code[i] = (i & 63) == 63 ? 0x14000001u : 0x91000400u; // b .+4; add x0, x0, #1
        for (int p = -1; p < pages; p++) m.Map(Runs + (ulong)(p * 4096L), TestMachine.SparePage, execute: true);
        return m;
    }

    [Fact]
    public void AJumpToABlockThatABranchDoesNotReachGoesThroughAVeneer()
    {
        Assert.SkipUnless(CpuEngine.DefaultHost == Architecture.Arm64, "the arm64 back end's: a jump of x64 reaches all of its cache");
        // Regions of 128 KiB and a reach of as much, where a B's is 128 MiB: the same code without gigabytes of it
        const int pages = 41;
        using var m = RunsMachine(pages, new CpuEngineOptions { Arm64RegionBytes = 128 << 10, Arm64Reach = 128 << 10 });
        // The first run's block is made first, then 190 KiB of other blocks; what runs then, from the page before,
        // is made behind those: its jump into the first run, and the first run's jump on, reach too far
        Assert.Equal(TranslateResult.Native, m.Engine.Translate(Runs));
        for (int p = 1; p < pages; p++)
            for (int run = 0; run < 16; run++) Assert.Equal(TranslateResult.Native, m.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes)));
        Assert.Equal(0, m.Engine.Statistics.Veneers);
        for (int pass = 0; pass < 2; pass++) // (the second time by the links, and none of them made anew)
        {
            m.X(0) = 0;
            m.Pc = Runs - RunBytes;
            Assert.Equal(CpuExit.NoBlock, m.Run(out long used, budget: 10_000_000));
            Assert.Equal(Runs + pages * 4096UL, m.Pc);
            Assert.Equal((1 + 16UL * pages) * RunAdds, m.X(0));
            Assert.Equal((1 + 16L * pages) * (RunAdds + 1), used);
            var made = m.Engine.Statistics;
            Assert.InRange(made.Veneers, 3, 64);
            Assert.Equal(0, made.CacheFlushes);
            if (pass == 1) Assert.Equal(1, made.NativeExits - _exitsBefore);
            _exitsBefore = made.NativeExits;
        }
    }

    private long _exitsBefore;

    [Fact]
    public void ARegionWithoutRoomForAnotherVeneerHasTheCacheEmptied()
    {
        Assert.SkipUnless(CpuEngine.DefaultHost == Architecture.Arm64, "the arm64 back end's: a jump of x64 reaches all of its cache");
        const int pages = 40;
        using var m = RunsMachine(pages + 32, new CpuEngineOptions { Arm64RegionBytes = 128 << 10, Arm64Reach = 128 << 10 });
        // Every second run's block first, then 150 KiB of other blocks: the runs between are made as they are
        // reached, far from the blocks before and behind them, and every jump between the two kinds wants a veneer.
        // A region has 128: more are not to be had, the jumps that find none go by the engine, and the next block
        // that is to be made has the cache emptied, after which all are made in the order they run.
        for (int p = 0; p < pages; p++)
            for (int run = 0; run < 16; run += 2) Assert.Equal(TranslateResult.Native, m.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes)));
        for (int p = pages; p < pages + 32; p++)
            for (int run = 0; run < 16; run++) Assert.Equal(TranslateResult.Native, m.Engine.Translate(Runs + (ulong)(p * 4096 + run * RunBytes)));
        m.X(0) = 0;
        m.Pc = Runs;
        Assert.Equal(CpuExit.NoBlock, m.Run(out long used, budget: 100_000_000));
        Assert.Equal(Runs + (pages + 32) * 4096UL, m.Pc);
        Assert.Equal(16UL * (pages + 32) * RunAdds, m.X(0));
        Assert.Equal(16L * (pages + 32) * (RunAdds + 1), used);
        Assert.True(m.Engine.Statistics.CacheFlushes >= 1, "the cache was not emptied");
    }

    [Fact]
    public void CallsNestedDeeperThanTheirStackStartItAnew()
    {
        // A guest call is a host call, with its return address on the host's stack: a megabyte of them at most
        using var m = NewMachine();
        m.X(0) = 200_000;
        m.RunToEnd(Programs.Deep);
        Assert.Equal(200_000UL, m.X(1));
    }

    [Fact]
    public void CallsKeepAboveTheFloorOfASmallStack()
    {
        // Windows: a thread's stack ends where it was reserved to, and here that is less than the megabyte
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the engine knows the end of the host's stack on Windows only");
        ulong calls = 0;
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var m = NewMachine();
                m.X(0) = 200_000;
                m.RunToEnd(Programs.Deep);
                calls = m.X(1);
            }
            catch (Exception e) { failed = e; }
        }, 256 << 10);
        thread.Start();
        thread.Join();
        Assert.Null(failed);
        Assert.Equal(200_000UL, calls);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void TheCallersRegistersComeBackInEitherConvention(bool windows, bool hostCalls)
    {
        // Windows' convention has generated code keep RSI, RDI and the vector registers from XMM6, which it uses.
        // Off Windows that convention is entered through code that throws when one of them comes back changed.
        // Without host calls (as where the host checks returns against a shadow stack) a missed access is told to
        // the engine by a jump.
        using var m = NewMachine(new CpuEngineOptions { WindowsAbi = windows, CallRet = hostCalls });
        sbyte[] counts = [0, 1, 7, 8, -1, -7, -8, -9, 3, -3, 127, -128, 2, -2, 5, -5];
        Span<byte> value = m.VBytes(1), by = m.VBytes(2);
        for (int i = 0; i < 16; i++) { value[i] = (byte)(0x81 + i * 23); by[i] = (byte)counts[i]; }
        *(ulong*)m.At(Data) = 1000;
        m.X(1) = 20; m.X(2) = 3; m.X(5) = Data;
        m.RunToEnd(Programs.Kept);
        Assert.Equal(1023UL, m.X(0));
        for (int i = 0; i < 16; i++)
        {
            int n = counts[i];
            byte signed = n >= 8 ? (byte)0 : n >= 0 ? (byte)(value[i] << n) : (byte)((sbyte)value[i] >> Math.Min(-n, 7));
            byte unsigned = n is >= 8 or <= -8 ? (byte)0 : n >= 0 ? (byte)(value[i] << n) : (byte)(value[i] >> -n);
            Assert.Equal(signed, m.VBytes(0)[i]);
            Assert.Equal(unsigned, m.VBytes(3)[i]);
        }
    }

    [Theory]
    [InlineData(1, 2, 1, 0)]
    [InlineData(5, 2, 2, 1)]
    [InlineData(-3, 2, 1, 1)]
    public void FlagsLastAcrossBlocks(long x1, long x2, ulong result, ulong carry)
    {
        using var m = NewMachine();
        m.X(1) = (ulong)x1; m.X(2) = (ulong)x2;
        m.RunToEnd(Programs.Flags);
        Assert.Equal(result, m.X(0));
        Assert.Equal(carry, m.X(3));
    }

    [Fact]
    public void AStoreExclusivePassesOnceAfterItsLoad()
    {
        using var m = NewMachine();
        *(ulong*)m.At(Data) = 4;
        m.X(2) = Data;
        m.RunToEnd(Programs.Exclusive);
        Assert.Equal(0UL, m.X(0));
        Assert.Equal(1UL, m.X(1));
        Assert.Equal(5UL, *(ulong*)m.At(Data));
        Assert.Null(m.Engine.Monitor);
    }

    [Theory]
    [InlineData(8, 0)]  // the monitor as the load of these bytes leaves it
    [InlineData(4, 1)]  // open on other bytes
    [InlineData(0, 1)]  // closed: what the kernel does on its way back to the guest
    public void AStoreExclusiveNeedsTheMonitorOnItsBytes(int bytes, ulong status)
    {
        using var m = NewMachine();
        *(ulong*)m.At(Data) = 4;
        m.X(2) = Data; m.X(3) = 9;
        m.Engine.Monitor = bytes == 0 ? null : (Data, bytes);
        m.Pc = Code + Programs.Exclusive + 8; // the two stores
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(status, m.X(0));
        Assert.Equal(1UL, m.X(1));
        Assert.Equal(status == 0 ? 9UL : 4UL, *(ulong*)m.At(Data));
    }

    [Fact]
    public void AtomicsAreReadModifyWrites()
    {
        using var m = NewMachine();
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
    public void FloatingPointIsTheHostsAndRaisesItsFlags()
    {
        using var m = NewMachine();
        m.D(1) = 1.5; m.D(2) = 2.25; m.D(3) = 4; m.D(4) = 7;
        m.V(0, 1) = 0x1111; // the upper half of a scalar's register becomes zero
        m.RunToEnd(Programs.Float);
        Assert.Equal((1.5 + 2.25) * 4 / 7, m.D(0));
        Assert.Equal(0UL, m.V(0, 1));
        Assert.Equal(2UL, m.X(0));
        Assert.Equal(1UL, m.X(1));
        Assert.Equal(0x10u, m.Fpsr); // inexact: the division and the conversion
    }

    [Theory]
    [InlineData(5, 3, 0x2u)]  // 5 - 3: C
    [InlineData(3, 5, 0x8u)]  // 3 - 5: N
    [InlineData(4, 4, 0x6u)]  // equal: Z and C
    public void TheFlagsAndTheFpStatusAreRegistersToo(long x1, long x2, uint nzcv)
    {
        using var m = NewMachine();
        m.X(1) = (ulong)x1; m.X(2) = (ulong)x2;
        m.X(3) = 0x1234_5678_9000_0FFF;      // N and V, and bits that are not NZCV's
        m.X(6) = 0xFFFF_FFFF_FFFF_FFE0;      // of FPSR only QC and IDC stay: no flag of an operation
        m.D(1) = 1.0; m.D(2) = 0.0;          // a division by zero
        m.X(8) = 0xFFFF_FFFF_0040_0000;      // of FPCR: round towards plus infinity (and no bit above the 32)
        m.RunToEnd(Programs.Status);
        Assert.Equal((ulong)nzcv << 28, m.X(0));
        Assert.Equal(0x9000_0000UL, m.X(4));
        Assert.Equal(1UL, m.X(5));
        Assert.Equal(0x9u, m.Nzcv);
        Assert.Equal(0x0800_0082UL, m.X(7)); // QC and IDC as set, and DZC of the division
        Assert.Equal(0x0800_0082u, m.Fpsr);
        Assert.Equal(0x0040_0000UL, m.X(9));
    }

    [Fact]
    public void AValueOutsideTheIntegerIsTheRangesEndAndInvalid()
    {
        using var m = NewMachine();
        m.D(0) = 1e30; m.D(1) = -5.0; m.D(2) = double.NaN; m.D(3) = double.NegativeInfinity; m.D(4) = 5e9;
        m.RunToEnd(Programs.Convert); // (machine code all the way: an instruction handed back would end the run)
        Assert.Equal(0x7FFF_FFFFUL, m.X(0));
        Assert.Equal((ulong)long.MaxValue, m.X(1));
        Assert.Equal(0UL, m.X(2));
        Assert.Equal(0UL, m.X(3));
        Assert.Equal(0UL, m.X(4));
        Assert.Equal(1UL << 63, m.X(5));
        Assert.Equal(0xFFFF_FFFFUL, m.X(6));
        Assert.Equal(1UL, m.X(7)); // invalid, and nothing else: not inexact
        Assert.Equal(1u, m.Fpsr);
    }

    [Fact]
    public void AValueInsideTheIntegerIsConvertedAsBefore()
    {
        using var m = NewMachine();
        m.D(0) = -2.75; m.D(1) = 3.5; m.D(2) = 7.0; m.D(3) = -2.5; m.D(4) = 4294967295.0;
        m.RunToEnd(Programs.Convert);
        Assert.Equal(0xFFFF_FFFEUL, m.X(0));
        Assert.Equal(unchecked((ulong)-2L), m.X(1));
        Assert.Equal(3UL, m.X(2));
        Assert.Equal(3UL, m.X(3));
        Assert.Equal(7UL, m.X(4));
        Assert.Equal(unchecked((ulong)-2L), m.X(5)); // to the nearest, a tie to the even one
        Assert.Equal(0xFFFF_FFFFUL, m.X(6));
        Assert.Equal(0x10UL, m.X(7)); // inexact
    }

    [Fact]
    public void RegistersLoadAndStoreTheirElementsInTurn()
    {
        using var m = NewMachine();
        byte* from = m.At(TestMachine.DataAt), to = m.At(TestMachine.DataAt + 0x800);
        for (int i = 0; i < 256; i++) from[i] = (byte)(i * 7 + 3);
        m.X(0) = TestMachine.DataAt; m.X(1) = TestMachine.DataAt + 0x800; m.X(2) = 40;
        m.RunToEnd(Programs.InTurn);
        var source = new ReadOnlySpan<byte>(from, 256);
        // Taken apart and put together again: the same bytes
        Assert.True(source[..32].SequenceEqual(new ReadOnlySpan<byte>(to, 32)));
        Assert.True(source[..48].SequenceEqual(new ReadOnlySpan<byte>(to + 32, 48)));
        Assert.True(source[..64].SequenceEqual(new ReadOnlySpan<byte>(to + 80, 64)));
        Assert.True(source[..32].SequenceEqual(new ReadOnlySpan<byte>(to + 144, 32)));
        Assert.True(source.Slice(64, 32).SequenceEqual(new ReadOnlySpan<byte>(to + 176, 32)));
        // And apart, each register has every second, third or fourth element
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(source[2 * i], m.VBytes(0)[i]);
            Assert.Equal(source[2 * i + 1], m.VBytes(1)[i]);
            Assert.Equal(source[6 * (i / 2) + i % 2 + 4], m.VBytes(4)[i]);
            Assert.Equal(source[16 * (i / 4) + i % 4 + 8], m.VBytes(7)[i]);
            Assert.Equal(source[4 * i + 3], m.VBytes(12)[i]);
            Assert.Equal(i < 8 ? source[64 + 40 + 3 * i + 1] : 0, m.VBytes(16)[i]);
        }
        Assert.Equal(TestMachine.DataAt + 64 + 40, m.X(0));
        Assert.Equal(TestMachine.DataAt + 0x800 + 176, m.X(1));
    }

    [Fact]
    public void Sha512AndSha3AreComputedWithoutInstructionsForThem()
    {
        using var m = NewMachine();
        var rng = new Random(512);
        ulong[][] v = new ulong[9][];
        for (int i = 0; i < 9; i++) { v[i] = [(ulong)rng.NextInt64(long.MinValue, long.MaxValue), (ulong)rng.NextInt64(long.MinValue, long.MaxValue)]; m.V(i) = v[i][0]; m.V(i, 1) = v[i][1]; }
        m.RunToEnd(Programs.Sha512);

        // The same, as the architecture's description has it
        static ulong R(ulong x, int n) => BitOperations.RotateRight(x, n);
        static ulong Big1(ulong x) => R(x, 14) ^ R(x, 18) ^ R(x, 41);
        static ulong Big0(ulong x) => R(x, 28) ^ R(x, 34) ^ R(x, 39);
        {
            ulong[] x = v[1], y = v[2], w = v[0];
            ulong high = ((y[1] & x[0]) ^ (~y[1] & x[1])) + Big1(y[1]) + w[1];
            ulong t = high + y[0];
            v[0] = [((t & y[1]) ^ (~t & x[0])) + Big1(t) + w[0], high];
        }
        {
            ulong[] x = v[1], y = v[0], w = v[3];
            ulong high = ((x[0] & y[1]) ^ (x[0] & y[0]) ^ (y[1] & y[0])) + Big0(y[0]) + w[1];
            v[3] = [((high & y[0]) ^ (high & y[1]) ^ (y[1] & y[0])) + Big0(high) + w[0], high];
        }
        {
            static ulong Small0(ulong x) => R(x, 1) ^ R(x, 8) ^ (x >> 7);
            v[4] = [v[4][0] + Small0(v[4][1]), v[4][1] + Small0(v[1][0])];
            static ulong Small1(ulong x) => R(x, 19) ^ R(x, 61) ^ (x >> 6);
            v[4] = [v[4][0] + Small1(v[2][0]) + v[3][0], v[4][1] + Small1(v[2][1]) + v[3][1]];
        }
        v[5] = [v[0][0] ^ v[3][0] ^ v[4][0], v[0][1] ^ v[3][1] ^ v[4][1]];
        v[6] = [v[5][0] ^ BitOperations.RotateLeft(v[4][0], 1), v[5][1] ^ BitOperations.RotateLeft(v[4][1], 1)];
        v[7] = [R(v[6][0] ^ v[5][0], 13), R(v[6][1] ^ v[5][1], 13)];
        v[8] = [v[7][0] ^ (v[6][0] & ~v[5][0]), v[7][1] ^ (v[6][1] & ~v[5][1])];
        for (int i = 0; i < 9; i++)
        {
            Assert.Equal(v[i][0], m.V(i));
            Assert.Equal(v[i][1], m.V(i, 1));
        }
    }

    [Fact]
    public void AMultiplicationByAnElementAndAShiftIntoARegister()
    {
        using var m = NewMachine();
        uint[] a = [0xFFFF_FFF1, 0x8000_0003, 0x1234_5678, 0x9ABC_DEF0], b = [7, 0xFFFF_FFFF, 0x1_0001, 0x8000_0001];
        m.V(0) = a[0] | (ulong)a[1] << 32; m.V(0, 1) = a[2] | (ulong)a[3] << 32;
        m.V(1) = b[0] | (ulong)b[1] << 32; m.V(1, 1) = b[2] | (ulong)b[3] << 32;
        m.V(6) = 0x0101_0101_0101_0101; m.V(6, 1) = 0x0202_0202_0202_0202;
        m.RunToEnd(Programs.Poly);
        // The lower two by an element, the upper two by another added, and the lower two by the lower two
        Assert.Equal((ulong)a[0] * b[1] + (ulong)a[2] * b[2] + (ulong)a[0] * b[0], m.V(2));
        Assert.Equal((ulong)a[1] * b[1] + (ulong)a[3] * b[2] + (ulong)a[1] * b[1], m.V(2, 1));
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(a[i] * b[3], MemoryMarshal.Cast<byte, uint>(m.VBytes(3))[i]);
            Assert.Equal(BitOperations.RotateLeft(a[i], 12), MemoryMarshal.Cast<byte, uint>(m.VBytes(4))[i]);
            Assert.Equal(BitOperations.RotateLeft(a[i], 7), MemoryMarshal.Cast<byte, uint>(m.VBytes(5))[i]);
        }
        Span<byte> bytes = stackalloc byte[16];
        MemoryMarshal.Cast<uint, byte>(a).CopyTo(bytes);
        Span<byte> rounded = stackalloc byte[16];
        for (int i = 0; i < 16; i++) rounded[i] = (byte)((bytes[i] + 4) >> 3);
        // (the rounded bytes, as words, plus the words of v1 shifted with their signs)
        var words = MemoryMarshal.Cast<byte, ushort>(rounded);
        var others = MemoryMarshal.Cast<uint, short>(b);
        for (int i = 0; i < 8; i++) Assert.Equal((ushort)(words[i] + (others[i] >> 2)), MemoryMarshal.Cast<byte, ushort>(m.VBytes(6))[i]);
        var wide = MemoryMarshal.Cast<uint, ushort>(a);
        for (int i = 0; i < 8; i++) Assert.Equal((byte)((wide[i] + 8) >> 4), m.VBytes(7)[i]);
        Assert.Equal(0UL, m.V(7, 1));
    }

    [Fact]
    public void VectorsOfFloatsAreTheHostsVectors()
    {
        using var m = NewMachine();
        float[] a = [1.5f, -2.5f, 3.25f, -0.4f], b = [2.0f, 0.5f, -1.0f, 8.0f], c = [10f, 20f, 30f, 0.1f];
        uint[] n = [0, 1, 0x8000_0081, 0xFFFF_FFFF];
        MemoryMarshal.Cast<float, byte>(a).CopyTo(m.VBytes(0));
        MemoryMarshal.Cast<float, byte>(b).CopyTo(m.VBytes(1));
        MemoryMarshal.Cast<float, byte>(c).CopyTo(m.VBytes(4));
        MemoryMarshal.Cast<uint, byte>(n).CopyTo(m.VBytes(9));
        m.D(11) = 2.5; m.X(1) = 0x1_8000;
        m.RunToEnd(Programs.Floats);
        Span<float> F(int v) => MemoryMarshal.Cast<byte, float>(m.VBytes(v));
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(a[i] + b[i], F(2)[i]);
            Assert.Equal(a[i] * b[i], F(3)[i]);
            Assert.Equal(MathF.FusedMultiplyAdd(a[i], b[i], c[i]), F(4)[i]);
            Assert.Equal(MathF.Min(a[i], b[i]), F(5)[i]);
            Assert.Equal(a[i] > b[i] ? uint.MaxValue : 0, MemoryMarshal.Cast<byte, uint>(m.VBytes(6))[i]);
            Assert.Equal((int)a[i], MemoryMarshal.Cast<byte, int>(m.VBytes(7))[i]);
            Assert.Equal((float)n[i], F(8)[i]);
            Assert.Equal(MathF.Round(a[i], MidpointRounding.AwayFromZero), F(10)[i]);
            Assert.Equal(a[i] * b[2], F(13)[i]);
        }
        Assert.True(float.IsNegative(F(10)[3])); // -0.4 rounds to a zero that keeps the sign
        Assert.Equal(3UL, m.X(0));
        Assert.Equal(1.5, m.D(12));
        Assert.Equal(0x10u, m.Fpsr); // inexact: the conversions that dropped a fraction, and the unsigned one that rounded
    }

    [Fact]
    public void ANaNResultIsTheInterpreters()
    {
        using var m = NewMachine();
        m.D(1) = 0;
        m.V(0) = 0x5555; m.V(0, 1) = 0x6666;
        m.Pc = Code + Programs.FloatNaN;
        if (m.Engine.Arm)
        {
            // An arm64 host makes the NaN itself, by the architecture's own rules: nothing is handed back
            Assert.Equal(CpuExit.Unsupported, m.Run(out long both));
            Assert.Equal(2, both);
            Assert.Equal(0x7FF8000000000000UL, m.V(0));
            Assert.Equal(0UL, m.V(0, 1));
            Assert.Equal(1u, m.Fpsr & 1); // an invalid operation
            return;
        }
        Assert.Equal(CpuExit.HandBack, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(7UL, m.X(0));
        Assert.Equal(Code + Programs.FloatNaN + 4, m.Pc);
        Assert.Equal(0x5555UL, m.V(0));
        Assert.Equal(0x6666UL, m.V(0, 1));
    }

    [Fact]
    public void VectorsAreTheHosts()
    {
        using var m = NewMachine();
        Span<byte> a = m.VBytes(1), b = m.VBytes(2);
        for (int i = 0; i < 16; i++) { a[i] = (byte)(i * 17); b[i] = (byte)(i * 17); }
        b[3] = 1; b[7] = 2; b[12] = 3;
        uint[] sums = new uint[4];
        for (int i = 0; i < 4; i++) sums[i] = BitConverter.ToUInt32(a[(4 * i)..]) + BitConverter.ToUInt32(b[(4 * i)..]);
        m.RunToEnd(Programs.Vectors);
        for (int i = 0; i < 16; i++) Assert.Equal(i is 3 or 7 or 12 ? 0 : 0xFF, m.VBytes(0)[i]);
        Assert.Equal(13UL, m.X(0));
        for (int i = 0; i < 4; i++) Assert.Equal(sums[i], BitConverter.ToUInt32(m.VBytes(3)[(4 * i)..]));
    }

    [Fact]
    public void CodeThatIsStoredIntoAndAnnouncedIsMadeAgain()
    {
        using var m = NewMachine();
        m.Map(Code, TestMachine.CodePage, write: true, execute: true);
        m.X(6) = 1;
        m.Pc = Code + Programs.SelfModifying;
        // The loop runs twice, the store into its page is made, and IC IVAU has the engine check the page's code:
        // the block of the loop is not what the page holds any more
        Assert.False(m.Engine.TakeCodeAnnounced());
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(0u, m.Engine.ExitWord);
        Assert.True(m.Engine.TakeCodeAnnounced());
        Assert.False(m.Engine.TakeCodeAnnounced());
        Assert.Equal(18UL, m.X(0));
        Assert.True(m.Engine.Statistics.Invalidated > 0, "no block was invalidated");
    }

    [Fact]
    public void AStoreIntoCodeFromAnotherPageIsSeenWhenTheCodeIsEntered()
    {
        using var m = NewMachine();
        const ulong Elsewhere = 0x50_0000;
        m.Map(Code, TestMachine.CodePage, write: true, execute: true);
        m.RunToEnd(Programs.One);
        Assert.Equal(1UL, m.X(0));

        // A program in another page stores into that code (its last store leaves 100 there), with no IC IVAU
        var run = Programs.Runs[0];
        new Span<uint>(run.Words, (Programs.Atomics - run.At) / 4, (Programs.Float - Programs.Atomics) / 4).CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), 64));
        m.Map(Elsewhere, TestMachine.SparePage, execute: true);
        m.X(2) = Code + Programs.One;
        m.Pc = Elsewhere;
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(100UL, *(ulong*)m.At(Code + Programs.One));
        Assert.True(m.Engine.Statistics.StoresIntoCode > 0);

        // The code as it is now: no instruction
        m.Pc = Code + Programs.One;
        m.X(0) = 77;
        Assert.Equal(CpuExit.Unsupported, m.Run(out long used));
        Assert.Equal(100u, m.Engine.ExitWord);
        Assert.Equal(0, used);
        Assert.Equal(77UL, m.X(0));
    }

    [Theory]
    [InlineData(0x100, 0)]  // every access at a multiple of its size
    [InlineData(0x101, 7)]  // none of them
    [InlineData(0xFF0, 0)]  // up to a page's last byte
    [InlineData(0xFF1, 7)]  // (the last of them is in two pages)
    public void AnAccessIsTheSameWhereverInAPageItIs(int at, int unaligned)
    {
        // The arm64 back end looks for an access as one at a multiple of its size, and again when it is not
        using var m = NewMachine(new CpuEngineOptions { CountHostInstructions = true, CountKinds = true });
        m.Map(Data + 0x1000, TestMachine.SparePage, write: true);
        new Span<byte>(m.Page(TestMachine.DataPage), 4096).Fill(0xA5);
        new Span<byte>(m.Page(TestMachine.SparePage), 4096).Fill(0x5A);
        m.X(1) = Data + (ulong)at;
        m.X(2) = 0x8122_3344_5566_F788;

        m.RunToEnd(Programs.Sizes);

        Assert.Equal(0x8122_3344_5566_F788UL, m.X(3));
        Assert.Equal(0x5566_F788UL, m.X(4));
        Assert.Equal(0xF788UL, m.X(5));
        // (the two bytes behind the two stored are the first page's, or the second's)
        int behind = (at + 14 < 4096 ? 0xA5 : 0x5A) | (at + 15 < 4096 ? 0xA5 : 0x5A) << 8;
        Assert.Equal((ulong)(0xF788 | behind << 16), m.X(6));
        byte[] first = new byte[4096], second = new byte[4096];
        Array.Fill(first, (byte)0xA5); Array.Fill(second, (byte)0x5A);
        byte[] stored = [0x88, 0xF7, 0x66, 0x55, 0x44, 0x33, 0x22, 0x81, 0x88, 0xF7, 0x66, 0x55, 0x88, 0xF7];
        for (int i = 0; i < stored.Length; i++)
        {
            if (at + i < 4096) first[at + i] = stored[i]; else second[at + i - 4096] = stored[i];
        }
        Assert.Equal(first, new ReadOnlySpan<byte>(m.Page(TestMachine.DataPage), 4096).ToArray());
        Assert.Equal(second, new ReadOnlySpan<byte>(m.Page(TestMachine.SparePage), 4096).ToArray());
        if (CpuEngine.DefaultHost == Architecture.Arm64) Assert.Equal(unaligned, m.Engine.Statistics.UnalignedLooks + m.Engine.Statistics.TwoPageAccesses);
    }

    [Theory]
    [InlineData(0x100, 1)]
    [InlineData(0xFE8, 1)]  // the group's range in two pages: every access looks for itself
    [InlineData(0x100, 0)]  // the branch in the group's middle is taken
    public void AGroupsAccessesAreItsOwnBehindOtherInstructions(int at, ulong x14)
    {
        // What a group keeps for its accesses lasts over an instruction that is copied, one that needs the
        // engine's registers, a look of another access (which misses, and is come back to) and a branch
        using var m = NewMachine();
        m.Map(Data + 0x1000, TestMachine.SparePage, write: true);
        ulong[] words = [0x1111_0000_0000_0001, 0x2222_0000_0000_0002, 0x3333_0000_0000_0003, 0x4444_0000_0000_0004, 0x5555_0000_0000_0005];
        for (int i = 0; i < words.Length; i++) *(ulong*)m.At(Data + (ulong)(at + 8 * i)) = words[i];
        *(ulong*)m.At(Data + 0x1800) = 0x7777_0000_0000_0007;
        m.X(1) = Data + (ulong)at; m.X(9) = 41; m.X(10) = Data + 0x1800; m.X(11) = 0; m.X(13) = 0x100; m.X(14) = x14;
        m.X(7) = 99;

        m.RunToEnd(Programs.Between);

        Assert.Equal(words[0], m.X(2));
        Assert.Equal(words[1], m.X(24));
        Assert.Equal(words[1] + 0x100, m.X(25));
        Assert.Equal(words[2], m.X(5));
        Assert.Equal(0x7777_0000_0000_0007UL, m.X(4));
        Assert.Equal(words[3], m.X(6));
        Assert.Equal(42UL, m.X(9));
        Assert.Equal(x14 != 0 ? words[1] + 0x100 : 99, m.X(7));
        Assert.Equal(x14 != 0 ? words[1] + 0x100 : words[4], *(ulong*)m.At(Data + (ulong)(at + 32)));
    }

    [Fact]
    public void AnAccessThatFaultsLeavesWithNothingOfItDone()
    {
        using var m = NewMachine();
        m.X(1) = 0x7000_0123; m.X(2) = 99; m.X(4) = 1; m.X(5) = 2;
        m.Pc = Code + Programs.Load;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(0x7000_0123UL, m.Engine.FaultAddress);
        Assert.False(m.Engine.FaultWrite);
        Assert.Equal(2, used);
        Assert.Equal(Code + Programs.Load + 8, m.Pc);
        Assert.Equal(7UL, m.X(0));
        Assert.Equal(99UL, m.X(2));
        Assert.Equal(0x8u, m.Nzcv); // what the compare before it set is there for whoever runs the load
        // The interpreter's part, and on
        m.X(2) = 42;
        m.Pc += 4;
        Assert.Equal(CpuExit.Unsupported, m.Run(out _));
        Assert.Equal(1UL, m.X(3));
    }

    [Fact]
    public void AnAccessInTwoPagesThatFaultsIsTheInterpreters()
    {
        // Which of the two pages faults, and what of the access happens before, is not the engine's to say
        using var m = NewMachine();
        m.X(1) = 0x7000_0FFC; m.X(2) = 99;
        m.Pc = Code + Programs.Load;
        Assert.Equal(CpuExit.HandBack, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(Code + Programs.Load + 8, m.Pc);
        Assert.Equal(99UL, m.X(2));

        // One of the two there, for a store: still the interpreter's, and nothing is stored
        m.Map(0x7000_0000, TestMachine.SparePage, write: true);
        new Span<byte>(m.Page(TestMachine.SparePage), 4096).Fill(0xEE);
        m.X(2) = 0x1122_3344_5566_7788;
        m.Pc = Code + Programs.Across;
        Assert.Equal(CpuExit.HandBack, m.Run(out _));
        Assert.Equal(Code + Programs.Across, m.Pc);
        Assert.Equal(-1, new ReadOnlySpan<byte>(m.Page(TestMachine.SparePage), 4096).IndexOfAnyExcept((byte)0xEE));
    }

    [Fact]
    public void AnAccessInTwoPagesRunsOnACopyOfTheirBytes()
    {
        using var m = NewMachine();
        // Two pages that follow each other for the guest and not in memory
        const int First = TestMachine.SparePage + 2, Second = TestMachine.SparePage;
        m.Map(0x7000_0000, First, write: true);
        m.Map(0x7000_1000, Second, write: true);
        new Span<byte>(m.Page(First), 4096).Fill(0xA5);
        new Span<byte>(m.Page(Second), 4096).Fill(0x5A);
        m.X(1) = 0x7000_0FFC;
        m.X(2) = 0x1122_3344_5566_7788; m.X(6) = 0x0101_0202_0303_0404; m.X(7) = 0x0A0B_0C0D_0E0F_1011;
        for (int i = 0; i < 16; i++) { m.VBytes(0)[i] = (byte)(0x20 + i); m.VBytes(1)[i] = (byte)(0x40 + i); }

        m.RunToEnd(Programs.Across);

        Assert.Equal(0x1122_3344_5566_7788UL, m.X(3));
        Assert.Equal(0x0101_0202_0303_0404UL, m.X(4));
        Assert.Equal(0x0A0B_0C0D_0E0F_1011UL, m.X(5));
        Assert.Equal(m.VBytes(1).ToArray(), m.VBytes(2).ToArray());
        Assert.Equal(0x4544_4342u, (uint)m.X(8)); // two bytes of each page, of q1's as it was stored
        Assert.Equal(7, m.Engine.Statistics.TwoPageAccesses);
        // What the two pages hold: the last store's 32 bytes around the boundary, and nothing else changed
        byte[] first = new byte[4096], second = new byte[4096];
        Array.Fill(first, (byte)0xA5); Array.Fill(second, (byte)0x5A);
        for (int i = 0; i < 16; i++) first[0xFEC + i] = (byte)(0x20 + i);
        for (int i = 0; i < 4; i++) first[0xFFC + i] = (byte)(0x40 + i);
        for (int i = 4; i < 16; i++) second[i - 4] = (byte)(0x40 + i);
        Assert.Equal(first, new ReadOnlySpan<byte>(m.Page(First), 4096).ToArray());
        Assert.Equal(second, new ReadOnlySpan<byte>(m.Page(Second), 4096).ToArray());
    }

    [Fact]
    public void APageMappedAnewRunsItsOwnCode()
    {
        using var m = NewMachine();
        const ulong At = 0x50_0000;
        // Two pages of memory with different code at the same place
        var runs = Programs.Runs[0];
        new Span<uint>(runs.Words, (Programs.One - runs.At) / 4, 2).CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), 2));
        new Span<uint>(runs.Words, (Programs.Two - runs.At) / 4, 2).CopyTo(new Span<uint>(m.Page(TestMachine.SparePage + 1), 2));

        ulong Run(int page, bool all)
        {
            m.Map(At, page, execute: true);
            if (all) m.Engine.FlushAll(); else m.Engine.FlushRange(At, At + 4096);
            m.Pc = At;
            Assert.Equal(CpuExit.Unsupported, m.Run(out _));
            return m.X(0);
        }

        Assert.Equal(1UL, Run(TestMachine.SparePage, all: false));
        Assert.Equal(2UL, Run(TestMachine.SparePage + 1, all: false));
        long blocks = m.Engine.Statistics.Blocks;
        Assert.Equal(1UL, Run(TestMachine.SparePage, all: true));
        Assert.Equal(2UL, Run(TestMachine.SparePage + 1, all: true));
        Assert.Equal(blocks, m.Engine.Statistics.Blocks); // each page's code was made once
    }

    [Fact]
    public void ACallIntoAnotherPageFollowsThatPagesMapping()
    {
        using var m = NewMachine();
        m.RunToEnd(Programs.CallFar);
        Assert.Equal(1011UL, m.X(0));
        m.RunToEnd(Programs.CallFar); // (now by the linked call)
        Assert.Equal(1011UL, m.X(0));

        // The far page becomes another page of memory, whose function gives 22
        new Span<byte>(m.Page(TestMachine.CodePage + 1), 4096).CopyTo(new Span<byte>(m.Page(TestMachine.SparePage), 4096));
        *(uint*)(m.Page(TestMachine.SparePage) + (Programs.Far & 0xFFF)) = 0xD28002C0; // mov x0, #22
        m.Map(Code + 4096, TestMachine.SparePage, execute: true);
        m.Engine.FlushRange(Code + 4096, Code + 8192);
        m.RunToEnd(Programs.CallFar);
        Assert.Equal(1022UL, m.X(0));
    }

    [Fact]
    public void CodeThatChangedWhileItsPageWasAwayIsMadeAgain()
    {
        using var m = NewMachine();
        m.RunToEnd(Programs.One);
        Assert.Equal(1UL, m.X(0));
        // The kernel writes the page (no store of the guest's), and says so as it must: a flush of the mapping
        *(uint*)m.At(Code + Programs.One) = 0xD28000A0; // mov x0, #5
        m.Engine.FlushRange(Code, Code + 4096);
        m.RunToEnd(Programs.One);
        Assert.Equal(5UL, m.X(0));
    }

    [Fact]
    public void APageThatHoldsWhatItHeldNeedsNoLookAtItsBlocks()
    {
        using var m = NewMachine();
        long Checked() => m.Engine.Statistics.PagesChecked;
        void Again(int program, ulong result)
        {
            m.Engine.FlushAll();
            m.RunToEnd(program);
            Assert.Equal(result, m.X(0));
        }

        m.RunToEnd(Programs.One);
        // Twice the blocks are looked at one by one; then the engine keeps the page as it is, and compares that
        Again(Programs.One, 1);
        Again(Programs.One, 1);
        long before = Checked();
        Assert.Equal(2, before);
        Again(Programs.One, 1);
        Again(Programs.One, 1);
        Assert.Equal(before, Checked());

        // The kernel writes the page and flushes: the page is not what it was, and the block is made again
        *(uint*)m.At(Code + Programs.One) = 0xD28000A0; // mov x0, #5
        Again(Programs.One, 5);
        Assert.Equal(before + 1, Checked());
        Again(Programs.One, 5);
        Assert.Equal(before + 1, Checked());
    }

    [Fact]
    public void CodeMadeFromAPageThatChangedAndChangedBackIsNotKept()
    {
        using var m = NewMachine();
        m.RunToEnd(Programs.One);
        for (int i = 0; i < 3; i++) { m.Engine.FlushAll(); m.RunToEnd(Programs.One); }
        long before = m.Engine.Statistics.PagesChecked;

        // The page changes where no block is yet (no store of the guest's, no flush), and a block is made of that:
        // from now on the page as the engine kept it says nothing of the page's blocks
        uint was = *(uint*)m.At(Code + Programs.Two);
        *(uint*)m.At(Code + Programs.Two) = 0xD28000E0; // mov x0, #7
        m.RunToEnd(Programs.Two);
        Assert.Equal(7UL, m.X(0));
        // The page is again what it was, and the kernel flushes: the block of the 7 must go
        *(uint*)m.At(Code + Programs.Two) = was;
        m.Engine.FlushAll();
        m.RunToEnd(Programs.Two);
        Assert.Equal(2UL, m.X(0));
        Assert.Equal(before + 1, m.Engine.Statistics.PagesChecked);
    }
}
