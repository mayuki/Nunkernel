using System.Buffers.Binary;
using System.IO.Compression;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// Every SIMD instruction against V8's results. <c>Simd/simd-cases.bin.gz</c> holds a module with a function per
/// instruction (and per lane index, shuffle, constant and memory offset), the inputs, and what each function leaves in
/// memory for each input when V8 (Node.js) runs it. The module and the inputs come from <see cref="Generate"/>; the
/// results from <c>Simd/simd-expected.mjs</c>. To make them again:
/// <code>
/// NUNKERNEL_SIMD_GENERATE=tests/Nunkernel.Runtime.Test/Simd/simd-cases.input dotnet test ... --filter-method *Generate
/// node tests/Nunkernel.Runtime.Test/Simd/simd-expected.mjs tests/Nunkernel.Runtime.Test/Simd/simd-cases.input tests/Nunkernel.Runtime.Test/Simd/simd-cases.bin.gz
/// </code>
/// </summary>
/// <remarks>
/// A function reads its operands from memory (v128s at 0, 16 and 32, a scalar at 48, the address of a load or
/// store at 64), and stores its result at 128, or stores into 384–415. The relaxed instructions get operands within
/// the range where their result is deterministic (the function narrows them first), since V8 picks other results
/// than this compiler outside it. A NaN that an arithmetic instruction returns may be any NaN.
/// </remarks>
public class SimdConformanceTests
{
    private const int InputSize = 512, ResultAt = 128, StoreAt = 384, LoadAt = 256, Cases = 32;
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Simd", "simd-cases.bin.gz");

    /// <summary>What a function's results are compared as.</summary>
    private enum Compare : byte { Exact, F32, F64 }

    private sealed record Function(int Sub, Compare Compare, bool Stores, string Name);

