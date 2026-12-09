using System.Globalization;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// Memories with guard pages behind them (<see cref="LinearMemory.TryAllocateGuarded"/>) and modules compiled to
/// access them without bounds checks (<see cref="WasmCompilerOptions.GuardedMemory"/>). An access out of bounds stops
/// the process there, so no test makes one.
/// </summary>
public class GuardedMemoryTests
{
    private static void RequireGuards() => Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");

    private static WasmModuleBuilder Accessors(WasmModuleBuilder b)
    {
        b.Export("load32", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load)));
        b.Export("load32_off4", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load, offset: 4)));
        b.Export("load8s", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load8S)));
        b.Export("load16u", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load16U)));
        b.Export("load64", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load)));
        b.Export("load64_32u", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load32U)));
        b.Export("store32", b.Function(I32I32, None, c => c.Get(0).Get(1).Store(Op.I32Store)));
        b.Export("store8", b.Function(I32I32, None, c => c.Get(0).Get(1).Store(Op.I32Store8)));
        b.Export("store64_off8", b.Function([ValType.I32, ValType.I64], None, c => c.Get(0).Get(1).Store(Op.I64Store, offset: 8)));
        return b;
    }

    [Fact]
    public void AGuardedMemoryIsZeroedAndKeepsHostAccessesChecked()
    {
        RequireGuards();
        using var memory = LinearMemory.TryAllocateGuarded(2);
        Assert.NotNull(memory);
        Assert.True(memory.IsGuarded);
        Assert.Equal(2 * LinearMemory.PageSize, memory.Size);
        Assert.Equal(0ul, memory.ReadU64(memory.Size - 8));
        memory.WriteU64(memory.Size - 8, 0x0102030405060708);
        Assert.Equal(0x0102030405060708ul, memory.ReadU64(memory.Size - 8));
        Assert.Throws<WasmTrapException>(() => { memory.ReadU8(memory.Size); });

        using var plain = LinearMemory.Allocate(1);
        Assert.False(plain.IsGuarded);
    }

    [Fact]
    public unsafe void TheReservationBehindAGuardedMemoryIsInaccessible()
    {
        RequireGuards();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads /proc/self/maps");
        using var memory = LinearMemory.TryAllocateGuarded(1)!;
        ulong start = (ulong)memory.Pointer, committed = start + memory.Size, end = start + LinearMemory.GuardedReservation;

        // The kernel may merge a mapping with a neighbour of the same protection, so only these hold: the memory is
        // readable and writable up to its size exactly, and everything from there to the reservation's end is mapped
        // with no access (so that nothing else can be mapped there either)
        var maps = File.ReadLines("/proc/self/maps").Select(line =>
        {
            var fields = line.Split(' ', 3);
            var range = fields[0].Split('-');
            return (Start: ulong.Parse(range[0], NumberStyles.HexNumber), End: ulong.Parse(range[1], NumberStyles.HexNumber), Access: fields[1]);
        }).Where(m => m.End > start && m.Start < end).OrderBy(m => m.Start).ToList();

        Assert.True(maps[0].Start <= start);
        Assert.Equal("rw-p", maps[0].Access);
        Assert.Equal(committed, maps[0].End);
        ulong covered = committed;
        foreach (var m in maps.Skip(1))
        {
            Assert.Equal(covered, m.Start);
            Assert.Equal("---p", m.Access);
            covered = m.End;
        }
        Assert.True(covered >= end);
    }

    [Fact]
    public unsafe void AGuardedMemoryAsksForLargePages()
    {
        RequireGuards();
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists("/sys/kernel/mm/transparent_hugepage/enabled"),
            "the request is Linux's (transparent huge pages)");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("NUNKERNEL_HUGEPAGES") == "0", "NUNKERNEL_HUGEPAGES=0 turns the request off");
        using var memory = LinearMemory.TryAllocateGuarded(64)!; // 4 MiB
        ulong start = (ulong)memory.Pointer;

        // Whether the kernel then finds 2 MiB pages depends on the machine; that it was asked shows in the mapping's
        // flags: "hg" (MADV_HUGEPAGE) in the VmFlags of /proc/self/smaps
        string? flags = null;
        bool inMapping = false;
        foreach (string line in File.ReadLines("/proc/self/smaps"))
        {
            int dash = line.IndexOf('-'), space = line.IndexOf(' ');
            if (dash > 0 && space > dash && ulong.TryParse(line.AsSpan(0, dash), NumberStyles.HexNumber, null, out ulong from)
                && ulong.TryParse(line.AsSpan(dash + 1, space - dash - 1), NumberStyles.HexNumber, null, out ulong to))
            {
                inMapping = from <= start && start < to;
            }
            else if (inMapping && line.StartsWith("VmFlags:", StringComparison.Ordinal))
            {
                flags = line;
                break;
            }
        }
        Assert.NotNull(flags);
        Assert.Contains(" hg", flags);
    }

    [Fact]
    public void AGuardedModuleLoadsAndStoresUpToTheLastByte()
    {
        RequireGuards();
        var m = Instantiate(Accessors(new WasmModuleBuilder().Memory(1)), guarded: true);
        Assert.True(m.Compiled.GuardedMemory);
        Assert.True(m.Memory.IsGuarded);

        m.GetFunction<Action<int, long>>("store64_off8")(8, 0x0102030405060708);
        Assert.Equal(0x05060708, m.GetFunction<Func<int, int>>("load32")(16));
        Assert.Equal(0x01020304, m.GetFunction<Func<int, int>>("load32_off4")(16));
        Assert.Equal(0x0102030405060708, m.GetFunction<Func<int, long>>("load64")(16));
        Assert.Equal(0x0708, m.GetFunction<Func<int, int>>("load16u")(16));
        m.GetFunction<Action<int, int>>("store8")(3, 0x1FF);
        Assert.Equal(-1, m.GetFunction<Func<int, int>>("load8s")(3));
        m.GetFunction<Action<int, int>>("store32")(32, -2);
        Assert.Equal(0xFFFFFFFEL, m.GetFunction<Func<int, long>>("load64_32u")(32));

        // The last bytes of the memory
        m.GetFunction<Action<int, long>>("store64_off8")(65520, -2);
        Assert.Equal(-2, m.GetFunction<Func<int, long>>("load64")(65528));
        Assert.Equal(-1, m.GetFunction<Func<int, int>>("load32_off4")(65528));
        m.GetFunction<Action<int, int>>("store8")(65535, 7);
        Assert.Equal(7, m.Memory.ReadU8(65535));
    }

    [Fact]
    public void AGuardedModuleNeedsAGuardedMemory()
    {
        RequireGuards();
        var b = Accessors(new WasmModuleBuilder().ImportMemory("env", "memory", 1));
        using var plain = LinearMemory.Allocate(1);
        var ex = Assert.Throws<InvalidOperationException>(() => Instantiate(b, new WasmImports { Memory = plain }, guarded: true));
        Assert.Contains("guarded", ex.Message);

        using var guarded = LinearMemory.TryAllocateGuarded(1)!;
        guarded.WriteU32(100, 0xCAFEBABE);
        var m = Instantiate(b, new WasmImports { Memory = guarded }, guarded: true);
        Assert.Equal(unchecked((int)0xCAFEBABE), m.GetFunction<Func<int, int>>("load32")(100));
        m.GetFunction<Action<int, int>>("store32")(4, 42);
        Assert.Equal(42u, guarded.ReadU32(4));
    }

    [Fact]
    public void AModuleCompiledWithChecksRunsOnAGuardedMemoryToo()
    {
        RequireGuards();
        using var guarded = LinearMemory.TryAllocateGuarded(1)!;
        var m = Instantiate(Accessors(new WasmModuleBuilder().ImportMemory("env", "memory", 1)), new WasmImports { Memory = guarded }, guarded: false);
        Assert.False(m.Compiled.GuardedMemory);
        m.GetFunction<Action<int, int>>("store32")(65532, 5);
        Assert.Equal(5, m.GetFunction<Func<int, int>>("load32")(65532));
        AssertTrap(() => m.GetFunction<Func<int, int>>("load32")(65533), "out of bounds");
    }

    [Fact]
    public void AddressesAboveTwoGiBAreNotSignExtended()
    {
        RequireGuards();
        // 2 GiB and a page: only the pages touched take memory
        using var memory = LinearMemory.TryAllocateGuarded(0x8001);
        Assert.SkipWhen(memory is null, "2 GiB cannot be committed here");
        var m = Instantiate(Accessors(new WasmModuleBuilder().ImportMemory("env", "memory", 1)), new WasmImports { Memory = memory }, guarded: true);
        m.GetFunction<Action<int, int>>("store32")(unchecked((int)0x80000010), 0x12345678);
        Assert.Equal(0x12345678u, memory!.ReadU32(0x80000010));
        memory.WriteU32(0x80000024, 0x9ABCDEF0);
        Assert.Equal(unchecked((int)0x9ABCDEF0), m.GetFunction<Func<int, int>>("load32_off4")(unchecked((int)0x80000020)));
    }

    [Fact]
    public void ASavedModuleRemembersWhetherItNeedsAGuardedMemory()
    {
        RequireGuards();
        var module = WasmModule.Parse(Accessors(new WasmModuleBuilder().Memory(1)).Build());
        var guarded = CompileSaved(module, out _, guarded: true);
        Assert.True(guarded.GuardedMemory);
        var instance = WasmInstance.Instantiate(guarded, new WasmImports());
        Assert.True(instance.Memory.IsGuarded);
        instance.GetFunction<Action<int, int>>("store32")(65532, 9);
        Assert.Equal(9, instance.GetFunction<Func<int, int>>("load32")(65532));

        Assert.False(CompileSaved(module, out _, guarded: false).GuardedMemory);
    }

    [Fact]
    public void RegionsSplitOffAGuardedFunctionAccessTheMemoryToo()
    {
        RequireGuards();
        // f(n): mem[8 * i] = i for i < n (in a loop, which moves into a method of its own), then the sum of them
        var b = new WasmModuleBuilder().Memory(1);
        b.Export("f", b.Function(I32, I64, c => c
            .Block().Loop()
                .Get(1).Get(0).Op(Op.I32GeU).BrIf(1)
                .Get(1).I32(3).Op(Op.I32Shl).Get(1).Op(Op.I64ExtendI32U).Store(Op.I64Store)
                .Get(1).I32(1).Op(Op.I32Add).Set(1)
                .Br(0)
            .End().End()
            .I32(0).Set(1)
            .Block().Loop()
                .Get(1).Get(0).Op(Op.I32GeU).BrIf(1)
                .Get(2).Get(1).I32(3).Op(Op.I32Shl).Load(Op.I64Load).Op(Op.I64Add).Set(2)
                .Get(1).I32(1).Op(Op.I32Add).Set(1)
                .Br(0)
            .End().End()
            .Get(2), ValType.I32, ValType.I64));
        var module = WasmModule.Parse(b.Build());
        var compiled = WasmCompiler.Compile(module, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.GuardedSplit{Guid.NewGuid():N}",
            Collectible = true,
            SplitFunctions = Forced,
            GuardedMemory = true,
        });
        Assert.True(compiled.SplitRegions > 0);
        var m = WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.Equal(100 * 99 / 2, m.GetFunction<Func<int, long>>("f")(100));
        Assert.Equal(99ul, m.Memory.ReadU64(8 * 99));
    }

    [Fact]
    public void AModuleLinkedToAGuardedHostAccessesItsMemoryUnchecked()
    {
        RequireGuards();
        ValType[] i64x4 = [ValType.I64, ValType.I64, ValType.I64, ValType.I64];
        WasmInstance Host(bool guarded)
        {
            var b = new WasmModuleBuilder().Memory(1).Table(2);
            b.Elements(1, b.Function(i64x4, I64, c => c.I64(-1)));
            b.Export("load64", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load)));
            return Instantiate(b, guarded: guarded);
        }
        // f(x, a, ...) = mem[a + 8] after mem[a] = x and mem[a + 8] = mem[a] * 2
        var jit = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        jit.Export("f", jit.Function(i64x4, I64, c => c
            .Get(1).Op(Op.I32WrapI64).Get(0).Store(Op.I64Store)
            .Get(1).Op(Op.I32WrapI64).Get(1).Op(Op.I32WrapI64).Load(Op.I64Load).I64(2).Op(Op.I64Mul).Store(Op.I64Store, offset: 8)
            .Get(1).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 8)));
        var module = WasmModule.Parse(jit.Build());

        var host = Host(guarded: true);
        var linked = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        var f = linked.Function.CreateDelegate<Func<long, long, long, long, long>>();
        Assert.Equal(42, f(21, 65520, 0, 0));
        Assert.Equal(42, host.GetFunction<Func<int, long>>("load64")(65528));

        // The same module against a host that checks is larger: every access carries its check
        var checkedLinked = WasmCompiler.CompileLinked(module, Host(guarded: false).Compiled, "f");
        Assert.True(linked.ILSize < checkedLinked.ILSize, $"{linked.ILSize} >= {checkedLinked.ILSize}");
    }
}
