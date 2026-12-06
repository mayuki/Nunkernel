using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>The kwvirtio transport, driven the way the kernel drives it.</summary>
public sealed class VirtioHostTests : IDisposable
{
    private const long Version1 = 1L << 32;
    private const int InterruptVring = 1, InterruptConfig = 2;
    private readonly LinearMemory _memory = LinearMemory.Allocate(4);
    private readonly List<string> _log = [];

    /// <summary>A device that answers each chain with its request reversed, at once or when the test says so.</summary>
    private sealed class EchoDevice(bool later = false) : IVirtioDevice
    {
        public readonly List<(Virtqueue Queue, VirtqChain Chain, byte[] Request)> Held = [];
        public Action? ConfigChanged;
        public int Resets;
        public ulong Accepted;
        public byte[] Config = [1, 2, 3, 4, 5, 6];

        public int DeviceId => 42;
        public ulong Features => 0b101;
        public IReadOnlyList<int> QueueSizes { get; } = [VirtioDriver.QueueSize, 16];
        public void Attach(Action configChanged) => ConfigChanged = configChanged;

        public void ReadConfig(int offset, Span<byte> destination)
        {
            if (offset >= Config.Length) return;
            var from = Config.AsSpan(offset);
            from[..Math.Min(from.Length, destination.Length)].CopyTo(destination);
        }

        public void WriteConfig(int offset, ReadOnlySpan<byte> data) => data.CopyTo(Config.AsSpan(offset));
        public void SetFeatures(ulong features) => Accepted = features;
        public void Reset() => Resets++;

        public void Notify(Virtqueue queue)
        {
            while (queue.Pop() is { } chain)
            {
                byte[] request = queue.Read(chain);
                if (later) Held.Add((queue, chain, request));
                else queue.Complete(chain, Reverse(request));
            }
        }

        public void AnswerHeld()
        {
            foreach (var (queue, chain, request) in Held) queue.Complete(chain, Reverse(request));
            Held.Clear();
        }

        private static byte[] Reverse(byte[] data) => [.. data.Reverse()];
    }

    private (VirtioHost Host, VirtioDriver Driver) Create(IVirtioDevice device)
    {
        VirtioDriver? driver = null;
        var host = new VirtioHost(() => _memory, irq => driver!.RaiseIrq(irq), _log.Add);
        host.Add(device);
        driver = new VirtioDriver(_memory, host);
        return (host, driver);
    }

    [Fact]
    public void AKernelWithoutDevicesFindsNone()
    {
        var host = new VirtioHost(() => _memory, _ => { }, _log.Add);
        Assert.False(host.Probed);
        Assert.Equal(0, host.Init(0));
        Assert.True(host.Probed);
        Assert.Equal(0, host.Features(0));
        Assert.Equal(-19, host.SetFeatures(0, Version1)); // ENODEV
        Assert.Equal(0, host.QueueMax(0, 0));
        Assert.Equal(0, host.Interrupt(0));
    }

    [Fact]
    public void TheDevicesAreNumberedInTheOrderTheyWereAdded()
    {
        var device = new EchoDevice();
        var (host, _) = Create(device);
        Assert.Equal(42, host.Init(0));
        Assert.Equal(0, host.Init(1));
        Assert.Equal(0, host.Init(-1));

        Assert.Equal(Version1 | 0b101, host.Features(0));
        Assert.Equal(-22, host.SetFeatures(0, Version1 | 0b010)); // a feature the device did not offer
        Assert.Equal(0, host.SetFeatures(0, Version1 | 0b001));
        Assert.Equal((ulong)Version1 | 0b001, device.Accepted);

        Assert.Equal(VirtioDriver.QueueSize, host.QueueMax(0, 0));
        Assert.Equal(16, host.QueueMax(0, 1));
        Assert.Equal(0, host.QueueMax(0, 2));
    }

    [Fact]
    public void TheConfigSpaceIsCopiedToAndFromKernelMemory()
    {
        var device = new EchoDevice();
        var (host, _) = Create(device);
        const ulong buffer = 0x800;
        _memory.GetSpan(buffer, 8).Fill(0xEE);
        host.Config(0, 2, (long)buffer, 8, 0);
        Assert.Equal([3, 4, 5, 6, 0, 0, 0, 0], _memory.GetSpan(buffer, 8).ToArray()); // past the end reads 0

        _memory.Write(buffer, [9, 8]);
        host.Config(0, 1, (long)buffer, 2, 1);
        Assert.Equal([1, 9, 8, 4, 5, 6], device.Config);
    }

    [Fact]
    public void AQueueNeedsRingsInsideTheMemory()
    {
        var (host, _) = Create(new EchoDevice());
        long desc = (long)VirtioDriver.Desc(0), avail = (long)VirtioDriver.Avail(0), used = (long)VirtioDriver.Used(0);
        Assert.Equal(-2, host.QueueSet(0, 2, 8, desc, avail, used));   // ENOENT: no such queue
        Assert.Equal(-22, host.QueueSet(0, 0, 16, desc, avail, used)); // larger than the device takes
        Assert.Equal(-22, host.QueueSet(0, 0, 6, desc, avail, used));  // not a power of two
        Assert.Equal(-22, host.QueueSet(0, 0, 8, desc, avail, (long)_memory.Size - 8));
        Assert.Equal(0, host.QueueSet(0, 0, 8, desc, avail, used));
        Assert.Equal(0, host.QueueSet(0, 0, 0, 0, 0, 0)); // taken down
    }

