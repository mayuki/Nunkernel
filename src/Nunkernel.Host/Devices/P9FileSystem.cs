using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Nunkernel.Devices;

internal enum P9FileType { File, Directory, Symlink }

internal sealed record P9Attr(P9FileType Type, uint Mode, long Size, DateTime AccessTime, DateTime ModifyTime, DateTime ChangeTime, uint Nlink);

/// <summary>A 9p request failed with a Linux errno.</summary>
internal sealed class P9Exception(int errno, string? message = null) : Exception(message ?? $"errno {errno}")
{
    public int Errno { get; } = errno;
}

internal static class Errno
{
    public const int EPERM = 1, ENOENT = 2, EIO = 5, EBADF = 9, EAGAIN = 11, EACCES = 13, EBUSY = 16, EEXIST = 17, EXDEV = 18,
        ENOTDIR = 20, EISDIR = 21, EINVAL = 22, EFBIG = 27, ENOSPC = 28, EROFS = 30, ENAMETOOLONG = 36, ENOTEMPTY = 39,
        ELOOP = 40, EPROTO = 71, EILSEQ = 84, EOPNOTSUPP = 95, ESTALE = 116;

    /// <summary>The Linux errno for a host I/O exception.</summary>
    public static int Of(Exception ex) => ex switch
    {
        P9Exception p => p.Errno,
        FileNotFoundException or DirectoryNotFoundException => ENOENT,
        UnauthorizedAccessException => EACCES,
        PathTooLongException => ENAMETOOLONG,
        IOException io when OperatingSystem.IsWindows() => (io.HResult & 0xFFFF) switch
        {
            2 or 3 => ENOENT,
            5 => EACCES,
            32 or 33 => EBUSY,
            80 or 183 => EEXIST,
            112 => ENOSPC,
            145 => ENOTEMPTY,
            267 => ENOTDIR,
            _ => EIO,
        },
        // On Linux, .NET reports the raw errno of the host call, which is the guest's too
        IOException io when OperatingSystem.IsLinux() && io.HResult is > 0 and < 134 => io.HResult,
        _ => EIO,
    };
}

/// <summary>An open regular file of a 9p export.</summary>
internal interface IP9File : IDisposable
{
    bool CanWrite { get; }
    int Read(long offset, Span<byte> buffer);
    int Write(long offset, ReadOnlySpan<byte> data);
    P9Attr GetAttr();
    void SetSize(long size);
    void Flush();
}

/// <summary>
/// A file system served over 9p, by path: every path is absolute and normalised ("/" the root, no "." or ".." parts).
/// Errors are <see cref="P9Exception"/>s or host I/O exceptions (mapped with <see cref="Errno.Of"/>).
/// </summary>
internal interface IP9FileSystem
{
    P9Attr GetAttr(string path);
    IReadOnlyList<(string Name, P9FileType Type)> ReadDir(string path);
    IP9File Open(string path, bool read, bool write, bool truncate);
    /// <summary>Creates a regular file (EEXIST if the name exists) and returns it open for reading and writing.</summary>
    IP9File Create(string path, uint mode);
    void Mkdir(string path, uint mode);
    void Symlink(string path, string target);
    string ReadLink(string path);
    void Remove(string path, bool directory);
    /// <summary>Replaces <paramref name="to"/> if it exists (an empty directory, or a non-directory over a non-directory).</summary>
    void Rename(string from, string to);
    void SetAttr(string path, uint? mode, long? size, DateTime? accessTime, DateTime? modifyTime);
    (ulong Blocks, ulong Free, ulong Available, uint BlockSize) StatFs();
}

/// <summary>
/// A host directory as a 9p file system (upstream node/nodefs.ts). Symlinks are listed and read as symlinks and never
/// followed: every directory on a path must be a real directory (no symlink or other reparse point) and opens refuse a
/// final symlink, so the guest cannot reach outside the directory through a link it made. Every file shows uid and gid
/// 1000 (the distro images' user) and chown is ignored, since host and guest ids mean different users. On Windows,
/// files and directories get the execute bits where they have read (Windows keeps only a read-only attribute).
/// </summary>
internal sealed class HostDirectoryFileSystem : IP9FileSystem
{
    private readonly string _root;

    public HostDirectoryFileSystem(string directory)
    {
        _root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (_root.Length == 0) _root = Path.DirectorySeparatorChar.ToString();
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException($"{directory} is not a directory");
    }

    public string Root => _root;

