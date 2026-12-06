using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// The atomic instructions of the threads proposal (0xFE) on a shared memory: what an SMP kernel's CPUs, each an
/// instance of the module on a thread of its own, order their work with.
/// </summary>
public class AtomicTests
{
    private static readonly ValType[] I32I64 = [ValType.I32, ValType.I64];

    /// <summary>A module with f(address, operand) for one instruction, and plain accessors of the same memory.</summary>
    private static WasmInstance Module(Action<WasmModuleBuilder> functions, bool shared = true)
    {
        var b = shared ? new WasmModuleBuilder().Memory(1, 1, shared: true) : new WasmModuleBuilder().Memory(1);
        b.Export("get", b.Function(I32, I64, c => c.Get(0).Load(Op.I64Load)));
        b.Export("set", b.Function(I32I64, None, c => c.Get(0).Get(1).Store(Op.I64Store)));
        functions(b);
        return Instantiate(b);
    }

    private static readonly int[] s_group = [4, 8, 1, 2, 1, 2, 4];

    private static ulong Mask(int size) => size == 8 ? ulong.MaxValue : (1UL << (size * 8)) - 1;

    [Fact]
    public void LoadsZeroExtendAndStoresWrap()
    {
        var m = Module(b =>
        {
            for (int i = 0; i < 7; i++)
            {
                bool wide = i is 1 or >= 4;
                int load = Atomic.I32Load + i, store = Atomic.I32Store + i;
                b.Export($"load{i}", b.Function(I32, I64, c => { c.Get(0).Atomic(load, offset: 8); if (!wide) c.Op(Op.I64ExtendI32U); }));
                b.Export($"store{i}", b.Function(I32I64, None, c => { c.Get(0).Get(1); if (!wide) c.Op(Op.I32WrapI64); c.Atomic(store, offset: 8); }));
            }
        });
        var get = m.GetFunction<Func<int, long>>("get");
        var set = m.GetFunction<Action<int, long>>("set");
        const long pattern = unchecked((long)0xF1E2D3C4B5A69788);
        for (int i = 0; i < 7; i++)
        {
            int size = s_group[i];
            set(24, pattern);
            Assert.Equal(pattern & (long)Mask(size), m.GetFunction<Func<int, long>>($"load{i}")(16));
            // A store writes its width of the value and leaves the bytes after it
            set(24, 0x1111111111111111);
            m.GetFunction<Action<int, long>>($"store{i}")(16, pattern);
            Assert.Equal((0x1111111111111111 & ~(long)Mask(size)) | (pattern & (long)Mask(size)), get(24));
        }
    }

