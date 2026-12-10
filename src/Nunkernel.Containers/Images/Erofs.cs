using System.Buffers.Binary;
using System.Formats.Tar;
using System.Text;

namespace Nunkernel.Containers.Images;

/// <summary>The erofs on-disk format, as far as the layer writer uses it (Linux's fs/erofs/erofs_fs.h).</summary>
internal static class Erofs
{
    public const uint Magic = 0xE0F5E1E2;
    public const int SuperBlockOffset = 1024;
    public const int BlockBits = 12;
    public const int BlockSize = 1 << BlockBits;
    public const int SlotSize = 32;              // an inode's address (its nid) counts 32-byte slots
    public const int CompactInodeSize = 32;
    public const int ExtendedInodeSize = 64;
    public const int DirentSize = 12;
    public const int XattrHeaderSize = 12;
    public const int MaxNameLength = 255;

    // Data layouts (an inode's i_format bits 1-3)
    public const int FlatPlain = 0;              // the data in blocks from raw_blkaddr
    public const int FlatInline = 2;             // whole blocks from raw_blkaddr, the tail after the inode

    // Directory entries' file types
    public const byte TypeFile = 1, TypeDirectory = 2, TypeCharacterDevice = 3, TypeBlockDevice = 4, TypeFifo = 5, TypeSocket = 6, TypeSymlink = 7;

    // Extended attributes' name prefixes
    public const byte XattrUser = 1, XattrTrusted = 4, XattrSecurity = 6;

    // st_mode
    public const uint FileTypeMask = 0xF000, Socket = 0xC000, Symlink = 0xA000, Regular = 0x8000, BlockDevice = 0x6000,
        Directory = 0x4000, CharacterDevice = 0x2000, Fifo = 0x1000;

    public static byte DirentType(uint mode) => (mode & FileTypeMask) switch
    {
        Regular => TypeFile,
        Directory => TypeDirectory,
        CharacterDevice => TypeCharacterDevice,
        BlockDevice => TypeBlockDevice,
        Fifo => TypeFifo,
        Socket => TypeSocket,
        Symlink => TypeSymlink,
        _ => 0,
    };

    /// <summary>A device number as the kernel's new_encode_dev.</summary>
    public static uint EncodeDevice(int major, int minor)
        => (uint)(minor & 0xff) | ((uint)major << 8) | ((uint)(minor & ~0xff) << 12);

    public static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;
}

/// <summary>The attributes of a directory in the layers below the one converted (for one the layer does not list).</summary>
internal sealed record ErofsDirectoryAttributes(uint Mode, int Uid, int Gid, long MTime, uint MTimeNanoseconds);

/// <summary>
/// Converts a layer's tar into an uncompressed erofs image, for the guest to mount as one of the overlay's lower
/// layers. The files' data is written as it comes (in blocks after the superblock's), the metadata after it: one
/// extended inode per file (owner, mode, time to the nanosecond, links), its extended attributes inline, and the tail of
/// its data inline after it when it fits in the inode's block (else in a block of its own). OCI whiteouts become
/// overlayfs ones: <c>.wh.NAME</c> a character device 0/0 named NAME, <c>.wh..wh..opq</c> the directory's
/// <c>trusted.overlay.opaque=y</c>. A directory the tar does not list (but a file of it) takes its attributes from the
/// layers below (as unpacking the layers one over the other would leave them), or 0755 root's.
/// </summary>
internal sealed class ErofsLayerWriter
{
    private const int CopyBufferSize = 1 << 20;
    private const int MaxXattrBytes = 2048;     // per file (larger ones are left out)

    private readonly Stream _output;
    private readonly Func<string, ErofsDirectoryAttributes?>? _lower;
    private readonly Node _root;
    private readonly TailStore _tails = new();
    private long _dataBlocks;                    // blocks written after block 0

    private ErofsLayerWriter(Stream output, Func<string, ErofsDirectoryAttributes?>? lower)
    {
        _output = output;
        _lower = lower;
        _root = Node.ImplicitDirectory("");
    }

