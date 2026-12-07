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
/// A buffer of a GPU client (linux-dmabuf) as a commit names it: the virtio-gpu resource behind the dmabuf, and what
/// the client said of the buffer when it made it.
/// </summary>
/// <param name="Resource">The virtio-gpu resource id (never 0).</param>
/// <param name="Width">The buffer's width in pixels.</param>
/// <param name="Height">The buffer's height in pixels.</param>
/// <param name="Format">The DRM fourcc (drm_fourcc.h), one of the formats the relay offers.</param>
/// <param name="Flags">The zwp_linux_buffer_params_v1 flags: 1 y_invert, 2 interlaced, 4 bottom_first.</param>
/// <param name="Modifier">Plane 0's modifier (<see cref="ImplicitModifier"/>: whatever the driver allocated).</param>
public readonly record struct GpuBuffer(uint Resource, int Width, int Height, uint Format, uint Flags, ulong Modifier)
{
    /// <summary>DRM_FORMAT_MOD_INVALID: no explicit modifier.</summary>
    public const ulong ImplicitModifier = 0x00ffffffffffffff;

    public const uint Argb8888 = 0x34325241, Xrgb8888 = 0x34325258, Abgr8888 = 0x34324241, Xbgr8888 = 0x34324258;

    /// <summary>The buffer's first row is the picture's bottom row.</summary>
    public bool YInvert => (Flags & 1) != 0;

    /// <summary>The format has no alpha: the surface is opaque whatever the fourth byte of a pixel is.</summary>
    public bool Opaque => Format is Xrgb8888 or Xbgr8888;
}

/// <summary>
/// Reads the buffers GPU clients commit (a COMMIT of kind virtgpu): supplied by an embedder whose machine has the
/// renderer that holds them. Without one the compositor offers apps no linux-dmabuf, and they render in software.
/// </summary>
public interface IGpuSource
{
    /// <summary>
    /// Copies a buffer's picture as it is once the renderer has run everything the guest submitted before the commit:
    /// <see cref="GpuBuffer.Height"/> rows of <see cref="GpuBuffer.Width"/> × 4 bytes, the picture's top row first
    /// (<see cref="GpuBuffer.YInvert"/> honoured), a pixel's bytes blue, green, red, alpha (premultiplied; 0xFF for a
    /// format without alpha). False when the resource is not there or is not such a picture: the commit shows nothing,
    /// and <paramref name="destination"/> is as it was.
    /// </summary>
    bool Read(in GpuBuffer buffer, Span<byte> destination);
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
