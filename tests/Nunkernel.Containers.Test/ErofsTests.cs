using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using Nunkernel.Containers.Images;

namespace Nunkernel.Containers.Test;

/// <summary>The erofs images made of layers: read back with <see cref="ErofsReader"/>, and checked by fsck.erofs where it is installed.</summary>
public sealed class ErofsTests : IDisposable
{
    private static readonly DateTimeOffset Time = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero).AddTicks(1234567);
    private static readonly int[] Sizes = [0, 1, 100, 4095, 4096, 4097, 8191, 8192, 12345, 3 << 20];

    private readonly string _directory = Directory.CreateTempSubdirectory("nunkernel-erofs-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void KeepsTheLayersFilesAndTheirAttributes()
    {
        var tar = new Tar()
            .Directory("./", mode: 0b111_101_101, uid: 0, gid: 0)
            .Directory("data", mode: 0b111_000_000, uid: 1000, gid: 1001);
        foreach (int size in Sizes) tar.File($"data/f{size}", Bytes(size), mode: 0b110_100_000, uid: 7, gid: 8);
        tar.File("data/setuid", "x"u8.ToArray(), mode: 0b100_111_101_101)
            .Symlink("data/link", "f100")
            .Symlink("data/long-link", new string('t', 3000))
            .HardLink("data/hard", "data/f4097")
            .Device(TarEntryType.CharacterDevice, "data/null", 1, 3)
            .Device(TarEntryType.BlockDevice, "data/big", 259, 300)
            .Fifo("data/fifo")
            .File("data/xattrs", "v"u8.ToArray(), xattrs: new() { ["SCHILY.xattr.user.k"] = "value", ["SCHILY.xattr.security.capability"] = "c", ["SCHILY.xattr.trusted.overlay.opaque"] = "y", ["SCHILY.xattr.system.posix_acl_access"] = "a" })
            .File("data/ünïcödé ファイル", "u"u8.ToArray());
        string image = Write(tar);

        using var reader = new ErofsReader(image);
        var data = Lookup(reader, "data");
        Assert.Equal(Erofs.Directory | 0b111_000_000u, data.Mode);
        Assert.Equal((1000, 1001), (data.Uid, data.Gid));
        Assert.Equal((Time.ToUnixTimeSeconds(), 123456700u), (data.MTime, data.MTimeNanoseconds));
        Assert.Equal(2, data.Links);
        foreach (int size in Sizes)
        {
            var file = Lookup(reader, $"data/f{size}");
            Assert.Equal(Erofs.Regular | 0b110_100_000u, file.Mode);
            Assert.Equal((7, 8), (file.Uid, file.Gid));
            Assert.Equal(size, file.Size);
            Assert.Equal(Bytes(size), reader.ReadData(file));
            // The tail inline, after the inode, where it fits in the inode's block
            int tail = size % Erofs.BlockSize;
            Assert.Equal(tail > 0 && Erofs.ExtendedInodeSize + tail <= Erofs.BlockSize ? Erofs.FlatInline : Erofs.FlatPlain, file.Layout);
        }
        Assert.Equal(Erofs.Regular | 0b100_111_101_101u, Lookup(reader, "data/setuid").Mode);
        var link = Lookup(reader, "data/link");
        Assert.Equal(Erofs.Symlink, link.Mode & Erofs.FileTypeMask);
        Assert.Equal("f100"u8.ToArray(), reader.ReadData(link));
        Assert.Equal(new string('t', 3000), Encoding.UTF8.GetString(reader.ReadData(Lookup(reader, "data/long-link"))));
        var hard = Lookup(reader, "data/hard");
        Assert.Equal(Lookup(reader, "data/f4097").Nid, hard.Nid);
        Assert.Equal(2, hard.Links);
        Assert.Equal(Erofs.EncodeDevice(1, 3), Lookup(reader, "data/null").Device);
        Assert.Equal(Erofs.CharacterDevice, Lookup(reader, "data/null").Mode & Erofs.FileTypeMask);
        Assert.Equal((259u << 8) | (300 & 0xff) | ((300u & ~0xffu) << 12), Lookup(reader, "data/big").Device);
        Assert.Equal(Erofs.Fifo, Lookup(reader, "data/fifo").Mode & Erofs.FileTypeMask);
        // The attributes a layer can set; not overlayfs' own, nor ACLs
        var xattrs = Lookup(reader, "data/xattrs");
        Assert.Equal(["security.capability", "user.k"], xattrs.Xattrs.Select(x => x.Name).Order());
        Assert.Equal("value"u8.ToArray(), xattrs.Xattrs.Single(x => x.Name == "user.k").Value);
        Assert.Equal("v"u8.ToArray(), reader.ReadData(xattrs));
        Assert.Equal("u"u8.ToArray(), reader.ReadData(Lookup(reader, "data/ünïcödé ファイル")));
        Assert.Equal(Erofs.Directory | 0b111_101_101u, reader.Root.Mode);
        Assert.Equal(3, reader.Root.Links);
        Fsck(image, tar);
    }

    [Fact]
    public void TurnsWhiteoutsIntoOverlayfsOnes()
    {
        var tar = new Tar()
            .Directory("etc")
            .File("etc/.wh.removed", [])
            .Directory("etc/dir")
            .File("etc/dir/.wh..wh..opq", [])
            .File("etc/dir/b", "b"u8.ToArray())
            .File("etc/.wh..wh.plnk", [])
            .File("gone/.wh.deep", []);
        string image = Write(tar);

        using var reader = new ErofsReader(image);
        var removed = Lookup(reader, "etc/removed");
        Assert.Equal(Erofs.CharacterDevice, removed.Mode);
        Assert.Equal(0u, removed.Device);
        Assert.DoesNotContain(reader.ReadDirectory(Lookup(reader, "etc")), e => e.Name.StartsWith(".wh.", StringComparison.Ordinal));
        var dir = Lookup(reader, "etc/dir");
        Assert.Equal(("trusted.overlay.opaque", "y"), dir.Xattrs.Select(x => (x.Name, Encoding.UTF8.GetString(x.Value))).Single());
        Assert.NotNull(reader.Lookup("etc/dir/b", out bool opaque));
        Assert.True(opaque);
        Assert.Equal(Erofs.CharacterDevice, Lookup(reader, "gone/deep").Mode);
        Fsck(image, null);
    }

    [Fact]
    public void GivesDirectoriesTheLayerDoesNotListTheAttributesOfTheLayersBelow()
    {
        var tar = new Tar().File("usr/local/bin/tool", "t"u8.ToArray()).File("home/app/.profile", "p"u8.ToArray());
        string image = Write(tar, path => path switch
        {
            "usr" => new ErofsDirectoryAttributes(Erofs.Directory | 0b111_101_101, 0, 0, 100, 5),
            "usr/local" => new ErofsDirectoryAttributes(Erofs.Directory | 0b111_111_101, 0, 50, 200, 6),
            "home/app" => new ErofsDirectoryAttributes(Erofs.Regular | 0b110_100_100, 1, 1, 1, 1),    // not a directory below
            _ => null,
        });

        using var reader = new ErofsReader(image);
        var local = Lookup(reader, "usr/local");
        Assert.Equal((Erofs.Directory | 0b111_111_101u, 0, 50, 200L, 6u), (local.Mode, local.Uid, local.Gid, local.MTime, local.MTimeNanoseconds));
        Assert.Equal(200, Lookup(reader, "usr/local").MTime);
        Assert.Equal(100, Lookup(reader, "usr").MTime);
        var bin = Lookup(reader, "usr/local/bin");
        Assert.Equal((Erofs.Directory | 0b111_101_101u, 0, 0, 0L), (bin.Mode, bin.Uid, bin.Gid, bin.MTime));
        Assert.Equal(Erofs.Directory | 0b111_101_101u, Lookup(reader, "home/app").Mode);
    }

    [Fact]
    public void SortsLargeDirectoriesAcrossBlocks()
    {
        var tar = new Tar().Directory("many");
        var names = new List<string>();
        var random = new Random(42);
        for (int i = 0; i < 700; i++)
        {
            string name = $"{(char)('a' + random.Next(26))}{i:x}-" + new string('n', random.Next(1, 60));
            names.Add(name);
            tar.File("many/" + name, Encoding.UTF8.GetBytes(name));
        }
        // A later entry replaces an earlier one; ".." is not a layer's
        tar.File("many/" + names[0], "again"u8.ToArray()).File("../escape", "x"u8.ToArray()).File("many/../../escape2", "x"u8.ToArray());
        string image = Write(tar);

        using var reader = new ErofsReader(image);
        var many = Lookup(reader, "many");
        Assert.True(many.Size > 3 * Erofs.BlockSize);
        var entries = reader.ReadDirectory(many);
        var ordered = entries.Select(e => Encoding.UTF8.GetBytes(e.Name)).ToList();
        for (int i = 1; i < ordered.Count; i++) Assert.True(ordered[i - 1].AsSpan().SequenceCompareTo(ordered[i]) < 0);
        Assert.Equal(names.Count + 2, entries.Count);
        Assert.Equal(Lookup(reader, "").Nid, entries.Single(e => e.Name == "..").Nid);
        Assert.Equal("again"u8.ToArray(), reader.ReadData(Lookup(reader, "many/" + names[0])));
        foreach (string name in names.Skip(1)) Assert.Equal(Encoding.UTF8.GetBytes(name), reader.ReadData(Lookup(reader, "many/" + name)));
        Assert.Equal(["many"], reader.ReadDirectory(reader.Root).Select(e => e.Name).Where(n => n is not ("." or "..")));
        Fsck(image, null);
    }

    [Fact]
    public void RefusesHardLinksToFilesItDoesNotHave()
    {
        var tar = new Tar().HardLink("bin/sh", "bin/busybox");
        using var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => ErofsLayerWriter.Write(new MemoryStream(tar.ToArray()), output, new byte[16]));
    }

    private static ErofsReader.Inode Lookup(ErofsReader reader, string path)
        => reader.Lookup(path, out _) ?? throw new Xunit.Sdk.XunitException($"{path} is not in the image");

    private static byte[] Bytes(int size)
    {
        byte[] bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        return bytes;
    }

    private string Write(Tar tar, Func<string, ErofsDirectoryAttributes?>? lower = null)
    {
        string image = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".erofs");
        using (var output = File.Create(image))
        {
            long size = ErofsLayerWriter.Write(new MemoryStream(tar.ToArray()), output, Guid.NewGuid().ToByteArray(), lower);
            Assert.Equal(output.Length, size);
            Assert.Equal(0, size % Erofs.BlockSize);
        }
        return image;
    }

    // fsck.erofs (erofs-utils) checks the image, and its files where the tar is given
    private void Fsck(string image, Tar? tar)
    {
        string? fsck = new[] { "/usr/bin/fsck.erofs", "/usr/sbin/fsck.erofs", "/usr/local/bin/fsck.erofs" }.FirstOrDefault(File.Exists);
        if (fsck is null) return;
        string extract = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(fsck) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in (string[])["--extract=" + extract, "--no-preserve", image]) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output);
        if (tar is null) return;
        foreach (var (path, content) in tar.Files) Assert.Equal(content, File.ReadAllBytes(Path.Combine(extract, path)));
    }

    private sealed class Tar
    {
        private readonly MemoryStream _tar = new();
        private readonly TarWriter _writer;

        public Tar() => _writer = new TarWriter(_tar, TarEntryFormat.Pax, leaveOpen: true);

        public List<(string Path, byte[] Content)> Files { get; } = [];

        public Tar Directory(string path, int mode = 0b111_101_101, int uid = 0, int gid = 0)
            => Add(new PaxTarEntry(TarEntryType.Directory, path.TrimEnd('/') + "/"), mode, uid, gid);

        public Tar File(string path, byte[] content, int mode = 0b110_100_100, int uid = 0, int gid = 0, Dictionary<string, string>? xattrs = null)
        {
            if (!path.Contains("..") && !path.Split('/')[^1].StartsWith(".wh.", StringComparison.Ordinal))
            {
                Files.RemoveAll(f => f.Path == path);
                Files.Add((path, content));
            }
            return Add(new PaxTarEntry(TarEntryType.RegularFile, path, xattrs ?? []) { DataStream = new MemoryStream(content) }, mode, uid, gid);
        }

        public Tar Symlink(string path, string target) => Add(new PaxTarEntry(TarEntryType.SymbolicLink, path) { LinkName = target }, 0b111_111_111, 0, 0);

        public Tar HardLink(string path, string target) => Add(new PaxTarEntry(TarEntryType.HardLink, path) { LinkName = target }, 0b110_100_100, 0, 0);

        public Tar Device(TarEntryType type, string path, int major, int minor)
            => Add(new PaxTarEntry(type, path) { DeviceMajor = major, DeviceMinor = minor }, 0b110_110_110, 0, 0);

        public Tar Fifo(string path) => Add(new PaxTarEntry(TarEntryType.Fifo, path), 0b110_100_100, 0, 0);

        private Tar Add(PaxTarEntry entry, int mode, int uid, int gid)
        {
            entry.Mode = (UnixFileMode)mode;
            entry.Uid = uid;
            entry.Gid = gid;
            entry.ModificationTime = Time;
            _writer.WriteEntry(entry);
            return this;
        }

        public byte[] ToArray()
        {
            _writer.Dispose();
            return _tar.ToArray();
        }
    }
}
