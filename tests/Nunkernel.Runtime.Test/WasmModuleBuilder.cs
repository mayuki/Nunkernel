using System.Text;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// Builds Wasm binaries for tests. Function bodies are generated in <see cref="Build"/>, so a body
/// can refer to functions defined after it.
/// </summary>
internal sealed class WasmModuleBuilder
{
    private readonly List<FuncType> _types = [];
    private readonly List<byte[]> _imports = [];
    private int _importedFunctions;
    private readonly List<(int Type, ValType[] Locals, Action<Code> Body)> _functions = [];
    private (uint Min, uint? Max, bool Shared)? _memory;
    private (uint Min, uint? Max)? _table;
    private readonly List<byte[]> _globals = [];
    private readonly List<byte[]> _exports = [];
    private readonly List<byte[]> _elements = [];
    private readonly List<byte[]> _data = [];
    private int? _start;

    public int Type(ValType[] parameters, ValType[] results)
    {
        var t = new FuncType(parameters, results);
        int i = _types.IndexOf(t);
        if (i >= 0) return i;
        _types.Add(t);
        return _types.Count - 1;
    }

    public int ImportFunction(string module, string name, ValType[] parameters, ValType[] results)
    {
        if (_functions.Count > 0) throw new InvalidOperationException("imports must be added before functions");
        var e = new Bytes().Name(module).Name(name).Byte(0x00).U32((uint)Type(parameters, results));
        _imports.Add(e.ToArray());
        return _importedFunctions++;
    }

    /// <param name="shared">A memory that several threads may use (the threads proposal); it needs a maximum.</param>
    public WasmModuleBuilder ImportMemory(string module, string name, uint min, uint? max = null, bool shared = false)
    {
        _imports.Add(new Bytes().Name(module).Name(name).Byte(0x02).Limits(min, max, shared).ToArray());
        return this;
    }

    public WasmModuleBuilder ImportTable(string module, string name, uint min, uint? max = null)
    {
        _imports.Add(new Bytes().Name(module).Name(name).Byte(0x01).Byte(0x70).Limits(min, max).ToArray());
        return this;
    }

    public WasmModuleBuilder Memory(uint min, uint? max = null, bool shared = false)
    {
        _memory = (min, max, shared);
        return this;
    }

    public WasmModuleBuilder Table(uint min, uint? max = null)
    {
        _table = (min, max);
        return this;
    }

    public int Global(ValType type, bool mutable, Action<Code> init)
    {
        var code = new Code();
        init(code);
        _globals.Add(new Bytes().Byte((byte)type).Byte(mutable ? (byte)1 : (byte)0).Raw(code.End().ToArray()).ToArray());
        return _globals.Count - 1;
    }

    public int Function(ValType[] parameters, ValType[] results, Action<Code> body, params ValType[] locals)
    {
        _functions.Add((Type(parameters, results), locals, body));
        return _importedFunctions + _functions.Count - 1;
    }

    public WasmModuleBuilder Export(string name, int function) => AddExport(name, 0x00, function);
    public WasmModuleBuilder ExportMemory(string name) => AddExport(name, 0x02, 0);
    public WasmModuleBuilder ExportGlobal(string name, int global) => AddExport(name, 0x03, global);

    private WasmModuleBuilder AddExport(string name, byte kind, int index)
    {
        _exports.Add(new Bytes().Name(name).Byte(kind).U32((uint)index).ToArray());
        return this;
    }

    /// <summary>An active element segment placing functions in table 0 from <paramref name="offset"/>.</summary>
    public WasmModuleBuilder Elements(int offset, params int[] functions)
    {
        var e = new Bytes().U32(0).Raw(new Code().I32(offset).End().ToArray()).U32((uint)functions.Length);
        foreach (var f in functions) e.U32((uint)f);
        _elements.Add(e.ToArray());
        return this;
    }

    public WasmModuleBuilder ActiveData(int offset, byte[] bytes)
    {
        _data.Add(new Bytes().U32(0).Raw(new Code().I32(offset).End().ToArray()).U32((uint)bytes.Length).Raw(bytes).ToArray());
        return this;
    }

