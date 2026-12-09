using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Test;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Native.Test;

/// <summary>
/// The native compiler against the CIL backend: every module here is compiled both ways, installed in the same table
/// slot of a kernel-like host (a guarded memory, helpers in the table) and entered through the table as kwemu enters
/// its blocks; both must return the same, leave memory the same and trap alike. Memory after a trap is not compared:
/// neither backend keeps kwemu's registers in it then (see the register homes).
/// <para>
/// Register homes rely on a promise of kwemu's: nothing but its loads and stores of a register touches the register's
/// home while a function runs. The random regions of <see cref="KwemuLikeModule"/> break it (they also read the
/// register file at computed addresses), so they are compared with homes off in both backends, where both follow Wasm's
/// semantics to the letter; the other modules keep it, and are compared with homes on.
/// </para>
/// </summary>
public unsafe class DifferentialTests
{
    private static readonly ValType[] Sig = KwemuLikeModule.Signature;
    /// <summary>Where the tests put the register file (x) and the rest of the guest's state (cpu), and how much memory they compare.</summary>
    private const int X = 1024, Cpu = 8192, Area = 16384;
    private const int Slot = 4, Slot2 = 5, FirstLocal = 4;

    /// <summary>The native compiler's options with every optimization off (to check the plain paths too).</summary>
    private static readonly X64CompilerOptions Plain = X64CompilerOptions.Parse("nohomes,noforward,nomerge,nofuse,nodispatch");

