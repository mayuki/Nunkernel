using System.Collections.Concurrent;
using System.Text;
using Nunkernel.Host;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Devices;

/// <summary>Why a kwshm operation failed: <see cref="Code"/> is the errno name (ENOENT, EINVAL, ...).</summary>
public sealed class ShmException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// One kwshm export: a guest shmem file (a memfd, a file in /dev/shm), or a page-aligned range of one, whose pages
/// the kernel holds while the host may look at them. The page list is the one the kernel announced; a refresh of the
/// export or its release makes this object stale (<see cref="IsReleased"/>), and reads then fail rather than resolve
/// the id again (ids are reused).
/// </summary>
public sealed class ShmExport
{
    private readonly Func<LinearMemory> _memory;
    // Runs of consecutive pages: start offset in the export, linear address, length (bytes)
    private readonly ulong[] _runOffset;
    private readonly uint[] _runAddress;
    private readonly uint[] _runLength;
    private volatile bool _released;

    internal ShmExport(uint id, uint flags, uint generation, ulong size, ReadOnlySpan<uint> pages, Func<LinearMemory> memory)
    {
        Id = id;
        Flags = flags;
        PageList = pages.ToArray();
        Size = size;
        Pages = pages.Length;
        Writable = (flags & ShmDevice.FlagWritable) != 0;
        Guest = (flags & ShmDevice.FlagGuest) != 0;
        Generation = generation;
        _memory = memory;
        int runs = 0;
        for (int i = 0; i < pages.Length; i++)
            if (i == 0 || pages[i] != pages[i - 1] + ShmDevice.PageSize) runs++;
        _runOffset = new ulong[runs];
        _runAddress = new uint[runs];
        _runLength = new uint[runs];
        int r = -1;
        for (int i = 0; i < pages.Length; i++)
        {
            if (i == 0 || pages[i] != pages[i - 1] + ShmDevice.PageSize)
            {
                r++;
                _runOffset[r] = (ulong)i * ShmDevice.PageSize;
                _runAddress[r] = pages[i];
            }
            _runLength[r] += ShmDevice.PageSize;
        }
    }

    /// <summary>The export's id (for a guest export, the one KWSHM_IOC_EXPORT returned).</summary>
    public uint Id { get; }
    /// <summary>Bytes exported.</summary>
    public ulong Size { get; }
    /// <summary>Pages held (the size rounded up to whole pages).</summary>
    public int Pages { get; }
    /// <summary>Whether the host may write (the guest's fd was writable, or a file the host opened read-write).</summary>
    public bool Writable { get; }
    /// <summary>Made by the guest (KWSHM_IOC_EXPORT) rather than opened or created by the host.</summary>
    public bool Guest { get; }
    /// <summary>Counts the page lists the kernel announced for this export.</summary>
    public uint Generation { get; }
    /// <summary>Runs of consecutive pages in the page list.</summary>
    public int Runs => _runOffset.Length;

    /// <summary>The flags the kernel announced (<see cref="ShmDevice.FlagWritable"/>, <see cref="ShmDevice.FlagGuest"/>).</summary>
    internal uint Flags { get; }

    /// <summary>The linear address of each page, as the kernel announced them.</summary>
    internal uint[] PageList { get; }

    /// <summary>
    /// The guest released the export, or a refresh replaced its page list: the pages may be another file's now.
    /// </summary>
    public bool IsReleased => _released;

    internal void Release() => _released = true;

    /// <summary>
    /// Copies <paramref name="destination"/>.Length bytes from <paramref name="offset"/> out of the export. Callable
    /// from any thread. The kernel frees the pages only after it withdrew the export, so a read that races the
    /// guest's release can see other data, never unmapped memory; the protocol on top (a relay that releases a
    /// buffer only once the host acknowledged it) keeps that from happening.
    /// </summary>
    public unsafe void Read(ulong offset, Span<byte> destination)
    {
        CheckRange(offset, (ulong)destination.Length, "read");
        var memory = _memory();
        byte* basePtr = memory.Pointer;
        ulong memSize = memory.Size;
        int run = FindRun(offset);
        int pos = 0;
        while (pos < destination.Length)
        {
            ulong inRun = offset + (ulong)pos - _runOffset[run];
            int n = (int)Math.Min(_runLength[run] - inRun, (ulong)(destination.Length - pos));
            ulong address = _runAddress[run] + inRun;
            if (address + (ulong)n > memSize) throw new ShmException("EFAULT", $"read: export {Id} has a page outside the guest memory");
            new ReadOnlySpan<byte>(basePtr + address, n).CopyTo(destination[pos..]);
            pos += n;
            run++;
        }
    }