    public int PassiveData(byte[] bytes)
    {
        _data.Add(new Bytes().U32(1).U32((uint)bytes.Length).Raw(bytes).ToArray());
        return _data.Count - 1;
    }

    public WasmModuleBuilder Start(int function)
    {
        _start = function;
        return this;
    }

    public byte[] Build()
    {
        var m = new Bytes().Raw([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);

        // Generate the bodies first (Type() may add types)
        var bodies = _functions.Select(f =>
        {
            var code = new Code();
            f.Body(code);
            var body = new Bytes().U32((uint)f.Locals.Length);
            foreach (var l in f.Locals) body.U32(1).Byte((byte)l);
            body.Raw(code.End().ToArray());
            return body.ToArray();
        }).ToList();

        Section(m, 1, _types.Select(t =>
        {
            var b = new Bytes().Byte(0x60).U32((uint)t.Params.Length);
            foreach (var p in t.Params) b.Byte((byte)p);
            b.U32((uint)t.Results.Length);
            foreach (var r in t.Results) b.Byte((byte)r);
            return b.ToArray();
        }).ToList());
        Section(m, 2, _imports);
        Section(m, 3, _functions.Select(f => new Bytes().U32((uint)f.Type).ToArray()).ToList());
        if (_table is { } table) Section(m, 4, [new Bytes().Byte(0x70).Limits(table.Min, table.Max).ToArray()]);
        if (_memory is { } memory) Section(m, 5, [new Bytes().Limits(memory.Min, memory.Max, memory.Shared).ToArray()]);
        Section(m, 6, _globals);
        Section(m, 7, _exports);
        if (_start is { } start) RawSection(m, 8, new Bytes().U32((uint)start).ToArray());
        Section(m, 9, _elements);
        if (_data.Count > 0) RawSection(m, 12, new Bytes().U32((uint)_data.Count).ToArray());
        Section(m, 10, bodies.Select(b => new Bytes().U32((uint)b.Length).Raw(b).ToArray()).ToList());
        Section(m, 11, _data);
        return m.ToArray();
    }

    private static void Section(Bytes module, byte id, List<byte[]> entries)
    {
        if (entries.Count == 0) return;
        var content = new Bytes().U32((uint)entries.Count);
        foreach (var e in entries) content.Raw(e);
        RawSection(module, id, content.ToArray());
    }

    private static void RawSection(Bytes module, byte id, byte[] content)
        => module.Byte(id).U32((uint)content.Length).Raw(content);
}

/// <summary>Encoders for LEB128 and friends.</summary>
internal class Bytes
{
    private readonly List<byte> _bytes = [];

    public Bytes Byte(byte b)
    {
        _bytes.Add(b);
        return this;
    }

    public Bytes Raw(ReadOnlySpan<byte> bytes)
    {
        _bytes.AddRange(bytes);
        return this;
    }

    public Bytes U32(uint v)
    {
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            _bytes.Add(v != 0 ? (byte)(b | 0x80) : b);
        } while (v != 0);
        return this;
    }

    public Bytes S64(long v)
    {
        while (true)
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            bool done = (v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0);
            _bytes.Add(done ? b : (byte)(b | 0x80));
            if (done) return this;
        }
    }

    public Bytes Name(string s)
    {
        var utf8 = Encoding.UTF8.GetBytes(s);
        return U32((uint)utf8.Length).Raw(utf8);
    }

    public Bytes Limits(uint min, uint? max, bool shared = false)
        => max is { } m ? Byte((byte)(shared ? 0x03 : 0x01)).U32(min).U32(m) : Byte(0x00).U32(min);

    public byte[] ToArray() => [.. _bytes];
}

/// <summary>The instructions of a function body.</summary>
internal sealed class Code : Bytes
{
    public Code Op(params byte[] opcodes)
    {
        Raw(opcodes);
        return this;
    }

    public Code I32(int v) { Byte(0x41); S64(v); return this; }
    public Code I64(long v) { Byte(0x42); S64(v); return this; }
    public Code F32(float v) { Byte(0x43); Raw(BitConverter.GetBytes(v)); return this; }
    public Code F64(double v) { Byte(0x44); Raw(BitConverter.GetBytes(v)); return this; }