    /// <summary>The host path of a guest path; every directory on the way must be a real directory.</summary>
    private string Real(string path, bool checkParents = true)
    {
        if (!path.StartsWith('/') || path.Contains('\0') || path.Split('/').Any(c => c is "." or ".."))
            throw new P9Exception(Errno.EINVAL, $"bad path {path}");
        // On Windows a guest's name may hold what the host reads as a separator, a drive or a stream
        if (OperatingSystem.IsWindows() && (path.Contains('\\') || path.Contains(':')))
            throw new P9Exception(Errno.EINVAL, $"bad path {path}");
        if (path == "/") return _root;
        string real = _root + path.Replace('/', Path.DirectorySeparatorChar);
        if (checkParents)
        {
            for (int at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1))
            {
                var dir = new DirectoryInfo(_root + path[..at].Replace('/', Path.DirectorySeparatorChar));
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new P9Exception(Errno.ESTALE, $"{path}: a directory on its path is not one");
            }
        }
        return real;
    }

    /// <summary>The entry itself (never its symlink target), or null when there is none.</summary>
    private static FileSystemInfo? Entry(string real)
    {
        var file = new FileInfo(real);
        if (file.Exists) return file;
        var dir = new DirectoryInfo(real);
        if (dir.Exists) return dir;
        // A dangling symlink exists although neither sees it
        return file.LinkTarget is not null ? file : null;
    }

    private static P9FileType TypeOf(FileSystemInfo e)
        => e.LinkTarget is not null ? P9FileType.Symlink : e is DirectoryInfo ? P9FileType.Directory : P9FileType.File;

    private static uint ModeOf(FileSystemInfo e, P9FileType type)
    {
        if (type == P9FileType.Symlink) return 0x1FF;
        if (OperatingSystem.IsWindows()) return e.Attributes.HasFlag(FileAttributes.ReadOnly) ? 0x16Du : 0x1FFu; // 0555 : 0777
        return (uint)e.UnixFileMode & 0xFFF;
    }

    private static P9Attr AttrOf(FileSystemInfo e)
    {
        var type = TypeOf(e);
        long size = type switch
        {
            P9FileType.File => ((FileInfo)e).Length,
            P9FileType.Symlink => Encoding.UTF8.GetByteCount(e.LinkTarget!),
            _ => 4096,
        };
        return new P9Attr(type, ModeOf(e, type), size, e.LastAccessTimeUtc, e.LastWriteTimeUtc, e.LastWriteTimeUtc,
            type == P9FileType.Directory ? 2u : 1u);
    }

    public P9Attr GetAttr(string path)
        => AttrOf(Entry(Real(path)) ?? throw new P9Exception(Errno.ENOENT, path));

    public IReadOnlyList<(string Name, P9FileType Type)> ReadDir(string path)
    {
        var dir = new DirectoryInfo(Real(path));
        if (!dir.Exists) throw new P9Exception(new FileInfo(dir.FullName).Exists ? Errno.ENOTDIR : Errno.ENOENT, path);
        var list = new List<(string, P9FileType)>();
        foreach (var e in dir.EnumerateFileSystemInfos())
        {
            // Names the guest could not use (Windows reserved characters are fine to list, but not '/')
            if (e.Name.Contains('/')) continue;
            list.Add((e.Name, TypeOf(e)));
        }
        return list;
    }

    public string ReadLink(string path)
    {
        var e = Entry(Real(path)) ?? throw new P9Exception(Errno.ENOENT, path);
        return e.LinkTarget ?? throw new P9Exception(Errno.EINVAL, $"{path} is not a symlink");
    }

    public IP9File Open(string path, bool read, bool write, bool truncate)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw new P9Exception(Errno.ENOENT, path);
        var type = TypeOf(e);
        if (type == P9FileType.Directory) throw new P9Exception(Errno.EISDIR, path);
        if (type == P9FileType.Symlink) throw new P9Exception(Errno.ELOOP, $"{path} is a symlink");
        var access = write ? (read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read;
        var stream = new FileStream(real, truncate ? FileMode.Truncate : FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        return new HostFile(stream, write);
    }

    public IP9File Create(string path, uint mode)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new P9Exception(Errno.EEXIST, path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = (UnixFileMode)(mode & 0xFFF);
        return new HostFile(new FileStream(real, options), writable: true);
    }

    public void Mkdir(string path, uint mode)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new P9Exception(Errno.EEXIST, path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(real);
        else Directory.CreateDirectory(real, (UnixFileMode)(mode & 0xFFF));
    }

    public void Symlink(string path, string target)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new P9Exception(Errno.EEXIST, path);
        try
        {
            File.CreateSymbolicLink(real, target);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            throw new P9Exception(Errno.EPERM, "creating symlinks needs the privilege on Windows");
        }
    }

    public void Remove(string path, bool directory)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw new P9Exception(Errno.ENOENT, path);
        var type = TypeOf(e);
        if (directory && type != P9FileType.Directory) throw new P9Exception(Errno.ENOTDIR, path);
        if (!directory && type == P9FileType.Directory) throw new P9Exception(Errno.EISDIR, path);
        if (type == P9FileType.Directory)
        {
            if (Directory.EnumerateFileSystemEntries(real).Any()) throw new P9Exception(Errno.ENOTEMPTY, path);
            Directory.Delete(real);
        }
        else e.Delete();
    }

    public void Rename(string from, string to)
    {
        string src = Real(from), dst = Real(to);
        var source = Entry(src) ?? throw new P9Exception(Errno.ENOENT, from);
        var target = Entry(dst);
        bool sourceIsDir = TypeOf(source) == P9FileType.Directory;
        if (target is not null)
        {
            bool targetIsDir = TypeOf(target) == P9FileType.Directory;
            if (sourceIsDir && !targetIsDir) throw new P9Exception(Errno.ENOTDIR, to);
            if (!sourceIsDir && targetIsDir) throw new P9Exception(Errno.EISDIR, to);
            if (targetIsDir)
            {
                if (Directory.EnumerateFileSystemEntries(dst).Any()) throw new P9Exception(Errno.ENOTEMPTY, to);
                Directory.Delete(dst);
            }
        }
        if (sourceIsDir) Directory.Move(src, dst);
        else File.Move(src, dst, overwrite: true);
    }

    public void SetAttr(string path, uint? mode, long? size, DateTime? accessTime, DateTime? modifyTime)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw new P9Exception(Errno.ENOENT, path);
        var type = TypeOf(e);
        if (type == P9FileType.Symlink)
        {
            // Only times could change on a link itself, and .NET cannot set them without following it: ignore
            if (size is not null) throw new P9Exception(Errno.EINVAL);
            return;
        }
        if (size is { } length)
        {
            if (type == P9FileType.Directory) throw new P9Exception(Errno.EISDIR, path);
            using var handle = File.OpenHandle(real, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.SetLength(handle, length);
        }
        if (mode is { } m)
        {
            if (OperatingSystem.IsWindows())
            {
                // Only the owner's write bit has a Windows counterpart: the read-only attribute
                var attributes = e.Attributes;
                e.Attributes = (m & 0x80) != 0 ? attributes & ~FileAttributes.ReadOnly : attributes | FileAttributes.ReadOnly;
            }
            else File.SetUnixFileMode(real, (UnixFileMode)(m & 0xFFF));
        }
        if (accessTime is { } at) e.LastAccessTimeUtc = at;
        if (modifyTime is { } mt) e.LastWriteTimeUtc = mt;
    }

    public (ulong Blocks, ulong Free, ulong Available, uint BlockSize) StatFs()
    {
        try
        {
            var drive = new DriveInfo(_root);
            const uint bs = 4096;
            return ((ulong)drive.TotalSize / bs, (ulong)drive.TotalFreeSpace / bs, (ulong)drive.AvailableFreeSpace / bs, bs);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return (0, 0, 0, 4096);
        }
    }

    /// <summary>An open host file: positional reads and writes on one handle (it survives renames and unlink).</summary>
    private sealed class HostFile(FileStream stream, bool writable) : IP9File
    {
        private readonly SafeFileHandle handle = stream.SafeFileHandle;

        public bool CanWrite => writable;

        public int Read(long offset, Span<byte> buffer)
        {
            int n = 0;
            while (n < buffer.Length)
            {
                int r = RandomAccess.Read(handle, buffer[n..], offset + n);
                if (r == 0) break;
                n += r;
            }
            return n;
        }

        public int Write(long offset, ReadOnlySpan<byte> data)
        {
            RandomAccess.Write(handle, data, offset);
            return data.Length;
        }

        public P9Attr GetAttr()
        {
            long length = RandomAccess.GetLength(handle);
            var now = DateTime.UtcNow;
            DateTime atime = now, mtime = now;
            uint mode = 0x1A4; // 0644
            try
            {
                atime = File.GetLastAccessTimeUtc(handle);
                mtime = File.GetLastWriteTimeUtc(handle);
                if (!OperatingSystem.IsWindows()) mode = (uint)File.GetUnixFileMode(handle) & 0xFFF;
                else mode = File.GetAttributes(handle).HasFlag(FileAttributes.ReadOnly) ? 0x16Du : 0x1FFu;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            return new P9Attr(P9FileType.File, mode, length, atime, mtime, mtime, 1);
        }

        public void SetSize(long size)
        {
            if (!writable) throw new P9Exception(Errno.EBADF);
            RandomAccess.SetLength(handle, size);
        }

        public void Flush()
        {
            if (writable) stream.Flush(flushToDisk: true);
        }

        public void Dispose() => stream.Dispose();
    }
}
