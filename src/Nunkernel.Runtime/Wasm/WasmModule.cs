using System.Text;

namespace Nunkernel.Runtime.Wasm;

/// <summary>A parsed Wasm module.</summary>
public sealed class WasmModule
{
    public required ReadOnlyMemory<byte> Bytes { get; init; }
    public List<FuncType> Types { get; } = [];
    public List<Import> Imports { get; } = [];
    /// <summary>Type indices of the functions defined in the module.</summary>
    public List<int> FunctionTypeIndices { get; } = [];
    public List<TableType> Tables { get; } = [];
    public List<MemoryType> Memories { get; } = [];
    public List<GlobalDef> Globals { get; } = [];
    public List<Export> Exports { get; } = [];
    public int? StartFunction { get; set; }
    public List<ElementSegment> Elements { get; } = [];
    public List<DataSegment> Data { get; } = [];
    public int? DataCount { get; set; }
    public List<FunctionBody> Bodies { get; } = [];
    public List<CustomSection> CustomSections { get; } = [];

    public string? ModuleName { get; set; }
    /// <summary>Function names from the name section (in the function index space, including imports).</summary>
    public Dictionary<int, string> FunctionNames { get; } = [];
    public Dictionary<int, string> GlobalNames { get; } = [];

    public int ImportedFunctionCount { get; private set; }
    public int ImportedTableCount { get; private set; }
    public int ImportedMemoryCount { get; private set; }
    public int ImportedGlobalCount { get; private set; }

    public int TotalFunctionCount => ImportedFunctionCount + FunctionTypeIndices.Count;
    public int TotalGlobalCount => ImportedGlobalCount + Globals.Count;

    public IEnumerable<Import> FunctionImports => Imports.Where(i => i.Kind == ExternalKind.Function);

    private int[]? _funcTypeIndices;
    private GlobalType[]? _globalTypes;

    /// <summary>Gets the type index of a function in the function index space (including imports).</summary>
    public int GetFunctionTypeIndex(int funcIndex)
    {
        _funcTypeIndices ??= [.. FunctionImports.Select(i => i.TypeIndex), .. FunctionTypeIndices];
        return _funcTypeIndices[funcIndex];
    }

    /// <summary>Gets the function type of a function in the function index space.</summary>
    public FuncType GetFunctionType(int funcIndex) => Types[GetFunctionTypeIndex(funcIndex)];

    public GlobalType GetGlobalType(int globalIndex)
    {
        _globalTypes ??= [.. Imports.Where(i => i.Kind == ExternalKind.Global).Select(i => i.Global!), .. Globals.Select(g => g.Type)];
        return _globalTypes[globalIndex];
    }

    public CustomSection? GetCustomSection(string name) => CustomSections.FirstOrDefault(c => c.Name == name);

    public string GetFunctionName(int funcIndex)
        => FunctionNames.TryGetValue(funcIndex, out var n) ? n : $"func{funcIndex}";

    public static WasmModule Parse(ReadOnlyMemory<byte> bytes)
    {
        var module = new WasmModule { Bytes = bytes };
        module.ParseCore();
        return module;
    }

    private void ParseCore()
    {
        var span = Bytes.Span;
        var r = new WasmReader(span);
        if (r.ReadFixedU32() != 0x6D736100) throw new WasmFormatException("not a wasm module (bad magic)", 0);
        uint version = r.ReadFixedU32();
        if (version != 1) throw new WasmFormatException($"unsupported wasm version {version}", 4);

        while (!r.EndOfData)
        {
            byte id = r.ReadByte();
            int size = checked((int)r.ReadU32());
            int start = r.Position;
            int end = start + size;
            var sr = new WasmReader(span[..end], start);
            switch (id)
            {
                case 0: ParseCustom(ref sr, end); break;
                case 1: ParseTypes(ref sr); break;
                case 2: ParseImports(ref sr); break;
                case 3: ParseFunctions(ref sr); break;
                case 4: ParseTables(ref sr); break;
                case 5: ParseMemories(ref sr); break;
                case 6: ParseGlobals(ref sr); break;
                case 7: ParseExports(ref sr); break;
                case 8: StartFunction = checked((int)sr.ReadU32()); break;
                case 9: ParseElements(ref sr); break;
                case 10: ParseCode(ref sr); break;
                case 11: ParseData(ref sr); break;
                case 12: DataCount = checked((int)sr.ReadU32()); break;
                case 13: throw new WasmFormatException("tag section (exception handling) is not supported", start);
                default: throw new WasmFormatException($"unknown section id {id}", start);
            }
            r.Position = end;
        }

        if (Bodies.Count != FunctionTypeIndices.Count)
            throw new WasmFormatException("function and code section counts differ", 0);
    }