    [Fact]
    public void AnAnswerDuringTheNotificationIsInTheRingWhenItReturns()
    {
        var (host, driver) = Create(new EchoDevice());
        driver.Start(queues: 2);
        ushort head = driver.Add(0, [1, 2, 3, 4, 5], responseSize: 16);
        Assert.Equal(0, driver.UsedIndex(0));
        driver.Notify(0);

        var used = driver.Reap(0);
        Assert.NotNull(used);
        Assert.Equal(head, used.Value.Head);
        Assert.Equal([5, 4, 3, 2, 1], used.Value.Response);
        Assert.Equal([VirtioHost.Irq], driver.Irqs);
        Assert.Equal(InterruptVring, host.Interrupt(0));
        Assert.Equal(0, host.Interrupt(0)); // read and cleared
        Assert.Equal(new VirtioStatistics(Notifies: 1, Completions: 1, Interrupts: 1), host.Statistics);

        // An answer longer than the chain's writable bytes is cut
        driver.Add(0, new byte[32], responseSize: 4);
        driver.Notify(0);
        Assert.Equal(4, driver.Reap(0)!.Value.Response.Length);
    }

    [Fact]
    public void ADriverThatLooksItselfGetsNoInterrupt()
    {
        var (host, driver) = Create(new EchoDevice());
        driver.Start(queues: 1);
        _memory.WriteU16(VirtioDriver.Avail(0), 1); // VIRTQ_AVAIL_F_NO_INTERRUPT
        driver.Add(0, [7], responseSize: 4);
        driver.Notify(0);
        Assert.Equal([7], driver.Reap(0)!.Value.Response);
        Assert.Empty(driver.Irqs);
        Assert.Equal(0, host.Interrupt(0));
    }

    [Fact]
    public async Task AnAnswerFromAnotherThreadIsWrittenWhenTheKernelTakesTheInterrupt()
    {
        var device = new EchoDevice(later: true);
        var (host, driver) = Create(device);
        driver.Start(queues: 1);
        _memory.WriteU16(VirtioDriver.Avail(0), 1); // even for a driver that asked for no interrupts
        driver.Add(0, [1, 2], responseSize: 8);
        driver.Add(0, [3, 4], responseSize: 8);
        driver.Notify(0);
        Assert.Null(driver.Reap(0));
        Assert.Empty(driver.Irqs);

        await Task.Run(device.AnswerHeld, TestContext.Current.CancellationToken);
        // The rings are the kernel's until it asks: one interrupt for both answers, nothing written yet
        Assert.Equal([VirtioHost.Irq], driver.Irqs);
        Assert.Equal(0, driver.UsedIndex(0));

        Assert.Equal(InterruptVring, host.Interrupt(0));
        Assert.Equal([2, 1], driver.Reap(0)!.Value.Response);
        Assert.Equal([4, 3], driver.Reap(0)!.Value.Response);
        Assert.Equal(0, host.Interrupt(0));
    }

    [Fact]
    public void AConfigChangeInterruptsARunningDriver()
    {
        var device = new EchoDevice();
        var (host, driver) = Create(device);
        device.ConfigChanged!();
        Assert.Empty(driver.Irqs); // no driver yet

        driver.Start(queues: 1);
        device.ConfigChanged!();
        Assert.Equal([VirtioHost.Irq], driver.Irqs);
        Assert.Equal(InterruptConfig, host.Interrupt(0));
        Assert.Equal(0, host.Interrupt(0));
    }

    [Fact]
    public void AResetForgetsTheQueuesAndWhatWasNotAnswered()
    {
        var device = new EchoDevice(later: true);
        var (host, driver) = Create(device);
        driver.Start(queues: 1);
        Assert.Equal(1, device.Resets); // a driver starts with one
        driver.Add(0, [1], responseSize: 4);
        driver.Notify(0);
        var held = device.Held[0];

        host.Status(0, 0);
        Assert.Equal(2, device.Resets);
        Assert.False(held.Queue.Alive);
        // The answer to a command from before the reset goes nowhere: the rings may be freed memory now
        device.AnswerHeld();
        Assert.Equal(0, host.Interrupt(0));
        Assert.Equal(0, driver.UsedIndex(0));
        driver.Notify(0); // and a notification of a queue that is gone is ignored
    }

    [Theory]
    [InlineData("loop")]
    [InlineData("head")]
    [InlineData("outside")]
    [InlineData("indirect")]
    public void AMalformedChainStopsTheDeviceUntilItIsReset(string what)
    {
        var device = new EchoDevice();
        var (host, driver) = Create(device);
        driver.Start(queues: 1);
        driver.Add(0, [1], responseSize: 4);
        switch (what)
        {
            case "loop":
                driver.Descriptor(0, 0, VirtioDriver.RequestAt(0), 1, flags: 1, next: 0);
                break;
            case "head":
                _memory.WriteU16(VirtioDriver.Avail(0) + 4, 99);
                break;
            case "outside":
                driver.Descriptor(0, 0, _memory.Size - 2, 4, flags: 0, next: 0);
                break;
            case "indirect":
                driver.Descriptor(0, 0, VirtioDriver.RequestAt(0), 16, flags: 4, next: 0);
                break;
        }
        driver.Notify(0);
        Assert.Null(driver.Reap(0));
        Assert.Contains(_log, l => l.Contains("the device stops"));

        // Nothing more is taken until the driver resets the device and sets its queues up again
        driver.Add(0, [2], responseSize: 4);
        driver.Notify(0);
        Assert.Null(driver.Reap(0));

        driver.Start(queues: 1);
        driver.Add(0, [3], responseSize: 4);
        driver.Notify(0);
        Assert.Equal([3], driver.Reap(0)!.Value.Response);
    }

    public void Dispose() => _memory.Dispose();
}
