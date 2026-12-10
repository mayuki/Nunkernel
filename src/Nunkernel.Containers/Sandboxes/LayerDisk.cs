using Microsoft.Win32.SafeHandles;
using Nunkernel.Devices;

namespace Nunkernel.Containers.Sandboxes;

/// <summary>
/// The image's layers as one read-only disk: their erofs images one after the other, each at a 4096-byte boundary
/// (the guest's loop devices take each from its offset, and mount it). The files are shared: other containers'
/// machines read them too, and they stay readable when deleted (on Linux) while the machine runs.
/// </summary>
internal sealed class LayerDisk : IBlockDevice
{
    private const int Alignment = 4096;
    private readonly (long Offset, long Length, SafeFileHandle File)[] _layers;

    public LayerDisk(IReadOnlyList<string> layers)
    {
        _layers = new (long, long, SafeFileHandle)[layers.Count];
        long offset = 0;
        try
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var file = File.OpenHandle(layers[i], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
                long length = RandomAccess.GetLength(file);
                _layers[i] = (offset, length, file);
                offset += (length + Alignment - 1) / Alignment * Alignment;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        Capacity = Math.Max(offset, Alignment);
    }

    /// <summary>Each layer's offset on the disk, lowest first.</summary>
    public IEnumerable<long> Offsets => _layers.Select(l => l.Offset);

    public long Capacity { get; }

    public bool IsReadOnly => true;

    public BlockDeviceFeatures Features => BlockDeviceFeatures.None;

    public ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var span = buffer.Span;
        span.Clear();
        long end = offset + span.Length;
        // The first layer that ends after the offset, then those it spans
        int lo = 0, hi = _layers.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_layers[mid].Offset + _layers[mid].Length <= offset) lo = mid + 1;
            else hi = mid;
        }
        for (int i = lo; i < _layers.Length && _layers[i].Offset < end; i++)
        {
            var (start, length, file) = _layers[i];
            long from = Math.Max(offset, start), to = Math.Min(end, start + length);
            var part = span[(int)(from - offset)..(int)(to - offset)];
            int done = 0;
            while (done < part.Length)
            {
                int n = RandomAccess.Read(file, part[done..], from - start + done);
                if (n == 0) break;
                done += n;
            }
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("the layers' disk is read-only");

    public void Dispose()
    {
        foreach (var layer in _layers) layer.File?.Dispose();
    }
}
