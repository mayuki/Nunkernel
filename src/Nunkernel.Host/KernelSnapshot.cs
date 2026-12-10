using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// A saved machine (<see cref="KernelHost.SnapshotAsync"/>; upstream js/core/snapshot.ts). The kernel parks every
/// task at a point where all of its state is in memory, so a snapshot is the guest's memory plus a few host values;
/// <see cref="KernelOptions.Restore"/> resumes it in another kernel host, in this process or another.
/// </summary>
/// <remarks>
/// Disks are not copied: the snapshot records each disk's identity and write generation
/// (<see cref="ISnapshotBlockDevice"/>), and a restore refuses a disk that changed since. The devices keep what the
/// kernel told their host side once (<see cref="DeviceSnapshots"/>). Connections do not survive a restore: the kernel
/// resets its vsock connections, and the network stack answers TCP segments of flows it does not know with a reset.
/// Host directories mounted in the guest do (<see cref="VsockSnapshot.Mounts"/>): the kernel keeps their connections,
/// and the restored host serves them on, given the same directories (<see cref="KernelOptions.RestoreMounts"/>).
/// </remarks>
public sealed class KernelSnapshot
{
    /// <summary>The version this host writes and reads.</summary>
    public const int CurrentVersion = 1;

    private const string Magic = "KWSNAP1\n";

    /// <summary>The kernel build it came from (its <c>linux_banner</c>); a restore refuses another.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>The CPUs the machine had. A restore needs as many: each task is held on its CPU.</summary>
    public int Cpus { get; init; } = 1;

    /// <summary>All of the guest's memory; the pages the kernel reported free are zero.</summary>
    public required SnapshotMemory Memory { get; init; }

    /// <summary>Bytes of free pages left out of <see cref="Memory"/> (0 if the kernel reported none).</summary>
    public long FreeBytes { get; init; }

    /// <summary>The guest's monotonic clock at the snapshot; a restore continues from it.</summary>
    public long MonotonicNanoseconds { get; init; }

    /// <summary>The console size, rows &lt;&lt; 16 | columns, 0 when unknown.</summary>
    public int ConsoleSize { get; init; }

    /// <summary>Console input the guest had not read yet.</summary>
    public byte[] Input { get; init; } = [];

    /// <summary>The disks, in order (/dev/wda, wdb, ...); a restore needs the same ones, unchanged.</summary>
    public IReadOnlyList<DiskSnapshotState> Disks { get; init; } = [];

    /// <summary>The host side of the other devices.</summary>
    public DeviceSnapshots Devices { get; init; } = new();

    /// <summary>
    /// The disk a restore boots the distro from: the first disk, when the machine had a distro image
    /// (its <see cref="DiskSnapshotState.Name"/> is the image's path), else null.
    /// </summary>
    public DiskSnapshotState? DistroDisk => Disks is [var first, ..] && first.Identity.StartsWith("distro ", StringComparison.Ordinal) ? first : null;

