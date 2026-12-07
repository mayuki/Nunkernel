using Nunkernel.Devices;
using Nunkernel.Wayland;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// Reads GL apps' buffers from the guest's graphics card: the relay names each by its virtio-gpu resource, and the
/// card's renderer holds what the app drew into it on this machine's GPU.
/// </summary>
internal sealed class VirtioGpuSource(VirtioGpu gpu) : IGpuSource
{
    public bool Read(in GpuBuffer buffer, Span<byte> destination)
        => gpu.ReadResource(buffer.Resource, buffer.Width, buffer.Height, destination, opaque: buffer.Opaque, flip: buffer.YInvert);
}
