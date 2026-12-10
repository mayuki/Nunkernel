namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// The engine alone (<see cref="CpuEngineOptions.Complete"/>): every instruction its own, behind its blocks by its
/// interpreter, and what an instruction raises said by the engine itself, with nothing that asks for another
/// interpreter. Whatever its blocks are made as.
/// </summary>
public unsafe class WholeEngineTests
{
    // (None: no blocks at all, the interpreter alone)
    public static TheoryData<CpuBackend> Backends => [CpuBackend.Native, CpuBackend.Il, CpuBackend.None];

    private const ulong At = 0x50_0000;
    private const uint Udf = 0, Nop = 0xD503201F;

    /// <summary>A machine with the words at <see cref="At"/>, and its pc there.</summary>
    private static TestMachine NewMachine(CpuBackend backend, params uint[] words) => NewMachine(backend, false, words);

    private static TestMachine NewMachine(CpuBackend backend, bool everyFlag, params uint[] words)
    {
        if (backend == CpuBackend.Il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        else if (backend == CpuBackend.Native) Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, for Linux and Windows");
        var m = new TestMachine(new CpuEngineOptions { Backend = backend, Complete = true, SvcExits = true, AlwaysSaveFlags = everyFlag });
        words.CopyTo(new Span<uint>(m.Page(TestMachine.SparePage), words.Length));
        m.Map(At, TestMachine.SparePage, execute: true);
        m.Pc = At;
        return m;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AWordThatIsNoInstructionIsSaidWhereItIs(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0xD2800020, Udf); // MOVZ X0, #1; an undefined word
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.Equal(Udf, m.Engine.ExitWord);
        Assert.Equal(1UL, m.X(0));
    }

    [Theory]
    [InlineData(0xD4000002u)] // HVC
    [InlineData(0xD4000003u)] // SMC
    [InlineData(0xD4400000u)] // HLT
    [InlineData(0xD5381000u)] // MRS X0, SCTLR_EL1
    [InlineData(0xD50342DFu)] // MSR DAIFSet, #2
    [InlineData(0xD508871Fu)] // TLBI VMALLE1
    [InlineData(0xD69F03E0u)] // ERET
    [InlineData(0x1EE02820u)] // FADD of halves
    [InlineData(0x38BFC020u ^ 0x04000000u)] // an atomic of vectors
    public void WhatEl0MayNotRunIsIllegal(uint word)
    {
        foreach (CpuBackend backend in new[] { CpuBackend.Native, CpuBackend.Il, CpuBackend.None })
        {
            if (backend == CpuBackend.Il ? !CpuEngine.IlSupported : backend == CpuBackend.Native && !CpuEngine.IsSupported) continue;
            using var m = NewMachine(backend, Nop, word);
            Assert.Equal(CpuExit.Illegal, m.Run(out long used));
            Assert.Equal(1, used);
            Assert.Equal(At + 4, m.Pc);
            Assert.Equal(word, m.Engine.ExitWord);
        }
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ABreakpointIsSaidWithItsWord(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, Nop, 0xD4200060); // BRK #3
        Assert.Equal(CpuExit.Breakpoint, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(At + 8, m.Pc);
        Assert.Equal(0xD4200060u, m.Engine.ExitWord);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ASystemCallRetiresAndIsSaid(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0xD2800BA8, 0xD4000001, Udf); // MOVZ X8, #93; SVC #0
        Assert.Equal(CpuExit.Syscall, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(At + 8, m.Pc);
        Assert.Equal(93UL, m.X(8));
    }

    [Theory]
    [InlineData(0xC85F7C20u, false)] // LDXR X0, [X1]
    [InlineData(0xC8DFFC20u, false)] // LDAR X0, [X1]
    [InlineData(0xC89FFC20u, true)]  // STLR X0, [X1]
    [InlineData(0xF8220020u, true)]  // LDADD X2, X0, [X1]
    [InlineData(0xC8A07C22u, true)]  // CAS X0, X2, [X1]
    public void AnExclusiveOrAtomicAccessThatIsNotAlignedIsSaidWithItsAddress(uint word, bool stores)
    {
        foreach (CpuBackend backend in new[] { CpuBackend.Native, CpuBackend.Il, CpuBackend.None })
        {
            if (backend == CpuBackend.Il ? !CpuEngine.IlSupported : backend == CpuBackend.Native && !CpuEngine.IsSupported) continue;
            using var m = NewMachine(backend, Nop, word);
            m.X(1) = TestMachine.DataAt + 3;
            *(ulong*)m.At(TestMachine.DataAt) = 0x1122334455667788;
            m.X(0) = 5; m.X(2) = 7;
            Assert.Equal(CpuExit.Misaligned, m.Run(out long used));
            Assert.Equal(1, used);
            Assert.Equal(At + 4, m.Pc);
            Assert.Equal(TestMachine.DataAt + 3, m.Engine.FaultAddress);
            // (nothing of it has happened)
            Assert.Equal(5UL, m.X(0));
            Assert.Equal(0x1122334455667788UL, *(ulong*)m.At(TestMachine.DataAt));
            _ = stores;
        }
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AJumpToAPcThatIsNotAlignedIsSaidThere(CpuBackend backend)
    {
        using var m = NewMachine(backend, 0xD61F0020); // BR X1
        m.X(1) = At + 0x102;
        Assert.Equal(CpuExit.Misaligned, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 0x102, m.Pc);
        Assert.Equal(At + 0x102, m.Engine.FaultAddress);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AJumpIntoAPageThatIsNoCodeIsAFaultOfTheCode(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, 0xD61F0020); // BR X1
        m.X(1) = TestMachine.DataAt + 0x40;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(2, used);
        Assert.Equal(TestMachine.DataAt + 0x40, m.Pc);
        Assert.True(m.Engine.FaultExec);
        Assert.Equal(TestMachine.DataAt + 0x40, m.Engine.FaultAddress);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AnAccessToAPageThatIsNotThereIsAFaultOfTheData(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, 0xF9400020, Udf); // LDR X0, [X1]
        m.X(1) = 0x7000_0000;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.False(m.Engine.FaultExec);
        Assert.False(m.Engine.FaultWrite);
        Assert.Equal(0x7000_0000UL, m.Engine.FaultAddress);
        // And a store into a page the guest may only read: the code's own
        m.Pc = At + 0x10;
        *(uint*)m.At(At + 0x10) = 0xF9000020; // STR X0, [X1]
        m.X(1) = At + 0x800;
        Assert.Equal(CpuExit.Fault, m.Run(out used));
        Assert.Equal(0, used);
        Assert.True(m.Engine.FaultWrite);
        Assert.False(m.Engine.FaultExec);
        Assert.Equal(At + 0x800, m.Engine.FaultAddress);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AStoreInTwoPagesOfWhichOneIsNotThereChangesNeither(CpuBackend backend)
    {
        // STP X2, X3, [X1]: its first register in the last bytes of the data's page, its second where nothing is
        using var m = NewMachine(backend, Nop, 0xA9000C22, Udf);
        m.X(1) = TestMachine.DataAt + 0xFFC;
        m.X(2) = 0x0102030405060708; m.X(3) = 0x1112131415161718;
        *(uint*)m.At(TestMachine.DataAt + 0xFFC) = 0xAABBCCDD;
        Assert.Equal(CpuExit.Fault, m.Run(out long used));
        Assert.Equal(1, used);
        Assert.Equal(At + 4, m.Pc);
        Assert.True(m.Engine.FaultWrite);
        // (some byte of the page that is not there)
        Assert.Equal((TestMachine.DataAt + 0x1000) >> 12, m.Engine.FaultAddress >> 12);
        Assert.Equal(0xAABBCCDDu, *(uint*)m.At(TestMachine.DataAt + 0xFFC));
        // With the page there, the same store is made, half here and half there
        m.Map(TestMachine.DataAt + 0x1000, TestMachine.SparePage + 1, write: true);
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(1, used);
        Assert.Equal(0x05060708u, *(uint*)m.At(TestMachine.DataAt + 0xFFC));
        Assert.Equal(0x01020304u, *(uint*)m.At(TestMachine.DataAt + 0x1000));
        Assert.Equal(0x1112131415161718UL, *(ulong*)m.At(TestMachine.DataAt + 0x1004));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ASliceEndsWhereItsBudgetDoes(CpuBackend backend)
    {
        using var m = NewMachine(backend);
        const int N = 1000, Slice = 37;
        m.X(1) = N;
        m.Pc = TestMachine.CodeAt + Programs.Sum;
        long total = 0;
        CpuExit exit;
        while ((exit = m.Run(out long used, Slice)) == CpuExit.Stop)
        {
            // (to the instruction: no block is left half run, and none is waited for)
            Assert.Equal(Slice, used);
            total += used;
        }
        Assert.Equal(CpuExit.Illegal, exit);
        Assert.Equal((ulong)(N * (N + 1) / 2), m.X(0));
        Assert.Equal((1 + 3 * N) / Slice * Slice, total);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AnInterruptThatWaitsStopsTheEngineBeforeItRuns(CpuBackend backend)
    {
        using var m = NewMachine(backend, Nop, Nop, Udf);
        uint pending = 1;
        m.Engine.InterruptWord = &pending;
        Assert.Equal(CpuExit.Stop, m.Run(out long used));
        Assert.Equal(0, used);
        Assert.Equal(At, m.Pc);
        pending = 0;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(2, used);
        m.Engine.InterruptWord = null;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void FloatingPointThatTheHostDoesOtherwiseIsTheEnginesOwn(CpuBackend backend)
    {
        // FADD D0, D1, D2 of the two infinities: the default NaN, and an invalid operation; FDIV D3, D4, D5 by zero;
        // FCVTZS W6, D7 of a number that does not fit; FADD D8, D9, D10 with FPCR rounding upwards
        using var m = NewMachine(backend, 0x1E622820, 0x1E651883, 0x1E7800E6, 0xD51B4400 | 11, 0x1E6A2928, Udf);
        m.D(1) = double.PositiveInfinity; m.D(2) = double.NegativeInfinity;
        m.D(4) = 3; m.D(5) = 0;
        m.D(7) = 1e20;
        m.X(11) = 1 << 22;
        m.D(9) = 1; m.D(10) = double.Epsilon;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(5, used);
        Assert.Equal(0x7FF8000000000000UL, m.V(0));
        Assert.Equal(double.PositiveInfinity, m.D(3));
        Assert.Equal(0x7FFFFFFFUL, m.X(6));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(1) + 1, m.V(8));
        // IOC (twice), DZC, IXC
        Assert.Equal(0x13u, m.Fpsr & 0x9F);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheCpuSaysOfItselfWhatKwemusDoes(CpuBackend backend)
    {
        // MRS X0, MIDR_EL1; X1, ID_AA64ISAR0_EL1; X2, CNTFRQ_EL0; X3, CNTVCT_EL0; X4, TPIDRRO_EL0; X5, ID_AA64PFR0_EL1
        using var m = NewMachine(backend, 0xD5380000, 0xD5380601, 0xD53BE002, 0xD53BE043, 0xD53BD064, 0xD5380405, Udf);
        m.X(4) = 99;
        m.Engine.CounterBase = 1000;
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(6, used);
        Assert.Equal(0xF0000UL, m.X(0));
        Assert.Equal(0x100212120UL, m.X(1));
        Assert.Equal(1_000_000_000UL, m.X(2));
        Assert.Equal(1003UL, m.X(3)); // (the instructions that had retired before it)
        Assert.Equal(0UL, m.X(4));
        Assert.Equal(0x11UL, m.X(5));
    }

    // An instruction of each optional part of the instruction set (the contract's KW_ISA bits), and one of the
    // same class that is of no part: left out, the first is no instruction and the second runs as before
    public static TheoryData<CpuBackend, ulong, uint, uint> OptionalParts
    {
        get
        {
            var data = new TheoryData<CpuBackend, ulong, uint, uint>();
            (ulong Part, uint Word, uint Beside)[] parts =
            [
                (CpuEngine.IsaAes, 0x4E284820, 0x4E205820),    // AESE V0.16B, V1.16B; CNT V0.16B, V1.16B
                (CpuEngine.IsaPmull, 0x0EE2E020, 0x0E22E020),  // PMULL V0.1Q, V1.1D, V2.1D; PMULL V0.8H, V1.8B, V2.8B
                (CpuEngine.IsaSha1, 0x5E280820, 0x5EE0B820),   // SHA1H S0, S1; ABS D0, D1 (of the scalars)
                (CpuEngine.IsaSha2, 0x5E024020, 0x5EE0B820),   // SHA256H Q0, Q1, V2.4S
                (CpuEngine.IsaCrc32, 0x1AC24020, 0x1AC20820),  // CRC32B W0, W1, W2; UDIV W0, W1, W2
                (CpuEngine.IsaLse, 0xF8220020, 0xF8BFC020),    // LDADD X2, X0, [X1]; LDAPR X0, [X1]
                (CpuEngine.IsaSha512, 0xCE628020, 0x4E205820), // SHA512H Q0, Q1, V2.2D
                (CpuEngine.IsaSha3, 0xCE020C20, 0x4E205820),   // EOR3 V0.16B, V1.16B, V2.16B, V3.16B
            ];
            foreach (CpuBackend backend in new[] { CpuBackend.Native, CpuBackend.Il, CpuBackend.None })
                foreach (var (part, word, beside) in parts)
                    data.Add(backend, part, word, beside);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OptionalParts))]
    public void AnOptionalPartThatIsLeftOutIsNoInstruction(CpuBackend backend, ulong part, uint word, uint beside)
    {
        // The instruction, then MRS X9, ID_AA64ISAR0_EL1, then the one beside it
        using var m = NewMachine(backend, Nop, beside, 0xD5380609, word, Udf);
        m.Map(0x60_0000, TestMachine.SparePage + 1, write: true);
        m.X(1) = 0x60_0000;
        // With every part: all three run, and the CPU says it has them all
        Assert.Equal(CpuExit.Illegal, m.Run(out long used));
        Assert.Equal(4, used);
        Assert.Equal(At + 16, m.Pc);
        Assert.Equal(0x100212120UL, m.X(9));

        // Without the part (and without SHA-512 where SHA-256 goes): the word is none, where it stands
        ulong left = CpuEngine.IsaAll & ~part;
        ulong now = m.Engine.SetIsa(left);
        Assert.Equal(part == CpuEngine.IsaSha2 ? left & ~CpuEngine.IsaSha512 : left, now);
        Assert.Equal(now, m.Engine.Isa);
        m.Pc = At;
        m.X(1) = 0x60_0000;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(3, used);
        Assert.Equal(At + 12, m.Pc);
        Assert.Equal(word, m.Engine.ExitWord);
        // (and the CPU says so of itself: the part's field of ID_AA64ISAR0_EL1 is lower or nothing)
        Assert.True(m.X(9) < 0x100212120UL, $"ID_AA64ISAR0_EL1 is {m.X(9):x}");

        // With it again: as at first
        Assert.Equal(CpuEngine.IsaAll, m.Engine.SetIsa(CpuEngine.IsaAll));
        m.Pc = At;
        m.X(1) = 0x60_0000;
        Assert.Equal(CpuExit.Illegal, m.Run(out used));
        Assert.Equal(4, used);
        Assert.Equal(0x100212120UL, m.X(9));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheProgramsRunAsTheInterpreterAloneRunsThem(CpuBackend backend)
    {
        // The programs of the other tests, each from registers that mostly point into the data: whatever comes of
        // that (an end at its undefined word, a fault, the budget's end), the engine with its blocks and the
        // interpreter alone, which Unicorn agreed with, say the same and leave the same registers and data
        int[] programs =
        [
            Programs.Sum, Programs.Fib, Programs.Flags, Programs.Exclusive, Programs.Atomics, Programs.Float, Programs.FloatNaN, Programs.Vectors,
            Programs.Load, Programs.Counting, Programs.Barriers, Programs.Across, Programs.Sizes, Programs.Between, Programs.Status, Programs.Convert,
            Programs.Sha512, Programs.Poly, Programs.Floats, Programs.Kept, Programs.Deep, Programs.Others,
        ];
        foreach (int program in programs)
        {
            // (with NZCV stored wherever it is set: a block's code otherwise leaves flags that nothing reads as they were)
            using var m = NewMachine(backend, everyFlag: true);
            // (never hot: all of it interpreted)
            using var alone = new TestMachine(new CpuEngineOptions { Backend = CpuBackend.Il, Complete = true, SvcExits = true, IlHot = 60000 });
            foreach (TestMachine machine in new[] { m, alone })
            {
                for (int g = 0; g < 31; g++) machine.X(g) = TestMachine.DataAt + 0x400 + 16 * (ulong)g;
                machine.X(1) = 9;
                for (int v = 0; v < 32; v++)
                {
                    machine.V(v) = BitConverter.DoubleToUInt64Bits(1.5 * v - 7);
                    machine.V(v, 1) = BitConverter.SingleToUInt32Bits(0.25f * v) | (ulong)BitConverter.SingleToUInt32Bits(-3f * v) << 32;
                }
                for (int i = 0; i < 4096; i++) machine.At(TestMachine.DataAt)[i] = (byte)(i * 7 + 3);
                machine.Pc = TestMachine.CodeAt + (ulong)program;
            }
            CpuExit exit = m.Run(out long used, 20_000), same = alone.Run(out long usedThere, 20_000);
            string where = $"the program at {program:x}";
            Assert.True(same == exit, $"{where} came back with {exit} at {m.Pc:x}, the interpreter alone with {same} at {alone.Pc:x}");
            Assert.True(usedThere == used, $"{where} ran {used} instructions, the interpreter alone {usedThere}");
            Assert.True(new ReadOnlySpan<byte>(m.Regs, 264).SequenceEqual(new ReadOnlySpan<byte>(alone.Regs, 264)), $"{where} leaves other registers than the interpreter alone");
            Assert.True(new ReadOnlySpan<byte>(m.Regs + 268, 800 - 268).SequenceEqual(new ReadOnlySpan<byte>(alone.Regs + 268, 800 - 268)), $"{where} leaves other FP or vector registers than the interpreter alone");
            Assert.True(alone.Nzcv == m.Nzcv, $"{where} leaves other flags than the interpreter alone");
            Assert.True(new ReadOnlySpan<byte>(m.At(TestMachine.DataAt), 4096).SequenceEqual(new ReadOnlySpan<byte>(alone.At(TestMachine.DataAt), 4096)), $"{where} leaves other data than the interpreter alone");
        }
    }
}
