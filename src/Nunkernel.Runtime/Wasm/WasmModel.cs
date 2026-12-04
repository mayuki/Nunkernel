namespace Nunkernel.Runtime.Wasm;

/// <summary>A WebAssembly value type.</summary>
public enum ValType : byte
{
    I32 = 0x7F,
    I64 = 0x7E,
    F32 = 0x7D,
    F64 = 0x7C,
    V128 = 0x7B,
    FuncRef = 0x70,
    ExternRef = 0x6F,
}

public enum ExternalKind : byte
{
    Function = 0,
    Table = 1,
    Memory = 2,
    Global = 3,
}

/// <summary>A function type (params) -> (results).</summary>
public sealed record FuncType(ValType[] Params, ValType[] Results)
{
    public override string ToString()
        => $"({string.Join(", ", Params.Select(p => p.ToShortName()))}) -> ({string.Join(", ", Results.Select(p => p.ToShortName()))})";

    public bool Equals(FuncType? other)
        => other is not null && Params.AsSpan().SequenceEqual(other.Params) && Results.AsSpan().SequenceEqual(other.Results);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var p in Params) hash.Add(p);
        hash.Add(0xFF);
        foreach (var r in Results) hash.Add(r);
        return hash.ToHashCode();
    }
}

public readonly record struct Limits(ulong Min, ulong? Max, bool Shared, bool Is64);

public sealed record TableType(ValType ElementType, Limits Limits);

public sealed record MemoryType(Limits Limits);

public sealed record GlobalType(ValType Type, bool Mutable);

public sealed record Import(string Module, string Name, ExternalKind Kind)
{
    /// <summary>The type index of a function import.</summary>
    public int TypeIndex { get; init; } = -1;
    public TableType? Table { get; init; }
    public MemoryType? Memory { get; init; }
    public GlobalType? Global { get; init; }
}

public sealed record Export(string Name, ExternalKind Kind, int Index);

/// <summary>A constant expression. Only the shape the kernel uses (one instruction + end) is supported.</summary>
public readonly record struct ConstExpr(ConstExprKind Kind, long Value, int Index)
{
    public static ConstExpr I32(int v) => new(ConstExprKind.I32Const, v, -1);
    public override string ToString() => Kind switch
    {
        ConstExprKind.I32Const => $"i32.const {(int)Value}",
        ConstExprKind.I64Const => $"i64.const {Value}",
        ConstExprKind.F32Const => $"f32.const {BitConverter.Int32BitsToSingle((int)Value)}",
        ConstExprKind.F64Const => $"f64.const {BitConverter.Int64BitsToDouble(Value)}",
        ConstExprKind.GlobalGet => $"global.get {Index}",
        ConstExprKind.RefNull => "ref.null",
        ConstExprKind.RefFunc => $"ref.func {Index}",
        _ => Kind.ToString(),
    };
}

public enum ConstExprKind
{
    I32Const,
    I64Const,
    F32Const,
    F64Const,
    GlobalGet,
    RefNull,
    RefFunc,
}

public sealed record GlobalDef(GlobalType Type, ConstExpr Init);

public enum SegmentMode
{
    Active,
    Passive,
    Declarative,
}

public sealed record ElementSegment(SegmentMode Mode, int TableIndex, ConstExpr Offset, ValType ElementType, ConstExpr[] Items);

public sealed record DataSegment(SegmentMode Mode, int MemoryIndex, ConstExpr Offset, ReadOnlyMemory<byte> Data);

public sealed record CustomSection(string Name, ReadOnlyMemory<byte> Data);

/// <summary>A function body: its local declarations and the range of its code.</summary>
public sealed class FunctionBody
{
    public required ValType[] Locals { get; init; }
    /// <summary>The code, including the final end.</summary>
    public required ReadOnlyMemory<byte> Code { get; init; }
    /// <summary>The offset of the code from the start of the module (for diagnostics).</summary>
    public required int CodeOffset { get; init; }
}

public static class ValTypeExtensions
{
    public static string ToShortName(this ValType type) => type switch
    {
        ValType.I32 => "i32",
        ValType.I64 => "i64",
        ValType.F32 => "f32",
        ValType.F64 => "f64",
        ValType.V128 => "v128",
        ValType.FuncRef => "funcref",
        ValType.ExternRef => "externref",
        _ => $"0x{(byte)type:x2}",
    };

    public static bool IsReference(this ValType type) => type is ValType.FuncRef or ValType.ExternRef;
}
