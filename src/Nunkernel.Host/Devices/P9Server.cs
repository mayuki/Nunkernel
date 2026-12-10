using System.Buffers.Binary;
using System.Text;
using Nunkernel.Host;

namespace Nunkernel.Devices;

/// <summary>
/// A file system offered to the guest under a made-up attach name (fs1, fs2, ...). The first connection that attaches
/// to it owns it; another gets EBUSY.
/// </summary>
internal sealed class P9Export(string name, IP9FileSystem fileSystem, bool readOnly, string? guestPath = null)
{
    public string Name { get; } = name;
    public IP9FileSystem FileSystem { get; } = fileSystem;
    public bool ReadOnly { get; } = readOnly;
    /// <summary>Where the guest mounts it (LinuxMachine.MountAsync), which a snapshot keeps; null for an export of another kind.</summary>
    public string? GuestPath { get; } = guestPath;
    public bool Attached { get; set; }
    public bool Removed { get; set; }
    public VsockConnection? Connection { get; set; }
    public long Requests, Errors, BytesRead, BytesWritten;
}

/// <summary>
/// A 9P2000.L file server on vsock port 564 (upstream js/core/9p.ts): host file systems in the guest. The guest's
/// <c>kwbox 9p NAME PATH</c> connects to host CID 2, port 564, and mounts 9p with trans=fd on that socket and
/// aname=NAME, so the guest kernel's 9p client talks to this server directly.
/// </summary>
/// <remarks>
/// Each connection is served one request at a time, in order (the host calls are short), so a Tflush always arrives
/// after the request it names was answered. A fid holds the path it was walked to; once the guest removes that path or
/// a directory above it (unlink, rmdir, the target of a rename), the fid's path operations answer ESTALE, so the guest
/// cannot replace a kept directory with a symlink and reach out of the export through the fid.
/// <para>
/// Snapshots (upstream js/core/9p.ts and mounts.ts): at a snapshot's consistent point a quiet session (every request
/// answered, nothing on the way) is saved as its fids, their paths and how their files were opened, with its vsock
/// connection's counters. A restore takes the connection over (<see cref="VsockHost.Adopt"/>), the restored kernel
/// keeps its socket, and the files are opened again by path; one that cannot be, or that the guest had unlinked while
/// it was open, answers ESTALE.
/// </para>
/// </remarks>
internal sealed class P9Server : IDisposable
{
    public const uint Port = 564;
    private const int MaxMessage = 128 * 1024;
    private const int Header = 7;
    private const string Version = "9P2000.L";

    // Message types (a reply is the request's type + 1)
    private const byte Rlerror = 7, Tstatfs = 8, Tlopen = 12, Tlcreate = 14, Tsymlink = 16, Tmknod = 18, Trename = 20,
        Treadlink = 22, Tgetattr = 24, Tsetattr = 26, Txattrwalk = 30, Txattrcreate = 32, Treaddir = 40, Tfsync = 50,
        Tlock = 52, Tgetlock = 54, Tlink = 70, Tmkdir = 72, Trenameat = 74, Tunlinkat = 76, Tversion = 100, Tauth = 102,
        Tattach = 104, Tflush = 108, Twalk = 110, Tread = 116, Twrite = 118, Tclunk = 120, Tremove = 122;

    private static readonly HashSet<byte> Mutating = [Tlcreate, Tsymlink, Tmknod, Trename, Tsetattr, Txattrcreate, Tlink, Tmkdir, Trenameat, Tunlinkat, Twrite];

    private readonly VsockListener _listener;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, P9Export> _exports = [];
    // The connection serving each attached export
    private readonly Dictionary<string, Link> _links = [];
    private int _next = 1;

    public P9Server(VsockHost vsock, Action<string> log)
    {
        _log = log;
        _listener = vsock.Listen(Port, connection => _ = ServeAsync(connection));
    }

    public P9Export Add(IP9FileSystem fileSystem, bool readOnly, string? guestPath = null)
    {
        lock (_lock)
        {
            var e = new P9Export($"fs{_next++}", fileSystem, readOnly, guestPath);
            _exports[e.Name] = e;
            return e;
        }
    }

    /// <summary>Drops an export: its connection is reset.</summary>
    public void Remove(P9Export export)
    {
        lock (_lock)
        {
            export.Removed = true;
            _exports.Remove(export.Name);
        }
        export.Connection?.Reset();
    }

    public void Dispose()
    {
        _listener.Close();
        P9Export[] all;
        lock (_lock) all = [.. _exports.Values];
        foreach (var e in all) Remove(e);
    }

    // ---- Connections ----