    public Code Get(int local) => Imm(0x20, local);
    public Code Set(int local) => Imm(0x21, local);
    public Code Tee(int local) => Imm(0x22, local);
    public Code GlobalGet(int global) => Imm(0x23, global);
    public Code GlobalSet(int global) => Imm(0x24, global);
    public Code Call(int function) => Imm(0x10, function);
    public Code CallIndirect(int type) { Imm(0x11, type); U32(0); return this; }
    public Code ReturnCall(int function) => Imm(0x12, function);
    public Code ReturnCallIndirect(int type) { Imm(0x13, type); U32(0); return this; }

    public Code Block(params ValType[] results) => Structured(0x02, results);
    public Code Loop(params ValType[] results) => Structured(0x03, results);
    public Code If(params ValType[] results) => Structured(0x04, results);
    /// <summary>A block type given by a type index (blocks with parameters).</summary>
    public Code BlockOfType(byte opcode, int type) { Byte(opcode); S64(type); return this; }
    public Code Else() => Op(0x05);
    public Code End() => Op(0x0B);

    public Code Br(int depth) => Imm(0x0C, depth);
    public Code BrIf(int depth) => Imm(0x0D, depth);
    public Code BrTable(int[] targets, int defaultTarget)
    {
        Byte(0x0E);
        U32((uint)targets.Length);
        foreach (var t in targets) U32((uint)t);
        U32((uint)defaultTarget);
        return this;
    }

    public Code Return() => Op(0x0F);
    public Code Drop() => Op(0x1A);
    public Code Select() => Op(0x1B);
    public Code Unreachable() => Op(0x00);

    public Code Load(byte opcode, int offset = 0, int alignLog2 = 0) { Byte(opcode); U32((uint)alignLog2); U32((uint)offset); return this; }
    public Code Store(byte opcode, int offset = 0, int alignLog2 = 0) => Load(opcode, offset, alignLog2);

    /// <summary>An instruction with the 0xFC prefix.</summary>
    public Code Fc(int sub, params int[] immediates)
    {
        Byte(0xFC);
        U32((uint)sub);
        foreach (var i in immediates) U32((uint)i);
        return this;
    }

    /// <summary>An atomic instruction (0xFE prefix) with its memory argument; atomic.fence has a zero byte instead.</summary>
    public Code Atomic(int sub, int offset = 0)
    {
        Byte(0xFE);
        U32((uint)sub);
        if (sub == Test.Atomic.Fence) return (Code)Byte(0x00);
        U32((uint)Test.Atomic.AlignLog2(sub));
        U32((uint)offset);
        return this;
    }

    /// <summary>Immediate bytes as they are (a v128.const's, a shuffle's lanes).</summary>
    public Code Data(ReadOnlySpan<byte> bytes)
    {
        Raw(bytes);
        return this;
    }

    /// <summary>A SIMD instruction (0xFD prefix), without its immediates.</summary>
    public Code Simd(int sub)
    {
        Byte(0xFD);
        U32((uint)sub);
        return this;
    }

    private Code Imm(byte opcode, int index) { Byte(opcode); U32((uint)index); return this; }

    private Code Structured(byte opcode, ValType[] results)
    {
        Byte(opcode);
        Byte(results.Length switch
        {
            0 => 0x40,
            1 => (byte)results[0],
            _ => throw new ArgumentException("use BlockOfType for multi-value blocks"),
        });
        return this;
    }
}

