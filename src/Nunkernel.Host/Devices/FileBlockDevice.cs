using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Nunkernel.Devices;

/// <summary>
/// A disk image file, read and written in place. Reads past the end of the file (a sparse or short image) return zeros.
/// </summary>
/// <remarks>
/// Snapshots (<see cref="ISnapshotBlockDevice"/>, upstream's FileDisk): a writable image's write generation lives in a
/// sidecar file, <c>IMAGE.kwsnap</c> (<c>{"uid", "gen"}</c>), created by the first snapshot that includes the image.
/// Once it exists, the first write after the image is opened or after a snapshot stores the next generation there
/// (synced) before the data is written, in every process that opens the image. The image's size and modification
/// time (the stamp) catch writes by other programs. A read-only image is identified by its size and a hash of its
/// first 64 KiB, where file systems keep their superblock (its UUID).
/// </remarks>
public sealed class FileBlockDevice : IBlockDevice, ISnapshotBlockDevice
{
    private readonly FileStream _file;
    private readonly SafeFileHandle _handle;
    private readonly Lock _lock = new();
    private long _generation;
    private string? _uid;
    private bool _sealed = true;
    private string? _head;

    public FileBlockDevice(string path, bool readOnly = false)
    {
        Path = path;
        IsReadOnly = readOnly;
        _file = new FileStream(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite,
            readOnly ? FileShare.Read : FileShare.Read, bufferSize: 0, FileOptions.RandomAccess);
        _handle = _file.SafeFileHandle;
        // Whole sectors only (an image whose size is not a multiple of 512 loses its tail)
        Capacity = RandomAccess.GetLength(_handle) / 512 * 512;
        if (!readOnly) ReadSidecar();
    }

    public string Path { get; }

    public long Capacity { get; }

    public bool IsReadOnly { get; }

    public BlockDeviceFeatures Features => IsReadOnly ? BlockDeviceFeatures.None : BlockDeviceFeatures.Flush;

    /// <summary>The file with a writable image's write generation (<see cref="ISnapshotBlockDevice"/>).</summary>
    public string SidecarPath => Path + ".kwsnap";

    /// <summary>The first word of a read-only image's identity: what a host looks for in a snapshot (the distro image is <c>distro</c>).</summary>
    internal string SnapshotKind { get; init; } = "file-ro";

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
        lock (_lock)
        {
            if (_sealed)
            {
                // A new generation, durable before the data it covers
                _sealed = false;
                _generation++;
                if (_uid is not null) WriteSidecar();
            }
        }
        RandomAccess.Write(_handle, buffer.Span, offset);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (!IsReadOnly) _file.Flush(flushToDisk: true);
        return ValueTask.CompletedTask;
    }

    public DiskSnapshotState GetSnapshotState()
    {
        string stamp = $"size={RandomAccess.GetLength(_handle)} mtime={File.GetLastWriteTimeUtc(Path).Ticks}";
        if (IsReadOnly) return new DiskSnapshotState(Path, $"{SnapshotKind} size={Capacity} head={Head()}", 0, stamp);
        lock (_lock) return new DiskSnapshotState(Path, $"file uid={_uid ?? "-"} size={Capacity}", _generation, stamp);
    }

    /// <summary>Syncs the image and stores the generation in the sidecar (created now if needed).</summary>
    public DiskSnapshotState Seal()
    {
        if (!IsReadOnly)
        {
            _file.Flush(flushToDisk: true);
            lock (_lock)
            {
                _uid ??= Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                WriteSidecar();
                _sealed = true;
            }
        }
        return GetSnapshotState();
    }

    private string Head()
    {
        if (_head is not null) return _head;
        var head = new byte[(int)Math.Min(Capacity, 65536)];
        ReadAsync(0, head);
        return _head = Convert.ToHexStringLower(SHA256.HashData(head))[..16];
    }

    private void ReadSidecar()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(SidecarPath));
            if (json.RootElement.TryGetProperty("uid", out var uid) && uid.ValueKind == JsonValueKind.String
                && json.RootElement.TryGetProperty("gen", out var gen) && gen.TryGetInt64(out long g))
            {
                _uid = uid.GetString();
                _generation = g;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // None (never in a snapshot) or unreadable: a new uid at the next snapshot
        }
    }

    private void WriteSidecar()
    {
        using var sidecar = new FileStream(SidecarPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        sidecar.Write(System.Text.Encoding.UTF8.GetBytes($"{{\"uid\":\"{_uid}\",\"gen\":{_generation}}}\n"));
        sidecar.Flush(flushToDisk: true);
    }

    public void Dispose() => _file.Dispose();
}