    /// <summary>Writes the image of a layer's tar to a seekable stream (from its position 0).</summary>
    /// <param name="uuid">The file system's UUID (16 bytes).</param>
    /// <param name="lowerDirectory">The attributes of a directory in the layers below, by path (no leading slash; "" for the root), or null.</param>
    /// <returns>The image's size in bytes.</returns>
    /// <exception cref="InvalidDataException">The tar is not a layer that can be converted.</exception>
    public static long Write(Stream tar, Stream output, ReadOnlySpan<byte> uuid, Func<string, ErofsDirectoryAttributes?>? lowerDirectory = null)
    {
        var writer = new ErofsLayerWriter(output, lowerDirectory);
        try
        {
            writer.ReadTar(tar);
            return writer.Finish(uuid);
        }
        finally
        {
            writer._tails.Dispose();
        }
    }

    // ---- The tar ----

    private void ReadTar(Stream tar)
    {
        _output.Position = Erofs.BlockSize;
        using var reader = new TarReader(tar, leaveOpen: true);
        byte[] buffer = new byte[CopyBufferSize];
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes) continue;
            if (Components(entry.Name) is not { } path) continue;    // ".." in it: not a layer's
            if (path.Length == 0)
            {
                // The root's own entry
                if (entry.EntryType == TarEntryType.Directory)
                {
                    _root.SetAttributes(entry, Erofs.Directory);
                    _root.Implicit = false;
                }
                continue;
            }
            var parent = Directory(path.AsSpan(0, path.Length - 1));
            string name = path[^1];
            if (name == ".wh..wh..opq")
            {
                parent.Opaque = true;
                continue;
            }
            if (name.StartsWith(".wh.", StringComparison.Ordinal))
            {
                if (name.StartsWith(".wh..wh.", StringComparison.Ordinal)) continue;    // aufs' own (hard link directories)
                string hidden = name[".wh.".Length..];
                if (!ValidName(hidden)) continue;
                var whiteout = new Node { Mode = Erofs.CharacterDevice };
                whiteout.SetAttributes(entry, Erofs.CharacterDevice);
                whiteout.Mode = Erofs.CharacterDevice;    // no permissions, device 0/0
                whiteout.Device = 0;
                parent.Add(hidden, whiteout);
                continue;
            }
            if (!ValidName(name)) continue;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    if (parent.Children!.TryGetValue(name, out var existing) && existing.IsDirectory)
                    {
                        existing.SetAttributes(entry, Erofs.Directory);
                        existing.Implicit = false;
                    }
                    else
                    {
                        var directory = Node.ImplicitDirectory(string.Join('/', path));
                        directory.Implicit = false;
                        directory.SetAttributes(entry, Erofs.Directory);
                        parent.Add(name, directory);
                    }
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                {
                    var file = new Node();
                    file.SetAttributes(entry, Erofs.Regular);
                    WriteData(file, entry, buffer);
                    parent.Add(name, file);
                    break;
                }
                case TarEntryType.SymbolicLink:
                {
                    byte[] target = Encoding.UTF8.GetBytes(entry.LinkName);
                    if (target.Length is 0 or >= Erofs.BlockSize) continue;
                    var link = new Node { Content = target, Size = target.Length };
                    link.SetAttributes(entry, Erofs.Symlink);
                    parent.Add(name, link);
                    break;
                }
                case TarEntryType.HardLink:
                {
                    var target = Components(entry.LinkName) is { Length: > 0 } targetPath ? Find(targetPath) : null;
                    if (target is null || target.IsDirectory)
                        throw new InvalidDataException($"the layer's hard link {entry.Name} is to {entry.LinkName}, which is not a file of the layer before it");
                    parent.Add(name, target);
                    break;
                }
                case TarEntryType.CharacterDevice or TarEntryType.BlockDevice or TarEntryType.Fifo:
                {
                    uint type = entry.EntryType switch
                    {
                        TarEntryType.CharacterDevice => Erofs.CharacterDevice,
                        TarEntryType.BlockDevice => Erofs.BlockDevice,
                        _ => Erofs.Fifo,
                    };
                    var node = new Node();
                    node.SetAttributes(entry, type);
                    if (entry is PosixTarEntry posix && type != Erofs.Fifo) node.Device = Erofs.EncodeDevice(posix.DeviceMajor, posix.DeviceMinor);
                    parent.Add(name, node);
                    break;
                }
                default:
                    break;    // sparse files and the like: left out
            }
        }
    }

    private static bool ValidName(string name)
        => name.Length > 0 && name is not ("." or "..") && !name.Contains('\0') && Encoding.UTF8.GetByteCount(name) <= Erofs.MaxNameLength;

    /// <summary>A tar name's components (without "." and empty ones), or null if it has "..".</summary>
    private static string[]? Components(string name)
    {
        var parts = new List<string>();
        foreach (string part in name.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") return null;
            parts.Add(part);
        }
        return [.. parts];
    }

    // The directory at the path, made (without attributes of its own) where the tar has not listed it
    private Node Directory(ReadOnlySpan<string> path)
    {
        var node = _root;
        for (int i = 0; i < path.Length; i++)
        {
            if (!node.Children!.TryGetValue(path[i], out var child) || !child.IsDirectory)
            {
                child = Node.ImplicitDirectory(string.Join('/', path[..(i + 1)].ToArray()));
                node.Add(path[i], child);
            }
            node = child;
        }
        return node;
    }

    private Node? Find(string[] path)
    {
        var node = _root;
        foreach (string part in path)
        {
            if (node.Children is null || !node.Children.TryGetValue(part, out var child)) return null;
            node = child;
        }
        return node;
    }

    // A file's data: its whole blocks into the data area, its tail kept for its inode's block when it fits there
    private void WriteData(Node file, TarEntry entry, byte[] buffer)
    {
        long size = entry.Length;
        file.Size = size;
        if (size == 0) return;
        int tail = (int)(size % Erofs.BlockSize);
        file.InlineTail = tail > 0 && Erofs.ExtendedInodeSize + file.XattrSize + tail <= Erofs.BlockSize;
        long toBlocks = file.InlineTail ? size - tail : size;
        var data = entry.DataStream ?? throw new InvalidDataException($"the layer's file {entry.Name} has no data");
        if (toBlocks > 0)
        {
            file.Block = 1 + _dataBlocks;
            long left = toBlocks;
            while (left > 0)
            {
                int n = data.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (n == 0) throw new InvalidDataException($"the layer's file {entry.Name} ends early");
                _output.Write(buffer, 0, n);
                left -= n;
            }
            long blocks = (toBlocks + Erofs.BlockSize - 1) / Erofs.BlockSize;
            int padding = (int)(blocks * Erofs.BlockSize - toBlocks);
            if (padding > 0) _output.Write(new byte[padding]);
            _dataBlocks += blocks;
        }
        if (file.InlineTail)
        {
            data.ReadExactly(buffer, 0, tail);
            file.TailOffset = _tails.Append(buffer.AsSpan(0, tail));
        }
    }

    // ---- The metadata ----

    private long Finish(ReadOnlySpan<byte> uuid)
    {
        // Every inode once, the root first (its nid is 16 bits), each directory's entries after it
        var order = new List<Node>();
        var seen = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<Node>();
        queue.Enqueue(_root);
        seen.Add(_root);
        _root.Parent = _root;
        while (queue.TryDequeue(out var node))
        {
            order.Add(node);
            if (node.Implicit && node.IsDirectory)
            {
                var lower = _lower?.Invoke(node.Path!);
                if (lower is not null && (lower.Mode & Erofs.FileTypeMask) == Erofs.Directory)
                    (node.Mode, node.Uid, node.Gid, node.MTime, node.MTimeNanoseconds) = (lower.Mode, lower.Uid, lower.Gid, lower.MTime, lower.MTimeNanoseconds);
            }
            if (node.Children is null) continue;
            foreach (var child in node.Children.Values)
            {
                if (child.IsDirectory) child.Parent = node;
                if (seen.Add(child)) queue.Enqueue(child);
            }
        }
        // Links: a file's names; a directory's 2 and its subdirectories'
        foreach (var node in order)
        {
            if (!node.IsDirectory) continue;
            node.Links += 2;
            foreach (var child in node.Children!.Values)
            {
                if (child.IsDirectory) node.Links++;
                else child.Links++;
            }
        }
        foreach (var node in order)
        {
            if (node.IsDirectory) node.PlanDirectory();
        }

        // Where each inode goes: 32-byte slots from the start of the metadata, an inode with its extended attributes
        // and inline tail within one block. The first slot is left empty: an inode of nid 0 would be inode 0.
        long cursor = Erofs.SlotSize;
        foreach (var node in order)
        {
            if (node.IsDirectory || node.IsSymlink)
            {
                int tail = (int)(node.Size % Erofs.BlockSize);
                node.InlineTail = tail > 0 && Erofs.ExtendedInodeSize + node.XattrSize + tail <= Erofs.BlockSize;
            }
            int size = node.InodeBytes;
            long position = Erofs.AlignUp(cursor, Erofs.SlotSize);
            if (position % Erofs.BlockSize + size > Erofs.BlockSize) position = Erofs.AlignUp(position, Erofs.BlockSize);
            node.Position = position;
            cursor = position + size;
        }
        long metaBlock = 1 + _dataBlocks;
        long metaBlocks = (cursor + Erofs.BlockSize - 1) / Erofs.BlockSize;
        // Directories' and links' whole blocks after the metadata
        long next = metaBlock + metaBlocks;
        foreach (var node in order)
        {
            if (!(node.IsDirectory || node.IsSymlink)) continue;
            long whole = node.InlineTail ? node.Size / Erofs.BlockSize : (node.Size + Erofs.BlockSize - 1) / Erofs.BlockSize;
            if (whole == 0) continue;
            node.Block = next;
            next += whole;
        }
        uint ino = 1;
        foreach (var node in order) node.Ino = ino++;

        // The metadata, in order
        _output.Position = metaBlock * Erofs.BlockSize;
        var block = new byte[Erofs.BlockSize];
        long written = 0;
        foreach (var node in order)
        {
            if (node.Position > written)
            {
                WriteZeros(node.Position - written);
                written = node.Position;
            }
            byte[] inode = new byte[node.InodeBytes];
            node.WriteInode(inode);
            if (node.InlineTail)
            {
                var tail = inode.AsSpan(Erofs.ExtendedInodeSize + node.XattrSize);
                if (node.IsDirectory || node.IsSymlink)
                    node.Content.AsSpan((int)(node.Size / Erofs.BlockSize * Erofs.BlockSize)).CopyTo(tail);
                else _tails.Read(node.TailOffset, tail);
            }
            _output.Write(inode);
            written += inode.Length;
        }
        WriteZeros(metaBlocks * Erofs.BlockSize - written);
        foreach (var node in order)
        {
            if (!(node.IsDirectory || node.IsSymlink) || node.Block == 0) continue;
            long whole = node.InlineTail ? node.Size / Erofs.BlockSize : (node.Size + Erofs.BlockSize - 1) / Erofs.BlockSize;
            var bytes = node.Content!;
            for (long i = 0; i < whole; i++)
            {
                block.AsSpan().Clear();
                int start = (int)(i * Erofs.BlockSize);
                bytes.AsSpan(start, Math.Min(Erofs.BlockSize, bytes.Length - start)).CopyTo(block);
                _output.Write(block);
            }
        }

        // The superblock
        long blocks = next;
        byte[] super = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(super, Erofs.Magic);
        super[12] = Erofs.BlockBits;
        BinaryPrimitives.WriteUInt16LittleEndian(super.AsSpan(14), checked((ushort)(_root.Position / Erofs.SlotSize)));
        BinaryPrimitives.WriteUInt64LittleEndian(super.AsSpan(16), (ulong)order.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(super.AsSpan(36), checked((uint)blocks));
        BinaryPrimitives.WriteUInt32LittleEndian(super.AsSpan(40), checked((uint)metaBlock));
        uuid[..Math.Min(16, uuid.Length)].CopyTo(super.AsSpan(48));
        "kwlayer"u8.CopyTo(super.AsSpan(64));
        _output.Position = Erofs.SuperBlockOffset;
        _output.Write(super);
        _output.SetLength(blocks * Erofs.BlockSize);
        _output.Flush();
        return blocks * Erofs.BlockSize;

        void WriteZeros(long count)
        {
            Array.Clear(block);
            while (count > 0)
            {
                int n = (int)Math.Min(count, block.Length);
                _output.Write(block, 0, n);
                count -= n;
            }
        }
    }

    private sealed class Node
    {
        public uint Mode = Erofs.Directory | 0x1ED;    // 0755
        public int Uid, Gid;
        public long MTime;
        public uint MTimeNanoseconds;
        public uint Device;
        public long Size;
        public Dictionary<string, Node>? Children;
        public Node? Parent;
        public string? Path;                          // an implicit directory's, for the layers below
        public bool Implicit;
        public bool Opaque;
        public List<(byte Index, byte[] Name, byte[] Value)> Xattrs = [];

        public long Block;                             // its data's first block (0: none)
        public bool InlineTail;
        public long TailOffset;
        public byte[]? Content;                        // a link's target, a directory's entries
        public long Position;                          // in the metadata
        public uint Ino;
        public int Links;
        private List<(byte[] Name, Node Node)>? _entries;

        public bool IsDirectory => (Mode & Erofs.FileTypeMask) == Erofs.Directory;
        public bool IsSymlink => (Mode & Erofs.FileTypeMask) == Erofs.Symlink;

        public static Node ImplicitDirectory(string path) => new() { Children = new(StringComparer.Ordinal), Implicit = true, Path = path };

        public void Add(string name, Node node)
        {
            Children![name] = node;
        }

        public void SetAttributes(TarEntry entry, uint type)
        {
            Mode = type | ((uint)entry.Mode & 0xFFF);
            Uid = entry.Uid;
            Gid = entry.Gid;
            long ticks = entry.ModificationTime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
            if (ticks < 0) ticks = 0;
            MTime = ticks / TimeSpan.TicksPerSecond;
            MTimeNanoseconds = (uint)(ticks % TimeSpan.TicksPerSecond * 100);
            var xattrs = new List<(byte, byte[], byte[])>();
            if (entry is PaxTarEntry pax)
            {
                int total = 0;
                foreach (var (key, value) in pax.ExtendedAttributes)
                {
                    if (!key.StartsWith("SCHILY.xattr.", StringComparison.Ordinal)) continue;
                    string name = key["SCHILY.xattr.".Length..];
                    (byte index, string suffix) = name switch
                    {
                        _ when name.StartsWith("user.", StringComparison.Ordinal) => (Erofs.XattrUser, name[5..]),
                        _ when name.StartsWith("security.", StringComparison.Ordinal) => (Erofs.XattrSecurity, name[9..]),
                        // overlayfs' own are not a layer's to set
                        _ when name.StartsWith("trusted.", StringComparison.Ordinal) && !name.StartsWith("trusted.overlay.", StringComparison.Ordinal) => (Erofs.XattrTrusted, name[8..]),
                        _ => ((byte)0, ""),
                    };
                    // The reader decodes values as UTF-8: one that was not is left out rather than changed
                    if (index == 0 || suffix.Length == 0 || value.Contains('�')) continue;
                    byte[] suffixBytes = Encoding.UTF8.GetBytes(suffix), valueBytes = Encoding.UTF8.GetBytes(value);
                    if (suffixBytes.Length > 255) continue;
                    total += XattrEntrySize(suffixBytes.Length, valueBytes.Length);
                    if (total > MaxXattrBytes) break;
                    xattrs.Add((index, suffixBytes, valueBytes));
                }
            }
            Xattrs = xattrs;
        }

        private static int XattrEntrySize(int name, int value) => (int)Erofs.AlignUp(4 + name + value, 4);

        private IEnumerable<(byte Index, byte[] Name, byte[] Value)> AllXattrs
            => Opaque ? [.. Xattrs, (Erofs.XattrTrusted, "overlay.opaque"u8.ToArray(), "y"u8.ToArray())] : Xattrs;

        public int XattrSize
        {
            get
            {
                int entries = AllXattrs.Sum(x => XattrEntrySize(x.Name.Length, x.Value.Length));
                return entries == 0 ? 0 : Erofs.XattrHeaderSize + entries;
            }
        }

        public int InodeBytes => Erofs.ExtendedInodeSize + XattrSize + (InlineTail ? (int)(Size % Erofs.BlockSize) : 0);

        /// <summary>Sorts a directory's entries and works out its size (they are written once the nids are known).</summary>
        public void PlanDirectory()
        {
            var entries = new List<(byte[] Name, Node Node)> { ("."u8.ToArray(), this), (".."u8.ToArray(), Parent ?? this) };
            foreach (var (name, child) in Children!) entries.Add((Encoding.UTF8.GetBytes(name), child));
            entries.Sort((a, b) => a.Name.AsSpan().SequenceCompareTo(b.Name));
            _entries = entries;
            long size = 0;
            int used = 0;
            foreach (var (name, _) in entries)
            {
                int need = Erofs.DirentSize + name.Length;
                if (used + need > Erofs.BlockSize)
                {
                    size += Erofs.BlockSize;
                    used = 0;
                }
                used += need;
            }
            Size = size + used;
        }

        // A directory's blocks of entries: in each, the entries, then their names (the last name ends at the next
        // entry's, the block's end, or the directory's)
        private byte[] DirectoryContent()
        {
            byte[] content = new byte[Size];
            int start = 0;
            var entries = _entries!;
            int i = 0;
            while (i < entries.Count)
            {
                int used = 0, count = 0;
                while (i + count < entries.Count && used + Erofs.DirentSize + entries[i + count].Name.Length <= Erofs.BlockSize)
                {
                    used += Erofs.DirentSize + entries[i + count].Name.Length;
                    count++;
                }
                int nameOffset = count * Erofs.DirentSize;
                for (int j = 0; j < count; j++)
                {
                    var (name, node) = entries[i + j];
                    var dirent = content.AsSpan(start + j * Erofs.DirentSize, Erofs.DirentSize);
                    BinaryPrimitives.WriteUInt64LittleEndian(dirent, (ulong)(node.Position / Erofs.SlotSize));
                    BinaryPrimitives.WriteUInt16LittleEndian(dirent[8..], (ushort)nameOffset);
                    dirent[10] = Erofs.DirentType(node.Mode);
                    name.CopyTo(content.AsSpan(start + nameOffset));
                    nameOffset += name.Length;
                }
                i += count;
                start += Erofs.BlockSize;
            }
            return content;
        }

        public void WriteInode(Span<byte> inode)
        {
            if (IsDirectory) Content = DirectoryContent();
            int layout = InlineTail ? Erofs.FlatInline : Erofs.FlatPlain;
            BinaryPrimitives.WriteUInt16LittleEndian(inode, (ushort)(layout << 1 | 1));
            int xattrs = XattrSize;
            BinaryPrimitives.WriteUInt16LittleEndian(inode[2..], (ushort)(xattrs == 0 ? 0 : (xattrs - Erofs.XattrHeaderSize) / 4 + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(inode[4..], (ushort)Mode);
            BinaryPrimitives.WriteUInt64LittleEndian(inode[8..], (ulong)Size);
            uint u = (Mode & Erofs.FileTypeMask) is Erofs.CharacterDevice or Erofs.BlockDevice ? Device : (uint)Block;
            BinaryPrimitives.WriteUInt32LittleEndian(inode[16..], u);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[20..], Ino);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[24..], (uint)Uid);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[28..], (uint)Gid);
            BinaryPrimitives.WriteUInt64LittleEndian(inode[32..], (ulong)MTime);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[40..], MTimeNanoseconds);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[44..], (uint)Math.Max(Links, 1));
            if (xattrs == 0) return;
            // The header (no name filter, no shared attributes), then each attribute, 4-byte aligned
            int at = Erofs.ExtendedInodeSize + Erofs.XattrHeaderSize;
            foreach (var (index, name, value) in AllXattrs)
            {
                inode[at] = (byte)name.Length;
                inode[at + 1] = index;
                BinaryPrimitives.WriteUInt16LittleEndian(inode[(at + 2)..], (ushort)value.Length);
                name.CopyTo(inode[(at + 4)..]);
                value.CopyTo(inode[(at + 4 + name.Length)..]);
                at += XattrEntrySize(name.Length, value.Length);
            }
        }
    }

    // Files' tails until their inodes are written: in memory, then in a temporary file past 32 MiB
    private sealed class TailStore : IDisposable
    {
        private const long InMemory = 32 << 20;
        private Stream _stream = new MemoryStream();

        public long Append(ReadOnlySpan<byte> data)
        {
            if (_stream is MemoryStream memory && memory.Length + data.Length > InMemory)
            {
                var file = new FileStream(System.IO.Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
                memory.Position = 0;
                memory.CopyTo(file);
                _stream = file;
            }
            long offset = _stream.Length;
            _stream.Position = offset;
            _stream.Write(data);
            return offset;
        }

        public void Read(long offset, Span<byte> destination)
        {
            _stream.Position = offset;
            _stream.ReadExactly(destination);
        }

        public void Dispose() => _stream.Dispose();
    }
}

