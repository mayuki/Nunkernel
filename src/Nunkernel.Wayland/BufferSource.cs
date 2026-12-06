namespace Nunkernel.Wayland;

/// <summary>
/// Opens the buffer handles the relay names (HANDLE_OPEN): shared memory the compositor reads apps' pixels from in
/// place. Supplied by the embedder, which knows how to reach the guest's memory.
/// </summary>
public interface IBufferSource
{
    /// <summary>Opens a handle: <paramref name="kind"/> 1 = kwshm (u32 export id, u64 size), 2 = procfd.</summary>
    /// <exception cref="Exception">The handle cannot be opened (the compositor ACKs its commits without presenting).</exception>
    IBufferHandle Open(uint kind, ReadOnlySpan<byte> bytes);
}

/// <summary>An open buffer handle: bytes 0 … <see cref="Size"/> − 1 of shared memory.</summary>
public interface IBufferHandle : IDisposable
{
    ulong Size { get; }

    /// <summary>Copies bytes at <paramref name="offset"/>; throws once the memory is gone.</summary>
    void Read(ulong offset, Span<byte> destination);
}

/// <summary>
/// The compositor's counters since it was made (<see cref="WaylandCompositor.Counters"/>): what it handled and how
/// long that took, to tell a slow app from a slow compositor.
/// </summary>
/// <param name="Messages">Link messages handled.</param>
/// <param name="MessageMilliseconds">Time in <see cref="WaylandCompositor.HandleMessage"/>, the embedder's handlers included.</param>
/// <param name="Commits">Surface commits with pixels.</param>
/// <param name="BytesCopied">Bytes of pixels copied out of the apps' buffers.</param>
/// <param name="CopyMilliseconds">Time those copies took.</param>
/// <param name="Ticks">Ticks of the frame clock that had a surface waiting.</param>
/// <param name="FrameCallbacks">Frame callbacks fired.</param>
/// <param name="FrameWaitMilliseconds">Time surfaces waited for the frame clock, summed.</param>
public readonly record struct CompositorCounters(long Messages, double MessageMilliseconds, long Commits, long BytesCopied,
    double CopyMilliseconds, long Ticks, long FrameCallbacks, double FrameWaitMilliseconds);