    /// <summary>
    /// Writes the snapshot: the magic <c>KWSNAP1\n</c>, a u32 header length, the JSON header (everything but the memory
    /// and the input), the input, then each 64 KiB chunk of the memory that is not zero as a u32 chunk index and its
    /// bytes, little-endian: upstream unkernel's format, whose readers ignore what they do not know of the header.
    /// </summary>
    public void WriteTo(Stream stream)
    {
        var header = new MemoryStream();
        using (var json = new Utf8JsonWriter(header))
        {
            json.WriteStartObject();
            json.WriteNumber("version", CurrentVersion);
            json.WriteString("fingerprint", Fingerprint);
            json.WriteNumber("cpus", Cpus);
            json.WriteBoolean("memory64", false);
            json.WriteNumber("memoryBytes", Memory.Size);
            json.WriteNumber("freeBytes", FreeBytes);
            json.WriteNumber("monotonicMs", MonotonicNanoseconds / 1e6);
            json.WriteNumber("monotonicNs", MonotonicNanoseconds);
            json.WriteNumber("consoleSize", ConsoleSize);
            json.WriteNumber("inputBytes", Input.Length);
            json.WriteNumber("chunks", Memory.ChunkCount);
            json.WriteStartArray("disks");
            foreach (var d in Disks)
            {
                json.WriteStartObject();
                json.WriteString("name", d.Name);
                json.WriteString("identity", d.Identity);
                json.WriteNumber("gen", d.Generation);
                if (d.Stamp is not null) json.WriteString("stamp", d.Stamp);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WritePropertyName("devices");
            Devices.Write(json);
            json.WriteString("host", "nunkernel");
            json.WriteEndObject();
        }
        Span<byte> word = stackalloc byte[4];
        stream.Write(Encoding.ASCII.GetBytes(Magic));
        BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)header.Length);
        stream.Write(word);
        stream.Write(header.GetBuffer().AsSpan(0, (int)header.Length));
        stream.Write(Input);
        for (int i = 0; i < Memory.ChunkCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)Memory.IndexAt(i));
            stream.Write(word);
            stream.Write(Memory.ChunkAt(i));
        }
    }

    /// <summary>Reads a snapshot that <see cref="WriteTo"/> wrote.</summary>
    /// <exception cref="InvalidDataException">The stream holds no snapshot, or one of another version.</exception>
    public static KernelSnapshot ReadFrom(Stream stream)
    {
        Span<byte> word = stackalloc byte[Magic.Length];
        stream.ReadExactly(word);
        if (!word.SequenceEqual(Encoding.ASCII.GetBytes(Magic))) throw new InvalidDataException("not an unkernel snapshot");
        stream.ReadExactly(word[..4]);
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(word);
        if (headerLength > 64 * 1024 * 1024) throw new InvalidDataException("the snapshot's header is too large");
        var header = new byte[headerLength];
        stream.ReadExactly(header);
        using var json = JsonDocument.Parse(header);
        var h = json.RootElement;
        int version = h.GetProperty("version").GetInt32();
        if (version != CurrentVersion) throw new InvalidDataException($"unsupported snapshot version {version}");
        if (h.TryGetProperty("memory64", out var m64) && m64.ValueKind == JsonValueKind.True)
            throw new InvalidDataException("the snapshot is of the memory64 kernel, which this host does not run");
        long size = h.GetProperty("memoryBytes").GetInt64();
        if (size <= 0 || size % SnapshotMemory.ChunkSize != 0) throw new InvalidDataException($"bad memory size {size}");
        int inputBytes = h.GetProperty("inputBytes").GetInt32();
        int chunks = h.GetProperty("chunks").GetInt32();
        long monotonic = h.TryGetProperty("monotonicNs", out var ns) && ns.TryGetInt64(out long n)
            ? n
            : (long)(h.GetProperty("monotonicMs").GetDouble() * 1e6);
        var disks = new List<DiskSnapshotState>();
        if (h.TryGetProperty("disks", out var ds) && ds.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in ds.EnumerateArray())
            {
                disks.Add(new DiskSnapshotState(d.GetProperty("name").GetString() ?? "", d.GetProperty("identity").GetString() ?? "",
                    d.GetProperty("gen").GetInt64(), d.TryGetProperty("stamp", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null));
            }
        }
        var input = new byte[inputBytes];
        stream.ReadExactly(input);
        long count = size / SnapshotMemory.ChunkSize;
        if (chunks < 0 || chunks > count) throw new InvalidDataException($"bad chunk count {chunks}");
        var indices = new int[chunks];
        var data = new byte[chunks][];
        for (int i = 0; i < chunks; i++)
        {
            stream.ReadExactly(word[..4]);
            uint index = BinaryPrimitives.ReadUInt32LittleEndian(word);
            if (index >= count || (i > 0 && index <= indices[i - 1])) throw new InvalidDataException($"bad chunk index {index}");
            indices[i] = (int)index;
            stream.ReadExactly(data[i] = new byte[SnapshotMemory.ChunkSize]);
        }
        return new KernelSnapshot
        {
            Fingerprint = h.GetProperty("fingerprint").GetString() ?? "",
            Cpus = h.TryGetProperty("cpus", out var cpus) && cpus.TryGetInt32(out int c) && c > 1 ? c : 1,
            Memory = new SnapshotMemory(size, indices, data),
            FreeBytes = h.TryGetProperty("freeBytes", out var fb) && fb.TryGetInt64(out long f) ? f : 0,
            MonotonicNanoseconds = monotonic,
            ConsoleSize = h.TryGetProperty("consoleSize", out var cs) && cs.TryGetInt32(out int s) ? s : 0,
            Input = input,
            Disks = disks,
            Devices = h.TryGetProperty("devices", out var dev) && dev.ValueKind == JsonValueKind.Object ? DeviceSnapshots.Read(dev) : new(),
        };
    }

    /// <summary>Writes the snapshot to a file (<see cref="WriteTo"/>), through a temporary file next to it, so that a failed write leaves no partial snapshot.</summary>
    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        string full = System.IO.Path.GetFullPath(path);
        string temp = $"{full}.{Environment.ProcessId}.tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                await Task.Run(() => WriteTo(file), cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Reads a snapshot file (<see cref="ReadFrom"/>).</summary>
    public static async Task<KernelSnapshot> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return await Task.Run(() => ReadFrom(file), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A snapshot's memory: the guest's whole memory as chunks of 64 KiB, of which only those that are not zero are kept.
/// </summary>
public sealed class SnapshotMemory
{
    /// <summary>The size of a chunk.</summary>
    public const int ChunkSize = 65536;
    private const int Page = 4096, PagesPerChunk = ChunkSize / Page;

    private readonly int[] _indices;
    private readonly byte[][] _chunks;

    internal SnapshotMemory(long size, int[] indices, byte[][] chunks)
    {
        Size = size;
        _indices = indices;
        _chunks = chunks;
    }

    /// <summary>The guest's memory size in bytes.</summary>
    public long Size { get; }

    /// <summary>The chunks kept (the others are zero).</summary>
    public int ChunkCount => _indices.Length;

    /// <summary>The bytes kept.</summary>
    public long StoredBytes => (long)_indices.Length * ChunkSize;

    internal int IndexAt(int i) => _indices[i];

    internal byte[] ChunkAt(int i) => _chunks[i];

    /// <summary>Reads guest memory at <paramref name="address"/> from the snapshot (for tests and tools).</summary>
    public void Read(long address, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(address);
        if (address + destination.Length > Size) throw new ArgumentOutOfRangeException(nameof(address));
        while (!destination.IsEmpty)
        {
            int chunk = (int)(address / ChunkSize), at = (int)(address % ChunkSize);
            int n = Math.Min(destination.Length, ChunkSize - at);
            int i = Array.BinarySearch(_indices, chunk);
            if (i >= 0) _chunks[i].AsSpan(at, n).CopyTo(destination);
            else destination[..n].Clear();
            destination = destination[n..];
            address += n;
        }
    }

    /// <summary>
    /// Copies the guest's memory, leaving out the pages the kernel reported free (<paramref name="free"/>: one bit per
    /// 4 KiB page, least significant bit first, for the first <paramref name="freeBits"/> pages; empty for none): they
    /// read as zero in the copy, which is what a restore gives them. Chunks that are zero are not kept.
    /// </summary>
    internal static unsafe SnapshotMemory Copy(LinearMemory memory, ReadOnlySpan<byte> free, long freeBits, out long freeBytes)
    {
        long size = (long)memory.Size;
        long pages = Math.Min(Math.Min(freeBits, size / Page), (long)free.Length * 8);
        var indices = new List<int>();
        var chunks = new List<byte[]>();
        long freePages = 0;
        byte* p = memory.Pointer;
        for (long c = 0, count = size / ChunkSize; c < count; c++)
        {
            var source = new ReadOnlySpan<byte>(p + c * ChunkSize, ChunkSize);
            // The chunk's 16 pages are two bytes of the map
            int freeMask = 0;
            long first = c * PagesPerChunk;
            if (first < pages)
            {
                int at = (int)(first >> 3);
                freeMask = free[at] | (at + 1 < free.Length ? free[at + 1] << 8 : 0);
                if (pages - first < PagesPerChunk) freeMask &= (1 << (int)(pages - first)) - 1;
                freePages += int.PopCount(freeMask);
            }
            if (freeMask == 0xFFFF) continue;
            if (freeMask == 0)
            {
                if (source.IndexOfAnyExcept((byte)0) < 0) continue;
                indices.Add((int)c);
                chunks.Add(source.ToArray());
                continue;
            }
            byte[]? copy = null;
            for (int pg = 0; pg < PagesPerChunk; pg++)
            {
                if ((freeMask & (1 << pg)) != 0) continue;
                var page = source.Slice(pg * Page, Page);
                if (page.IndexOfAnyExcept((byte)0) < 0) continue;
                copy ??= new byte[ChunkSize];
                page.CopyTo(copy.AsSpan(pg * Page));
            }
            if (copy is null) continue;
            indices.Add((int)c);
            chunks.Add(copy);
        }
        freeBytes = freePages * Page;
        return new SnapshotMemory(size, [.. indices], [.. chunks]);
    }

    /// <summary>
    /// Puts the snapshot into a fresh instance's memory of the same size: copies the chunks kept and clears the others
    /// below <paramref name="dirtyEnd"/>, the end of what instantiation may have written (the kernel image's
    /// <c>_end</c>); the memory above it is still zero, and untouched pages stay uncommitted.
    /// </summary>
    internal unsafe void RestoreInto(LinearMemory memory, long dirtyEnd)
    {
        if ((long)memory.Size != Size) throw new InvalidOperationException($"the memory is {memory.Size} bytes, the snapshot's {Size}");
        byte* p = memory.Pointer;
        long dirtyChunks = Math.Min((dirtyEnd + ChunkSize - 1) / ChunkSize, Size / ChunkSize);
        int next = 0;
        for (long c = 0; c < dirtyChunks; c++)
        {
            while (next < _indices.Length && _indices[next] < c) next++;
            if (next < _indices.Length && _indices[next] == c) continue;
            var chunk = new Span<byte>(p + c * ChunkSize, ChunkSize);
            if (chunk.IndexOfAnyExcept((byte)0) >= 0) chunk.Clear();
        }
        for (int i = 0; i < _indices.Length; i++)
            _chunks[i].CopyTo(new Span<byte>(p + (long)_indices[i] * ChunkSize, ChunkSize));
    }
}

/// <summary>
/// The host side of each device a snapshot's machine had: what the kernel told it once and does not tell a restored
/// host again. A device that is not null was configured; its <c>Started</c> says whether the kernel had started its
/// driver (it then starts it after the restore, as at boot). A restore needs the same devices configured.
/// </summary>
public sealed record DeviceSnapshots
{
    /// <summary>kwvsock, or null when the machine had no vsock device.</summary>
    public VsockSnapshot? Vsock { get; init; }
    /// <summary>kwnet, or null when the machine had no network.</summary>
    public NetworkSnapshot? Network { get; init; }
    /// <summary>kwshm, or null when the machine did not offer it.</summary>
    public ShmSnapshot? Shm { get; init; }

    internal void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        if (Vsock is { } v)
        {
            json.WritePropertyName("vsock");
            if (!v.Started) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteNumber("cid", v.GuestCid);
                json.WriteNumber("rxMax", v.RxMax);
                if (v.Mounts.Count > 0)
                {
                    json.WriteStartObject("mounts");
                    json.WriteStartArray("mounts");
                    foreach (var m in v.Mounts) m.Write(json);
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                if (v.Commands.Count > 0)
                {
                    json.WriteStartArray("commands");
                    foreach (var c in v.Commands) c.Write(json);
                    json.WriteEndArray();
                }
                json.WriteEndObject();
            }
        }
        if (Network is { } n)
        {
            json.WritePropertyName("network");
            if (n.Mac is null) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteStartArray("mac");
                foreach (byte b in n.Mac) json.WriteNumberValue(b);
                json.WriteEndArray();
                json.WriteEndObject();
            }
        }
        if (Shm is { } s)
        {
            json.WritePropertyName("shm");
            if (!s.Started) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteStartArray("exports");
                foreach (var e in s.Exports)
                {
                    json.WriteStartObject();
                    json.WriteNumber("id", e.Id);
                    json.WriteNumber("flags", e.Flags);
                    json.WriteNumber("gen", e.Generation);
                    json.WriteNumber("size", e.Size);
                    json.WriteStartArray("pages");
                    foreach (uint page in e.Pages) json.WriteNumberValue(page);
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
        }
        json.WriteEndObject();
    }

    internal static DeviceSnapshots Read(JsonElement d)
    {
        VsockSnapshot? vsock = null;
        NetworkSnapshot? network = null;
        ShmSnapshot? shm = null;
        if (d.TryGetProperty("vsock", out var v))
        {
            vsock = v.ValueKind == JsonValueKind.Object
                ? new VsockSnapshot(true, v.GetProperty("cid").GetUInt32(), v.GetProperty("rxMax").GetUInt32())
                {
                    Mounts = v.TryGetProperty("mounts", out var ms) && ms.ValueKind == JsonValueKind.Object && ms.TryGetProperty("mounts", out var list)
                        ? [.. list.EnumerateArray().Select(MountSnapshot.Read)]
                        : [],
                    Commands = v.TryGetProperty("commands", out var cs) && cs.ValueKind == JsonValueKind.Array
                        ? [.. cs.EnumerateArray().Select(CommandSnapshot.Read)]
                        : [],
                }
                : new VsockSnapshot(false, 0, 0);
        }
        if (d.TryGetProperty("network", out var n))
        {
            network = new NetworkSnapshot(n.ValueKind == JsonValueKind.Object && n.TryGetProperty("mac", out var mac)
                ? [.. mac.EnumerateArray().Select(b => b.GetByte())]
                : null);
        }
        if (d.TryGetProperty("shm", out var s))
        {
            var exports = new List<ShmExportSnapshot>();
            if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("exports", out var es))
            {
                foreach (var e in es.EnumerateArray())
                {
                    exports.Add(new ShmExportSnapshot(e.GetProperty("id").GetUInt32(), e.GetProperty("flags").GetUInt32(), e.GetProperty("gen").GetUInt32(),
                        e.GetProperty("size").GetUInt64(), [.. e.GetProperty("pages").EnumerateArray().Select(p => p.GetUInt32())]));
                }
            }
            shm = new ShmSnapshot(s.ValueKind == JsonValueKind.Object, exports);
        }
        return new DeviceSnapshots { Vsock = vsock, Network = network, Shm = shm };
    }

    /// <summary>
    /// Why a machine with these devices configured (<paramref name="vsock"/>, <paramref name="network"/> with the MAC
    /// <paramref name="mac"/>, <paramref name="shm"/>) cannot resume a snapshot with these, or null if it can: the
    /// restored kernel has exactly the drivers it had.
    /// </summary>
    public string? Mismatch(bool vsock, bool network, ReadOnlySpan<byte> mac, bool shm)
    {
        foreach (var (kind, had, present) in (ReadOnlySpan<(string, bool, bool)>)[("vsock", Vsock is not null, vsock), ("network", Network is not null, network), ("shm", Shm is not null, shm)])
        {
            if (had && !present) return $"the snapshot has a {kind} device, which this machine is not given";
            if (!had && present) return $"the snapshot has no {kind} device, but this machine is given one";
        }
        if (Network?.Mac is { } saved && network && !mac.SequenceEqual(saved)) return "the network device has another MAC than in the snapshot";
        return null;
    }
}