    /// <summary>Copies <paramref name="data"/> into the export at <paramref name="offset"/> (it must be writable).</summary>
    public unsafe void Write(ulong offset, ReadOnlySpan<byte> data)
    {
        if (!Writable) throw new ShmException("EACCES", $"write: export {Id} is read-only for the host");
        CheckRange(offset, (ulong)data.Length, "write");
        var memory = _memory();
        byte* basePtr = memory.Pointer;
        ulong memSize = memory.Size;
        int run = FindRun(offset);
        int pos = 0;
        while (pos < data.Length)
        {
            ulong inRun = offset + (ulong)pos - _runOffset[run];
            int n = (int)Math.Min(_runLength[run] - inRun, (ulong)(data.Length - pos));
            ulong address = _runAddress[run] + inRun;
            if (address + (ulong)n > memSize) throw new ShmException("EFAULT", $"write: export {Id} has a page outside the guest memory");
            data.Slice(pos, n).CopyTo(new Span<byte>(basePtr + address, n));
            pos += n;
            run++;
        }
    }

    /// <summary>Reads the whole export.</summary>
    public byte[] ReadAll()
    {
        var data = new byte[checked((int)Size)];
        Read(0, data);
        return data;
    }

    private void CheckRange(ulong offset, ulong length, string what)
    {
        if (_released) throw new ShmException("ESTALE", $"{what}: export {Id} was released");
        if (offset > Size || length > Size - offset)
            throw new ShmException("EINVAL", $"{what}: {offset}+{length} is outside export {Id} ({Size} bytes)");
    }

    private int FindRun(ulong offset)
    {
        int lo = 0, hi = _runOffset.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_runOffset[mid] <= offset) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }
}

/// <summary>Counters of kwshm.</summary>
public sealed record ShmStatistics(long Requests, long Failed, long Attaches, long Detaches, int Exports);

/// <summary>
/// The host side of kwshm (the kernel's drivers/misc/kwshm.c; upstream js/core/shm.ts): guest shmem files read and
/// written in place. The kernel runs in the direct map, so a shmem file's pages already lie in the kernel's memory;
/// kwshm tells the host which pages an export occupies (<c>wasm_driver_shm_attach</c>, during which the list is
/// copied) and holds them until it withdraws the export (<c>wasm_driver_shm_detach</c>). Exports come from the guest
/// (ioctl KWSHM_IOC_EXPORT on /dev/kwshm returns an id that a guest program sends to the host, e.g. the Wayland relay)
/// or from the host, which asks the kernel to open or create a file in /dev/shm: such requests are queued here,
/// announced with IRQ 7, taken by a kernel work item (<c>wasm_driver_shm_request</c>) and answered
/// (<c>wasm_driver_shm_reply</c>). No import blocks.
/// </summary>
public sealed class ShmDevice
{
    public const int Irq = 7;
    /// <summary>kwshm's page size.</summary>
    public const uint PageSize = 4096;
    internal const uint FlagWritable = 1, FlagGuest = 2;

    // struct kwshm_req: op, tag, id, flags (u32), size (u64), name[256]
    private const int RequestSize = 280;
    private const int NameMax = 255;
    private const int OpOpen = 1, OpCreate = 2, OpRefresh = 3, OpCheck = 4, OpClose = 5;
    private const int RefreshForce = 1;
    private const int ENODEV = 19, EINVAL = 22;

    private static readonly Dictionary<int, string> ErrnoNames = new()
    {
        [1] = "EPERM", [2] = "ENOENT", [5] = "EIO", [9] = "EBADF", [11] = "EAGAIN", [12] = "ENOMEM", [13] = "EACCES",
        [16] = "EBUSY", [17] = "EEXIST", [19] = "ENODEV", [20] = "ENOTDIR", [21] = "EISDIR", [22] = "EINVAL",
        [27] = "EFBIG", [28] = "ENOSPC", [30] = "EROFS", [36] = "ENAMETOOLONG", [40] = "ELOOP", [95] = "EOPNOTSUPP",
    };

    private readonly bool _enabled;
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly ConcurrentDictionary<uint, ShmExport> _exports = new();
    private readonly Lock _lock = new();
    private readonly Queue<byte[]> _queue = new();
    private readonly Dictionary<uint, (TaskCompletionSource<int> Done, string What)> _pending = [];
    private uint _nextTag = 1;
    private bool _closed;
    private long _requests, _failed, _attaches, _detaches;