    private void ParseCustom(ref WasmReader r, int end)
    {
        string name = r.ReadName();
        int start = r.Position;
        var data = Bytes.Slice(start, end - start);
        CustomSections.Add(new CustomSection(name, data));
        if (name == "name")
        {
            try { ParseNames(data); }
            catch (WasmFormatException) { /* the name section is only for diagnostics, so ignore a malformed one */ }
        }
    }

    private void ParseNames(ReadOnlyMemory<byte> data)
    {
        var r = new WasmReader(data.Span);
        while (!r.EndOfData)
        {
            byte sub = r.ReadByte();
            int size = checked((int)r.ReadU32());
            int end = r.Position + size;
            switch (sub)
            {
                case 0:
                    ModuleName = r.ReadName();
                    break;
                case 1:
                    ReadNameMap(ref r, FunctionNames);
                    break;
                case 7:
                    ReadNameMap(ref r, GlobalNames);
                    break;
            }
            r.Position = end;
        }
    }

    private static void ReadNameMap(ref WasmReader r, Dictionary<int, string> map)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            int idx = checked((int)r.ReadU32());
            map[idx] = r.ReadName();
        }
    }

    private void ParseTypes(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            byte form = r.ReadByte();
            if (form != 0x60) throw new WasmFormatException($"unsupported type form 0x{form:x2}", r.Position - 1);
            var ps = new ValType[r.ReadU32()];
            for (int j = 0; j < ps.Length; j++) ps[j] = r.ReadValType();
            var rs = new ValType[r.ReadU32()];
            for (int j = 0; j < rs.Length; j++) rs[j] = r.ReadValType();
            Types.Add(new FuncType(ps, rs));
        }
    }

    private static Limits ReadLimits(ref WasmReader r)
    {
        byte flags = r.ReadByte();
        bool hasMax = (flags & 1) != 0;
        bool shared = (flags & 2) != 0;
        bool is64 = (flags & 4) != 0;
        ulong min = is64 ? r.ReadU64() : r.ReadU32();
        ulong? max = hasMax ? (is64 ? r.ReadU64() : r.ReadU32()) : null;
        return new Limits(min, max, shared, is64);
    }

    private static TableType ReadTableType(ref WasmReader r)
    {
        var et = r.ReadValType();
        return new TableType(et, ReadLimits(ref r));
    }

    private void ParseImports(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            string mod = r.ReadName();
            string name = r.ReadName();
            var kind = (ExternalKind)r.ReadByte();
            switch (kind)
            {
                case ExternalKind.Function:
                    Imports.Add(new Import(mod, name, kind) { TypeIndex = checked((int)r.ReadU32()) });
                    ImportedFunctionCount++;
                    break;
                case ExternalKind.Table:
                    Imports.Add(new Import(mod, name, kind) { Table = ReadTableType(ref r) });
                    ImportedTableCount++;
                    break;
                case ExternalKind.Memory:
                    Imports.Add(new Import(mod, name, kind) { Memory = new MemoryType(ReadLimits(ref r)) });
                    ImportedMemoryCount++;
                    break;
                case ExternalKind.Global:
                    {
                        var t = r.ReadValType();
                        bool mut = r.ReadByte() != 0;
                        Imports.Add(new Import(mod, name, kind) { Global = new GlobalType(t, mut) });
                        ImportedGlobalCount++;
                        break;
                    }
                default:
                    throw new WasmFormatException($"unknown import kind {(byte)kind}", r.Position - 1);
            }
        }
    }

    private void ParseFunctions(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) FunctionTypeIndices.Add(checked((int)r.ReadU32()));
    }

    private void ParseTables(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) Tables.Add(ReadTableType(ref r));
    }

    private void ParseMemories(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) Memories.Add(new MemoryType(ReadLimits(ref r)));
    }

    private void ParseGlobals(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            var t = r.ReadValType();
            bool mut = r.ReadByte() != 0;
            var init = ReadConstExpr(ref r);
            Globals.Add(new GlobalDef(new GlobalType(t, mut), init));
        }
    }

    private void ParseExports(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            string name = r.ReadName();
            var kind = (ExternalKind)r.ReadByte();
            int index = checked((int)r.ReadU32());
            Exports.Add(new Export(name, kind, index));
        }
    }

    public static ConstExpr ReadConstExpr(ref WasmReader r)
    {
        int start = r.Position;
        byte op = r.ReadByte();
        ConstExpr result = op switch
        {
            0x41 => new ConstExpr(ConstExprKind.I32Const, r.ReadS32(), -1),
            0x42 => new ConstExpr(ConstExprKind.I64Const, r.ReadS64(), -1),
            0x43 => new ConstExpr(ConstExprKind.F32Const, r.ReadFixedU32(), -1),
            0x44 => new ConstExpr(ConstExprKind.F64Const, (long)r.ReadFixedU64(), -1),
            0x23 => new ConstExpr(ConstExprKind.GlobalGet, 0, checked((int)r.ReadU32())),
            0xD0 => new ConstExpr(ConstExprKind.RefNull, r.ReadByte(), -1),
            0xD2 => new ConstExpr(ConstExprKind.RefFunc, 0, checked((int)r.ReadU32())),
            _ => throw new WasmFormatException($"unsupported constant expression opcode 0x{op:x2}", start),
        };
        byte end = r.ReadByte();
        if (end != 0x0B) throw new WasmFormatException("extended constant expressions are not supported", r.Position - 1);
        return result;
    }

    private void ParseElements(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            uint flags = r.ReadU32();
            var mode = (flags & 1) == 0 ? SegmentMode.Active : (flags & 2) == 0 ? SegmentMode.Passive : SegmentMode.Declarative;
            int table = 0;
            ConstExpr offset = default;
            bool explicitTable = (flags & 2) != 0 && mode == SegmentMode.Active;
            if (explicitTable) table = checked((int)r.ReadU32());
            if (mode == SegmentMode.Active) offset = ReadConstExpr(ref r);
            bool usesExprs = (flags & 4) != 0;
            ValType elemType = ValType.FuncRef;
            if (mode != SegmentMode.Active || explicitTable)
            {
                if (usesExprs) elemType = r.ReadValType();
                else
                {
                    byte kind = r.ReadByte();
                    if (kind != 0) throw new WasmFormatException($"unsupported element kind {kind}", r.Position - 1);
                }
            }
            var items = new ConstExpr[r.ReadU32()];
            for (int j = 0; j < items.Length; j++)
                items[j] = usesExprs ? ReadConstExpr(ref r) : new ConstExpr(ConstExprKind.RefFunc, 0, checked((int)r.ReadU32()));
            Elements.Add(new ElementSegment(mode, table, offset, elemType, items));
        }
    }

    private void ParseCode(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            int size = checked((int)r.ReadU32());
            int start = r.Position;
            int end = start + size;
            var locals = new List<ValType>();
            uint groups = r.ReadU32();
            long total = 0;
            for (uint g = 0; g < groups; g++)
            {
                uint n = r.ReadU32();
                var t = r.ReadValType();
                total += n;
                if (total > 50000) throw new WasmFormatException("too many locals", r.Position);
                for (uint k = 0; k < n; k++) locals.Add(t);
            }
            int codeStart = r.Position;
            Bodies.Add(new FunctionBody
            {
                Locals = [.. locals],
                Code = Bytes.Slice(codeStart, end - codeStart),
                CodeOffset = codeStart,
            });
            r.Position = end;
        }
    }

    private void ParseData(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            uint flags = r.ReadU32();
            int mem = 0;
            ConstExpr offset = default;
            SegmentMode mode;
            switch (flags)
            {
                case 0: mode = SegmentMode.Active; offset = ReadConstExpr(ref r); break;
                case 1: mode = SegmentMode.Passive; break;
                case 2: mode = SegmentMode.Active; mem = checked((int)r.ReadU32()); offset = ReadConstExpr(ref r); break;
                default: throw new WasmFormatException($"unknown data segment flags {flags}", r.Position);
            }
            int len = checked((int)r.ReadU32());
            int start = r.Position;
            r.Skip(len);
            Data.Add(new DataSegment(mode, mem, offset, Bytes.Slice(start, len)));
        }
    }

    /// <summary>The contents of the target_features custom section (as "+name").</summary>
    public IReadOnlyList<string> GetTargetFeatures()
    {
        var sec = GetCustomSection("target_features");
        if (sec is null) return [];
        var r = new WasmReader(sec.Data.Span);
        var list = new List<string>();
        uint n = r.ReadU32();
        for (uint i = 0; i < n; i++)
        {
            char prefix = (char)r.ReadByte();
            list.Add(prefix + r.ReadName());
        }
        return list;
    }

    public string? GetCustomSectionString(string name)
    {
        var sec = GetCustomSection(name);
        return sec is null ? null : Encoding.UTF8.GetString(sec.Data.Span);
    }
}