/// <summary>Frequently used opcodes.</summary>
internal static class Op
{
    public const byte I32Eqz = 0x45, I32Eq = 0x46, I32LtS = 0x48, I32LtU = 0x49, I32GtS = 0x4A, I32GtU = 0x4B, I32LeS = 0x4C, I32GeU = 0x4F;
    public const byte I64Eqz = 0x50, I64LtU = 0x54;
    public const byte F32Lt = 0x5D, F64Lt = 0x63, F64Ge = 0x66;
    public const byte I32Clz = 0x67, I32Ctz = 0x68, I32Popcnt = 0x69;
    public const byte I32Add = 0x6A, I32Sub = 0x6B, I32Mul = 0x6C, I32DivS = 0x6D, I32DivU = 0x6E, I32RemS = 0x6F, I32RemU = 0x70;
    public const byte I32And = 0x71, I32Or = 0x72, I32Xor = 0x73, I32Shl = 0x74, I32ShrS = 0x75, I32ShrU = 0x76, I32Rotl = 0x77, I32Rotr = 0x78;
    public const byte I64Clz = 0x79, I64Ctz = 0x7A, I64Popcnt = 0x7B;
    public const byte I64Add = 0x7C, I64Sub = 0x7D, I64Mul = 0x7E, I64DivS = 0x7F, I64DivU = 0x80, I64RemS = 0x81, I64RemU = 0x82;
    public const byte I64And = 0x83, I64Or = 0x84, I64Xor = 0x85, I64Shl = 0x86, I64ShrS = 0x87, I64ShrU = 0x88, I64Rotl = 0x89, I64Rotr = 0x8A;
    public const byte F32Nearest = 0x90, F32Min = 0x96, F32Max = 0x97;
    public const byte F32Mul = 0x94, F64Nearest = 0x9E, F64Add = 0xA0, F64Min = 0xA4, F64Max = 0xA5, F64Copysign = 0xA6;
    public const byte F32DemoteF64 = 0xB6, F64PromoteF32 = 0xBB;
    public const byte I32WrapI64 = 0xA7, I32TruncF32S = 0xA8, I32TruncF64S = 0xAA, I32TruncF64U = 0xAB;
    public const byte I64ExtendI32S = 0xAC, I64ExtendI32U = 0xAD, I64TruncF64S = 0xB0, I64TruncF64U = 0xB1;
    public const byte F32ConvertI64U = 0xB5, F64ConvertI32U = 0xB8, F64ConvertI64U = 0xBA;
    public const byte I32ReinterpretF32 = 0xBC, F64ReinterpretI64 = 0xBF;
    public const byte I32Extend8S = 0xC0, I32Extend16S = 0xC1, I64Extend32S = 0xC4;

    public const byte I32Load = 0x28, I64Load = 0x29, I32Load8S = 0x2C, I32Load8U = 0x2D, I32Load16U = 0x2F, I64Load32U = 0x35;
    public const byte I32Store = 0x36, I64Store = 0x37, I32Store8 = 0x3A, I32Store16 = 0x3B;
    public const byte MemorySize = 0x3F;
}

/// <summary>The atomic instructions' sub-opcodes (the threads proposal).</summary>
internal static class Atomic
{
    public const int Notify = 0x00, Wait32 = 0x01, Wait64 = 0x02, Fence = 0x03;
    public const int I32Load = 0x10, I64Load = 0x11, I32Load8U = 0x12, I32Load16U = 0x13, I64Load8U = 0x14, I64Load16U = 0x15, I64Load32U = 0x16;
    public const int I32Store = 0x17, I64Store = 0x18, I32Store8 = 0x19, I32Store16 = 0x1A, I64Store8 = 0x1B, I64Store16 = 0x1C, I64Store32 = 0x1D;
    /// <summary>The first of each group of seven read-modify-write instructions: i32, i64, i32 8 and 16 bits, i64 8, 16 and 32 bits.</summary>
    public const int Add = 0x1E, Sub = 0x25, And = 0x2C, Or = 0x33, Xor = 0x3A, Exchange = 0x41, CompareExchange = 0x48;

    /// <summary>The bytes an instruction accesses, in the order of a group: every instruction but fence has that alignment.</summary>
    private static readonly int[] s_group = [4, 8, 1, 2, 1, 2, 4];

    public static int Size(int sub) => sub switch
    {
        Notify or Wait32 => 4,
        Wait64 => 8,
        >= I32Load and < I32Store => s_group[sub - I32Load],
        >= I32Store and < Add => s_group[sub - I32Store],
        _ => s_group[(sub - Add) % 7],
    };

    public static int AlignLog2(int sub) => System.Numerics.BitOperations.Log2((uint)Size(sub));
}
