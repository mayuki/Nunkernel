using Nunkernel.Devices;

namespace Nunkernel.Host.Test;

/// <summary>The host directory backend of 9p mounts: semantics, and that the guest cannot reach outside the directory.</summary>
public sealed class HostDirectoryFileSystemTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nunkernel-9p-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("nunkernel-9p-outside-").FullName;
    private readonly HostDirectoryFileSystem _fs;

    public HostDirectoryFileSystemTests()
    {
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(_root, "hello.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(_root, "dir"));
        _fs = new HostDirectoryFileSystem(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private static int ErrnoOf(Action action) => Errno.Of(Assert.ThrowsAny<Exception>(action));

    [Fact]
    public void FilesAndDirectories()
    {
        Assert.Equal(P9FileType.Directory, _fs.GetAttr("/").Type);
        var hello = _fs.GetAttr("/hello.txt");
        Assert.Equal((P9FileType.File, 5L), (hello.Type, hello.Size));
        Assert.Equal(["dir", "hello.txt"], _fs.ReadDir("/").Select(e => e.Name).Order());

        using (var f = _fs.Create("/dir/new.txt", 0x1A4))
        {
            f.Write(0, "abcdef"u8);
            f.SetSize(3);
            var buffer = new byte[10];
            Assert.Equal(3, f.Read(0, buffer));
            Assert.Equal("abc"u8.ToArray(), buffer[..3]);
        }
        Assert.Equal(Errno.EEXIST, ErrnoOf(() => _fs.Create("/dir/new.txt", 0x1A4).Dispose()));
        Assert.Equal(Errno.ENOENT, ErrnoOf(() => _fs.GetAttr("/missing")));
        Assert.Equal(Errno.EISDIR, ErrnoOf(() => _fs.Open("/dir", true, false, false)));

        _fs.Mkdir("/dir/sub", 0x1ED);
        Assert.Equal(Errno.EEXIST, ErrnoOf(() => _fs.Mkdir("/dir/sub", 0x1ED)));
        Assert.Equal(Errno.ENOTEMPTY, ErrnoOf(() => _fs.Remove("/dir", directory: true)));
        Assert.Equal(Errno.ENOTDIR, ErrnoOf(() => _fs.Remove("/hello.txt", directory: true)));
        _fs.Remove("/dir/sub", directory: true);

        _fs.Rename("/dir/new.txt", "/hello.txt"); // replaces the file
        Assert.Equal(3, _fs.GetAttr("/hello.txt").Size);
        Assert.Equal(Errno.ENOENT, ErrnoOf(() => _fs.GetAttr("/dir/new.txt")));
        Assert.Equal(Errno.EISDIR, ErrnoOf(() => _fs.Rename("/hello.txt", "/dir")));
        _fs.Rename("/dir", "/renamed");
        Assert.True(Directory.Exists(Path.Combine(_root, "renamed")));

        _fs.SetAttr("/hello.txt", null, 1, null, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var a = _fs.GetAttr("/hello.txt");
        Assert.Equal(1, a.Size);
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), a.ModifyTime);
    }

    [Fact]
    public void BadPathsAreRefused()
    {
        Assert.Equal(Errno.EINVAL, ErrnoOf(() => _fs.GetAttr("relative")));
        Assert.Equal(Errno.EINVAL, ErrnoOf(() => _fs.GetAttr("/dir/../hello.txt")));
        Assert.Equal(Errno.EINVAL, ErrnoOf(() => _fs.GetAttr("/./hello.txt")));
    }

    [Fact]
    public void SymlinksAreNeverFollowed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "creating symlinks needs a privilege on Windows");
        File.CreateSymbolicLink(Path.Combine(_root, "secret"), Path.Combine(_outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "out"), _outside);

        // The links themselves are visible and readable as links
        Assert.Equal(P9FileType.Symlink, _fs.GetAttr("/secret").Type);
        Assert.Equal(Path.Combine(_outside, "secret.txt"), _fs.ReadLink("/secret"));
        Assert.Contains(("out", P9FileType.Symlink), _fs.ReadDir("/"));

        // ... but never followed: not as the final name, not as a directory on the way
        Assert.Equal(Errno.ELOOP, ErrnoOf(() => _fs.Open("/secret", true, false, false)));
        Assert.Equal(Errno.ESTALE, ErrnoOf(() => _fs.GetAttr("/out/secret.txt")));
        Assert.Equal(Errno.ESTALE, ErrnoOf(() => _fs.Open("/out/secret.txt", true, false, false)));
        Assert.Equal(Errno.ESTALE, ErrnoOf(() => _fs.Create("/out/planted.txt", 0x1A4)));
        Assert.Equal(Errno.ESTALE, ErrnoOf(() => _fs.ReadDir("/out/x")));
        Assert.False(File.Exists(Path.Combine(_outside, "planted.txt")));

        // A symlink made by the guest is just a link on the host; removing it leaves its target alone
        _fs.Symlink("/mine", "/etc/passwd");
        Assert.Equal("/etc/passwd", _fs.ReadLink("/mine"));
        _fs.Remove("/out", directory: false);
        Assert.True(Directory.Exists(_outside));
    }
}