/// <summary>kwvsock's host side in a snapshot: the guest's CID and the largest packet it takes, once its driver started.</summary>
public sealed record VsockSnapshot(bool Started, uint GuestCid, uint RxMax)
{
    /// <summary>The host directories mounted in the guest, whose connections the restored kernel keeps.</summary>
    public IReadOnlyList<MountSnapshot> Mounts { get; init; } = [];

    /// <summary>
    /// The host commands the guest had (Nunkernel's <c>LinuxMachine.Commands</c>): their names in /run/kw/bin and the
    /// guest paths that run them. Their handlers are host objects and do not travel: a restore is given its commands,
    /// and the guest's are made to match them.
    /// </summary>
    public IReadOnlyList<CommandSnapshot> Commands { get; init; } = [];
}

/// <summary>How a guest path runs a host command (<see cref="CommandPathSnapshot"/>).</summary>
public enum CommandPathKind
{
    /// <summary>A symlink to kwbox put into the initramfs at boot; it stays.</summary>
    Boot,
    /// <summary>A symlink into /run/kw/bin made while the machine ran.</summary>
    Link,
    /// <summary>kwbox bind-mounted over a regular file of the guest.</summary>
    Bind,
}

/// <summary>A host command in a snapshot: its name, and the guest paths that ran it.</summary>
public sealed record CommandSnapshot(string Name)
{
    public IReadOnlyList<CommandPathSnapshot> Paths { get; init; } = [];

