using System.Buffers.Binary;
using System.IO.Compression;
using Nunkernel.Devices;

namespace Nunkernel.Host.Test;

public class BlockDeviceTests
{
    private static byte[] Pattern(int length, byte seed)
    {
        var b = new byte[length];
        for (int i = 0; i < length; i++) b[i] = (byte)(seed + i * 7);
        return b;
    }

    private static byte[] Read(IBlockDevice d, long offset, int length)
    {
        var b = new byte[length];
        d.ReadAsync(offset, b).AsTask().GetAwaiter().GetResult();
        return b;
    }

    [Fact]
    public async Task MemoryDeviceReadsZerosAndKeepsWrites()
    {
        using var d = new MemoryBlockDevice(1 << 20);
        Assert.Equal(new byte[8192], Read(d, 4096, 8192));
        var data = Pattern(6000, 1);
        await d.WriteAsync(1000, data, TestContext.Current.CancellationToken); // crosses block boundaries, unaligned
        Assert.Equal(data, Read(d, 1000, 6000));
        Assert.Equal(new byte[1000], Read(d, 0, 1000));
        Assert.Equal(2, d.BlockCount);
        await d.WriteZeroesAsync(0, 8192, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[8192], Read(d, 0, 8192));
        Assert.Throws<ArgumentOutOfRangeException>(() => Read(d, (1 << 20) - 512, 1024));
    }

    [Fact]
    public async Task CopyOnWriteOverlayLeavesTheBaseAlone()
    {
        using var baseDisk = new MemoryBlockDevice(64 * 1024);
        var original = Pattern(64 * 1024, 3);
        await baseDisk.WriteAsync(0, original, TestContext.Current.CancellationToken);

        using var overlay = new MemoryBlockDevice(baseDisk);
        Assert.Equal(original, Read(overlay, 0, original.Length));
        var patch = Pattern(100, 200);
        await overlay.WriteAsync(5000, patch, TestContext.Current.CancellationToken); // partial block: read-modify-write
        var expected = original.ToArray();
        patch.CopyTo(expected, 5000);
        Assert.Equal(expected, Read(overlay, 0, expected.Length));
        Assert.Equal(original, Read(baseDisk, 0, original.Length));

        await overlay.DiscardAsync(8192, 8192, TestContext.Current.CancellationToken); // whole blocks hide the base
        Assert.Equal(new byte[8192], Read(overlay, 8192, 8192));
        Assert.Equal(original.AsSpan(16384, 100).ToArray(), Read(overlay, 16384, 100));
    }

    [Fact]
    public async Task FileDeviceReadsPastTheEndAsZeros()
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Pattern(10_000, 9), TestContext.Current.CancellationToken);
            using (var d = new FileBlockDevice(path))
            {
                Assert.Equal(9728, d.Capacity); // whole sectors only
                Assert.False(d.IsReadOnly);
                await d.WriteAsync(512, Pattern(512, 77), TestContext.Current.CancellationToken);
                await d.FlushAsync(TestContext.Current.CancellationToken);
            }
            using (var d = new FileBlockDevice(path, readOnly: true))
            {
                Assert.Equal(Pattern(512, 77), Read(d, 512, 512));
                Assert.True(d.IsReadOnly);
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await d.WriteAsync(0, new byte[512], TestContext.Current.CancellationToken));
            }
            // A sparse image whose file is shorter than the disk would be still reads as zeros at the end
            File.WriteAllBytes(path, new byte[1024]);
            using var short1 = new FileBlockDevice(path);
            var buffer = Pattern(1024, 1);
            await short1.ReadAsync(0, buffer, TestContext.Current.CancellationToken);
            Assert.Equal(new byte[1024], buffer);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Encodes a kwsparse image (the format of the bundled data disk template).</summary>
    internal static byte[] Kwsparse(long size, params (long Index, byte[] Data)[] blocks)
    {
        var b = new byte[24 + 8 * blocks.Length + 4096 * blocks.Length];
        "KWSPARS1"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), (ulong)size);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), (uint)blocks.Length);
        for (int i = 0; i < blocks.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24 + 8 * i), (ulong)blocks[i].Index);
            blocks[i].Data.CopyTo(b, 24 + 8 * blocks.Length + 4096 * i);
        }
        return b;
    }

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Fastest)) gz.Write(data);
        return output.ToArray();
    }

    [Fact]
    public void KwsparseImagesDecodeToDisks()
    {
        var block1 = Pattern(4096, 5);
        var block9 = Pattern(4096, 50);
        var raw = Kwsparse(1 << 20, (1, block1), (9, block9));
        foreach (var bytes in new[] { raw, Gzip(raw) })
        {
            var image = KwsparseImage.Parse(bytes);
            Assert.Equal(1 << 20, image.Size);
            Assert.Equal([1L, 9L], image.Indices);
            using var disk = image.ToMemoryDevice();
            Assert.Equal(block1, Read(disk, 4096, 4096));
            Assert.Equal(block9, Read(disk, 9 * 4096, 4096));
            Assert.Equal(new byte[4096], Read(disk, 0, 4096));
        }
        Assert.Throws<InvalidDataException>(() => KwsparseImage.Parse("not an image at all, not even close"u8));
        Assert.Throws<InvalidDataException>(() => KwsparseImage.Parse(Kwsparse(4096, (2, block1)))); // block past the end
    }

    [Fact]
    public void KwsparseImagesBecomeSparseFiles()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(dir, "data.img");
            var block = Pattern(4096, 11);
            KwsparseImage.Parse(Kwsparse(64L << 20, (1000, block))).WriteImageFile(path);
            Assert.Equal(64L << 20, new FileInfo(path).Length);
            using var disk = new FileBlockDevice(path, readOnly: true);
            Assert.Equal(block, Read(disk, 1000 * 4096L, 4096));
            Assert.Equal(new byte[4096], Read(disk, 0, 4096));
            Assert.Throws<IOException>(() => KwsparseImage.Parse(Kwsparse(4096)).WriteImageFile(path)); // never overwrites
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