    internal ShmDevice(bool enabled, Func<LinearMemory> memory, Action<int> raiseIrq)
    {
        _enabled = enabled;
        _memory = memory;
        _raiseIrq = raiseIrq;
    }

    /// <summary>Whether the device is offered to the kernel.</summary>
    public bool Enabled => _enabled;

    /// <summary>The kernel's driver registered (it answered the probe).</summary>
    public bool Ready { get; private set; }

    /// <summary>An export's page list arrived or changed. Called on a kernel thread: do not block.</summary>
    public event Action<ShmExport>? Attached;
    /// <summary>An export was withdrawn. Called on a kernel thread: do not block.</summary>
    public event Action<uint>? Detached;

    public ShmStatistics Statistics => new(Interlocked.Read(ref _requests), Interlocked.Read(ref _failed),
        Interlocked.Read(ref _attaches), Interlocked.Read(ref _detaches), _exports.Count);

    /// <summary>
    /// The export <paramref name="id"/> as the kernel last described it, or null. A guest export is announced before
    /// the guest's ioctl returns, so an id a guest program sent is always found here until the guest releases it.
    /// Keep the returned object rather than look the id up again: it goes stale when the export does.
    /// </summary>
    public ShmExport? Find(uint id) => _exports.TryGetValue(id, out var e) ? e : null;

    // ---- Imports (kernel threads) ----

    internal int Init(int requestSize)
    {
        if (!_enabled) return -ENODEV;
        if (requestSize != RequestSize) return -EINVAL;
        Ready = true;
        return 0;
    }

    internal int Request(long buffer, int max)
    {
        byte[]? request;
        lock (_lock)
        {
            if (!_queue.TryDequeue(out request)) return 0;
        }
        int n = Math.Min(request.Length, max);
        _memory().Write((ulong)buffer, request.AsSpan(0, n));
        return n;
    }

    internal void Attach(int id, int flags, int generation, long size, long pages, int pageCount)
    {
        var memory = _memory();
        var list = new uint[(uint)pageCount];
        for (int i = 0; i < list.Length; i++) list[i] = memory.ReadU32((ulong)pages + (ulong)i * 4);
        var export = new ShmExport((uint)id, (uint)flags, (uint)generation, (ulong)size, list, _memory);
        _exports.AddOrUpdate((uint)id, export, (_, old) =>
        {
            old.Release();
            return export;
        });
        Interlocked.Increment(ref _attaches);
        try { Attached?.Invoke(export); } catch { }
    }

    internal void Detach(int id)
    {
        if (!_exports.TryRemove((uint)id, out var old)) return;
        old.Release();
        Interlocked.Increment(ref _detaches);
        try { Detached?.Invoke((uint)id); } catch { }
    }

    internal void Reply(int tag, int result)
    {
        (TaskCompletionSource<int> Done, string What) p;
        lock (_lock)
        {
            if (!_pending.Remove((uint)tag, out p)) return;
        }
        if (result < 0)
        {
            Interlocked.Increment(ref _failed);
            p.Done.TrySetException(ErrnoError(-result, p.What));
        }
        else p.Done.TrySetResult(result);
    }

    /// <summary>Requests the kernel has not answered yet, which a snapshot would lose, or null.</summary>
    internal string? SnapshotBlocker()
    {
        lock (_lock) return _queue.Count > 0 || _pending.Count > 0 ? "shm requests" : null;
    }

    /// <summary>What a snapshot keeps: the driver's start and the exports with their pages (the kernel keeps them held); null without the device.</summary>
    internal ShmSnapshot? SaveState()
        => _enabled ? new ShmSnapshot(Ready, [.. _exports.Values.OrderBy(e => e.Id).Select(e => new ShmExportSnapshot(e.Id, e.Flags, e.Generation, e.Size, e.PageList))]) : null;

    /// <summary>A restored kernel's driver started in the snapshot, with these exports: the restored kernel does not announce them again.</summary>
    internal void RestoreState(ShmSnapshot state)
    {
        if (!_enabled || !state.Started) return;
        Ready = true;
        foreach (var e in state.Exports) _exports[e.Id] = new ShmExport(e.Id, e.Flags, e.Generation, e.Size, e.Pages, _memory);
    }