    internal void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        json.WriteString("name", Name);
        json.WriteStartArray("paths");
        foreach (var p in Paths)
        {
            json.WriteStartObject();
            json.WriteString("path", p.Path);
            json.WriteString("kind", p.Kind.ToString().ToLowerInvariant());
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    internal static CommandSnapshot Read(JsonElement c) => new(c.GetProperty("name").GetString() ?? "")
    {
        Paths = c.TryGetProperty("paths", out var ps) && ps.ValueKind == JsonValueKind.Array
            ? [.. ps.EnumerateArray().Select(p => new CommandPathSnapshot(p.GetProperty("path").GetString() ?? "",
                Enum.TryParse<CommandPathKind>(p.TryGetProperty("kind", out var k) ? k.GetString() : null, ignoreCase: true, out var kind) ? kind : CommandPathKind.Link))]
            : [],
    };
}

/// <summary>A guest path that ran a host command at a snapshot, and how.</summary>
public sealed record CommandPathSnapshot(string Path, CommandPathKind Kind);

/// <summary>
/// A host directory mounted in the guest (<c>LinuxMachine.MountAsync</c>), as a snapshot keeps it: where, from which
/// directory (for messages: a restore is given the directory again), and its 9p session with its open files and vsock
/// connection, which a restore takes over.
/// </summary>
public sealed record MountSnapshot(string GuestPath, string HostDirectory, bool ReadOnly)
{
    internal string Export { get; init; } = "";
    internal VsockConnectionSnapshot Connection { get; init; } = new(0, 0, 0, 0, 0, 0, 0, 0);
    internal int MessageSize { get; init; }
    internal IReadOnlyList<P9FidSnapshot> Fids { get; init; } = [];

