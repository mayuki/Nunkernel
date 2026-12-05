using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

public class MemoryTests
{
    private static WasmInstance Accessors(Action<WasmModuleBuilder>? configure = null)
    {
        var b = new WasmModuleBuilder().Memory(1);
        configure?.Invoke(b);
        b.Export("load32", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load)));
        b.Export("load32_off4", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load, offset: 4)));
        b.Export("load8s", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load8S)));
        b.Export("load8u", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load8U)));
        b.Export("load16u", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load16U)));
        b.Export("load64", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load)));
        b.Export("load64_32u", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load32U)));
        b.Export("store32", b.Function(I32I32, None, c => c.Get(0).Get(1).Store(Op.I32Store)));
        b.Export("store8", b.Function(I32I32, None, c => c.Get(0).Get(1).Store(Op.I32Store8)));
        b.Export("store64", b.Function([ValType.I32, ValType.I64], None, c => c.Get(0).Get(1).Store(Op.I64Store)));
        b.Export("size", b.Function(None, I32, c => c.Op(Op.MemorySize, 0x00)));
        b.Export("grow", b.Function(I32, I32, c => c.Get(0).Op(0x40, 0x00)));
        b.Export("fill", b.Function([ValType.I32, ValType.I32, ValType.I32], None, c => c.Get(0).Get(1).Get(2).Fc(11, 0)));
        b.Export("copy", b.Function([ValType.I32, ValType.I32, ValType.I32], None, c => c.Get(0).Get(1).Get(2).Fc(10, 0, 0)));
        return Instantiate(b);
    }

    [Fact]
    public void LoadsAndStoresAreLittleEndianWithExtension()
    {
        var m = Accessors();
        m.GetFunction<Action<int, long>>("store64")(16, 0x0102030405060708);
        Assert.Equal(0x05060708, m.GetFunction<Func<int, int>>("load32")(16));
        Assert.Equal(0x01020304, m.GetFunction<Func<int, int>>("load32_off4")(16));
        Assert.Equal(0x0102030405060708, m.GetFunction<Func<int, long>>("load64")(16));
        Assert.Equal(0x0708, m.GetFunction<Func<int, int>>("load16u")(16));

        m.GetFunction<Action<int, int>>("store8")(3, 0x1FF);
        Assert.Equal(-1, m.GetFunction<Func<int, int>>("load8s")(3));
        Assert.Equal(255, m.GetFunction<Func<int, int>>("load8u")(3));
        m.GetFunction<Action<int, int>>("store32")(32, -2);
        Assert.Equal(0xFFFFFFFEL, m.GetFunction<Func<int, long>>("load64_32u")(32));
        Assert.Equal(0xFF, m.Memory.ReadU8(3));
    }

    [Fact]
    public void AccessesAreBoundsChecked()
    {
        RequireBoundsChecks();
        var m = Accessors();
        var load32 = m.GetFunction<Func<int, int>>("load32");
        var load32Off4 = m.GetFunction<Func<int, int>>("load32_off4");
        var load64 = m.GetFunction<Func<int, long>>("load64");
        Assert.Equal(0, load32(65532));
        AssertTrap(() => load32(65533), "out of bounds");
        Assert.Equal(0, load32Off4(65528));
        AssertTrap(() => load32Off4(65529));
        // Adding the offset does not wrap around
        AssertTrap(() => load32Off4(-4));
        AssertTrap(() => load32(-1));
        AssertTrap(() => load64(65529));
        AssertTrap(() => m.GetFunction<Action<int, int>>("store8")(65536, 0));
    }

    [Fact]
    public void MemorySizeAndGrow()
    {
        var m = Accessors();
        Assert.Equal(1, m.GetFunction<Func<int>>("size")());
        Assert.Equal(1, m.GetFunction<Func<int, int>>("grow")(0));
        Assert.Equal(-1, m.GetFunction<Func<int, int>>("grow")(1)); // the host provides a fixed-size memory
    }

    [Fact]
    public void FillAndOverlappingCopy()
    {
        var m = Accessors();
        m.GetFunction<Action<int, int, int>>("fill")(100, 0xAB, 4);
        Assert.Equal(unchecked((int)0xABABABAB), m.GetFunction<Func<int, int>>("load32")(100));
        for (int i = 0; i < 8; i++) m.Memory.WriteU8((ulong)(200 + i), (byte)(i + 1));
        m.GetFunction<Action<int, int, int>>("copy")(202, 200, 6); // an overlapping forward copy
        Assert.Equal(new byte[] { 1, 2, 1, 2, 3, 4, 5, 6 }, m.Memory.GetSpan(200, 8).ToArray());
        AssertTrap(() => m.GetFunction<Action<int, int, int>>("fill")(65535, 0, 2));
        AssertTrap(() => m.GetFunction<Action<int, int, int>>("copy")(0, 65535, 2));
    }

    [Fact]
    public void ActiveAndPassiveDataSegments()
    {
        int passive = 0;
        var b = new WasmModuleBuilder().Memory(1);
        b.ActiveData(8, [0x78, 0x56, 0x34, 0x12]);
        passive = b.PassiveData([1, 2, 3, 4, 5]);
        b.Export("init", b.Function([ValType.I32, ValType.I32, ValType.I32], None, c => c.Get(0).Get(1).Get(2).Fc(8, passive, 0)));
        b.Export("drop", b.Function(None, None, c => c.Fc(9, passive)));
        var m = Instantiate(b);

        Assert.Equal(0x12345678u, m.Memory.ReadU32(8));
        m.GetFunction<Action<int, int, int>>("init")(100, 1, 3);
        Assert.Equal(new byte[] { 2, 3, 4 }, m.Memory.GetSpan(100, 3).ToArray());
        AssertTrap(() => m.GetFunction<Action<int, int, int>>("init")(0, 3, 3));
        m.GetFunction<Action>("drop")();
        m.GetFunction<Action<int, int, int>>("init")(0, 0, 0); // a zero length succeeds even after the drop
        AssertTrap(() => m.GetFunction<Action<int, int, int>>("init")(0, 0, 1));
    }

    [Fact]
    public void ImportedMemoryIsShared()
    {
        using var memory = AllocateMemory(2);
        memory.WriteU32(0x10000, 0xCAFEBABE);
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 2, 2);
        b.Export("load32", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load)));
        b.Export("store32", b.Function(I32I32, None, c => c.Get(0).Get(1).Store(Op.I32Store)));
        var m = Instantiate(b, new WasmImports { Memory = memory });

        Assert.Equal(unchecked((int)0xCAFEBABE), m.GetFunction<Func<int, int>>("load32")(0x10000));
        m.GetFunction<Action<int, int>>("store32")(4, 42);
        Assert.Equal(42u, memory.ReadU32(4));
        if (!Guarded) AssertTrap(() => m.GetFunction<Func<int, int>>("load32")(0x20000));
    }

    [Fact]
    public void ImportedMemoryMustMatchLimits()
    {
        using var memory = AllocateMemory(1);
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 2);
        Assert.Throws<InvalidOperationException>(() => Instantiate(b, new WasmImports { Memory = memory }));
    }
}
