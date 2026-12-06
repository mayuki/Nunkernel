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
