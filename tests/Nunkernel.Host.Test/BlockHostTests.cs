using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>The kwblk request protocol, driven the way the kernel drives it.</summary>
public sealed class BlockHostTests : IDisposable
{
    private const int OpRead = 0, OpWrite = 1, OpFlush = 2;
    private const ulong Req = 0x1000, Buf1 = 0x4000, Buf2 = 0x8000, Info = 0x200;
    private readonly LinearMemory _memory = LinearMemory.Allocate(1);
    private readonly List<int> _irqs = [];
    private readonly List<string> _log = [];

    private BlockHost Create(params IBlockDevice[] disks)
        => new(disks, () => _memory, irq => { lock (_irqs) _irqs.Add(irq); }, _log.Add);

    /// <summary>struct kwblk_req: dev u32, op u32, sector u64, bytes u64, nr_segs u32, status s32, segs[] { addr u64, len u64 }.</summary>
    private void Request(int dev, int op, long sector, params (ulong Addr, int Length)[] segments)
    {
        _memory.WriteU32(Req, (uint)dev);
        _memory.WriteU32(Req + 4, (uint)op);
        _memory.WriteU64(Req + 8, (ulong)sector);
        _memory.WriteU64(Req + 16, (ulong)segments.Sum(s => s.Length));
        _memory.WriteU32(Req + 24, (uint)segments.Length);
        _memory.WriteU32(Req + 28, 0xDEAD);
        for (int i = 0; i < segments.Length; i++)
        {
            _memory.WriteU64(Req + 32 + 16 * (ulong)i, segments[i].Addr);
            _memory.WriteU64(Req + 40 + 16 * (ulong)i, (ulong)segments[i].Length);
        }
    }

    [Fact]
    public void InfoDescribesTheDisks()
    {
        using var disk = new MemoryBlockDevice(1 << 20, readOnly: true);
        var host = Create(disk);
        Assert.Equal(0, host.Info(0, (long)Info));
        Assert.Equal(1UL << 20, _memory.ReadU64(Info));
        Assert.Equal(1u, _memory.ReadU32(Info + 8) & 1); // read-only
        Assert.Equal(512u, _memory.ReadU32(Info + 12));
        Assert.Equal(-19, host.Info(1, (long)Info)); // ENODEV
    }

    [Fact]
    public void SynchronousRequestsScatterAndGather()
    {
        using var disk = new MemoryBlockDevice(1 << 20);
        var host = Create(disk);
        _memory.Write(Buf1, Enumerable.Repeat((byte)0xAA, 512).ToArray());
        _memory.Write(Buf2, Enumerable.Repeat((byte)0xBB, 1024).ToArray());
        Request(0, OpWrite, 8, (Buf1, 512), (Buf2, 1024));
        Assert.Equal(0, host.Submit((long)Req));

        _memory.Write(Buf1, new byte[1536]);
        Request(0, OpRead, 8, (Buf1, 1536));
        Assert.Equal(0, host.Submit((long)Req));
        Assert.Equal([.. Enumerable.Repeat((byte)0xAA, 512), .. Enumerable.Repeat((byte)0xBB, 1024)], _memory.GetSpan(Buf1, 1536).ToArray());

        Request(0, OpFlush, 0);
        Assert.Equal(0, host.Submit((long)Req));
        Assert.Empty(_irqs); // synchronous completions need no IRQ
        Assert.Equal(0, host.Reap());
    }

    [Fact]
    public void ErrorsAreReturnedAsNegativeErrno()
    {
        using var ro = new MemoryBlockDevice(4096, readOnly: true);
        var host = Create(ro);
        Request(0, OpWrite, 0, (Buf1, 512));
        Assert.Equal(-30, host.Submit((long)Req)); // EROFS
        Request(0, OpRead, 8, (Buf1, 512));
        Assert.Equal(-5, host.Submit((long)Req));  // EIO: past the end
        Request(3, OpRead, 0, (Buf1, 512));
        Assert.Equal(-19, host.Submit((long)Req)); // ENODEV
        Request(0, 99, 0);
        Assert.Equal(-95, host.Submit((long)Req)); // EOPNOTSUPP
    }

    /// <summary>A disk whose reads complete when the test says so.</summary>
    private sealed class SlowDisk : IBlockDevice
    {
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Capacity => 1 << 20;
        public bool IsReadOnly => false;
        public BlockDeviceFeatures Features => BlockDeviceFeatures.None;

        public async ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Gate.Task;
            buffer.Span.Fill(0x5A);
        }

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("broken disk");

        public void Dispose() { }
    }

    [Fact]
    public async Task AsynchronousRequestsCompleteThroughTheIrq()
    {
        var disk = new SlowDisk();
        var host = Create(disk);
        Request(0, OpRead, 0, (Buf1, 512));
        Assert.Equal(1, host.Submit((long)Req)); // in flight
        Assert.Equal(0, host.Reap());
        Assert.Equal(1, host.InFlight);

        disk.Gate.SetResult();
        Assert.True(SpinWait.SpinUntil(() => host.InFlight == 0, TimeSpan.FromSeconds(10)));
        await Task.Yield();
        Assert.Equal((long)Req, host.Reap());
        Assert.Equal(0u, _memory.ReadU32(Req + 28)); // status
        Assert.Equal(0x5A, _memory.ReadU8(Buf1 + 100));
        lock (_irqs) Assert.Equal([BlockHost.Irq], _irqs);

        Request(0, OpWrite, 0, (Buf1, 512));
        Assert.Equal(-5, host.Submit((long)Req)); // a failing device is EIO
        Assert.Contains(_log, l => l.Contains("broken disk"));
    }

    public void Dispose() => _memory.Dispose();
}
