namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// The decoded form the engine's interpreter runs most instructions by (CpuEngine.Interpreter.Decode.cs): it runs
/// what the instructions' words do, is made again wherever the word is another, and is no reason for the
/// interpreter to stay in a page of code that is not where it was.
/// </summary>
public unsafe class DecodedFormTests
{
    private const ulong At = 0x50_0000;
    private const uint Udf = 0, Nop = 0xD503201F, Ret = 0xD65F03C0;

    // (-1: as it is by default; 1: every page of code has the same ops, each decoded again wherever the pages
    // differ; 0: no decoded form, every instruction from its word)
    public static TheoryData<int> Tables => [-1, 1, 0];

    private static uint MovZ(int rd, int value) => 0xD2800000 | (uint)value << 5 | (uint)rd;
    private static uint AddImm(int rd, int rn, int value) => 0x91000000 | (uint)value << 10 | (uint)rn << 5 | (uint)rd;
    private static uint SubsImm(int rd, int rn, int value) => 0xF1000000 | (uint)value << 10 | (uint)rn << 5 | (uint)rd;
    private static uint Bl(int words) => 0x94000000 | (uint)words & 0x3FFFFFF;
    private static uint BNe(int words) => 0x54000001 | ((uint)words & 0x7FFFF) << 5;

    private static TestMachine NewMachine(CpuBackend backend, int decodedPages)
    {
        if (backend == CpuBackend.Il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        else if (backend == CpuBackend.Native) Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, for Linux and Windows");
        return new TestMachine(new CpuEngineOptions { Backend = backend, Complete = true, SvcExits = true, DecodedPages = decodedPages });
    }

    private static void Put(TestMachine m, int page, int at, params uint[] words) => words.CopyTo(new Span<uint>(m.Page(page) + at, words.Length));

    /// <summary>
    /// Random instructions of every kind, and random words: the interpreter with its decoded forms leaves what it
    /// leaves when it runs each from its word, in registers, flags and memory, and stops where that stops.
    /// </summary>
    [Theory]
    [InlineData(false, false, -1)]
    [InlineData(true, false, -1)]
    [InlineData(false, true, -1)]
    [InlineData(false, false, 1)]
    public void TheDecodedFormRunsWhatTheWordsDo(bool anyWord, bool vectors, int decodedPages)
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        const int Seed = 60613, Tests = 40_000, Chunk = 1000;
        using var words = new FuzzCases(Seed, vectorsOnly: vectors, backend: CpuBackend.Il) { AnyWord = anyWord, RandomFpcr = true, DecodedPages = 0 };
        using var decoded = new FuzzCases(Seed, vectorsOnly: vectors, backend: CpuBackend.Il) { AnyWord = anyWord, RandomFpcr = true, DecodedPages = decodedPages };
        var expected = words.Digests(Tests, Chunk, lazyFlags: false, own: true);
        var digests = decoded.Digests(Tests, Chunk, lazyFlags: false, own: true);
        Assert.Equal(expected.Count, digests.Count);
        for (int i = 0; i < digests.Count; i++)
            Assert.True(expected[i] == digests[i], $"tests {i * Chunk} to {(i + 1) * Chunk - 1} of seed {Seed} give another result by their decoded forms than from their words");
    }

    /// <summary>
    /// A loop that calls into another page, and one that runs from a page's end into the next: every instruction is
    /// counted, a slice ends at its last, and what the code computes is what it computes in one piece.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void AnEngineThatMakesNoBlocksGoesOnFromPageToPage(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        const int N = 500;
        // x1 times: a call into the next page, and two instructions at this page's end before the loop's own end there
        Put(m, TestMachine.SparePage, 0, MovZ(0, 0), MovZ(1, N), Bl((0x1010 - 8) / 4), 0x14000000 | (0xFF8 - 12) / 4);
        Put(m, TestMachine.SparePage, 0xFF8, AddImm(0, 0, 1), AddImm(0, 0, 1));
        Put(m, TestMachine.SparePage + 1, 0, SubsImm(1, 1, 1), BNe((8 - 0x1004) / 4), Udf, Udf, AddImm(0, 0, 16), Ret);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Map(At + 0x1000, TestMachine.SparePage + 1, execute: true);