    /// <summary>A connection being served: its session once attached, and the bytes of the guest's requests answered.</summary>
    private sealed class Link(VsockConnection connection)
    {
        public readonly VsockConnection Connection = connection;
        public Session? Session;
        public int MessageSize = MaxMessage;
        /// <summary>Bytes of requests answered (wrapping, as the connection counts what it received).</summary>
        public uint Handled;
    }

    private async Task ServeAsync(VsockConnection connection, Link? restored = null)
    {
        var link = restored ?? new Link(connection);
        var pending = new byte[MaxMessage * 2];
        int length = 0;
        try
        {
            while (true)
            {
                if (length == pending.Length) throw new InvalidDataException("9p: message buffer overflow");
                int n = await connection.ReadAsync(pending.AsMemory(length)).ConfigureAwait(false);
                if (n == 0) break;
                length += n;
                int at = 0;
                while (length - at >= 4)
                {
                    int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(pending.AsSpan(at));
                    if (size < Header || size > MaxMessage) throw new InvalidDataException($"9p: a message of {size} bytes");
                    if (length - at < size) break;
                    var frame = pending.AsSpan(at, size).ToArray();
                    at += size;
                    long served = HostProfile.Now();
                    byte[]? reply = Dispatch(link, frame);
                    long written = HostProfile.Now();
                    if (HostProfile.Enabled) HostProfile.P9Served(frame[4], served, written, reply?.Length ?? 0);
                    if (reply is not null) await connection.WriteAsync(reply).ConfigureAwait(false);
                    if (HostProfile.Enabled) HostProfile.P9Written(written);
                    Volatile.Write(ref link.Handled, link.Handled + (uint)size);
                }
                if (at > 0)
                {
                    pending.AsSpan(at, length - at).CopyTo(pending);
                    length -= at;
                }
            }
        }
        catch (VsockException)
        {
            // reset by either side, or the kernel exited
        }
        catch (Exception ex)
        {
            _log($"[9p] {link.Session?.Export.Name ?? "connection"}: {ex.Message}; resetting");
            connection.Reset();
        }
        finally
        {
            connection.Close();
            if (link.Session is { } session)
            {
                session.Destroy();
                session.Export.Attached = false;
                lock (_lock)
                {
                    if (_links.TryGetValue(session.Export.Name, out var l) && l == link) _links.Remove(session.Export.Name);
                }
            }
        }
    }