/// <summary>
/// Reads an uncompressed erofs image (flat layouts, compact and extended inodes): enough to look a directory up in
/// a lower layer, and for the tests to read back what the writer wrote.
/// </summary>
internal sealed class ErofsReader : IDisposable
{
    private readonly FileStream _file;
    private readonly long _metaStart;

    public ErofsReader(string path)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
        Span<byte> super = stackalloc byte[128];
        Read(Erofs.SuperBlockOffset, super);
        if (BinaryPrimitives.ReadUInt32LittleEndian(super) != Erofs.Magic) throw new InvalidDataException($"{path} is not an erofs image");
        if (super[12] != Erofs.BlockBits) throw new InvalidDataException($"{path} has blocks of {1 << super[12]} bytes");
        RootNid = BinaryPrimitives.ReadUInt16LittleEndian(super[14..]);
        Inodes = (long)BinaryPrimitives.ReadUInt64LittleEndian(super[16..]);
        Blocks = BinaryPrimitives.ReadUInt32LittleEndian(super[36..]);
        _metaStart = (long)BinaryPrimitives.ReadUInt32LittleEndian(super[40..]) * Erofs.BlockSize;
        Uuid = super.Slice(48, 16).ToArray();
    }

    public long RootNid { get; }
    public long Inodes { get; }
    public long Blocks { get; }
    public byte[] Uuid { get; }

    public sealed record Inode(long Nid, uint Mode, long Size, int Uid, int Gid, long MTime, uint MTimeNanoseconds, int Links, uint Device,
        int Layout, long Block, long Position, int InodeSize, int XattrSize, IReadOnlyList<(string Name, byte[] Value)> Xattrs)
    {
        public bool IsDirectory => (Mode & Erofs.FileTypeMask) == Erofs.Directory;
    }

    public Inode Root => ReadInode(RootNid);

    public Inode ReadInode(long nid)
    {
        long position = _metaStart + nid * Erofs.SlotSize;
        byte[] raw = new byte[Erofs.ExtendedInodeSize];
        Read(position, raw);
        ushort format = BinaryPrimitives.ReadUInt16LittleEndian(raw);
        bool extended = (format & 1) == 1;
        int layout = (format >> 1) & 7;
        int icount = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(2));
        uint mode = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4));
        int inodeSize = extended ? Erofs.ExtendedInodeSize : Erofs.CompactInodeSize;
        int xattrSize = icount == 0 ? 0 : Erofs.XattrHeaderSize + (icount - 1) * 4;
        long size; uint u; int uid, gid, links; long mtime; uint nsec;
        if (extended)
        {
            size = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(8));
            u = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(16));
            uid = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(24));
            gid = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(28));
            mtime = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(32));
            nsec = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(40));
            links = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(44));
        }
        else
        {
            links = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(6));
            size = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8));
            u = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(16));
            uid = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(24));
            gid = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(26));
            mtime = 0;
            nsec = 0;
        }
        var xattrs = new List<(string, byte[])>();
        if (xattrSize > 0)
        {
            byte[] body = new byte[xattrSize];
            Read(position + inodeSize, body);
            int shared = body[4];
            int at = Erofs.XattrHeaderSize + shared * 4;
            while (at + 4 <= body.Length)
            {
                int nameLength = body[at];
                byte index = body[at + 1];
                int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at + 2));
                string prefix = index switch { Erofs.XattrUser => "user.", Erofs.XattrTrusted => "trusted.", Erofs.XattrSecurity => "security.", _ => $"#{index}." };
                xattrs.Add((prefix + Encoding.UTF8.GetString(body, at + 4, nameLength), body.AsSpan(at + 4 + nameLength, valueLength).ToArray()));
                at += (int)Erofs.AlignUp(4 + nameLength + valueLength, 4);
            }
        }
        bool device = (mode & Erofs.FileTypeMask) is Erofs.CharacterDevice or Erofs.BlockDevice;
        return new Inode(nid, mode, size, uid, gid, mtime, nsec, links, device ? u : 0, layout, device ? 0 : u, position, inodeSize, xattrSize, xattrs);
    }

    /// <summary>A file's data (a regular file's, a link's target, a directory's entries).</summary>
    public byte[] ReadData(Inode inode)
    {
        if (inode.Layout is not (Erofs.FlatPlain or Erofs.FlatInline)) throw new NotSupportedException($"layout {inode.Layout}");
        byte[] data = new byte[inode.Size];
        long whole = inode.Layout == Erofs.FlatInline ? inode.Size / Erofs.BlockSize * Erofs.BlockSize : inode.Size;
        if (whole > 0) Read(inode.Block * Erofs.BlockSize, data.AsSpan(0, (int)whole));
        if (whole < inode.Size) Read(inode.Position + inode.InodeSize + inode.XattrSize, data.AsSpan((int)whole));
        return data;
    }

    /// <summary>A directory's entries (with "." and "..").</summary>
    public IReadOnlyList<(string Name, long Nid, byte Type)> ReadDirectory(Inode directory)
    {
        byte[] data = ReadData(directory);
        var entries = new List<(string, long, byte)>();
        for (int start = 0; start < data.Length; start += Erofs.BlockSize)
        {
            int end = Math.Min(data.Length, start + Erofs.BlockSize);
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start + 8)) / Erofs.DirentSize;
            for (int i = 0; i < count; i++)
            {
                var dirent = data.AsSpan(start + i * Erofs.DirentSize);
                long nid = (long)BinaryPrimitives.ReadUInt64LittleEndian(dirent);
                int nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(dirent[8..]);
                int nameEnd = i + 1 < count ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start + (i + 1) * Erofs.DirentSize + 8)) : end - start;
                var name = data.AsSpan(start + nameOffset, nameEnd - nameOffset);
                if (name.IndexOf((byte)0) is >= 0 and var zero) name = name[..zero];
                entries.Add((Encoding.UTF8.GetString(name), nid, dirent[10]));
            }
        }
        return entries;
    }

    /// <summary>The inode at a path (no leading slash; "" for the root), without following links; null if there is none.</summary>
    /// <param name="opaque">Whether a directory on the way (or the inode itself) is opaque: the layers below have nothing there.</param>
    public Inode? Lookup(string path, out bool opaque)
    {
        var node = Root;
        opaque = IsOpaque(node);
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!node.IsDirectory) return null;
            var entry = ReadDirectory(node).FirstOrDefault(e => e.Name == part);
            if (entry.Name is null) return null;
            node = ReadInode(entry.Nid);
            opaque |= IsOpaque(node);
        }
        return node;
    }

    private static bool IsOpaque(Inode inode) => inode.Xattrs.Any(x => x.Name == "trusted.overlay.opaque" && x.Value is [(byte)'y']);

    private void Read(long offset, Span<byte> buffer)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int n = RandomAccess.Read(_file.SafeFileHandle, buffer[done..], offset + done);
            if (n == 0) throw new InvalidDataException("the erofs image ends early");
            done += n;
        }
    }

    public void Dispose() => _file.Dispose();
}