    // The layout of upstream's mounts (path, readOnly, export: name, conn, msize, fids), with the host directory
    internal void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        json.WriteString("path", GuestPath);
        json.WriteBoolean("readOnly", ReadOnly);
        json.WriteString("host", HostDirectory);
        json.WriteStartObject("export");
        json.WriteString("name", Export);
        json.WriteStartObject("conn");
        var c = Connection;
        json.WriteNumber("localPort", c.LocalPort);
        json.WriteNumber("remotePort", c.RemotePort);
        json.WriteNumber("rxCnt", c.RxCnt);
        json.WriteNumber("fwdCnt", c.FwdCnt);
        json.WriteNumber("sentFwd", c.SentFwd);
        json.WriteNumber("peerBufAlloc", c.PeerBufAlloc);
        json.WriteNumber("peerFwdCnt", c.PeerFwdCnt);
        json.WriteNumber("txCnt", c.TxCnt);
        json.WriteEndObject();
        json.WriteNumber("msize", MessageSize);
        json.WriteStartArray("fids");
        foreach (var f in Fids)
        {
            json.WriteStartObject();
            json.WriteNumber("fid", f.Fid);
            json.WriteString("path", f.Path);
            json.WriteString("type", TypeName(f.Type));
            if (f.Open && !f.Orphan)
            {
                json.WriteStartObject("open");
                json.WriteBoolean("read", f.Read);
                json.WriteBoolean("write", f.Write);
                json.WriteBoolean("append", false);
                json.WriteEndObject();
            }
            if (f.Orphan) json.WriteBoolean("orphan", true);
            if (f.Gone) json.WriteBoolean("gone", true);
            if (f.Listing is { } listing)
            {
                json.WriteStartArray("dir");
                foreach (var (name, type) in listing)
                {
                    json.WriteStartObject();
                    json.WriteString("name", name);
                    json.WriteString("type", TypeName(type));
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    internal static MountSnapshot Read(JsonElement m)
    {
        var e = m.GetProperty("export");
        var c = e.GetProperty("conn");
        var fids = new List<P9FidSnapshot>();
        foreach (var f in e.GetProperty("fids").EnumerateArray())
        {
            bool open = f.TryGetProperty("open", out var o) && o.ValueKind == JsonValueKind.Object;
            bool orphan = f.TryGetProperty("orphan", out var or) && or.ValueKind == JsonValueKind.True;
            fids.Add(new P9FidSnapshot(f.GetProperty("fid").GetUInt32(), f.GetProperty("path").GetString() ?? "/", TypeOf(f.GetProperty("type").GetString()))
            {
                Open = open || orphan,
                Read = open && o.TryGetProperty("read", out var r) && r.ValueKind == JsonValueKind.True,
                Write = open && o.TryGetProperty("write", out var w) && w.ValueKind == JsonValueKind.True,
                Orphan = orphan,
                Gone = f.TryGetProperty("gone", out var g) && g.ValueKind == JsonValueKind.True,
                Listing = f.TryGetProperty("dir", out var d) && d.ValueKind == JsonValueKind.Array
                    ? [.. d.EnumerateArray().Select(x => (x.GetProperty("name").GetString() ?? "", TypeOf(x.GetProperty("type").GetString())))]
                    : null,
            });
        }
        return new MountSnapshot(m.GetProperty("path").GetString() ?? "", m.TryGetProperty("host", out var h) ? h.GetString() ?? "" : "",
            m.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True)
        {
            Export = e.GetProperty("name").GetString() ?? "",
            Connection = new VsockConnectionSnapshot(c.GetProperty("localPort").GetUInt32(), c.GetProperty("remotePort").GetUInt32(),
                c.GetProperty("rxCnt").GetUInt32(), c.GetProperty("fwdCnt").GetUInt32(), c.GetProperty("sentFwd").GetUInt32(),
                c.GetProperty("peerBufAlloc").GetUInt32(), c.GetProperty("peerFwdCnt").GetUInt32(), c.GetProperty("txCnt").GetUInt32()),
            MessageSize = e.GetProperty("msize").GetInt32(),
            Fids = fids,
        };
    }

    private static string TypeName(P9FileType t) => t switch { P9FileType.Directory => "dir", P9FileType.Symlink => "symlink", _ => "file" };

    private static P9FileType TypeOf(string? name) => name switch { "dir" => P9FileType.Directory, "symlink" => P9FileType.Symlink, _ => P9FileType.File };
}

/// <summary>A host directory for a mount a snapshot has (<see cref="KernelOptions.RestoreMounts"/>): the mount at <see cref="GuestPath"/> continues on <see cref="HostDirectory"/>.</summary>
public sealed record HostMount(string HostDirectory, string GuestPath, bool ReadOnly = false);

/// <summary>kwnet's host side in a snapshot: the MAC the guest's driver got, or null if it had not started.</summary>
public sealed record NetworkSnapshot(byte[]? Mac);

/// <summary>kwshm's host side in a snapshot: whether its driver started, and the exports and their pages (the kernel keeps the pages held).</summary>
public sealed record ShmSnapshot(bool Started, IReadOnlyList<ShmExportSnapshot> Exports);

/// <summary>One kwshm export: its id, flags, generation, size and the linear address of each page.</summary>
public sealed record ShmExportSnapshot(uint Id, uint Flags, uint Generation, ulong Size, uint[] Pages);

/// <summary>Options of <see cref="KernelHost.SnapshotAsync"/>.</summary>
public sealed record SnapshotOptions
{
    /// <summary>Stop the kernel right after the copy: no task runs after it, so the disks stay as saved.</summary>
    public bool Stop { get; init; }

    /// <summary>
    /// Store the snapshot before the kernel is given up: the kernel waits at its consistent point (every task parked,
    /// on SMP every other CPU held) while this runs. Completed: the kernel stops there, as with <see cref="Stop"/>.
    /// Failed, or still running after <see cref="CommitTimeout"/>: the kernel goes on as after a snapshot without
    /// <see cref="Stop"/>, and the snapshot fails with a <see cref="SnapshotCommitException"/>, so a failed save never
    /// loses the machine. The token is cancelled when the snapshot is given up (the timeout); a commit that stored
    /// something should then remove it, since the machine runs on past it.
    /// </summary>
    public Func<KernelSnapshot, CancellationToken, Task>? Commit { get; init; }

    /// <summary>How long <see cref="Commit"/> may take.</summary>
    public TimeSpan CommitTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Have the guest write back its dirty file data and drop its clean file cache on the way to the snapshot, so that
    /// the cache is not saved (its pages are free then, and left out). Default: true for a snapshot the machine stops at
    /// (<see cref="Stop"/> or <see cref="Commit"/>), false for one it runs on from.
    /// </summary>
    public bool? DropCaches { get; init; }
}

/// <summary>A snapshot failed: the kernel runs on (unless it ended for another reason).</summary>
public class SnapshotException : Exception
{
    public SnapshotException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A snapshot's <see cref="SnapshotOptions.Commit"/> failed or timed out: the kernel runs on.</summary>
public sealed class SnapshotCommitException : SnapshotException
{
    public SnapshotCommitException(string message, bool timedOut, Exception? inner = null) : base(message, inner) => TimedOut = timedOut;

    /// <summary>The commit took longer than <see cref="SnapshotOptions.CommitTimeout"/>.</summary>
    public bool TimedOut { get; }
}
