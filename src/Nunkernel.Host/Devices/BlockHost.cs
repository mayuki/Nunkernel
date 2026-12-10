using System.Buffers;
using Nunkernel.Host;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Devices;

/// <summary>
/// The host side of kwblk (drivers/block/kwblk.c; upstream js/core/block.ts). The kernel describes a request in guest
/// memory and calls <c>wasm_driver_block_submit</c>, which must not block. A request that completes synchronously
/// returns its status (0 or -errno); otherwise submit returns 1, and once the device finishes, the status is written
/// into the request, the request is queued for <c>wasm_driver_block_reap</c> and the block IRQ is raised.
/// The request's pages stay pinned until the kernel reaps it.
/// </summary>
internal sealed class BlockHost
{
    public const int Irq = 3;
    private const int MaxDevices = 16;
    private const int OpRead = 0, OpWrite = 1, OpFlush = 2, OpDiscard = 3, OpWriteZeroes = 4;
    private const int FlagReadOnly = 1;
    private const int EIO = 5, ENODEV = 19, EROFS = 30, EOPNOTSUPP = 95;
    // struct kwblk_req (packed): dev u32 @0, op u32 @4, sector u64 @8, bytes u64 @16, nr_segs u32 @24,
    // status s32 @28, segs[] { addr u64, len u64 } @32
    private const int ReqStatus = 28, ReqSegs = 32;

    private readonly IBlockDevice[] _disks;
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Queue<long> _done = new();
    private int _inflight;

    public BlockHost(IReadOnlyList<IBlockDevice> disks, Func<LinearMemory> memory, Action<int> raiseIrq, Action<string> log)
    {
        if (disks.Count > MaxDevices) throw new ArgumentException($"at most {MaxDevices} disks", nameof(disks));
        _disks = [.. disks];
        _memory = memory;
        _raiseIrq = raiseIrq;
        _log = log;
    }

    public long Reads, Writes, Flushes, Discards, AsyncRequests, BytesRead, BytesWritten;

    public int InFlight => Volatile.Read(ref _inflight);

    /// <summary>Requests in flight, or completed and not reaped yet, which a snapshot would lose.</summary>
    public bool Busy
    {
        get
        {
            lock (_lock) return Volatile.Read(ref _inflight) > 0 || _done.Count > 0;
        }
    }

    /// <summary>wasm_driver_block_info(dev, info): size u64 @0, flags u32 @8, block size u32 @12.</summary>
    public int Info(int dev, long info)
    {
        if ((uint)dev >= (uint)_disks.Length) return -ENODEV;
        var d = _disks[dev];
        var mem = _memory();
        int flags = (int)d.Features & ~FlagReadOnly;
        if (d.IsReadOnly) flags |= FlagReadOnly;
        mem.WriteU64((ulong)info, (ulong)d.Capacity);
        mem.WriteU32((ulong)info + 8, (uint)flags);
        mem.WriteU32((ulong)info + 12, (uint)d.BlockSize);
        return 0;
    }

    /// <summary>wasm_driver_block_reap(): the next completed asynchronous request, or 0.</summary>
    public long Reap()
    {
        lock (_lock) return _done.TryDequeue(out long req) ? req : 0;
    }

    /// <summary>wasm_driver_block_submit(req).</summary>
    public unsafe int Submit(long req)
    {
        var mem = _memory();
        ulong p = (ulong)req;
        int dev = (int)mem.ReadU32(p);
        int op = (int)mem.ReadU32(p + 4);
        long offset = (long)mem.ReadU64(p + 8) * 512;
        long bytes = (long)mem.ReadU64(p + 16);
        int segments = (int)mem.ReadU32(p + 24);
        if ((uint)dev >= (uint)_disks.Length) return -ENODEV;
        var disk = _disks[dev];
        if (op != OpFlush && (offset < 0 || bytes < 0 || offset + bytes > disk.Capacity)) return -EIO;
        if (op == OpWrite && disk.IsReadOnly) return -EROFS;

        Memory<byte>[] buffers = [];
        if (op is OpRead or OpWrite)
        {
            buffers = new Memory<byte>[segments];
            for (int i = 0; i < segments; i++)
            {
                ulong addr = mem.ReadU64(p + ReqSegs + 16 * (ulong)i);
                int len = (int)mem.ReadU64(p + ReqSegs + 16 * (ulong)i + 8);
                mem.GetSpan(addr, len); // bounds check
                buffers[i] = new GuestMemory(mem.Pointer + addr, len).Memory;
            }
        }

        long submitted = HostProfile.Now();
        var pending = Execute(disk, dev, op, offset, bytes, buffers);
        if (HostProfile.Enabled) HostProfile.BlockSubmitted(bytes, submitted, !pending.IsCompleted);
        if (pending.IsCompleted) return pending.Result;

        Interlocked.Increment(ref AsyncRequests);
        Interlocked.Increment(ref _inflight);
        _ = CompleteLater(pending, req);
        return 1;
    }

    private async Task CompleteLater(ValueTask<int> pending, long req)
    {
        int status = await pending.ConfigureAwait(false);
        _memory().WriteU32((ulong)req + ReqStatus, (uint)status);
        // Queued and no longer in flight at once, as Busy sees it
        lock (_lock)
        {
            _done.Enqueue(req);
            Interlocked.Decrement(ref _inflight);
        }
        _raiseIrq(Irq);
    }

    private async ValueTask<int> Execute(IBlockDevice disk, int dev, int op, long offset, long bytes, Memory<byte>[] buffers)
    {
        try
        {
            switch (op)
            {
                case OpRead:
                    Interlocked.Increment(ref Reads);
                    Interlocked.Add(ref BytesRead, bytes);
                    foreach (var b in buffers)
                    {
                        await disk.ReadAsync(offset, b).ConfigureAwait(false);
                        offset += b.Length;
                    }
                    return 0;
                case OpWrite:
                    Interlocked.Increment(ref Writes);
                    Interlocked.Add(ref BytesWritten, bytes);
                    foreach (var b in buffers)
                    {
                        await disk.WriteAsync(offset, b).ConfigureAwait(false);
                        offset += b.Length;
                    }
                    return 0;
                case OpFlush:
                    Interlocked.Increment(ref Flushes);
                    await disk.FlushAsync().ConfigureAwait(false);
                    return 0;
                case OpDiscard:
                    Interlocked.Increment(ref Discards);
                    if (!disk.Features.HasFlag(BlockDeviceFeatures.Discard)) return -EOPNOTSUPP;
                    await disk.DiscardAsync(offset, bytes).ConfigureAwait(false);
                    return 0;
                case OpWriteZeroes:
                    if (!disk.Features.HasFlag(BlockDeviceFeatures.WriteZeroes)) return -EOPNOTSUPP;
                    await disk.WriteZeroesAsync(offset, bytes).ConfigureAwait(false);
                    return 0;
                default:
                    return -EOPNOTSUPP;
            }
        }
        catch (Exception ex)
        {
            _log($"[host] block: wd{(char)('a' + dev)} op {op} @{offset}+{bytes}: {ex.Message}");
            return -EIO;
        }
    }

    /// <summary>A <see cref="Memory{T}"/> over a range of guest memory.</summary>
    private sealed unsafe class GuestMemory(byte* pointer, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(pointer, length);

        public override MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }
}
