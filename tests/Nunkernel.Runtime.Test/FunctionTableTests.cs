using System.Runtime.InteropServices;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>The function table: entry points and type IDs side by side, where compiled code reads them through an address.</summary>
public class FunctionTableTests
{
    [Fact]
    public void ANewTablesEntriesAreEmpty()
    {
        var table = new FunctionTable(4);
        Assert.Equal(4, table.Length);
        for (int i = 0; i < table.Length; i++)
        {
            Assert.Equal(0, table[i]);
            Assert.Equal(FunctionTable.NoType, table.TypeId(i));
        }
        Assert.Equal(0, new FunctionTable(0).Length);
    }

    [Fact]
    public void AnEntryIsItsEntryPointAndItsTypeAtAFixedAddress()
    {
        var table = new FunctionTable(3);
        table.Set(2, 0x1234_5678, typeId: 7);
        nint address = table.Address;
        Assert.NotEqual(0, address);

        // What compiled code reads: the index times the entry's size, the type beside the entry point
        nint entry = address + 2 * FunctionTable.EntrySize;
        Assert.Equal(0x1234_5678, Marshal.ReadIntPtr(entry));
        Assert.Equal(7, Marshal.ReadInt32(entry + FunctionTable.TypeIdOffset));
        Assert.Equal(FunctionTable.NoType, Marshal.ReadInt32(address + FunctionTable.EntrySize + FunctionTable.TypeIdOffset));

        // The table does not move
        Churn();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.Equal(address, table.Address);
        Assert.Equal(0x1234_5678, Marshal.ReadIntPtr(entry));
        Assert.Equal(7, table.TypeId(2));

        static void Churn()
        {
            var garbage = new byte[64][];
            for (int i = 0; i < 20_000; i++) garbage[i % garbage.Length] = new byte[512];
        }
    }

    [Fact]
    public void AnEntryNeverStraddlesACacheLine()
    {
        // Entries are as large as their alignment, a divisor of a cache line's size: whatever came before on the heap
        var tables = new List<FunctionTable>();
        for (int i = 0; i < 64; i++)
        {
            tables.Add(new FunctionTable(1 + i % 5));
            GC.KeepAlive(GC.AllocateArray<byte>(8 * (1 + i % 3), pinned: true));
        }
        Assert.All(tables, table => Assert.Equal(0, table.Address % FunctionTable.EntrySize));
        Assert.Equal(0, 64 % FunctionTable.EntrySize);
    }

    [Fact]
    public void AnEntryPointIsReplacedInPlace()
    {
        var table = new FunctionTable(2);
        table.Set(1, 100, typeId: 3);
        table[1] = 200;
        Assert.Equal(200, table[1]);
        Assert.Equal(3, table.TypeId(1)); // the type stays: only code of the same type takes an entry's place
        Assert.Equal(200, Volatile.Read(ref table[1]));
        Assert.Equal(200, Marshal.ReadIntPtr(table.Address + FunctionTable.EntrySize));
    }

    [Fact]
    public void IndicesOutsideTheTableAreRefused()
    {
        var table = new FunctionTable(2);
        Assert.Throws<IndexOutOfRangeException>(() => table[2]);
        Assert.Throws<IndexOutOfRangeException>(() => table[-1]);
        Assert.Throws<IndexOutOfRangeException>(() => table.TypeId(2));
        Assert.Throws<IndexOutOfRangeException>(() => table.Set(2, 1, 1));
    }

    [Fact]
    public void AnInstancesTableHoldsItsElements()
    {
        var b = new WasmModuleBuilder().Table(4);
        int binary = b.Type(I32I32, I32);
        int add = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add));
        int other = b.Function(I32, I32, c => c.Get(0));
        b.Elements(1, add, other);
        b.Export("dispatch", b.Function([ValType.I32, ValType.I32, ValType.I32], I32, c => c.Get(1).Get(2).Get(0).CallIndirect(binary)));
        var instance = Instantiate(b);

        var table = instance.Table;
        Assert.Equal(4, table.Length);
        Assert.Equal(instance.TableSize, table.Length);
        Assert.Equal(FunctionTable.NoType, table.TypeId(0));
        Assert.NotEqual(0, table[1]);
        Assert.NotEqual(table.TypeId(1), table.TypeId(2));
        Assert.Equal(FunctionTable.NoType, table.TypeId(3));

        // The code calls what the table holds: move add's entry to slot 3
        var dispatch = instance.GetFunction<Func<int, int, int, int>>("dispatch");
        AssertTrap(() => dispatch(3, 7, 5), "uninitialized");
        table.Set(3, table[1], table.TypeId(1));
        Assert.Equal(12, dispatch(3, 7, 5));
    }

    [Theory]
    [InlineData(4), InlineData(5), InlineData(-1), InlineData(int.MaxValue), InlineData(int.MinValue)]
    public void AnIndexOutsideTheTableTraps(int index)
    {
        var b = new WasmModuleBuilder().Table(4);
        int binary = b.Type(I32I32, I32);
        b.Elements(0, b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add)));
        b.Export("dispatch", b.Function([ValType.I32, ValType.I32, ValType.I32], I32, c => c.Get(1).Get(2).Get(0).CallIndirect(binary)));
        b.Export("jump", b.Function([ValType.I32, ValType.I32, ValType.I32], I32, c => c.Get(1).Get(2).Get(0).ReturnCallIndirect(binary)));
        var instance = Instantiate(b);
        Assert.Equal(12, instance.GetFunction<Func<int, int, int, int>>("dispatch")(0, 7, 5));
        AssertTrap(() => instance.GetFunction<Func<int, int, int, int>>("dispatch")(index, 7, 5), "undefined element");
        AssertTrap(() => instance.GetFunction<Func<int, int, int, int>>("jump")(index, 7, 5), "undefined element");
    }

    [Fact]
    public void EveryIndexOfAnEmptyTableTraps()
    {
        var b = new WasmModuleBuilder().Table(0);
        int binary = b.Type(I32I32, I32);
        b.Export("dispatch", b.Function([ValType.I32, ValType.I32, ValType.I32], I32, c => c.Get(1).Get(2).Get(0).CallIndirect(binary)));
        var instance = Instantiate(b);
        Assert.Equal(0, instance.Table.Length);
        AssertTrap(() => instance.GetFunction<Func<int, int, int, int>>("dispatch")(0, 7, 5), "undefined element");
    }
}
