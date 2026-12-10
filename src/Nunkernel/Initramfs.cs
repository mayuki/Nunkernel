using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Nunkernel;

/// <summary>
/// A newc ("070701") cpio archive for the kernel's initramfs unpacker: directories, files and symlinks owned by root.
/// The kernel unpacks archives one after another, so one appended to an initramfs adds to it (and replaces what was
/// at its paths, a directory excepted: the unpacker keeps an existing directory and changes its mode and owner).
/// </summary>
internal sealed class InitramfsArchive
{
    public const int DirectoryMode = 0x41ED;  // S_IFDIR | 0755
    public const int SymlinkMode = 0xA1FF;    // S_IFLNK | 0777
    public const int FileMode = 0x81A4;       // S_IFREG | 0644
    private const int TypeMask = 0xF000;

    private readonly MemoryStream _data = new();
    private int _ino = 0x6B770000;

    public void AddDirectory(string path, int mode = DirectoryMode) => Add(path, (mode & ~TypeMask) | 0x4000, []);

    public void AddSymlink(string path, string target) => Add(path, SymlinkMode, Encoding.UTF8.GetBytes(target));

    public void AddFile(string path, ReadOnlySpan<byte> content, int mode = FileMode) => Add(path, (mode & ~TypeMask) | 0x8000, content);

    private void Add(string path, int mode, ReadOnlySpan<byte> content)
    {
        string name = path.TrimStart('/');
        if (name.Length == 0 || name.Contains('\0')) throw new ArgumentException($"bad archive path {path}", nameof(path));
        WriteEntry(name, mode, _ino++, content);
    }

    private void WriteEntry(string name, int mode, int ino, ReadOnlySpan<byte> content)
    {
        byte[] nameBytes = [.. Encoding.UTF8.GetBytes(name), 0];
        var header = new StringBuilder("070701");
        // ino, mode, uid, gid, nlink, mtime, filesize, devmajor, devminor, rdevmajor, rdevminor, namesize, check
        foreach (int field in (ReadOnlySpan<int>)[ino, mode, 0, 0, 1, 0, content.Length, 0, 0, 0, 0, nameBytes.Length, 0])
            header.Append(field.ToString("x8", CultureInfo.InvariantCulture));
        _data.Write(Encoding.ASCII.GetBytes(header.ToString()));
        _data.Write(nameBytes);
        Pad(4);
        _data.Write(content);
        Pad(4);
    }

    private void Pad(int alignment)
    {
        while (_data.Length % alignment != 0) _data.WriteByte(0);
    }

    /// <summary>The archive with its trailer, padded to 512 bytes.</summary>
    public byte[] ToArray()
    {
        WriteEntry("TRAILER!!!", 0, 0, []);
        Pad(512);
        return _data.ToArray();
    }

    /// <summary>
    /// The entries of an initramfs (its newc archives, uncompressed or gzip-compressed, one after another) by path
    /// without the leading "/", with their modes; a later entry wins. Parsing stops at what it cannot read (another
    /// compression), so the list may be short.
    /// </summary>
    public static Dictionary<string, int> ReadEntries(ReadOnlySpan<byte> initramfs)
    {
        Dictionary<string, int> entries = new(StringComparer.Ordinal);
        try
        {
            Read(initramfs, entries, depth: 0);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or ArgumentOutOfRangeException or OverflowException)
        {
            // what was read so far
        }
        return entries;
    }

    private static void Read(ReadOnlySpan<byte> data, Dictionary<string, int> entries, int depth)
    {
        int at = 0;
        while (at < data.Length)
        {
            if (data[at] == 0)
            {
                at++; // padding between archives
                continue;
            }
            if (data.Length - at >= 2 && data[at] == 0x1F && data[at + 1] == 0x8B && depth == 0)
            {
                // gzip to the end (its members one after another): the kernel takes no archive after a compressed one's end either
                using var gzip = new GZipStream(new MemoryStream(data[at..].ToArray()), CompressionMode.Decompress);
                var plain = new MemoryStream();
                try
                {
                    gzip.CopyTo(plain);
                }
                catch (InvalidDataException)
                {
                    // something else after the gzip members: what was decompressed
                }
                Read(plain.GetBuffer().AsSpan(0, (int)plain.Length), entries, depth + 1);
                return;
            }
            if (data.Length - at < 110 || !data.Slice(at, 6).SequenceEqual("070701"u8) && !data.Slice(at, 6).SequenceEqual("070702"u8)) return;
            var header = data.Slice(at, 110);
            int mode = Field(header, 1), fileSize = Field(header, 6), nameSize = Field(header, 11);
            if (nameSize < 1) return;
            string name = Encoding.UTF8.GetString(data.Slice(at + 110, nameSize - 1));
            at = Align(at + 110 + nameSize);
            at = Align(at + fileSize);
            if (name == "TRAILER!!!") continue;
            string path = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name.TrimStart('/');
            if (path.Length > 0 && path != ".") entries[path] = mode;
        }
    }

    private static int Align(int n) => (n + 3) & ~3;

    private static int Field(ReadOnlySpan<byte> header, int index)
        => int.Parse(Encoding.ASCII.GetString(header.Slice(6 + index * 8, 8)), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    public static bool IsDirectory(int mode) => (mode & TypeMask) == 0x4000;
}
