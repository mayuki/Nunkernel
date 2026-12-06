using System.Runtime.Intrinsics;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// v128 values in the compiler's machinery: control flow, locals of split regions, bounds checks, address bases and
/// registers that stay in memory (the instructions themselves: <see cref="SimdConformanceTests"/>).
/// </summary>
public class SimdCompilerTests
{
    private const int V128Load = 0x00, V128Store = 0x0B, V128Const = 0x0C, I32x4ExtractLane = 0x1B, I32x4Add = 0xAE, I64x2ExtractLane = 0x1D;
    private const int V128Load64Zero = 0x5D;

    private static Code Const(Code c, int a, int b, int d, int e)
    {
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), a);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), b);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), d);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), e);
        return c.Simd(V128Const).Data(bytes);
    }

    private static Code Lane(Code c, int lane) => c.Simd(I32x4ExtractLane).Data([(byte)lane]);

    /// <summary>
    /// Blocks and branches that carry v128s: a block's result, br_if with operands to drop below it, select, a
    /// local; compiled whole and with every region split off.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VectorsFlowThroughBlocksBranchesAndSelect(bool split)
    {
        var b = new WasmModuleBuilder();
        // f(n): v = (n, 2n, 3n, 4n) built in a loop; block (result v128) { extra i32; v; br_if 0 when n odd ... }
        b.Export("f", b.Function(I32, I32, c =>
        {
            Const(c, 0, 0, 0, 0).Set(1);
            c.Block().Loop()
                .Get(2).Get(0).Op(0x4E).BrIf(1) // i32.ge_s
                .Get(1);
            Const(c, 1, 2, 3, 4).Simd(I32x4Add).Set(1);
            c.Get(2).I32(1).Op(Op.I32Add).Set(2).Br(0)
             .End().End();
            // A block whose result is a v128, left by a br_if that drops an i32 below it; or, not taken, + 100
            c.Block(ValType.V128).I32(99).Get(1).Get(0).I32(1).Op(Op.I32And).BrIf(0);
            Const(c, 100, 100, 100, 100).Simd(I32x4Add).Set(3).Drop().Get(3);
            c.End();
            // select: it when n >= 5, else a constant
            Const(c, -1, -1, -1, -1).Get(0).I32(5).Op(0x4E).Select(); // i32.ge_s
            Lane(c, 3);
        }, ValType.V128, ValType.I32, ValType.V128));
        var module = WasmModule.Parse(b.Build());
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.SimdFlow{(split ? "Split" : "")}",
            Collectible = true,
            SplitFunctions = split ? Forced : null,
        });
        var f = WasmInstance.Instantiate(compiled, new WasmImports()).GetFunction<Func<int, int>>("f");
        Assert.Equal(-1, f(3));       // n < 5: the constant
        Assert.Equal(4 * 7, f(7));    // odd: the loop's vector as the branch left it
        Assert.Equal(4 * 8 + 100, f(8));
    }

    [Fact]
    public void VectorAccessesAreBoundsChecked()
    {
        RequireBoundsChecks();
        var b = new WasmModuleBuilder().Memory(1);
        b.Export("load", b.Function(I32, I32, c => Lane(c.Get(0).Simd(V128Load).Data([0, 0]), 3)));
        b.Export("store", b.Function(I32, None, c => Const(c.Get(0), 1, 2, 3, 4).Simd(V128Store).Data([0, 0])));
        b.Export("load64", b.Function(I32, I64, c => c.Get(0).Simd(V128Load64Zero).Data([0, 0]).Simd(I64x2ExtractLane).Data([0])));
        var instance = Instantiate(b, guarded: false);
        var load = instance.GetFunction<Func<int, int>>("load");
        var store = instance.GetFunction<Action<int>>("store");
        var load64 = instance.GetFunction<Func<int, long>>("load64");
        const int size = 65536;
        store(size - 16);
        Assert.Equal(4, load(size - 16));
        Assert.Equal(0x0000_0004_0000_0003, load64(size - 8));
        AssertTrap(() => load(size - 15), "out of bounds");
        AssertTrap(() => store(size - 1), "out of bounds");
        AssertTrap(() => load64(size - 7), "out of bounds");
        AssertTrap(() => load(-16), "out of bounds");
    }

    // ---- Linked modules: address bases and registers in memory ----

    private const int X = 1024, Cpu = 4096, FirstLocal = 4;

    private static WasmInstance Host()
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        return Instantiate(new WasmModuleBuilder().Memory(1).Table(4), guarded: true);
    }

    private static WasmModule Module(Action<Code> body)
    {
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        b.Export("f", b.Function(KwemuLikeModule.Signature, I64, body, [.. Enumerable.Repeat(ValType.I64, 4), ValType.V128]));
        return WasmModule.Parse(b.Build());
    }

    private static (long Result, byte[] Memory) Run(WasmInstance host, LinkedModule module, int seed)
    {
        var bytes = new byte[256];
        new Random(seed).NextBytes(bytes);
        host.Memory.Write(X, bytes);
        long result = module.Function.CreateDelegate<Func<long, long, long, long, long>>()(X, Cpu, 0, 0);
        return (result, host.Memory.GetSpan(X, 256).ToArray());
    }

    private static Code LoadRegister(Code c, int r) => c.Get(0).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 8 * r).Set(FirstLocal + r);

    /// <summary>
    /// Vector loads and stores through x, kwemu's register file (the guest's vector registers): addressed through
    /// x's address base like the scalar ones, and a vector store over the home of a register held in a local keeps
    /// that register out of memory (its home is not its own).
    /// </summary>
    [Fact]
    public void VectorAccessesThroughTheRegisterFileUseItsAddressBase()
    {
        var host = Host();
        // r0 and r1 loaded; v = load(x + 64) + load(x + 80), stored over r0 and r1's homes (x + 0); result r0 + r1
        var module = Module(c =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(0).Op(Op.I32WrapI64).Simd(V128Load).Data([0, 64])
             .Get(0).Op(Op.I32WrapI64).Simd(V128Load).Data([0, 80])
             .Simd(I32x4Add).Set(8);
            c.Get(0).Op(Op.I32WrapI64).Get(8).Simd(V128Store).Data([0, 0]);
            c.Get(4).Get(5).Op(Op.I64Add);
        });
        var plain = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        var homes = WasmCompiler.CompileLinked(module, host.Compiled, "f", registerHomes: true);
        Assert.Equal(0, homes.RegistersInMemory);
        var expected = Run(host, plain, 3);
        Assert.Equal(expected, Run(host, homes, 3), (a, b) => a.Result == b.Result && a.Memory.AsSpan().SequenceEqual(b.Memory));

        // And what it computes
        var bytes = new byte[256];
        new Random(3).NextBytes(bytes);
        var r = BitConverter.ToInt64(bytes, 0) + BitConverter.ToInt64(bytes, 8);
        Assert.Equal(r, expected.Result);
        var sum = Vector128.Create(bytes.AsSpan(64, 16)).AsUInt32() + Vector128.Create(bytes.AsSpan(80, 16)).AsUInt32();
        var sumBytes = new byte[16];
        sum.AsByte().CopyTo(sumBytes);
        Assert.Equal(sumBytes, expected.Memory.AsSpan(0, 16).ToArray());
    }

    /// <summary>
    /// The instructions a kernel's crypto and compression code is made of are calls of Vector128's own APIs: a helper
    /// stays a call in a method with as many locals as kwemu's large modules have.
    /// </summary>
    [Fact]
    public void FrequentInstructionsAreVectorApis()
    {
        string[] frequent =
        [
            "v128.load", "v128.store", "v128.const", "i8x16.shuffle", "v128.and", "v128.or", "v128.xor", "v128.not", "v128.andnot",
            "v128.bitselect", "v128.any_true", "i8x16.splat", "i32x4.splat", "i64x2.splat",
            "i8x16.extract_lane_u", "i32x4.extract_lane", "i64x2.extract_lane", "i32x4.replace_lane", "i64x2.replace_lane",
            "i8x16.add", "i32x4.add", "i64x2.add", "i32x4.sub", "i32x4.mul", "i32x4.shl", "i32x4.shr_u", "i32x4.shr_s",
            "i64x2.shl", "i64x2.shr_u", "i16x8.shl", "i8x16.eq", "i32x4.eq", "i8x16.all_true", "i8x16.bitmask",
            "v128.load32_zero", "v128.load64_zero", "v128.load8x8_u", "v128.load32_splat", "v128.load32_lane", "v128.store64_lane",
            "i16x8.extend_low_i8x16_u", "i8x16.min_u", "i8x16.add_sat_u", "i8x16.narrow_i16x8_s", "f32x4.abs", "f32x4.neg",
        ];
        var indirect = frequent.Where(name => !SimdInstructions.IsDirect(Enumerable.Range(0, SimdInstructions.Count).First(s => SimdInstructions.GetName(s) == name))).ToArray();
        Assert.Empty(indirect);
    }
}