    private sealed record Fixture(byte[] Module, Function[] Functions, byte[][] Inputs, byte[][][] Expected);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    public void MatchesV8(bool guarded, bool split, bool manyLocals = false)
    {
        Assert.SkipWhen(guarded && !LinearMemory.IsGuardSupported, "no guarded memory here");
        var fixture = ReadFixture();
        // With more locals than the JIT tracks, as kwemu's large modules have: it inlines nothing into such a method
        var module = WasmModule.Parse(manyLocals ? WithExtraLocals(fixture.Module, 1100) : fixture.Module);
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Simd{(guarded ? "G" : "")}{(split ? "S" : "")}{(manyLocals ? "L" : "")}",
            Collectible = true,
            GuardedMemory = guarded,
            SplitFunctions = split ? TestModule.Forced : null,
        });
        var instance = WasmInstance.Instantiate(compiled, new WasmImports());
        var failures = new List<string>();
        for (int f = 0; f < fixture.Functions.Length; f++)
        {
            var fn = fixture.Functions[f];
            var call = instance.GetFunction<Action>($"f{f}");
            for (int c = 0; c < fixture.Inputs.Length; c++)
            {
                instance.Memory.Write(0UL, fixture.Inputs[c]);
                call();
                var expected = fixture.Expected[f][c];
                var actual = instance.Memory.GetSpan((ulong)(fn.Stores ? StoreAt : ResultAt), expected.Length);
                if (!Matches(expected, actual, fn.Compare))
                {
                    failures.Add($"f{f} {fn.Name} case {c}: expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(actual)}"
                        + $" (operands {Convert.ToHexString(fixture.Inputs[c].AsSpan(0, 72))})");
                    break;
                }
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {fixture.Functions.Length} functions differ:\n{string.Join("\n", failures)}");
    }

    [Fact]
    public void CoversEverySimdInstruction()
    {
        var covered = ReadFixture().Functions.Select(f => f.Sub).ToHashSet();
        var missing = Enumerable.Range(0, SimdInstructions.Count).Where(s => SimdInstructions.GetName(s) is not null && !covered.Contains(s))
            .Select(s => SimdInstructions.GetName(s)).ToList();
        Assert.Empty(missing);
    }

    private static bool Matches(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, Compare compare)
    {
        if (expected.SequenceEqual(actual)) return true;
        int lane = compare switch { Compare.F32 => 4, Compare.F64 => 8, _ => 0 };
        if (lane == 0) return false;
        for (int i = 0; i < expected.Length; i += lane)
        {
            var e = expected.Slice(i, lane);
            var a = actual.Slice(i, lane);
            if (e.SequenceEqual(a)) continue;
            bool bothNaN = lane == 4
                ? float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(e)) && float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(a))
                : double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(e)) && double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(a));
            if (!bothNaN) return false;
        }
        return true;
    }

    /// <summary><paramref name="module"/> with <paramref name="count"/> more i64 locals in every function.</summary>
    private static byte[] WithExtraLocals(byte[] module, int count)
    {
        static uint Leb(byte[] b, ref int p)
        {
            uint v = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte x = b[p++];
                v |= (uint)(x & 0x7F) << shift;
                if (x < 0x80) return v;
            }
        }
        static void WriteLeb(List<byte> o, uint v)
        {
            do
            {
                byte x = (byte)(v & 0x7F);
                v >>= 7;
                o.Add(v != 0 ? (byte)(x | 0x80) : x);
            } while (v != 0);
        }
        var output = new List<byte>(module.AsSpan(0, 8).ToArray());
        for (int p = 8; p < module.Length;)
        {
            byte id = module[p++];
            int size = (int)Leb(module, ref p), end = p + size;
            if (id != 10)
            {
                output.Add(id);
                WriteLeb(output, (uint)size);
                output.AddRange(module.AsSpan(p, size).ToArray());
                p = end;
                continue;
            }
            var code = new List<byte>();
            uint bodies = Leb(module, ref p);
            WriteLeb(code, bodies);
            for (uint i = 0; i < bodies; i++)
            {
                int bodySize = (int)Leb(module, ref p), bodyEnd = p + bodySize;
                // The extra locals after the function's own, whose indices stay
                // (the case functions take no parameters), each read once so that the compiler declares it
                var body = new List<byte>();
                uint groups = Leb(module, ref p), own = 0;
                WriteLeb(body, groups + 1);
                for (uint g = 0; g < groups; g++)
                {
                    uint n = Leb(module, ref p);
                    own += n;
                    WriteLeb(body, n);
                    body.Add(module[p++]);
                }
                WriteLeb(body, (uint)count);
                body.Add((byte)ValType.I64);
                for (uint l = 0; l < count; l++)
                {
                    body.Add(0x20); // local.get
                    WriteLeb(body, own + l);
                    body.Add(0x1A); // drop
                }
                body.AddRange(module.AsSpan(p, bodyEnd - p).ToArray());
                WriteLeb(code, (uint)body.Count);
                code.AddRange(body);
                p = bodyEnd;
            }
            output.Add(id);
            WriteLeb(output, (uint)code.Count);
            output.AddRange(code);
            p = end;
        }
        return [.. output];
    }

    private static Fixture ReadFixture()
    {
        using var file = File.OpenRead(FixturePath);
        using var gz = new GZipStream(file, CompressionMode.Decompress);
        using var r = new BinaryReader(gz);
        if (new string(r.ReadChars(8)) != "NKSIMD01") throw new InvalidDataException("not a SIMD case file");
        var module = r.ReadBytes(r.ReadInt32());
        var functions = new Function[r.ReadInt32()];
        for (int f = 0; f < functions.Length; f++)
        {
            int sub = r.ReadUInt16();
            var compare = (Compare)r.ReadByte();
            bool stores = r.ReadByte() != 0;
            functions[f] = new Function(sub, compare, stores, SimdInstructions.GetName(sub) ?? $"0x{sub:x}");
        }
        var inputs = new byte[r.ReadInt32()][];
        int size = r.ReadInt32();
        for (int c = 0; c < inputs.Length; c++) inputs[c] = r.ReadBytes(size);
        var expected = new byte[functions.Length][][];
        for (int f = 0; f < functions.Length; f++)
        {
            expected[f] = new byte[inputs.Length][];
            int length = functions[f].Stores ? 32 : 16;
            for (int c = 0; c < inputs.Length; c++) expected[f][c] = r.ReadBytes(length);
        }
        return new Fixture(module, functions, inputs, expected);
    }

    // ---- Generating the module and the inputs ----

    /// <summary>Writes the module and the inputs (the case file without the results) to NUNKERNEL_SIMD_GENERATE.</summary>
    [Fact]
    public void Generate()
    {
        string? path = Environment.GetEnvironmentVariable("NUNKERNEL_SIMD_GENERATE");
        Assert.SkipWhen(path is null, "set NUNKERNEL_SIMD_GENERATE to write the SIMD case inputs");
        var rng = new Random(20261205);
        var b = new WasmModuleBuilder().Memory(1).ExportMemory("memory");
        var functions = new List<Function>();
        foreach (int sub in Enumerable.Range(0, SimdInstructions.Count)) // one variable per instruction, for the bodies' closures
        {
            string? name = SimdInstructions.GetName(sub);
            if (name is null) continue;
            var imm = SimdInstructions.GetImmediate(sub);
            var compare = CompareOf(name);
            bool stores = sub is 0x0B or (>= 0x58 and <= 0x5B);
            // The variants of the immediates: lanes, memory offsets, shuffles and constants
            var variants = new List<Action<Code>>();
            switch (imm)
            {
                case SimdImmediate.None: variants.Add(_ => { }); break;
                case SimdImmediate.Lane:
                    for (int lane = 0; lane < SimdInstructions.LaneCount(sub); lane++) { byte l = (byte)lane; variants.Add(c => c.Byte(l)); }
                    break;
                case SimdImmediate.Memory:
                    foreach (int offset in new[] { 0, 5 }) variants.Add(c => c.U32(0).U32((uint)offset));
                    break;
                case SimdImmediate.MemoryLane:
                    for (int lane = 0; lane < SimdInstructions.LaneCount(sub); lane++) { byte l = (byte)lane; variants.Add(c => c.U32(0).U32(3).Byte(l)); }
                    break;
                case SimdImmediate.Bytes16:
                    for (int v = 0; v < 4; v++)
                    {
                        var bytes = new byte[16];
                        if (sub == 0x0D)
                        {
                            for (int i = 0; i < 16; i++) bytes[i] = (byte)(v == 0 ? i : v == 1 ? 31 - i : rng.Next(32));
                        }
                        else
                        {
                            rng.NextBytes(bytes);
                            if (v == 0) BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x7FA00001); // a signaling NaN stays itself
                        }
                        variants.Add(c => c.Raw(bytes));
                    }
                    break;
            }
            foreach (var immediates in variants)
            {
                var (ps, rs) = SimdInstructions.GetSignature(sub);
                b.Export($"f{functions.Count}", b.Function([], [], c =>
                {
                    if (!stores) c.I32(ResultAt);
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (i == 0 && imm is SimdImmediate.Memory or SimdImmediate.MemoryLane)
                        {
                            // The address: the case's byte at 64 (0–15) past the loads' or the stores' area
                            c.I32(64).Load(0x28).I32(15).Op(Op.I32And).I32(stores ? StoreAt : LoadAt).Op(Op.I32Add);
                            continue;
                        }
                        int vectors = ps.Take(i).Count(p => p == ValType.V128);
                        switch (ps[i])
                        {
                            case ValType.V128: c.I32(16 * vectors).Simd(0x00).U32(0).U32(0); break;
                            case ValType.I32: c.I32(48).Load(0x28); break;
                            case ValType.I64: c.I32(48).Load(0x29); break;
                            case ValType.F32: c.I32(48).Load(0x2A); break;
                            case ValType.F64: c.I32(48).Load(0x2B); break;
                        }
                        if (ps[i] == ValType.V128) Narrow(c, sub, vectors);
                    }
                    c.Simd(sub);
                    immediates(c);
                    if (!stores)
                    {
                        switch (rs[0])
                        {
                            case ValType.V128: c.Simd(0x0B).U32(0).U32(0); break;
                            case ValType.I32: c.Store(0x36); break;
                            case ValType.I64: c.Store(0x37); break;
                            case ValType.F32: c.Store(0x38); break;
                            case ValType.F64: c.Store(0x39); break;
                        }
                    }
                }, ValType.V128));
                functions.Add(new Function(sub, compare, stores, name));
            }
        }

        var inputs = Enumerable.Range(0, Cases).Select(c => Input(rng, c)).ToList();
        using var file = File.Create(path!);
        using var w = new BinaryWriter(file);
        w.Write("NKSIMD01".ToCharArray());
        var module = b.Build();
        w.Write(module.Length);
        w.Write(module);
        w.Write(functions.Count);
        foreach (var f in functions)
        {
            w.Write((ushort)f.Sub);
            w.Write((byte)f.Compare);
            w.Write((byte)(f.Stores ? 1 : 0));
        }
        w.Write(inputs.Count);
        w.Write(InputSize);
        foreach (var input in inputs) w.Write(input);
    }

    /// <summary>
    /// Floating-point results that may be any NaN where V8's is one; abs, neg, the pseudo-min and -max, splats and
    /// lane accesses move bits and must match exactly.
    /// </summary>
    private static Compare CompareOf(string name)
    {
        string[] exact = [".abs", ".neg", "pmin", "pmax", "splat", "_lane", "laneselect"];
        if (exact.Any(name.Contains)) return Compare.Exact;
        if (name[(name.IndexOf('.') + 1)..] is "eq" or "ne" or "lt" or "gt" or "le" or "ge") return Compare.Exact;
        return name.StartsWith("f32x4.") ? Compare.F32 : name.StartsWith("f64x2.") ? Compare.F64 : Compare.Exact;
    }

    /// <summary>
    /// Narrows the v128 operand on the stack (the <paramref name="index"/>-th of the instruction's) of a relaxed
    /// instruction to the range where its result is deterministic.
    /// </summary>
    private static void Narrow(Code c, int sub, int index)
    {
        switch (sub)
        {
            case 0x100 when index == 1: // relaxed_swizzle: indices below 16 or with the top bit set
                c.Simd(0x0C).Data(Enumerable.Repeat((byte)0x8F, 16).ToArray()).Simd(0x4E);
                break;
            case 0x101 or 0x102: // relaxed_trunc_f32x4: in range, no NaN
                NoNaN(c, 0x13, 0x41, BitConverter.SingleToInt32Bits(1.5f));
                c.Simd(0x0C).Data(Splat4(BitConverter.SingleToInt32Bits(sub == 0x101 ? -2147483520f : 0f))).Simd(0xEB); // pmax
                c.Simd(0x0C).Data(Splat4(BitConverter.SingleToInt32Bits(sub == 0x101 ? 2147483520f : 4294967040f))).Simd(0xEA); // pmin
                break;
            case 0x103 or 0x104: // relaxed_trunc_f64x2: in range, no NaN
                NoNaN(c, 0x14, 0x47, BitConverter.DoubleToInt64Bits(1.5));
                c.Simd(0x0C).Data(Splat8(BitConverter.DoubleToInt64Bits(sub == 0x103 ? -2147483648.0 : 0.0))).Simd(0xF7);
                c.Simd(0x0C).Data(Splat8(BitConverter.DoubleToInt64Bits(sub == 0x103 ? 2147483647.0 : 4294967295.0))).Simd(0xF6);
                break;
            case >= 0x109 and <= 0x10C when index == 2: // relaxed_laneselect: masks of whole lanes
                c.Simd(0x0C).Data(new byte[16]).Simd(sub switch { 0x109 => 0x25, 0x10A => 0x2F, 0x10B => 0x39, _ => 0xD8 }); // lt_s 0
                break;
            case 0x10D or 0x10E: // relaxed_min/max on f32: no NaN, no -0
                NoNaN(c, 0x13, 0x41, BitConverter.SingleToInt32Bits(1.5f));
                c.Simd(0x0C).Data(new byte[16]).Simd(0xE4); // + 0: -0 becomes +0
                break;
            case 0x10F or 0x110:
                NoNaN(c, 0x14, 0x47, BitConverter.DoubleToInt64Bits(1.5));
                c.Simd(0x0C).Data(new byte[16]).Simd(0xF0);
                break;
            case 0x111 when index == 1: // relaxed_q15mulr_s: not -32768 * -32768
                c.Simd(0x0C).Data(Splat2(-32767)).Simd(0x98); // max_s
                break;
            case 0x112 or 0x113 when index == 1: // relaxed_dot_i8x16_i7x16: the second operand's bytes 0–127
                c.Simd(0x0C).Data(Enumerable.Repeat((byte)0x7F, 16).ToArray()).Simd(0x4E);
                break;
        }
    }

    /// <summary>Replaces the NaN lanes of the float vector on the stack with a number: bitselect(v, number, eq(v, v)).</summary>
    private static void NoNaN(Code c, int splat, int eq, long numberBits)
    {
        c.Tee(0).Simd(0x0C).Data(splat == 0x13 ? Splat4((int)numberBits) : Splat8(numberBits)).Get(0).Get(0).Simd(eq).Simd(0x52);
    }

    private static byte[] Splat2(int v) { var b = new byte[16]; for (int i = 0; i < 16; i += 2) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i), (short)v); return b; }
    private static byte[] Splat4(int v) { var b = new byte[16]; for (int i = 0; i < 16; i += 4) BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(i), v); return b; }
    private static byte[] Splat8(long v) { var b = new byte[16]; for (int i = 0; i < 16; i += 8) BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(i), v); return b; }

    private static readonly float[] s_floats =
    [
        0f, -0f, 1f, -1f, 0.5f, -0.5f, 1.5f, -1.5f, 2.5f, -2.5f, 3.5f, float.PositiveInfinity, float.NegativeInfinity,
        BitConverter.Int32BitsToSingle(0x7FC00000), BitConverter.Int32BitsToSingle(unchecked((int)0xFFC00000)),
        BitConverter.Int32BitsToSingle(0x7FA00001), BitConverter.Int32BitsToSingle(0x7FC12345), float.Epsilon, -float.Epsilon,
        float.MaxValue, float.MinValue, 2147483520f, 2147483648f, -2147483648f, -2147483904f, 4294967040f, 4294967296f,
        1e10f, -1e10f, 16777217f, 0.49999997f, 8388609.5f, 1.17549435e-38f,
    ];

    private static readonly double[] s_doubles =
    [
        0, -0.0, 1, -1, 0.5, -0.5, 1.5, -1.5, 2.5, -2.5, double.PositiveInfinity, double.NegativeInfinity,
        BitConverter.Int64BitsToDouble(0x7FF8000000000000), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000000)),
        BitConverter.Int64BitsToDouble(0x7FF4000000000001), double.Epsilon, double.MaxValue, double.MinValue,
        2147483647, 2147483647.5, 2147483648, -2147483648, -2147483648.5, -2147483649, 4294967295, 4294967295.5, 4294967296,
        1e300, -1e300, 3.4028235677973366e38, 1.401298464324817e-45, 0.49999999999999994, 4503599627370497.0,
    ];

    private static readonly ushort[] s_shorts = [0, 1, 0x7FFF, 0x8000, 0x8001, 0xFFFF, 0xFFFE, 0x00FF, 0xFF00, 0x0080, 0xFF80, 0x007F, 0x0100, 0x4000, 0xC000];
    private static readonly byte[] s_bytes = [0, 1, 2, 0x7F, 0x80, 0x81, 0xFE, 0xFF, 0x40, 0x0F, 0x10];
    private static readonly uint[] s_ints = [0, 1, 0x7FFFFFFF, 0x80000000, 0x80000001, 0xFFFFFFFF, 0xFFFF, 0x10000, 0x8000, 0xFFFF8000, 0x7FFF];

    /// <summary>A case: random operands, or operands of the special values of one lane type.</summary>
    private static byte[] Input(Random rng, int c)
    {
        var input = new byte[InputSize];
        rng.NextBytes(input);
        var operands = input.AsSpan(0, 48);
        switch (c % 8)
        {
            case 2: for (int i = 0; i < 48; i += 4) BinaryPrimitives.WriteSingleLittleEndian(operands[i..], s_floats[rng.Next(s_floats.Length)]); break;
            case 3: for (int i = 0; i < 48; i += 8) BinaryPrimitives.WriteDoubleLittleEndian(operands[i..], s_doubles[rng.Next(s_doubles.Length)]); break;
            case 4: for (int i = 0; i < 48; i++) operands[i] = s_bytes[rng.Next(s_bytes.Length)]; break;
            case 5: for (int i = 0; i < 48; i += 2) BinaryPrimitives.WriteUInt16LittleEndian(operands[i..], s_shorts[rng.Next(s_shorts.Length)]); break;
            case 6: for (int i = 0; i < 48; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(operands[i..], s_ints[rng.Next(s_ints.Length)]); break;
            case 7:
                for (int i = 0; i < 48; i += 4) BinaryPrimitives.WriteSingleLittleEndian(operands[i..], (rng.Next(15) - 7) * 0.5f);
                break;
        }
        // The scalar: a shift count or a lane value, of the same special values
        var scalar = input.AsSpan(48, 8);
        switch (c % 4)
        {
            case 0: BinaryPrimitives.WriteInt64LittleEndian(scalar, rng.Next(140)); break;
            case 1: BinaryPrimitives.WriteSingleLittleEndian(scalar, s_floats[rng.Next(s_floats.Length)]); break;
            case 2: BinaryPrimitives.WriteDoubleLittleEndian(scalar, s_doubles[rng.Next(s_doubles.Length)]); break;
        }
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(64), rng.Next(16));
        input.AsSpan(ResultAt, 16).Clear();
        return input;
    }
}