    public static TheoryData<int, long, long, long> Operations => new()
    {
        // The group's first sub-opcode, the value in memory, the operand, the result in memory (before it is cut to the width)
        { Atomic.Add, 0x00FF_FFFF_FFFF_FFF0, 0x11, 0x0100_0000_0000_0001 },
        { Atomic.Sub, 0x0100_0000_0000_0001, 0x11, 0x00FF_FFFF_FFFF_FFF0 },
        { Atomic.And, 0x0F0F_F0F0_3C3C_55AA, 0x00FF_0FF0_F00F_0FF0, 0x000F_00F0_300C_05A0 },
        { Atomic.Or, 0x0F0F_F0F0_3C3C_55AA, 0x00FF_0FF0_F00F_0FF0, 0x0FFF_FFF0_FC3F_5FFA },
        { Atomic.Xor, 0x0F0F_F0F0_3C3C_55AA, 0x00FF_0FF0_F00F_0FF0, 0x0FF0_FF00_CC33_5A5A },
        { Atomic.Exchange, 0x0F0F_F0F0_3C3C_55AA, 0x1234_5678_9ABC_DEF0, 0x1234_5678_9ABC_DEF0 },
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public void AReadModifyWriteReturnsTheOldValueAtEveryWidth(int group, long before, long operand, long after)
    {
        var m = Module(b =>
        {
            for (int i = 0; i < 7; i++)
            {
                bool wide = i is 1 or >= 4;
                int sub = group + i;
                b.Export($"f{i}", b.Function(I32I64, I64, c =>
                {
                    c.Get(0).Get(1);
                    if (!wide) c.Op(Op.I32WrapI64);
                    c.Atomic(sub);
                    if (!wide) c.Op(Op.I64ExtendI32U);
                }));
            }
        });
        var get = m.GetFunction<Func<int, long>>("get");
        var set = m.GetFunction<Action<int, long>>("set");
        for (int i = 0; i < 7; i++)
        {
            long mask = (long)Mask(s_group[i]);
            // Bytes around the value are not its business
            set(32, unchecked((long)0xEEEE_EEEE_EEEE_EEEE));
            set(40, before & mask | ~mask & unchecked((long)0xEEEE_EEEE_EEEE_EEEE));
            long old = m.GetFunction<Func<int, long, long>>($"f{i}")(40, operand);
            Assert.Equal(before & mask, old);
            Assert.Equal(after & mask | ~mask & unchecked((long)0xEEEE_EEEE_EEEE_EEEE), get(40));
            Assert.Equal(unchecked((long)0xEEEE_EEEE_EEEE_EEEE), get(32));
        }
    }

    [Fact]
    public void ACompareExchangeStoresOnlyWhenTheValueIsTheExpectedOne()
    {
        var m = Module(b =>
        {
            for (int i = 0; i < 7; i++)
            {
                bool wide = i is 1 or >= 4;
                int sub = Atomic.CompareExchange + i;
                b.Export($"f{i}", b.Function([ValType.I32, ValType.I64, ValType.I64], I64, c =>
                {
                    c.Get(0).Get(1);
                    if (!wide) c.Op(Op.I32WrapI64);
                    c.Get(2);
                    if (!wide) c.Op(Op.I32WrapI64);
                    c.Atomic(sub);
                    if (!wide) c.Op(Op.I64ExtendI32U);
                }));
            }
        });
        var get = m.GetFunction<Func<int, long>>("get");
        var set = m.GetFunction<Action<int, long>>("set");
        const long value = 0x0123_4567_89AB_CDEF, replacement = 0x1122_3344_5566_7788;
        for (int i = 0; i < 7; i++)
        {
            long mask = (long)Mask(s_group[i]);
            var f = m.GetFunction<Func<int, long, long, long>>($"f{i}");
            set(48, value);
            // Another value: nothing is stored, and what is there comes back
            Assert.Equal(value & mask, f(48, (value & mask) ^ 1, replacement));
            Assert.Equal(value, get(48));
            // The expected value is cut to the width before it is compared
            Assert.Equal(value & mask, f(48, value, replacement));
            Assert.Equal(value & ~mask | replacement & mask, get(48));
        }
    }

    [Fact]
    public void AnUnalignedAtomicAccessTraps()
    {
        var m = Module(b =>
        {
            b.Export("load32", b.Function(I32, I32, c => c.Get(0).Atomic(Atomic.I32Load)));
            b.Export("load16", b.Function(I32, I32, c => c.Get(0).Atomic(Atomic.I32Load16U)));
            b.Export("load8", b.Function(I32, I32, c => c.Get(0).Atomic(Atomic.I32Load8U)));
            b.Export("store64", b.Function(I32I64, None, c => c.Get(0).Get(1).Atomic(Atomic.I64Store)));
            b.Export("add64_off4", b.Function(I32I64, I64, c => c.Get(0).Get(1).Atomic(Atomic.Add + 1, offset: 4)));
            b.Export("notify", b.Function(I32, I32, c => c.Get(0).I32(1).Atomic(Atomic.Notify)));
        });
        AssertTrap(() => m.GetFunction<Func<int, int>>("load32")(2), "unaligned atomic");
        AssertTrap(() => m.GetFunction<Func<int, int>>("load16")(1), "unaligned atomic");
        AssertTrap(() => m.GetFunction<Action<int, long>>("store64")(4, 1), "unaligned atomic");
        // The offset counts: 8 + 4 is not a multiple of 8, 4 + 4 is
        AssertTrap(() => m.GetFunction<Func<int, long, long>>("add64_off4")(8, 1), "unaligned atomic");
        Assert.Equal(0, m.GetFunction<Func<int, long, long>>("add64_off4")(4, 1));
        AssertTrap(() => m.GetFunction<Func<int, int>>("notify")(6), "unaligned atomic");
        Assert.Equal(0, m.GetFunction<Func<int, int>>("load8")(3));
        Assert.Equal(0, m.GetFunction<Func<int, int>>("load16")(2));
    }

    [Fact]
    public void AnAtomicAccessOutOfBoundsTraps()
    {
        RequireBoundsChecks();
        var m = Module(b =>
        {
            b.Export("load32", b.Function(I32, I32, c => c.Get(0).Atomic(Atomic.I32Load)));
            b.Export("add64", b.Function(I32I64, I64, c => c.Get(0).Get(1).Atomic(Atomic.Add + 1)));
        });
        Assert.Equal(0, m.GetFunction<Func<int, int>>("load32")(65532));
        AssertTrap(() => m.GetFunction<Func<int, int>>("load32")(65536), "out of bounds");
        AssertTrap(() => m.GetFunction<Func<int, long, long>>("add64")(65536, 1), "out of bounds");
        AssertTrap(() => m.GetFunction<Func<int, int>>("load32")(-4), "out of bounds");
    }

    private static WasmInstance Waiter(bool shared = true) => Module(b =>
    {
        b.Export("wait32", b.Function([ValType.I32, ValType.I32, ValType.I64], I32, c => c.Get(0).Get(1).Get(2).Atomic(Atomic.Wait32)));
        b.Export("wait64", b.Function([ValType.I32, ValType.I64, ValType.I64], I32, c => c.Get(0).Get(1).Get(2).Atomic(Atomic.Wait64)));
        b.Export("notify", b.Function(I32I32, I32, c => c.Get(0).Get(1).Atomic(Atomic.Notify)));
        b.Export("store32", b.Function(I32I32, None, c => c.Get(0).Get(1).Atomic(Atomic.I32Store)));
        b.Export("fence", b.Function(I32, I32, c => c.Atomic(Atomic.Fence).Get(0)));
    }, shared);

    [Fact]
    public void AWaitComparesFirstAndTimesOut()
    {
        var m = Waiter();
        var wait32 = m.GetFunction<Func<int, int, long, int>>("wait32");
        var wait64 = m.GetFunction<Func<int, long, long, int>>("wait64");
        m.GetFunction<Action<int, long>>("set")(64, 7);
        // Another value than the expected one: "not-equal" (1), without waiting
        Assert.Equal(1, wait32(64, 8, -1));
        Assert.Equal(1, wait64(64, 8, -1));
        // The expected value and nobody to notify: "timed-out" (2)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(2, wait32(64, 7, 20_000_000));
        Assert.True(sw.ElapsedMilliseconds >= 15, $"waited {sw.ElapsedMilliseconds} ms");
        Assert.Equal(2, wait64(64, 7, 0));
        // A wait64 queues in the table of waiters on every platform (so does a wait32 where there are no futexes):
        // its timeout counts in milliseconds, and one below a millisecond is spent yielding
        sw.Restart();
        Assert.Equal(2, wait64(64, 7, 20_000_000));
        Assert.InRange(sw.ElapsedMilliseconds, 15, 2000);
        sw.Restart();
        Assert.Equal(2, wait64(64, 7, 200_000));
        Assert.InRange(sw.Elapsed.TotalMilliseconds, 0.15, 1000);
        // Nobody waits: nobody is woken
        Assert.Equal(0, m.GetFunction<Func<int, int, int>>("notify")(64, 5));
        Assert.Equal(3, m.GetFunction<Func<int, int>>("fence")(3));
    }

    [Fact]
    public void ANotifyWakesAsManyWaitersAsAsked()
    {
        var m = Waiter();
        var wait32 = m.GetFunction<Func<int, int, long, int>>("wait32");
        var notify = m.GetFunction<Func<int, int, int>>("notify");
        var results = new int[3];
        var threads = new Thread[3];
        for (int i = 0; i < threads.Length; i++)
        {
            int n = i;
            // Two wait at 128, one at 136
            threads[i] = new Thread(() => results[n] = wait32(n == 2 ? 136 : 128, 0, 30_000_000_000L)) { IsBackground = true };
            threads[i].Start();
        }

        // One of the two at 128, once it waits; a notify elsewhere wakes neither
        int woken = 0;
        for (int tries = 0; tries < 2000 && woken == 0; tries++)
        {
            Assert.Equal(0, notify(256, 10));
            woken = notify(128, 1);
            if (woken == 0) Thread.Sleep(1);
        }
        Assert.Equal(1, woken);
        // Then all that are left there, which is one (it may not wait yet)
        woken = 0;
        for (int tries = 0; tries < 2000 && woken == 0; tries++)
        {
            woken = notify(128, int.MaxValue);
            if (woken == 0) Thread.Sleep(1);
        }
        Assert.Equal(1, woken);
        Assert.True(threads[0].Join(10_000) && threads[1].Join(10_000));
        Assert.Equal(new[] { 0, 0 }, results[..2]);

        // The waiter at 136 is still there
        Assert.False(threads[2].Join(20));
        for (int tries = 0; tries < 2000 && notify(136, 1) == 0; tries++) Thread.Sleep(1);
        Assert.True(threads[2].Join(10_000));
        Assert.Equal(0, results[2]);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void AStoreBeforeTheNotifyIsNotMissedByAWaiter(bool wide)
    {
        // The pattern of every lock: wait while the word is 0; another thread stores 1 and notifies. Whichever comes
        // first, the waiter returns: woken (0), or because the word is not 0 any more (1). A wait64 queues in the
        // table on every platform; a wait32 is a futex where there are futexes
        var m = Waiter();
        var wait32 = m.GetFunction<Func<int, int, long, int>>("wait32");
        var wait64 = m.GetFunction<Func<int, long, long, int>>("wait64");
        var notify = m.GetFunction<Func<int, int, int>>("notify");
        var store32 = m.GetFunction<Action<int, int>>("store32");
        for (int round = 0; round < 300; round++)
        {
            store32(192, 0);
            int result = -1;
            var waiter = new Thread(() => result = wide ? wait64(192, 0, 30_000_000_000L) : wait32(192, 0, 30_000_000_000L)) { IsBackground = true };
            waiter.Start();
            if (round % 3 == 1) Thread.Yield();
            if (round % 3 == 2) Thread.SpinWait(round * 20);
            store32(192, 1);
            notify(192, 1);
            Assert.True(waiter.Join(10_000), $"round {round}: the waiter was not woken");
            Assert.InRange(result, 0, 1);
        }
    }

    [Fact]
    public void ANotifyWakesWaitersOfBothWidths()
    {
        var m = Waiter();
        var wait32 = m.GetFunction<Func<int, int, long, int>>("wait32");
        var wait64 = m.GetFunction<Func<int, long, long, int>>("wait64");
        var notify = m.GetFunction<Func<int, int, int>>("notify");
        int narrow = -1, wide = -1;
        Thread[] threads =
        [
            new(() => narrow = wait32(320, 0, 30_000_000_000L)) { IsBackground = true },
            new(() => wide = wait64(320, 0, 30_000_000_000L)) { IsBackground = true },
        ];
        foreach (var t in threads) t.Start();
        int woken = 0;
        for (int tries = 0; tries < 4000 && woken < 2; tries++)
        {
            woken += notify(320, 2 - woken);
            if (woken < 2) Thread.Sleep(1);
        }
        Assert.Equal(2, woken);
        Assert.True(threads[0].Join(10_000) && threads[1].Join(10_000));
        Assert.Equal((0, 0), (narrow, wide));
    }

    [Fact]
    public void TheInstructionsHaveTheirNames()
    {
        (int Sub, string Name)[] names =
        [
            (Atomic.Notify, "memory.atomic.notify"), (Atomic.Wait32, "memory.atomic.wait32"), (Atomic.Wait64, "memory.atomic.wait64"), (Atomic.Fence, "atomic.fence"),
            (Atomic.I32Load, "i32.atomic.load"), (Atomic.I64Load, "i64.atomic.load"), (Atomic.I32Load8U, "i32.atomic.load8_u"), (Atomic.I64Load32U, "i64.atomic.load32_u"),
            (Atomic.I32Store, "i32.atomic.store"), (Atomic.I32Store16, "i32.atomic.store16"), (Atomic.I64Store32, "i64.atomic.store32"),
            (Atomic.Add, "i32.atomic.rmw.add"), (Atomic.Add + 3, "i32.atomic.rmw16.add_u"), (Atomic.Sub + 1, "i64.atomic.rmw.sub"), (Atomic.And + 2, "i32.atomic.rmw8.and_u"),
            (Atomic.Or + 4, "i64.atomic.rmw8.or_u"), (Atomic.Xor + 5, "i64.atomic.rmw16.xor_u"), (Atomic.Exchange + 6, "i64.atomic.rmw32.xchg_u"),
            (Atomic.CompareExchange, "i32.atomic.rmw.cmpxchg"), (Atomic.CompareExchange + 6, "i64.atomic.rmw32.cmpxchg_u"),
        ];
        foreach (var (sub, name) in names)
        {
            Assert.Equal(name, AtomicInstructions.Name(sub));
            Assert.Equal(name, OpcodeInfo.GetName((ushort)(Instruction.AtomicBase + sub)));
            if (sub != Atomic.Fence) Assert.Equal(Atomic.Size(sub), AtomicInstructions.Size(sub));
        }
        Assert.False(AtomicInstructions.IsValid(0x04));
        Assert.False(AtomicInstructions.IsValid(0x4F));
        Assert.Throws<WasmFormatException>(() => WasmModule.Parse(Unknown(0x4F)).Bodies.ForEach(Decode));
        // An alignment that is not the access's size is no atomic access
        Assert.Throws<WasmFormatException>(() => WasmModule.Parse(Unknown(Atomic.I32Load, align: 1)).Bodies.ForEach(Decode));

        static byte[] Unknown(int sub, int align = 2)
        {
            var b = new WasmModuleBuilder().Memory(1, 1, shared: true);
            b.Export("f", b.Function(I32, I32, c => c.Get(0).Op(0xFE, (byte)sub, (byte)align, 0x00)));
            return b.Build();
        }

        static void Decode(FunctionBody body)
        {
            var reader = new InstructionReader(body.Code.Span);
            while (reader.Read(out _)) { }
        }
    }

    [Fact]
    public void AWaitOnAMemoryThatIsNotSharedTraps()
    {
        var m = Waiter(shared: false);
        AssertTrap(() => m.GetFunction<Func<int, int, long, int>>("wait32")(64, 0, 0), "not shared");
        AssertTrap(() => m.GetFunction<Func<int, long, long, int>>("wait64")(64, 0, 0), "not shared");
        // The other instructions work there as they do on a shared one
        Assert.Equal(0, m.GetFunction<Func<int, int, int>>("notify")(64, 1));
        m.GetFunction<Action<int, int>>("store32")(64, 5);
        Assert.Equal(5, m.GetFunction<Func<int, long>>("get")(64));
    }

    [Fact]
    public void ThreadsAddToOneCounterWithoutLosingAny()
    {
        var m = Module(b =>
        {
            // loop: counter32 += 1 (atomically), counter16 += 1 (it wraps), plain += 1 (it loses some); n times
            b.Export("run", b.Function(I32, None, c => c
                .Loop()
                    .I32(64).I32(1).Atomic(Atomic.Add).Drop()
                    .I32(72).I32(1).Atomic(Atomic.Add + 3).Drop()
                    .I32(80).I64(1).Atomic(Atomic.Add + 1).Drop()
                    .Get(0).I32(1).Op(Op.I32Sub).Tee(0).BrIf(0)
                .End()));
        });
        const int threads = 4, each = 200_000;
        var run = m.GetFunction<Action<int>>("run");
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() => run(each))).ToArray();
        foreach (var w in workers) w.Start();
        foreach (var w in workers) w.Join();
        var get = m.GetFunction<Func<int, long>>("get");
        Assert.Equal(threads * each, get(64));
        Assert.Equal(threads * each & 0xFFFF, get(72));
        Assert.Equal(threads * each, get(80));
    }
}