    /// <summary>The kernel exited: fail what is pending and forget every export.</summary>
    internal void Close()
    {
        List<(TaskCompletionSource<int> Done, string What)> pending;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            pending = [.. _pending.Values];
            _pending.Clear();
            _queue.Clear();
        }
        foreach (var p in pending) p.Done.TrySetException(new ShmException("ECONNABORTED", $"{p.What}: the kernel exited"));
        foreach (var e in _exports.Values) e.Release();
        _exports.Clear();
    }

    // ---- Host requests ----

    /// <summary>
    /// Opens /dev/shm/<paramref name="name"/> in the guest (one path component) and exports it. Fails with a
    /// <see cref="ShmException"/>: ENOENT, EISDIR, EOPNOTSUPP (not a shmem file), ENODEV without kwshm, ETIMEDOUT.
    /// </summary>
    public async Task<ShmExport> OpenAsync(string name, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        int id = await RequestAsync(OpOpen, $"open \"{name}\"", 0, 0, 0, name, timeout, cancellationToken).ConfigureAwait(false);
        return Find((uint)id) ?? throw new ShmException("ENOENT", $"open \"{name}\": no export {id}");
    }

    /// <summary>
    /// Creates /dev/shm/<paramref name="name"/> with <paramref name="size"/> bytes (zeros) and exports it for writing.
    /// Fails with EEXIST if it exists. <paramref name="mode"/> defaults to 0600.
    /// </summary>
    public async Task<ShmExport> CreateAsync(string name, long size, int mode = 0x180, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        int id = await RequestAsync(OpCreate, $"create \"{name}\"", 0, (uint)(mode & 0x1FF), (ulong)size, name, timeout, cancellationToken).ConfigureAwait(false);
        return Find((uint)id) ?? throw new ShmException("ENOENT", $"create \"{name}\": no export {id}");
    }

    /// <summary>Takes the file's current pages if the export is stale (or always, with <paramref name="force"/>).</summary>
    public async Task<ShmExport> RefreshAsync(uint id, bool force = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        await RequestAsync(OpRefresh, $"refresh {id}", id, force ? RefreshForce : 0u, 0, null, timeout, cancellationToken).ConfigureAwait(false);
        return Find(id) ?? throw new ShmException("ENOENT", $"refresh: no export {id}");
    }

    /// <summary>Asks the kernel whether the export is stale (the file changed size, or a held page left it).</summary>
    public async Task<bool> IsStaleAsync(uint id, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => await RequestAsync(OpCheck, $"check {id}", id, 0, 0, null, timeout, cancellationToken).ConfigureAwait(false) == 1;

    /// <summary>Releases an export the host opened or created.</summary>
    public async Task CloseAsync(uint id, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!_exports.ContainsKey(id)) return;
        await RequestAsync(OpClose, $"close {id}", id, 0, 0, null, timeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> RequestAsync(int op, string what, uint id, uint flags, ulong size, string? name, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (!_enabled) throw new ShmException("ENODEV", $"{what}: the kernel has no kwshm");
        var request = new byte[RequestSize];
        if (name is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            if (bytes.Length > NameMax) throw new ShmException("ENAMETOOLONG", $"{what}: name longer than {NameMax} bytes");
            if (bytes.Contains((byte)0)) throw new ShmException("EINVAL", $"{what}: name contains NUL");
            bytes.CopyTo(request, 24);
        }
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint tag;
        lock (_lock)
        {
            if (_closed) throw new ShmException("ECONNABORTED", $"{what}: the kernel exited");
            tag = _nextTag;
            _nextTag = _nextTag == uint.MaxValue ? 1 : _nextTag + 1;
            BitConverter.TryWriteBytes(request.AsSpan(0), (uint)op);
            BitConverter.TryWriteBytes(request.AsSpan(4), tag);
            BitConverter.TryWriteBytes(request.AsSpan(8), id);
            BitConverter.TryWriteBytes(request.AsSpan(12), flags);
            BitConverter.TryWriteBytes(request.AsSpan(16), size);
            _pending[tag] = (done, what);
            _queue.Enqueue(request);
        }
        Interlocked.Increment(ref _requests);
        _raiseIrq(Irq);
        try
        {
            return await done.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_lock)
            {
                _pending.Remove(tag);
                var rest = _queue.Where(r => !ReferenceEquals(r, request)).ToArray();
                _queue.Clear();
                foreach (var r in rest) _queue.Enqueue(r);
            }
            if (ex is TimeoutException) throw new ShmException("ETIMEDOUT", $"{what}: no answer from the kernel in time");
            throw;
        }
    }

    private static ShmException ErrnoError(int errno, string what)
    {
        string code = ErrnoNames.TryGetValue(errno, out var n) ? n : $"E{errno}";
        return new ShmException(code, $"{what}: {code}");
    }
}
