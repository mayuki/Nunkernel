using System.Buffers.Binary;
using System.IO;
using Nunkernel.Devices;
using Nunkernel.Wayland;

namespace Nunkernel.Desktop.Windows;

/// <summary>Opens the relay's kwshm handles: the apps' buffers in the guest's memory, read in place.</summary>
internal sealed class KwshmBufferSource(ShmDevice shm) : IBufferSource
{
    public IBufferHandle Open(uint kind, ReadOnlySpan<byte> bytes)
    {
        if (kind != 1) throw new NotSupportedException($"buffer handles of kind {kind} (only kwshm)");
        if (bytes.Length != 12) throw new InvalidDataException($"a kwshm handle of {bytes.Length} bytes");
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(bytes[4..]);
        // Bound to this export: once the guest releases it, reads fail (ids are reused)
        var export = shm.Find(id) ?? throw new InvalidOperationException($"no kwshm export {id}");
        if (export.Size < size) throw new InvalidDataException($"kwshm export {id} has {export.Size} bytes, the handle names {size}");
        return new Handle(export, size);
    }

    private sealed class Handle(ShmExport export, ulong size) : IBufferHandle
    {
        public ulong Size => size;

        public void Read(ulong offset, Span<byte> destination)
        {
            if (offset > size || (ulong)destination.Length > size - offset)
                throw new ArgumentOutOfRangeException(nameof(offset), $"{offset}+{destination.Length} is outside a handle of {size} bytes");
            export.Read(offset, destination);
        }

        public void Dispose() { }
    }
}
