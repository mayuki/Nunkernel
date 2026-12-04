namespace Nunkernel.Devices;

/// <summary>Optional operations a block device supports.</summary>
[Flags]
public enum BlockDeviceFeatures
{
    None = 0,
    /// <summary><see cref="IBlockDevice.FlushAsync"/> makes written data durable.</summary>
    Flush = 2,
    /// <summary><see cref="IBlockDevice.DiscardAsync"/> is supported.</summary>
    Discard = 4,
    /// <summary><see cref="IBlockDevice.WriteZeroesAsync"/> is supported.</summary>
    WriteZeroes = 8,
}

/// <summary>
/// A disk attached to the guest as a kwblk device (/dev/wda, /dev/wdb, ... in the order given).
/// Offsets and lengths are in bytes and are multiples of 512 (or of <see cref="BlockSize"/>).
/// </summary>
/// <remarks>
/// Methods are called on a kernel thread. A method that completes synchronously finishes the guest's request at once;
/// one that completes later lets the kernel run on and completes the request through the block IRQ, like DMA.
/// The buffers passed to a method point into guest memory and are only valid until the returned task completes.
/// </remarks>
public interface IBlockDevice : IDisposable
{
    /// <summary>The size in bytes (a multiple of 512).</summary>
    long Capacity { get; }

    /// <summary>The logical block size the guest sees.</summary>
    int BlockSize => 512;

    /// <summary>Whether the guest's writes fail with EROFS.</summary>
    bool IsReadOnly { get; }

    BlockDeviceFeatures Features { get; }

    ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    ValueTask DiscardAsync(long offset, long length, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
