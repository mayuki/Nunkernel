namespace Nunkernel.Devices;

/// <summary>
/// A disk kept in memory in 4 KiB blocks. Blocks never written read as zeros, or, with a base device, as the base's
/// content: then this is a copy-on-write overlay and the base is never written. Writes are lost when it is disposed.
/// </summary>
/// <remarks>
/// Snapshots (<see cref="ISnapshotBlockDevice"/>): its blocks are not saved, so it can be in a snapshot only while
/// nothing was written to it, as an empty disk or over a base that can be in a snapshot itself.
/// </remarks>
public sealed class MemoryBlockDevice : IBlockDevice, ISnapshotBlockDevice
{
    public const int OverlayBlockSize = 4096;

    private readonly IBlockDevice? _base;
    private readonly bool _ownsBase;
    private readonly Lock _lock = new();
    // Block index -> content. An empty array is a block that reads as zeros (it hides the base).
    private readonly Dictionary<long, byte[]> _blocks = [];
    // Anything changed its content (a write, or a block loaded): it can no longer be in a snapshot
    private volatile bool _changed;

    /// <summary>An empty (all-zero) disk.</summary>
    public MemoryBlockDevice(long capacity, bool readOnly = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        if (capacity % 512 != 0) throw new ArgumentException("the capacity must be a multiple of 512", nameof(capacity));
        Capacity = capacity;
        IsReadOnly = readOnly;
    }

    /// <summary>A copy-on-write overlay over <paramref name="baseDevice"/>, which is only read.</summary>
    public MemoryBlockDevice(IBlockDevice baseDevice, bool ownsBase = false, bool readOnly = false)
        : this(baseDevice.Capacity, readOnly)
    {
        _base = baseDevice;
        _ownsBase = ownsBase;
    }

    public long Capacity { get; }

    public bool IsReadOnly { get; }

    public BlockDeviceFeatures Features => BlockDeviceFeatures.Flush | BlockDeviceFeatures.Discard | BlockDeviceFeatures.WriteZeroes;

    /// <summary>The number of blocks held in memory.</summary>
    public int BlockCount
    {
        get { lock (_lock) return _blocks.Count; }
    }

    /// <summary>Sets the content of whole blocks without going through a write (used to load sparse images).</summary>
    public void LoadBlock(long index, ReadOnlySpan<byte> data)
    {
        if (data.Length != OverlayBlockSize) throw new ArgumentException($"a block is {OverlayBlockSize} bytes", nameof(data));
        if ((index + 1) * OverlayBlockSize > Capacity) throw new ArgumentOutOfRangeException(nameof(index));
        _changed = true;
        lock (_lock) _blocks[index] = data.ToArray();
    }

    public async ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        CheckRange(offset, buffer.Length);
        // Runs of blocks that are not in memory are read from the base in one call
        long runStart = -1;
        int pos = 0;
        while (pos < buffer.Length)
        {
            long at = offset + pos;
            long block = at / OverlayBlockSize;
            int inBlock = (int)(at % OverlayBlockSize);
            int n = Math.Min(OverlayBlockSize - inBlock, buffer.Length - pos);
            byte[]? data;
            lock (_lock) _blocks.TryGetValue(block, out data);
            if (data is null)
            {
                if (runStart < 0) runStart = pos;
            }
            else
            {
                if (runStart >= 0)
                {
                    await ReadBaseAsync(offset + runStart, buffer[(int)runStart..pos], cancellationToken).ConfigureAwait(false);
                    runStart = -1;
                }
                if (data.Length == 0) buffer.Span.Slice(pos, n).Clear();
                else data.AsSpan(inBlock, n).CopyTo(buffer.Span.Slice(pos, n));
            }
            pos += n;
        }
        if (runStart >= 0)
            await ReadBaseAsync(offset + runStart, buffer[(int)runStart..], cancellationToken).ConfigureAwait(false);
    }

    private ValueTask ReadBaseAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_base is not null) return _base.ReadAsync(offset, buffer, cancellationToken);
        buffer.Span.Clear();
        return ValueTask.CompletedTask;
    }

    public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (IsReadOnly) throw new InvalidOperationException("the disk is read-only");
        CheckRange(offset, buffer.Length);
        _changed = true;
        int pos = 0;
        while (pos < buffer.Length)
        {
            long at = offset + pos;
            long block = at / OverlayBlockSize;
            int inBlock = (int)(at % OverlayBlockSize);
            int n = Math.Min(OverlayBlockSize - inBlock, buffer.Length - pos);
            byte[]? data;
            lock (_lock) _blocks.TryGetValue(block, out data);
            if (data is null || data.Length == 0)
            {
                bool zero = data is not null;
                data = new byte[OverlayBlockSize];
                // A partial write keeps the rest of the block (read-modify-write from the base)
                if (n < OverlayBlockSize && !zero && _base is not null)
                    await _base.ReadAsync(block * OverlayBlockSize, data, cancellationToken).ConfigureAwait(false);
            }
            buffer.Span.Slice(pos, n).CopyTo(data.AsSpan(inBlock, n));
            lock (_lock) _blocks[block] = data;
            pos += n;
        }
    }

    public ValueTask DiscardAsync(long offset, long length, CancellationToken cancellationToken = default)
        => WriteZeroesAsync(offset, length, cancellationToken);

    public async ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken = default)
    {
        if (IsReadOnly) throw new InvalidOperationException("the disk is read-only");
        CheckRange(offset, length);
        _changed = true;
        long end = offset + length;
        long first = (offset + OverlayBlockSize - 1) / OverlayBlockSize, last = end / OverlayBlockSize; // whole blocks [first, last)
        if (first >= last)
        {
            await WriteAsync(offset, new byte[length], cancellationToken).ConfigureAwait(false);
            return;
        }
        if (offset < first * OverlayBlockSize)
            await WriteAsync(offset, new byte[first * OverlayBlockSize - offset], cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            for (long b = first; b < last; b++)
            {
                if (_base is null) _blocks.Remove(b);
                else _blocks[b] = [];
            }
        }
        if (end > last * OverlayBlockSize)
            await WriteAsync(last * OverlayBlockSize, new byte[end - last * OverlayBlockSize], cancellationToken).ConfigureAwait(false);
    }

    public DiskSnapshotState GetSnapshotState()
    {
        if (_changed) throw new InvalidOperationException("an in-memory disk that was written cannot be in a snapshot (its blocks are not saved)");
        if (_base is null) return new DiskSnapshotState("an in-memory disk", $"memory size={Capacity}", 0);
        if (_base is not ISnapshotBlockDevice b) throw new InvalidOperationException("the base of this in-memory overlay cannot be in a snapshot");
        var s = b.GetSnapshotState();
        return s with { Identity = $"overlay {s.Identity}" };
    }

    /// <summary>Nothing to make durable: the state, as long as nothing was written.</summary>
    public DiskSnapshotState Seal() => GetSnapshotState();

    private void CheckRange(long offset, long length)
    {
        if (offset < 0 || length < 0 || offset + length > Capacity)
            throw new ArgumentOutOfRangeException(nameof(offset), $"{offset}+{length} is outside the disk ({Capacity} bytes)");
    }

    public void Dispose()
    {
        lock (_lock) _blocks.Clear();
        if (_ownsBase) _base?.Dispose();
    }
}