        const long All = 2 + N * 8;
        foreach (int slice in new[] { 1_000_000, 7, 1 })
        {
            m.Pc = At;
            long total = 0;
            CpuExit exit;
            while ((exit = m.Run(out long used, slice)) == CpuExit.Stop)
            {
                Assert.Equal(slice, used);
                total += used;
            }
            Assert.Equal(CpuExit.Illegal, exit);
            Assert.Equal(At + 0x1008, m.Pc);
            Assert.Equal((ulong)(N * 18), m.X(0));
            Assert.Equal(All / slice * slice, total);
        }
    }

    /// <summary>
    /// A page of code that is another page of memory now, and one whose words the kernel has changed where they
    /// are: once the engine is told, as the kernel tells it, the code that runs is the new one, although the
    /// interpreter has been in the page, and has its instructions decoded.
    /// </summary>
    [Theory]
    [InlineData(CpuBackend.None, -1)]
    [InlineData(CpuBackend.None, 1)]
    [InlineData(CpuBackend.Il, -1)]
    [InlineData(CpuBackend.Native, -1)]
    public void APageOfCodeThatIsAnotherNowIsNotRunAsItWas(CpuBackend backend, int decodedPages)
    {
        using var m = NewMachine(backend, decodedPages);
        const int N = 300;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 0), MovZ(1, N), Bl((0x1000 - 8) / 4), SubsImm(1, 1, 1), BNe(-2), Udf);
        Put(m, TestMachine.SparePage + 1, 0, AddImm(0, 0, 1), Ret);
        Put(m, TestMachine.SparePage + 2, 0, AddImm(0, 0, 2), Nop, Ret);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Map(At + 0x1000, TestMachine.SparePage + 1, execute: true);

        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal((ulong)N, m.X(0));
        Assert.Equal(2 + N * 5, used);

        // (the page at that address is another)
        m.Map(At + 0x1000, TestMachine.SparePage + 2, execute: true);
        m.Engine.FlushRange(At + 0x1000, At + 0x2000);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal((ulong)(2 * N), m.X(0));
        Assert.Equal(2 + N * 6, used);

        // (the page's words are others)
        Put(m, TestMachine.SparePage + 2, 0, AddImm(0, 0, 3), Ret);
        m.Engine.FlushRange(At + 0x1000, At + 0x2000);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal((ulong)(3 * N), m.X(0));
        Assert.Equal(2 + N * 5, used);
    }

    /// <summary>
    /// Code that writes an instruction it is about to run, in a page it has run before: the instruction the
    /// interpreter runs is the one that was written, with nobody told. (A block that stores into itself runs to
    /// its end as it was made, which the architecture allows of code that has not been announced.)
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void AnInstructionThatTheCodeWritesIsTheOneTheInterpreterRuns(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        // LDR W2, [X3]; STR W2, [X4]; NOP; MOVZ X0, #5 (which the store is over, or is not); UDF
        Put(m, TestMachine.SparePage, 0, 0xB9400062, 0xB9000082, Nop, MovZ(0, 5), Udf);
        m.Map(At, TestMachine.SparePage, write: true, execute: true);
        *(uint*)m.At(TestMachine.DataAt) = MovZ(0, 7);

        for (int round = 0; round < 3; round++)
        {
            // (first as it is, the store to the data; then over the instruction; then as it was once more)
            *(uint*)m.At(At + 12) = MovZ(0, 5);
            if (round == 2) m.Engine.FlushRange(At, At + 0x1000);
            m.X(3) = TestMachine.DataAt;
            m.X(4) = round == 1 ? At + 12 : TestMachine.DataAt + 64;
            m.Pc = At;
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            Assert.Equal(4, used);
            Assert.Equal(round == 1 ? 7UL : 5UL, m.X(0));
        }
    }

    /// <summary>
    /// A page of memory that held code and holds other code now, which the kernel put there (a page it gave to
    /// another file's code), mapped at another address than the first was: the code that runs there is what the
    /// page holds. Nothing was stored into the page by the guest, and no mapping of the new address was flushed,
    /// since there was none.
    /// </summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public void APageThatTheKernelGaveOtherCodeRunsThatCodeAtAnotherAddress(int decodedPages)
    {
        using var m = NewMachine(CpuBackend.None, decodedPages);
        const ulong Other = At + 0x40_0000;
        Put(m, TestMachine.SparePage, 0, MovZ(0, 5), Udf);
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        Assert.Equal(CpuExit.Illegal, m.Run(out _));
        Assert.Equal(5UL, m.X(0));

        // (the first mapping goes, as the kernel says it; the page gets its new code; the new mapping comes)
        m.Unmap(At);
        m.Engine.FlushRange(At, At + 0x1000);
        Put(m, TestMachine.SparePage, 0, MovZ(0, 7), MovZ(1, 9), Udf);
        m.Map(Other, TestMachine.SparePage, execute: true);
        m.Pc = Other;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(7UL, m.X(0));
        Assert.Equal(9UL, m.X(1));
    }
}