    private byte[]? Dispatch(Link link, byte[] frame)
    {
        byte type = frame[4];
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(5));
        if (type == Tflush) return new Writer().Finish((byte)(Tflush + 1), tag); // requests run in order: the old one was answered
        if (link.Session is null)
        {
            if (type == Tversion)
            {
                var r = new Reader(frame);
                link.MessageSize = (int)Math.Clamp(r.U32(), 4096u, MaxMessage);
                string version = r.Str();
                return new Writer().U32((uint)link.MessageSize).Str(version.StartsWith(Version, StringComparison.Ordinal) ? Version : "unknown").Finish(Tversion + 1, tag);
            }
            if (type != Tattach) return Error(tag, type == Tauth ? Errno.EOPNOTSUPP : Errno.EBADF);
            // The first attach binds the connection to the file system it names
            P9Export? export;
            try
            {
                var r = new Reader(frame);
                r.U32();
                r.U32();
                r.Str();
                string aname = r.Str();
                lock (_lock) _exports.TryGetValue(aname, out export);
            }
            catch (P9Exception)
            {
                export = null;
            }
            if (export is null || export.Removed)
            {
                _log("[9p] attach to a file system that is not served");
                return Error(tag, Errno.ENOENT);
            }
            lock (_lock)
            {
                if (export.Connection is not null)
                {
                    _log($"[9p] {export.Name}: attach from a second connection refused");
                    return Error(tag, Errno.EBUSY);
                }
                export.Connection = link.Connection;
                export.Attached = true;
                link.Session = new Session(export, link.MessageSize, _log);
                _links[export.Name] = link;
            }
        }
        return link.Session.Handle(type, tag, frame);
    }

    // ---- Snapshots ----

    /// <summary>
    /// At a snapshot's consistent point: why the mounts cannot be saved now (one being mounted, a request in flight),
    /// or null. Every guest task is parked, so a quiet session stays quiet.
    /// </summary>
    public string? SnapshotBlocker()
    {
        foreach (var (export, link) in Mounts())
        {
            string what = export.GuestPath ?? export.Name;
            if (export.GuestPath is null) return $"{what} is not a mount";
            if (link?.Session is null) return $"{what} is being mounted";
            if (link.Connection.SnapshotBlocker(Volatile.Read(ref link.Handled)) is { } why) return $"the mount at {what}: {why}";
        }
        return null;
    }

    /// <summary>Exports are mounted, or being mounted.</summary>
    public bool HasExports => Mounts().Count > 0;

    /// <summary>The exports mounted or being mounted; not those whose connection ended (unmounted in the guest).</summary>
    private List<(P9Export Export, Link? Link)> Mounts()
    {
        lock (_lock)
        {
            return [.. _exports.Values.OrderBy(e => e.Name, StringComparer.Ordinal)
                .Select(e => (e, _links.GetValueOrDefault(e.Name)))
                .Where(m => m.Item2 is not null || m.e.Connection is null)];
        }
    }

    /// <summary>At a snapshot's consistent point (<see cref="SnapshotBlocker"/> was null): each mount's session and connection.</summary>
    public IReadOnlyList<MountSnapshot> Save()
        => [.. Mounts().Select(m => new MountSnapshot(m.Export.GuestPath!, (m.Export.FileSystem as HostDirectoryFileSystem)?.Root ?? "", m.Export.ReadOnly)
        {
            Export = m.Export.Name,
            Connection = m.Link!.Connection.SaveState(),
            MessageSize = m.Link.Session!.MessageSize,
            Fids = m.Link.Session.Save(),
        })];

    /// <summary>
    /// A restore, before the kernel runs: serves <paramref name="fileSystem"/> as the saved mount on
    /// <paramref name="connection"/>, the connection <see cref="VsockHost.Adopt"/> took over, with the saved fids.
    /// </summary>
    public P9Export Restore(MountSnapshot saved, IP9FileSystem fileSystem, VsockConnection connection)
    {
        var export = new P9Export(saved.Export, fileSystem, saved.ReadOnly, saved.GuestPath) { Connection = connection, Attached = true };
        var session = Session.Restore(export, Math.Clamp(saved.MessageSize, 4096, MaxMessage), saved.Fids, _log);
        var link = new Link(connection) { Session = session, MessageSize = session.MessageSize, Handled = saved.Connection.RxCnt };
        lock (_lock)
        {
            if (!_exports.TryAdd(export.Name, export))
            {
                session.Destroy();
                throw new InvalidOperationException($"9p: export {export.Name} exists");
            }
            _links[export.Name] = link;
            if (export.Name.StartsWith("fs", StringComparison.Ordinal) && int.TryParse(export.Name.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out int n))
                _next = Math.Max(_next, n + 1);
        }
        _ = ServeAsync(connection, link);
        return export;
    }

    private static byte[] Error(ushort tag, int errno) => new Writer().U32((uint)errno).Finish(Rlerror, tag);

    // ---- Encoding ----

    private sealed class Writer
    {
        private byte[] _buffer = new byte[256];

        public int Length { get; private set; } = Header;

        private Span<byte> Take(int n)
        {
            if (Length + n > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + n));
            var span = _buffer.AsSpan(Length, n);
            Length += n;
            return span;
        }

        public Writer U8(byte v) { Take(1)[0] = v; return this; }
        public Writer U16(ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v); return this; }
        public Writer U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v); return this; }
        public Writer U64(ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v); return this; }
        public Writer Bytes(ReadOnlySpan<byte> b) { b.CopyTo(Take(b.Length)); return this; }
        public Writer Str(string s) { var b = Encoding.UTF8.GetBytes(s); return U16((ushort)b.Length).Bytes(b); }
        public Writer Qid(Qid q) => U8(q.Type).U32(q.Version).U64(q.Path);

        /// <summary>Overwrites a u32 written earlier at <paramref name="at"/>.</summary>
        public void PatchU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(at), v);

        public byte[] Finish(byte type, ushort tag)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer, (uint)Length);
            _buffer[4] = type;
            BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(5), tag);
            return _buffer.AsSpan(0, Length).ToArray();
        }
    }

    private sealed class Reader(byte[] buffer)
    {
        private int _at = Header;

        private ReadOnlySpan<byte> Take(int n)
        {
            if (_at + n > buffer.Length) throw new P9Exception(Errno.EPROTO, "a message shorter than its fields");
            var span = buffer.AsSpan(_at, n);
            _at += n;
            return span;
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public ReadOnlySpan<byte> Bytes(int n) => Take(n);

        /// <summary>A string where bad UTF-8 does no harm (user and attach names).</summary>
        public string Str() => Encoding.UTF8.GetString(Take(U16()));

        /// <summary>A file name or link target: EILSEQ unless valid UTF-8 (names never alias).</summary>
        public string Name()
        {
            var bytes = Take(U16());
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new P9Exception(Errno.EILSEQ, "a name that is not UTF-8");
            }
        }

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    }

    private readonly record struct Qid(byte Type, uint Version, ulong Path);

    // ---- A protocol session over a file system ----

    private sealed class Fid
    {
        public required string Path;
        public required P9FileType Type;
        public IP9File? File;
        /// <summary>How <see cref="File"/> was opened (a restore opens it again so).</summary>
        public bool OpenRead, OpenWrite;
        /// <summary>The guest removed or replaced this path or a directory above it: path operations answer ESTALE.</summary>
        public bool PathGone;
        /// <summary>The listing taken at readdir offset 0 (with . and ..).</summary>
        public List<(string Name, P9FileType Type)>? Listing;
    }

    private sealed class Session(P9Export export, int msize, Action<string> log)
    {
        private const byte QtDir = 0x80, QtSymlink = 0x02, QtFile = 0;
        private const uint SIfDir = 0x4000, SIfReg = 0x8000, SIfLnk = 0xA000;
        private const byte DtDir = 4, DtReg = 8, DtLnk = 10;
        private const uint AtRemoveDir = 0x200;
        private const uint OAccMode = 3, OExcl = 0x80, OTrunc = 0x200;
        private const ulong StatsBasic = 0x7FF;
        private const uint V9fsMagic = 0x01021997;
        private const uint DefaultOwner = 1000;

        private readonly Dictionary<uint, Fid> _fids = [];
        private int _msize = msize;
        private IP9FileSystem Fs => export.FileSystem;

        public P9Export Export => export;

        public int MessageSize => _msize;

        /// <summary>The fids, as a snapshot keeps them (at its consistent point: nothing in flight).</summary>
        public IReadOnlyList<P9FidSnapshot> Save()
            => [.. _fids.OrderBy(p => p.Key).Select(p => new P9FidSnapshot(p.Key, p.Value.Path, p.Value.Type)
            {
                Open = p.Value.File is not null,
                Read = p.Value.OpenRead,
                Write = p.Value.OpenWrite,
                // Unlinked or replaced while open: the restored host has no handle to it
                Orphan = p.Value.File is not null && (p.Value.PathGone || p.Value.File is StaleFile),
                Gone = p.Value.PathGone,
                Listing = p.Value.Listing is { } l ? [.. l] : null,
            })];

        /// <summary>
        /// A restore: the saved fids, with open files opened again by path. A file that is gone or is no longer a
        /// file, one the guest had unlinked while open, or one that does not open, leaves its fid stale (ESTALE).
        /// </summary>
        public static Session Restore(P9Export export, int msize, IReadOnlyList<P9FidSnapshot> saved, Action<string> log)
        {
            var session = new Session(export, msize, log);
            foreach (var s in saved)
            {
                var f = new Fid { Path = s.Path, Type = s.Type, PathGone = s.Gone, Listing = s.Listing is { } l ? [.. l] : null };
                if (s.Open)
                {
                    (f.OpenRead, f.OpenWrite) = (s.Read, s.Write);
                    f.File = s.Orphan ? new StaleFile(s.Path, "it was unlinked before the snapshot") : Reopen(export, s);
                }
                session._fids[s.Fid] = f;
            }
            return session;
        }

        private static IP9File Reopen(P9Export export, P9FidSnapshot s)
        {
            try
            {
                if (export.FileSystem.GetAttr(s.Path).Type != P9FileType.File) return new StaleFile(s.Path, "it is no longer a file");
                return export.FileSystem.Open(s.Path, s.Read, s.Write && !export.ReadOnly, truncate: false);
            }
            catch (Exception ex) when (ex is P9Exception or IOException or UnauthorizedAccessException)
            {
                return new StaleFile(s.Path, ex.Message);
            }
        }

        public void Destroy()
        {
            foreach (var f in _fids.Values) f.File?.Dispose();
            _fids.Clear();
        }

        public byte[] Handle(byte type, ushort tag, byte[] frame)
        {
            Interlocked.Increment(ref export.Requests);
            try
            {
                var w = Run(type, new Reader(frame));
                return w.Finish((byte)(type + 1), tag);
            }
            catch (Exception ex)
            {
                int errno = Errno.Of(ex);
                if (errno == Errno.EIO && ex is not P9Exception) log($"[9p] {export.Name}: {Name(type)}: {ex.Message}");
                Interlocked.Increment(ref export.Errors);
                return Error(tag, errno);
            }
        }

        private static string Name(byte type) => type switch
        {
            Tstatfs => "statfs", Tlopen => "lopen", Tlcreate => "lcreate", Tsymlink => "symlink", Trename => "rename",
            Treadlink => "readlink", Tgetattr => "getattr", Tsetattr => "setattr", Treaddir => "readdir", Tfsync => "fsync",
            Tmkdir => "mkdir", Trenameat => "renameat", Tunlinkat => "unlinkat", Tattach => "attach", Twalk => "walk",
            Tread => "read", Twrite => "write", Tclunk => "clunk", Tremove => "remove", _ => type.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        private Fid GetFid(uint n) => _fids.TryGetValue(n, out var f) ? f : throw new P9Exception(Errno.EBADF, $"unknown fid {n}");

        private static void Fresh(Fid f)
        {
            if (f.PathGone) throw new P9Exception(Errno.ESTALE, $"{f.Path}: the directory it named is gone");
        }

        /// <summary>A fid that must be a directory the guest has not removed since (names are made below it).</summary>
        private Fid GetDir(uint n)
        {
            var f = GetFid(n);
            Fresh(f);
            if (f.Type != P9FileType.Directory) throw new P9Exception(Errno.ENOTDIR);
            return f;
        }

        private static void CheckName(string name)
        {
            if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0')) throw new P9Exception(Errno.EINVAL, $"bad name {name}");
            if (Encoding.UTF8.GetByteCount(name) > 255) throw new P9Exception(Errno.ENAMETOOLONG);
        }

        private static string Join(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;

        private static string Parent(string path)
        {
            int i = path.LastIndexOf('/');
            return i <= 0 ? "/" : path[..i];
        }

        private static bool Under(string path, string prefix)
            => prefix == "/" || path == prefix || (path.StartsWith(prefix, StringComparison.Ordinal) && path[prefix.Length] == '/');

        /// <summary>qid.path: a 63-bit hash of the path with the top bit set (the host gives no inode numbers to .NET).</summary>
        private static ulong Inode(string path)
        {
            uint a = 0x811C9DC5, b = 0x050C5D1F;
            foreach (char c in path)
            {
                a = (a ^ c) * 0x01000193;
                b = ((b ^ c) * 0x01000193) ^ (b >> 15);
            }
            return 1UL << 63 | (ulong)((a >> 1) | 0x40000000) << 32 | b;
        }

        private static byte QidType(P9FileType t) => t switch { P9FileType.Directory => QtDir, P9FileType.Symlink => QtSymlink, _ => QtFile };

        private static Qid QidOf(string path, P9Attr a)
        {
            uint version = (uint)(a.ModifyTime.Ticks / 10) ^ (uint)a.Size * 0x9E3779B1;
            return new Qid(QidType(a.Type), version == 0 ? 1 : version, Inode(path));
        }

        /// <summary>The guest removed or replaced <paramref name="path"/>: fids at it or below it lose their path.</summary>
        private void Invalidate(string path)
        {
            foreach (var f in _fids.Values)
                if (Under(f.Path, path)) f.PathGone = true;
        }

        /// <summary>A rename: fids below <paramref name="from"/> follow it.</summary>
        private void Renamed(string from, string to)
        {
            foreach (var f in _fids.Values)
                if (Under(f.Path, from)) f.Path = to + f.Path[from.Length..];
        }

        private Writer Run(byte type, Reader r)
        {
            if (export.ReadOnly)
            {
                if (Mutating.Contains(type)) throw new P9Exception(Errno.EROFS);
                if (type == Tremove)
                {
                    // The fid goes away as Tremove's would, and the answer is EROFS
                    uint n = r.U32();
                    if (_fids.Remove(n, out var gone)) gone.File?.Dispose();
                    throw new P9Exception(Errno.EROFS);
                }
            }
            switch (type)
            {
                case Tversion:
                {
                    // A second Tversion: a new session on this connection
                    _msize = (int)Math.Clamp(r.U32(), 4096u, (uint)_msize);
                    string version = r.Str();
                    Destroy();
                    return new Writer().U32((uint)_msize).Str(version.StartsWith(P9Server.Version, StringComparison.Ordinal) ? P9Server.Version : "unknown");
                }
                case Tauth:
                    throw new P9Exception(Errno.EOPNOTSUPP);
                case Tattach:
                {
                    // The guest attaches again for each uid it acts as (access=client), naming the same file system
                    uint fid = r.U32();
                    r.U32();
                    r.Str();
                    if (r.Str() != export.Name) throw new P9Exception(Errno.ENOENT, "an attach to another file system on this connection");
                    var a = Fs.GetAttr("/");
                    if (a.Type != P9FileType.Directory) throw new P9Exception(Errno.ENOTDIR);
                    Replace(fid, new Fid { Path = "/", Type = P9FileType.Directory });
                    return new Writer().Qid(QidOf("/", a));
                }
                case Twalk:
                {
                    uint fid = r.U32(), newFid = r.U32();
                    int count = r.U16();
                    var f = GetFid(fid);
                    Fresh(f);
                    string path = f.Path;
                    var ftype = f.Type;
                    var qids = new List<Qid>();
                    for (int i = 0; i < count; i++)
                    {
                        P9Attr a;
                        string next;
                        try
                        {
                            string name = r.Name();
                            if (ftype != P9FileType.Directory) throw new P9Exception(Errno.ENOTDIR);
                            if (name == "..") next = Parent(path);
                            else
                            {
                                CheckName(name);
                                next = Join(path, name);
                            }
                            a = Fs.GetAttr(next);
                        }
                        catch (Exception) when (i > 0)
                        {
                            break;
                        }
                        path = next;
                        qids.Add(QidOf(path, a));
                        ftype = a.Type;
                    }
                    if (qids.Count == count) Replace(newFid, new Fid { Path = path, Type = ftype });
                    var w = new Writer().U16((ushort)qids.Count);
                    foreach (var q in qids) w.Qid(q);
                    return w;
                }
                case Tclunk:
                case Tremove:
                {
                    uint n = r.U32();
                    var f = GetFid(n);
                    _fids.Remove(n);
                    f.File?.Dispose();
                    f.File = null;
                    if (type == Tremove)
                    {
                        // The fid is dropped either way; only the name resolution may fail
                        if (f.Path == "/") throw new P9Exception(Errno.EBUSY);
                        Fresh(f);
                        Fs.Remove(f.Path, f.Type == P9FileType.Directory);
                        Invalidate(f.Path);
                    }
                    return new Writer();
                }
                case Tstatfs:
                {
                    GetFid(r.U32());
                    var (blocks, free, available, bsize) = Fs.StatFs();
                    return new Writer().U32(V9fsMagic).U32(bsize).U64(blocks).U64(free).U64(available).U64(0).U64(0).U64(0).U32(255);
                }
                case Tlopen:
                {
                    var f = GetFid(r.U32());
                    Fresh(f);
                    uint flags = r.U32();
                    if (export.ReadOnly && ((flags & OAccMode) != 0 || (flags & OTrunc) != 0)) throw new P9Exception(Errno.EROFS);
                    var a = Fs.GetAttr(f.Path);
                    if ((a.Type == P9FileType.Directory) != (f.Type == P9FileType.Directory))
                        throw new P9Exception(Errno.ESTALE, $"{f.Path}: {(a.Type == P9FileType.Directory ? "a directory now" : "no longer a directory")}");
                    f.Type = a.Type;
                    if (a.Type == P9FileType.File)
                    {
                        bool write = (flags & OAccMode) != 0, read = (flags & OAccMode) != 1, truncate = (flags & OTrunc) != 0;
                        var file = Fs.Open(f.Path, read, write, truncate);
                        f.File?.Dispose();
                        f.File = file;
                        (f.OpenRead, f.OpenWrite) = (read, write);
                        if (truncate) a = file.GetAttr();
                    }
                    f.Listing = null;
                    return new Writer().Qid(QidOf(f.Path, a)).U32(0);
                }
                case Tlcreate:
                {
                    var f = GetDir(r.U32());
                    string name = r.Name();
                    uint flags = r.U32(), mode = r.U32();
                    CheckName(name);
                    string path = Join(f.Path, name);
                    IP9File file;
                    try
                    {
                        file = Fs.Create(path, mode & 0xFFF);
                    }
                    catch (P9Exception ex) when (ex.Errno == Errno.EEXIST && (flags & OExcl) == 0)
                    {
                        // The guest believed the name missing; if it exists now (made on the host meanwhile), open it
                        var existing = Fs.GetAttr(path);
                        if (existing.Type != P9FileType.File) throw new P9Exception(existing.Type == P9FileType.Directory ? Errno.EISDIR : Errno.EEXIST);
                        file = Fs.Open(path, (flags & OAccMode) != 1, true, (flags & OTrunc) != 0);
                    }
                    f.File?.Dispose();
                    f.File = file;
                    (f.OpenRead, f.OpenWrite) = (true, true); // created or opened for reading and writing
                    f.Path = path;
                    f.Type = P9FileType.File;
                    return new Writer().Qid(QidOf(path, file.GetAttr())).U32(0);
                }
                case Tmkdir:
                case Tsymlink:
                {
                    var f = GetDir(r.U32());
                    string name = r.Name();
                    CheckName(name);
                    string path = Join(f.Path, name);
                    if (type == Tmkdir) Fs.Mkdir(path, r.U32() & 0xFFF);
                    else Fs.Symlink(path, r.Name());
                    return new Writer().Qid(QidOf(path, Fs.GetAttr(path)));
                }
                case Tlink:
                    // .NET has no hard links
                    GetDir(r.U32());
                    GetFid(r.U32());
                    throw new P9Exception(Errno.EPERM, "hard links are not supported");
                case Tmknod:
                    throw new P9Exception(Errno.EOPNOTSUPP);
                case Tunlinkat:
                {
                    var f = GetDir(r.U32());
                    string name = r.Name();
                    uint flags = r.U32();
                    CheckName(name);
                    string path = Join(f.Path, name);
                    Fs.Remove(path, (flags & AtRemoveDir) != 0);
                    Invalidate(path);
                    return new Writer();
                }
                case Trenameat:
                case Trename:
                {
                    string from, to;
                    if (type == Trenameat)
                    {
                        var od = GetDir(r.U32());
                        string oldName = r.Name();
                        var nd = GetDir(r.U32());
                        string newName = r.Name();
                        CheckName(oldName);
                        CheckName(newName);
                        from = Join(od.Path, oldName);
                        to = Join(nd.Path, newName);
                    }
                    else
                    {
                        var f = GetFid(r.U32());
                        var d = GetDir(r.U32());
                        string name = r.Name();
                        CheckName(name);
                        Fresh(f);
                        from = f.Path;
                        to = Join(d.Path, name);
                    }
                    if (from == "/") throw new P9Exception(Errno.EBUSY);
                    if (Under(to, from) && to != from) throw new P9Exception(Errno.EINVAL);
                    if (from != to)
                    {
                        Fs.Rename(from, to);
                        Invalidate(to);
                        Renamed(from, to);
                    }
                    return new Writer();
                }
                case Treadlink:
                {
                    var f = GetFid(r.U32());
                    Fresh(f);
                    return new Writer().Str(Fs.ReadLink(f.Path));
                }
                case Tgetattr:
                {
                    var f = GetFid(r.U32());
                    if (f.File is null) Fresh(f);
                    var a = f.File?.GetAttr() ?? Fs.GetAttr(f.Path);
                    uint format = a.Type switch { P9FileType.Directory => SIfDir, P9FileType.Symlink => SIfLnk, _ => SIfReg };
                    var w = new Writer().U64(StatsBasic).Qid(QidOf(f.Path, a)).U32(format | (a.Mode & 0xFFF))
                        .U32(DefaultOwner).U32(DefaultOwner).U64(a.Nlink).U64(0).U64((ulong)a.Size).U64(4096)
                        .U64((ulong)((a.Size + 511) / 512));
                    foreach (var t in new[] { a.AccessTime, a.ModifyTime, a.ChangeTime })
                    {
                        long ticks = (t.ToUniversalTime() - DateTime.UnixEpoch).Ticks;
                        w.U64((ulong)Math.Max(0, ticks / TimeSpan.TicksPerSecond)).U64((ulong)Math.Max(0, ticks % TimeSpan.TicksPerSecond * 100));
                    }
                    return w.U64(0).U64(0).U64(0).U64(0); // btime, gen, data_version
                }
                case Tsetattr:
                {
                    var f = GetFid(r.U32());
                    uint valid = r.U32(), mode = r.U32();
                    r.U32();
                    r.U32();
                    ulong size = r.U64(), aSec = r.U64(), aNsec = r.U64(), mSec = r.U64(), mNsec = r.U64();
                    uint? newMode = (valid & 1) != 0 ? mode & 0xFFF : null;
                    long? newSize = (valid & 8) != 0 ? (long)size : null;
                    DateTime? atime = (valid & 16) != 0 ? (valid & 128) != 0 ? DateTime.UnixEpoch.AddTicks((long)aSec * TimeSpan.TicksPerSecond + (long)aNsec / 100) : DateTime.UtcNow : null;
                    DateTime? mtime = (valid & 32) != 0 ? (valid & 256) != 0 ? DateTime.UnixEpoch.AddTicks((long)mSec * TimeSpan.TicksPerSecond + (long)mNsec / 100) : DateTime.UtcNow : null;
                    // uid and gid (2, 4) are accepted and ignored: host and guest ids mean different users
                    if (newSize is { } s && f.File is { CanWrite: true } open)
                    {
                        open.SetSize(s);
                        newSize = null;
                    }
                    if (newMode is not null || newSize is not null || atime is not null || mtime is not null)
                    {
                        Fresh(f);
                        Fs.SetAttr(f.Path, newMode, newSize, atime, mtime);
                    }
                    return new Writer();
                }
                case Treaddir:
                {
                    var f = GetFid(r.U32());
                    ulong offset = r.U64();
                    uint count = r.U32();
                    if (f.Type != P9FileType.Directory) throw new P9Exception(Errno.ENOTDIR);
                    Fresh(f);
                    if (offset == 0 || f.Listing is null)
                        f.Listing = [(".", P9FileType.Directory), ("..", P9FileType.Directory), .. Fs.ReadDir(f.Path)];
                    int max = (int)Math.Min(count, (uint)(_msize - Header - 4));
                    var w = new Writer().U32(0);
                    int start = w.Length;
                    for (int i = (int)Math.Min(offset, (ulong)f.Listing.Count); i < f.Listing.Count; i++)
                    {
                        var (name, ftype) = f.Listing[i];
                        int nameLength = Encoding.UTF8.GetByteCount(name);
                        if (w.Length - start + 24 + nameLength > max) break;
                        string path = name == "." ? f.Path : name == ".." ? Parent(f.Path) : Join(f.Path, name);
                        w.U8(QidType(ftype)).U32(0).U64(Inode(path));
                        w.U64((ulong)i + 1).U8(ftype switch { P9FileType.Directory => DtDir, P9FileType.Symlink => DtLnk, _ => DtReg });
                        w.Str(name);
                    }
                    w.PatchU32(Header, (uint)(w.Length - start));
                    return w;
                }
                case Tread:
                {
                    var f = GetFid(r.U32());
                    ulong offset = r.U64();
                    int count = (int)Math.Min(r.U32(), (uint)(_msize - Header - 4));
                    var file = f.File ?? throw new P9Exception(f.Type == P9FileType.Directory ? Errno.EISDIR : Errno.EBADF);
                    var data = new byte[count];
                    int n = file.Read((long)offset, data);
                    Interlocked.Add(ref export.BytesRead, n);
                    return new Writer().U32((uint)n).Bytes(data.AsSpan(0, n));
                }
                case Twrite:
                {
                    var f = GetFid(r.U32());
                    ulong offset = r.U64();
                    int count = (int)r.U32();
                    var data = r.Bytes(count);
                    var file = f.File ?? throw new P9Exception(f.Type == P9FileType.Directory ? Errno.EISDIR : Errno.EBADF);
                    if (!file.CanWrite) throw new P9Exception(Errno.EBADF);
                    int n = file.Write((long)offset, data);
                    Interlocked.Add(ref export.BytesWritten, n);
                    return new Writer().U32((uint)n);
                }
                case Tfsync:
                    GetFid(r.U32()).File?.Flush();
                    return new Writer();
                case Tlock:
                    // Locks are the guest's own: its kernel checks conflicts before asking
                    GetFid(r.U32());
                    return new Writer().U8(0);
                case Tgetlock:
                {
                    GetFid(r.U32());
                    r.U8();
                    ulong start = r.U64(), length = r.U64();
                    uint procId = r.U32();
                    string client = r.Str();
                    return new Writer().U8(2).U64(start).U64(length).U32(procId).Str(client); // F_UNLCK
                }
                case Txattrwalk:
                case Txattrcreate:
                    throw new P9Exception(Errno.EOPNOTSUPP); // no extended attributes
                default:
                    throw new P9Exception(Errno.EOPNOTSUPP, $"unknown message type {type}");
            }
        }

        /// <summary>Sets a fid; one replaced (newfid in use, or walked in place) closes its open file.</summary>
        private void Replace(uint n, Fid f)
        {
            if (_fids.TryGetValue(n, out var old) && old.File is { } file && !ReferenceEquals(old, f)) file.Dispose();
            _fids[n] = f;
        }
    }
}

/// <summary>A fid as a snapshot keeps it (upstream P9FidSnapshot).</summary>
internal sealed record P9FidSnapshot(uint Fid, string Path, P9FileType Type)
{
    /// <summary>An open regular file, and how it was opened.</summary>
    public bool Open { get; init; }
    public bool Read { get; init; }
    public bool Write { get; init; }
    /// <summary>The guest unlinked or replaced it while open: ESTALE after a restore.</summary>
    public bool Orphan { get; init; }
    /// <summary>The guest removed or replaced its path or a directory above it: its path operations answer ESTALE.</summary>
    public bool Gone { get; init; }
    /// <summary>A directory listing being read.</summary>
    public IReadOnlyList<(string Name, P9FileType Type)>? Listing { get; init; }
}

/// <summary>A file open before a snapshot that a restore could not open again: every operation answers ESTALE.</summary>
internal sealed class StaleFile(string path, string why) : IP9File
{
    private P9Exception Stale() => new(Errno.ESTALE, $"{path}: the file open before the snapshot cannot be opened again ({why})");
    public bool CanWrite => true;
    public int Read(long offset, Span<byte> buffer) => throw Stale();
    public int Write(long offset, ReadOnlySpan<byte> data) => throw Stale();
    public P9Attr GetAttr() => throw Stale();
    public void SetSize(long size) => throw Stale();
    public void Flush() => throw Stale();
    public void Dispose() { }
}
