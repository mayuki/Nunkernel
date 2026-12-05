using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nunkernel.Runtime.Execution;

/// <summary>
/// An instance's function table: for each element the function's entry point and its canonical type ID, side by
/// side in memory that never moves. Compiled code reaches an entry through the table's address (index times
/// <see cref="EntrySize"/>), compares the type and calls the entry point: one cache line per indirect call, and no
/// array to load or to check.
/// </summary>
/// <remarks>
/// The table has a fixed length (the compiler has no table.grow), which compiled code checks an index against as a
/// constant. An entry point may be replaced while other threads call through the entry (a pointer-sized store).
/// </remarks>
public sealed unsafe class FunctionTable
{
    /// <summary>The size of an entry (bytes).</summary>
    public const int EntrySize = 1 << EntryShift;

    /// <summary>log2 of <see cref="EntrySize"/>: compiled code shifts the index.</summary>
    public const int EntryShift = 4;

    /// <summary>Where an entry's type ID is (an int; the entry point is at 0).</summary>
    public const int TypeIdOffset = 8;

    /// <summary>The type ID of an empty entry: no function's.</summary>
    public const int NoType = -1;

    [StructLayout(LayoutKind.Explicit, Size = EntrySize)]
    private struct Entry
    {
        [FieldOffset(0)] public nint Function;
        [FieldOffset(TypeIdOffset)] public int TypeId;
    }

    // On the pinned object heap: the addresses are good for as long as the array is referenced. One word more than
    // the entries need: they start at the first address that is a multiple of their size, so that none lies across
    // two cache lines.
    private readonly long[] _memory;
    private readonly Entry* _entries;

    /// <summary>A table of <paramref name="length"/> empty entries.</summary>
    public FunctionTable(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _memory = GC.AllocateArray<long>(checked(length * (EntrySize / sizeof(long)) + 1), pinned: true);
        nint start = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_memory));
        _entries = (Entry*)((start + (EntrySize - 1)) & -EntrySize);
        Length = length;
        for (int i = 0; i < length; i++) _entries[i].TypeId = NoType;
    }

    /// <summary>The number of entries.</summary>
    public int Length { get; }

    /// <summary>
    /// The address of entry 0, for compiled code. It is valid while this table is referenced: code that holds the
    /// address keeps the table in a static field of its assembly.
    /// </summary>
    public nint Address => (nint)_entries;

    /// <summary>An entry's entry point (0: empty). Assigning it leaves the entry's type as it is.</summary>
    public ref nint this[int index] => ref At(index).Function;

    /// <summary>The canonical type ID of an entry's function, or <see cref="NoType"/>.</summary>
    public int TypeId(int index) => At(index).TypeId;

    /// <summary>Puts a function into an entry. Not for entries that code on other threads may be calling: the two stores are not one.</summary>
    public void Set(int index, nint function, int typeId)
    {
        ref var entry = ref At(index);
        entry.TypeId = typeId;
        entry.Function = function;
    }

    private ref Entry At(int index)
    {
        if ((uint)index >= (uint)Length) throw new IndexOutOfRangeException($"table index {index} is outside the table's {Length} entries");
        return ref _entries[index];
    }
}