    /// <summary>
    /// A guarded memory and a table: slot 1, r[b] += r[a] + 1 through memory, returning the new r[b] (a and b: the
    /// third and fourth arguments, r at the first); slot 2 returns r[a]; slot 3 traps; slots 4 to 7 return -1.
    /// </summary>
    private static WasmInstance Host()
    {
        Assert.SkipUnless(NativeJit.IsSupported, "the native compiler needs x64 Linux with SSE4.1, SSSE3, POPCNT, LZCNT and BMI1");
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        var b = new WasmModuleBuilder().Memory(2).Table(8);
        int add = b.Function(Sig, I64, c => c
            .Get(0).Get(3).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64)
            .Get(0).Get(3).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load)
            .Get(0).Get(2).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load)
            .Op(Op.I64Add).I64(1).Op(Op.I64Add)
            .Store(Op.I64Store)
            .Get(0).Get(3).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load));
        int read = b.Function(Sig, I64, c => c.Get(0).Get(2).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load));
        int trap = b.Function(Sig, I64, c => c.Unreachable());
        int stub = b.Function(Sig, I64, c => c.I64(-1));
        b.Elements(1, add, read, trap, stub, stub, stub, stub);
        return Instantiate(b, guarded: true);
    }

    private static WasmModule Module(Action<Code, int> body, int locals = 12, params ValType[] extra)
    {
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        int type = b.Type(Sig, I64);
        b.Export("f", b.Function(Sig, I64, c => body(c, type), [.. Enumerable.Repeat(ValType.I64, locals), .. extra]));
        return WasmModule.Parse(b.Build());
    }

    private static void Fill(WasmInstance host, int seed)
    {
        var bytes = new byte[Area];
        new Random(seed).NextBytes(bytes);
        host.Memory.Write(0, bytes);
    }

    private readonly record struct Outcome(long Result, string? Trap, byte[] Memory);

    private static long Enter(WasmInstance host, int slot, long a, long b, long c, long d)
        => ((delegate*<long, long, long, long, long>)host.Table[slot])(a, b, c, d);

    private static Outcome Run(WasmInstance host, int slot, (long A, long B, long C, long D) args)
    {
        long result = 0;
        string? trap = null;
        try
        {
            result = Enter(host, slot, args.A, args.B, args.C, args.D);
        }
        catch (Exception ex) when (WasmTrapException.TryTranslate(ex, out var t))
        {
            trap = t.Message switch
            {
                var m when m.Contains("divide by zero") => "divide by zero",
                var m when m.Contains("overflow") => "overflow",
                var m when m.Contains("conversion") => "conversion",
                var m when m.Contains("unreachable") => "unreachable",
                _ => "indirect call",
            };
        }
        return new(result, trap, host.Memory.GetSpan(0, Area).ToArray());
    }

    /// <summary>Runs the module both ways for every set of arguments and compares (results through <paramref name="normalize"/>).</summary>
    private static void Agree(WasmInstance host, WasmModule module, IEnumerable<(long, long, long, long)> args,
        X64CompilerOptions? options = null, Func<long, long>? normalize = null, int seed = 7, bool homes = true)
    {
        normalize ??= v => v;
        var il = WasmCompiler.CompileLinked(module, host.Compiled, "f", registerHomes: homes);
        il.Prepare();
        var jit = NativeJit.For(host);
        jit.Options = (options ?? X64CompilerOptions.Default) with { RegisterHomes = homes && (options ?? X64CompilerOptions.Default).RegisterHomes };
        NativeModule native;
        try
        {
            native = jit.Compile(module);
        }
        finally
        {
            jit.Options = X64CompilerOptions.Default;
        }
        nint stub = host.Table[Slot];
        try
        {
            foreach (var a in args)
            {
                Fill(host, seed);
                jit.Uninstall(Slot);
                host.Table[Slot] = il.EntryPoint;
                var expected = Run(host, Slot, a);
                Fill(host, seed);
                jit.Install(Slot, native);
                var actual = Run(host, Slot, a);
                Assert.True(expected.Trap == actual.Trap, $"{a}: trap {expected.Trap ?? "none"} with CIL, {actual.Trap ?? "none"} native");
                if (expected.Trap is not null) continue;
                Assert.True(normalize(expected.Result) == normalize(actual.Result), $"{a}: {expected.Result:x} with CIL, {actual.Result:x} native");
                Assert.True(expected.Memory.AsSpan().SequenceEqual(actual.Memory), $"{a}: memory differs at {FirstDifference(expected.Memory, actual.Memory)}");
            }
        }
        finally
        {
            host.Table[Slot] = stub;
            jit.Uninstall(Slot);
        }
    }

    private static int FirstDifference(byte[] a, byte[] b) => a.AsSpan().CommonPrefixLength(b);

    private static IEnumerable<(long, long, long, long)> Args(params long[] values)
    {
        foreach (long a in values)
            foreach (long b in values)
                yield return (a, b, X, Cpu);
    }

    private static readonly long[] Edges =
    [
        0, 1, -1, 2, 7, 31, 32, 33, 63, 64, int.MaxValue, int.MinValue, uint.MaxValue, 0x80000000, long.MaxValue, long.MinValue,
        0x0123456789ABCDEF, unchecked((long)0xFEDCBA9876543210), 0x1_0000_0001, -0x7FFF_FFFF,
    ];

    // ---- kwemu's shapes ----

    [Theory]
    [InlineData(1, 4, 20)]
    [InlineData(2, 8, 40)]
    [InlineData(3, 16, 30)]
    [InlineData(4, 2, 120)]
    [InlineData(5, 12, 60)]
    public void KwemuLikeRegions(int seed, int members, int statements)
    {
        var host = Host();
        var module = WasmModule.Parse(KwemuLikeModule.Build(members, statements, seed).Build());
        long[] jl = [1, 2, 7, 100, 5000];
        var args = Enumerable.Range(0, members + 1).SelectMany(x => jl.Select(j => ((long)x, (long)Cpu, 0L, j))).ToArray();
        Agree(host, module, args, homes: false);
        Agree(host, module, args, Plain, homes: false);
    }

    [Theory]
    [InlineData(1, 4, 20)]
    [InlineData(2, 6, 50)]
    public void ChainedModulesJumpToOneAnother(int seed, int members, int statements)
    {
        // f tail-calls its own slot while x is not zero: native code jumps to its own chained entry
        var host = Host();
        var module = WasmModule.Parse(KwemuLikeModule.Build(members, statements, seed, chainSlot: Slot).Build());
        Agree(host, module, [.. new long[] { 0, 1, 3, 10 }.SelectMany(x => new long[] { 3, 50, 1000 }.Select(j => (x, (long)Cpu, 0L, j)))], homes: false);
    }

    [Fact]
    public void ChainIntoCilCode()
    {
        // Native code in Slot tail-calls Slot2, which holds the module compiled to CIL (the trampoline makes the call)
        var host = Host();
        var module = WasmModule.Parse(KwemuLikeModule.Build(5, 40, seed: 9, chainSlot: Slot2).Build());
        var il = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        il.Prepare();
        var jit = NativeJit.For(host);
        jit.Options = X64CompilerOptions.Default with { RegisterHomes = false };
        var native = jit.Compile(module);
        jit.Options = X64CompilerOptions.Default;
        foreach (long x in new long[] { 1, 4, 9 })
        {
            Fill(host, 3);
            host.Table[Slot] = il.EntryPoint;
            host.Table[Slot2] = il.EntryPoint;
            var expected = Run(host, Slot, (x, Cpu, 0, 500));
            Fill(host, 3);
            jit.Install(Slot, native);
            var actual = Run(host, Slot, (x, Cpu, 0, 500));
            jit.Uninstall(Slot);
            Assert.Null(expected.Trap);
            Assert.Equal(expected.Result, actual.Result);
            Assert.Equal(expected.Memory, actual.Memory);
        }
    }

    // ---- Calls: kwemu's helpers work on the register file through memory ----

    private static Code LoadRegister(Code c, int r) => c.Get(0).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 8 * r).Set(FirstLocal + r);
    private static Code StoreRegister(Code c, int r) => c.Get(0).Op(Op.I32WrapI64).Get(FirstLocal + r).Store(Op.I64Store, offset: 8 * r);
    private static Code CallHelper(Code c, int type, int slot, int a, int b) => c.Get(0).Get(1).I64(a).I64(b).I32(slot).CallIndirect(type);

    [Fact]
    public void CallsSeeAndChangeTheRegisterFile()
    {
        var host = Host();
        var module = Module((c, type) =>
        {
            for (int r = 0; r < 6; r++) LoadRegister(c, r);
            // r1 = r0 + jl; the helper adds r1 + 1 to r2 in memory; r2 is loaded again; r3 = r2 * 3
            c.Get(4).Get(3).Op(Op.I64Add).Set(5);
            StoreRegister(c, 1);
            CallHelper(c, type, 1, 1, 2).Drop();
            LoadRegister(c, 2);
            c.Get(6).I64(3).Op(Op.I64Mul).Set(7);
            c.Get(8).Get(9).Op(Op.I64Xor).Set(8);
            for (int r = 2; r < 5; r++) StoreRegister(c, r);
            c.Get(5).Get(7).Op(Op.I64Xor).Get(8).Op(Op.I64Add);
        });
        Agree(host, module, [(X, Cpu, 0, 0), (X, Cpu, 0, 5), (X, Cpu, 0, -9)]);
        Agree(host, module, [(X, Cpu, 0, 5)], Plain);
    }

    [Fact]
    public void CallsInADispatchLoop()
    {
        // A loop over two members that call helpers and count jl down, as kwemu's regions do
        var host = Host();
        var module = Module((c, type) =>
        {
            for (int r = 0; r < 4; r++) LoadRegister(c, r);
            c.Get(2).I64(1).Op(Op.I64And).Set(10); // the member to start with
            c.Block().Loop().Block().Block();
            c.Get(10).Op(Op.I32WrapI64).BrTable([0, 1], 2);
            c.End();
            // member 0: r0 += helper(add, r1 into r2); next member 1
            c.Get(3).I64(1).Op(Op.I64Sub).Tee(3).Op(Op.I64Eqz).BrIf(2);
            StoreRegister(c, 1);
            c.Get(4);
            CallHelper(c, type, 1, 1, 2);
            c.Op(Op.I64Add).Set(4);
            c.I64(1).Set(10).Br(1);
            c.End();
            // member 1: r1 = r1 * 5 + helper(read r2); next member 0
            c.Get(3).I64(1).Op(Op.I64Sub).Tee(3).Op(Op.I64Eqz).BrIf(1);
            c.Get(5).I64(5).Op(Op.I64Mul);
            CallHelper(c, type, 2, 2, 0);
            c.Op(Op.I64Add).Set(5);
            c.I64(0).Set(10).Br(0);
            c.End().End();
            for (int r = 0; r < 4; r++) StoreRegister(c, r);
            c.Get(4).Get(5).Op(Op.I64Add);
        });
        Agree(host, module, [(X, Cpu, 0, 1), (X, Cpu, 1, 2), (X, Cpu, 0, 17), (X, Cpu, 1, 100)]);
        Agree(host, module, [(X, Cpu, 1, 17)], Plain);
    }

    [Fact]
    public void TrapsInHelpersAndBadIndirectCalls()
    {
        var host = Host();
        // A helper that traps; a call by index (jl), which traps for an empty element (0) and past the table (8 and on)
        var module = Module((c, type) =>
        {
            LoadRegister(c, 0);
            c.Get(4).Get(0).Get(1).I64(0).I64(0).Get(3).Op(Op.I32WrapI64).CallIndirect(type).Op(Op.I64Add);
        });
        Agree(host, module, [(X, Cpu, 0, 0), (X, Cpu, 0, 1), (X, Cpu, 0, 2), (X, Cpu, 0, 3), (X, Cpu, 0, 6), (X, Cpu, 0, 8), (X, Cpu, 0, 1L << 33)]);
    }

    // ---- Integer instructions ----

    public static TheoryData<byte> I64Binary => [.. Enumerable.Range(0x7C, 0x8A - 0x7C + 1).Select(o => (byte)o)];
    public static TheoryData<byte> I32Binary => [.. Enumerable.Range(0x6A, 0x78 - 0x6A + 1).Select(o => (byte)o)];
    public static TheoryData<byte> Comparisons => [.. Enumerable.Range(0x46, 10).Concat(Enumerable.Range(0x51, 10)).Select(o => (byte)o)];

    [Theory]
    [MemberData(nameof(I64Binary))]
    public void I64Operations(byte op)
    {
        var host = Host();
        Agree(host, Module((c, _) => c.Get(0).Get(1).Op(op)), Args(Edges));
        foreach (long k in new long[] { 0, 1, -1, 5, 63, 64, 0xFFFFFFFF, long.MinValue })
        {
            Agree(host, Module((c, _) => c.Get(0).I64(k).Op(op)), Args(Edges));
            Agree(host, Module((c, _) => c.I64(k).Get(0).Op(op)), Args(Edges));
        }
        // Masked to the low half: kwemu's 32-bit operations
        Agree(host, Module((c, _) => c.Get(0).Get(1).Op(op).I64(0xFFFFFFFF).Op(Op.I64And)), Args(Edges));
        Agree(host, Module((c, _) => c.Get(0).I64(13).Op(op).I64(0xFFFFFFFF).Op(Op.I64And)), Args(Edges));
        Agree(host, Module((c, _) => c.Get(0).Get(1).Op(op)), Args(Edges), Plain);
    }

    [Theory]
    [MemberData(nameof(I32Binary))]
    public void I32Operations(byte op)
    {
        var host = Host();
        Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Get(1).Op(Op.I32WrapI64).Op(op).Op(Op.I64ExtendI32U)), Args(Edges));
        Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Get(1).Op(Op.I32WrapI64).Op(op).Op(Op.I64ExtendI32S)), Args(Edges));
        foreach (int k in new[] { 0, 1, -1, 5, 31, 32, int.MinValue })
            Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).I32(k).Op(op).Op(Op.I64ExtendI32U)), Args(Edges));
        // The operands in locals (an i32 local in a register, an i64 one read as its low half)
        Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Set(16).Get(1).Set(4)
            .Get(16).Get(4).Op(Op.I32WrapI64).Op(op).Get(16).Op(op).Op(Op.I64ExtendI32U), extra: [ValType.I32]), Args(Edges));
    }

    [Theory]
    [MemberData(nameof(Comparisons))]
    public void ComparisonsAsValuesBranchesAndSelects(byte op)
    {
        var host = Host();
        bool wide = op >= 0x51;
        Code Operands(Code c, int a, int b) => wide ? c.Get(a).Get(b) : c.Get(a).Op(Op.I32WrapI64).Get(b).Op(Op.I32WrapI64);
        Agree(host, Module((c, _) => Operands(c, 0, 1).Op(op).Op(Op.I64ExtendI32U)), Args(Edges));
        Agree(host, Module((c, _) => Operands(c, 0, 1).Op(op).If(I64).I64(10).Else().I64(20).End()), Args(Edges));
        Agree(host, Module((c, _) => { c.Block(); Operands(c, 0, 1).Op(op).BrIf(0).I64(5).Return().End().I64(6); }), Args(Edges));
        Agree(host, Module((c, _) => { c.Get(2).Get(3); Operands(c, 0, 1).Op(op).Select(); }), Args(Edges));
        Agree(host, Module((c, _) => Operands(c, 0, 1).Op(op).Op(Op.I32Eqz).Op(Op.I64ExtendI32U)), Args(Edges));
    }

    [Fact]
    public void UnaryIntegerOperations()
    {
        var host = Host();
        foreach (byte op in new byte[] { Op.I64Clz, Op.I64Ctz, Op.I64Popcnt, Op.I64Extend32S, 0xC2, 0xC3, Op.I64Eqz })
            Agree(host, Module((c, _) =>
            {
                c.Get(0).Op(op);
                if (op == Op.I64Eqz) c.Op(Op.I64ExtendI32U);
            }), Args(Edges));
        foreach (byte op in new byte[] { Op.I32Clz, Op.I32Ctz, Op.I32Popcnt, Op.I32Extend8S, Op.I32Extend16S, Op.I32Eqz })
            Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Op(op).Op(Op.I64ExtendI32U)), Args(Edges));
        Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Op(Op.I64ExtendI32S)), Args(Edges));
    }

    [Fact]
    public void MemoryAccessesOfEverySize()
    {
        var host = Host();
        byte[] loads = [0x28, 0x29, 0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35];
        foreach (byte op in loads)
        {
            bool i32 = op is >= 0x28 and <= 0x2F && op != 0x29;
            Agree(host, Module((c, _) =>
            {
                c.Get(0).I64(4095).Op(Op.I64And).Op(Op.I32WrapI64).Load(op, offset: 1000);
                if (i32) c.Op(Op.I64ExtendI32U);
            }), Args(Edges));
        }
        byte[] stores = [0x36, 0x37, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E];
        foreach (byte op in stores)
        {
            bool i32 = op is 0x36 or 0x3A or 0x3B;
            Agree(host, Module((c, _) =>
            {
                c.Get(0).I64(4095).Op(Op.I64And).Op(Op.I32WrapI64).Get(1);
                if (i32) c.Op(Op.I32WrapI64);
                c.Store(op, offset: 3000).I64(0);
            }), Args(Edges));
        }
    }

    // ---- Floating point (bits in and out through reinterpretations; NaNs compare as NaNs) ----

    private static readonly double[] Doubles =
    [
        0.0, -0.0, 1.0, -1.0, 0.5, -0.5, 1.5, 2.5, -2.5, 1e300, -1e300, double.PositiveInfinity, double.NegativeInfinity, double.NaN,
        2147483648.0, -2147483648.0, 2147483647.5, -2147483648.5, 4294967296.0, 9223372036854775808.0, -9223372036854775808.0,
        18446744073709551616.0, double.Epsilon, 123456.789,
    ];

    private static long[] DoubleBits => [.. Doubles.Select(BitConverter.DoubleToInt64Bits)];
    private static long[] FloatBits => [.. Doubles.Select(d => (long)(uint)BitConverter.SingleToInt32Bits((float)d))];

    private static long CanonicalF64(long bits) => double.IsNaN(BitConverter.Int64BitsToDouble(bits)) ? 0x7FF8000000000000 : bits;
    private static long CanonicalF32(long bits) => float.IsNaN(BitConverter.Int32BitsToSingle((int)bits)) ? 0x7FC00000 : (uint)bits;

    [Fact]
    public void F64Operations()
    {
        var host = Host();
        for (byte op = 0x99; op <= 0xA6; op++)
        {
            byte o = op;
            bool unary = op <= 0x9F;
            Agree(host, Module((c, _) =>
            {
                c.Get(0).Op(Op.F64ReinterpretI64);
                if (!unary) c.Get(1).Op(Op.F64ReinterpretI64);
                c.Op(o).Op(0xBD);
            }), Args(DoubleBits), normalize: CanonicalF64);
        }
        for (byte op = 0x61; op <= 0x66; op++)
        {
            byte o = op;
            Agree(host, Module((c, _) => c.Get(0).Op(Op.F64ReinterpretI64).Get(1).Op(Op.F64ReinterpretI64).Op(o).Op(Op.I64ExtendI32U)), Args(DoubleBits));
            Agree(host, Module((c, _) => c.Get(0).Op(Op.F64ReinterpretI64).Get(1).Op(Op.F64ReinterpretI64).Op(o).If(I64).I64(1).Else().I64(2).End()), Args(DoubleBits));
        }
        // select of floats, a float constant, and locals of type f64
        Agree(host, Module((c, _) => c.Get(0).Op(Op.F64ReinterpretI64).F64(-3.25).Get(1).Op(Op.I32WrapI64).Select().Tee(16).Get(16).Op(Op.F64Add).Op(0xBD),
            extra: [ValType.F64]), Args(DoubleBits), normalize: CanonicalF64);
    }

    [Fact]
    public void F32Operations()
    {
        var host = Host();
        for (byte op = 0x8B; op <= 0x98; op++)
        {
            byte o = op;
            bool unary = op <= 0x91;
            Agree(host, Module((c, _) =>
            {
                c.Get(0).Op(Op.I32WrapI64).Op(0xBE);
                if (!unary) c.Get(1).Op(Op.I32WrapI64).Op(0xBE);
                c.Op(o).Op(Op.I32ReinterpretF32).Op(Op.I64ExtendI32U);
            }), Args(FloatBits), normalize: CanonicalF32);
        }
        for (byte op = 0x5B; op <= 0x60; op++)
        {
            byte o = op;
            Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Op(0xBE).Get(1).Op(Op.I32WrapI64).Op(0xBE).Op(o).Op(Op.I64ExtendI32U)), Args(FloatBits));
        }
    }

    [Fact]
    public void Conversions()
    {
        var host = Host();
        // Truncations that trap (the unsigned ones to i64 are not compiled natively)
        foreach (byte op in new byte[] { 0xAA, 0xAB, 0xB0 })
            Agree(host, Module((c, _) => { c.Get(0).Op(Op.F64ReinterpretI64).Op(op); if (op != 0xB0) c.Op(Op.I64ExtendI32U); }), Args(DoubleBits));
        foreach (byte op in new byte[] { 0xA8, 0xA9, 0xAE })
            Agree(host, Module((c, _) => { c.Get(0).Op(Op.I32WrapI64).Op(0xBE).Op(op); if (op != 0xAE) c.Op(Op.I64ExtendI32U); }), Args(FloatBits));
        // From integers
        foreach (byte op in new byte[] { 0xB7, 0xB8 })
            Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Op(op).Op(0xBD)), Args(Edges), normalize: CanonicalF64);
        foreach (byte op in new byte[] { 0xB9, 0xBA })
            Agree(host, Module((c, _) => c.Get(0).Op(op).Op(0xBD)), Args(Edges), normalize: CanonicalF64);
        foreach (byte op in new byte[] { 0xB2, 0xB3 })
            Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Op(op).Op(Op.I32ReinterpretF32).Op(Op.I64ExtendI32U)), Args(Edges), normalize: CanonicalF32);
        foreach (byte op in new byte[] { 0xB4, 0xB5 })
            Agree(host, Module((c, _) => c.Get(0).Op(op).Op(Op.I32ReinterpretF32).Op(Op.I64ExtendI32U)), Args(Edges), normalize: CanonicalF32);
        // Between the two widths
        Agree(host, Module((c, _) => c.Get(0).Op(Op.F64ReinterpretI64).Op(Op.F32DemoteF64).Op(Op.I32ReinterpretF32).Op(Op.I64ExtendI32U)), Args(DoubleBits), normalize: CanonicalF32);
        Agree(host, Module((c, _) => c.Get(0).Op(Op.I32WrapI64).Op(0xBE).Op(Op.F64PromoteF32).Op(0xBD)), Args(FloatBits), normalize: CanonicalF64);
        // Reinterpretations of locals in registers and in memory
        Agree(host, Module((c, _) => c.Get(0).Set(4).Get(4).Op(Op.F64ReinterpretI64).F64(1.0).Op(Op.F64Add).Op(0xBD)), Args(DoubleBits), normalize: CanonicalF64);
    }

    // ---- SIMD (the instructions kwemu emits), on memory at unaligned addresses ----

    private static Code V128(Code c, int sub, int offset)
    {
        c.Simd(sub).U32(0).U32((uint)offset);
        return c;
    }

    private static Code Lane(Code c, int sub, int lane)
    {
        c.Simd(sub).Byte((byte)lane);
        return c;
    }

    /// <summary>A vector at x + 3 + offset (unaligned).</summary>
    private static Code LoadV(Code c, int offset) => V128(c.Get(0).Op(Op.I32WrapI64), 0x00, 3 + offset);

    private static Code StoreResult(Code c, Action<Code> value)
    {
        c.Get(0).Op(Op.I32WrapI64);
        value(c);
        V128(c, 0x0B, 1024 + 5);
        return c.I64(0);
    }

    [Fact]
    public void SimdInstructions()
    {
        Assert.SkipUnless(System.Runtime.Intrinsics.X86.Fma.IsSupported, "relaxed_madd is fused: FMA");
        var host = Host();
        (long, long, long, long)[] args = [.. Enumerable.Range(0, 6).Select(i => ((long)X + 97 * i, (long)i * 0x0123456789ABCDEF, 0L, 0L))];
        foreach (int sub in new[] { 0xCE, 0xD1, 0x37, 0xB9, 0x4E, 0x4F, 0x50, 0x51, 0x0E })
            Agree(host, Module((c, _) => StoreResult(c, v => LoadV(LoadV(v, 0), 16).Simd(sub))), args);
        Agree(host, Module((c, _) => StoreResult(c, v => LoadV(v, 0).Simd(0x4D))), args);
        // shuffles: of both operands, of one only
        var rng = new Random(5);
        for (int k = 0; k < 4; k++)
        {
            var lanes = Enumerable.Range(0, 16).Select(_ => (byte)rng.Next(k == 3 ? 16 : 32)).ToArray();
            Agree(host, Module((c, _) => StoreResult(c, v => LoadV(LoadV(v, 0), 16).Simd(0x0D).Data(lanes))), args);
        }
        // lanes and splats from and to integers
        Agree(host, Module((c, _) => StoreResult(c, v => v.Get(1).Simd(0x12))), args);
        Agree(host, Module((c, _) => StoreResult(c, v => Lane(LoadV(v, 0).Get(1), 0x1E, 1))), args);
        Agree(host, Module((c, _) => StoreResult(c, v => Lane(LoadV(v, 0).Get(1), 0x1E, 0))), args);
        Agree(host, Module((c, _) => Lane(LoadV(c, 0), 0x1D, 1)), args);
        Agree(host, Module((c, _) =>
        {
            LoadV(c, 0).Set(16);
            Lane(c.Get(16), 0x1D, 0);
            Lane(c.Get(16), 0x1D, 1);
            c.Op(Op.I64Xor);
        }, extra: [ValType.V128]), args);
        // loads of a half or a quarter, a constant
        Agree(host, Module((c, _) => StoreResult(c, v => V128(v.Get(0).Op(Op.I32WrapI64), 0x5D, 7))), args);
        Agree(host, Module((c, _) => StoreResult(c, v => V128(v.Get(0).Op(Op.I32WrapI64), 0x5C, 9))), args);
        Agree(host, Module((c, _) => StoreResult(c, v => LoadV(v, 0).Simd(0x0C).Data([.. Enumerable.Range(1, 16).Select(i => (byte)(i * 17))]).Simd(0x51))), args);
        // the fused multiply-add of FMADD
        Agree(host, Module((c, _) => StoreResult(c, v => LoadV(LoadV(LoadV(v, 0), 16), 32).Simd(0x107))), args);
    }

    // ---- What the native compiler leaves to the CIL backend ----

    [Fact]
    public void ModulesItDoesNotHandleAreRefused()
    {
        var host = Host();
        var jit = NativeJit.For(host);
        // a function of another type, a direct call, an instruction it has no code for
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        b.Export("f", b.Function(I64I64, I64, c => c.Get(0)));
        Assert.Throws<NotSupportedException>(() => jit.Compile(WasmModule.Parse(b.Build())));
        Assert.Throws<NotSupportedException>(() => jit.Compile(Module((c, _) => c.Get(0).Op(Op.F64ReinterpretI64).Op(Op.I64TruncF64U))));
        Assert.Throws<NotSupportedException>(() => jit.Compile(Module((c, _) => Lane(LoadV(LoadV(c, 0), 16).Simd(0xAE), 0x1D, 0))));
    }

    [Fact]
    public void CompilesADumpedCorpus()
    {
        // NUNKERNEL_JIT_CORPUS: a directory of modules kwemu handed over (NUNKERNEL_JIT_DUMP), compiled one by one
        string? corpus = Environment.GetEnvironmentVariable("NUNKERNEL_JIT_CORPUS");
        Assert.SkipWhen(corpus is null, "NUNKERNEL_JIT_CORPUS is not set");
        var host = Host();
        var jit = NativeJit.For(host);
        int compiled = 0;
        foreach (var file in Directory.EnumerateFiles(corpus!, "*.wasm"))
        {
            try
            {
                jit.Compile(WasmModule.Parse(File.ReadAllBytes(file)));
                compiled++;
            }
            catch (NotSupportedException)
            {
            }
        }
        Assert.True(compiled > 0);
    }
}
