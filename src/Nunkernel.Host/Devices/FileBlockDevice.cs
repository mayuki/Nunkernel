using Microsoft.Win32.SafeHandles;

namespace Nunkernel.Devices;

/// <summary>
/// A disk image file, read and written in place. Reads past the end of the file (a sparse or short image) return zeros.
/// </summary>
public sealed class FileBlockDevice : IBlockDevice
{
    private readonly FileStream _file;
    private readonly SafeFileHandle _handle;

    public FileBlockDevice(string path, bool readOnly = false)
    {
        Path = path;
        IsReadOnly = readOnly;
        _file = new FileStream(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite,
            readOnly ? FileShare.Read : FileShare.Read, bufferSize: 0, FileOptions.RandomAccess);
        _handle = _file.SafeFileHandle;
        // Whole sectors only (an image whose size is not a multiple of 512 loses its tail)
        Capacity = RandomAccess.GetLength(_handle) / 512 * 512;
    }

    public string Path { get; }

    public long Capacity { get; }

    public bool IsReadOnly { get; }

    public BlockDeviceFeatures Features => IsReadOnly ? BlockDeviceFeatures.None : BlockDeviceFeatures.Flush;

    public ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var span = buffer.Span;
        int done = 0;
        while (done < span.Length)
        {
            int n = RandomAccess.Read(_handle, span[done..], offset + done);
            if (n == 0) break;
            done += n;
        }
        if (done < span.Length) span[done..].Clear();
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (IsReadOnly) throw new InvalidOperationException("the disk is read-only");
        RandomAccess.Write(_handle, buffer.Span, offset);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (!IsReadOnly) _file.Flush(flushToDisk: true);
        return ValueTask.CompletedTask;
    }

    public void Dispose() => _file.Dispose();
}
