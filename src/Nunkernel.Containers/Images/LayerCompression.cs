using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Nunkernel.Containers.Internal;

namespace Nunkernel.Containers.Images;

/// <summary>
/// Layers as tar streams: a layer blob is a tar, plain or compressed with gzip or zstd, told apart by its first bytes
/// (as Docker does, whatever the media type says). zstd needs .NET 11's <c>ZstandardStream</c>.
/// </summary>
internal static class LayerCompression
{
    private static readonly Type? ZstandardStream = Type.GetType("System.IO.Compression.ZstandardStream, System.IO.Compression");

    /// <summary>Whether zstd layers can be read (the runtime is .NET 11 or later).</summary>
    public static bool SupportsZstd => ZstandardStream is not null;

    /// <summary>Opens a layer's tar stream over its blob (which must be seekable: its first bytes are read twice).</summary>
    public static Stream OpenTar(Stream blob)
    {
        Span<byte> magic = stackalloc byte[4];
        int read = blob.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        blob.Position = 0;
        if (read >= 2 && magic[0] == 0x1f && magic[1] == 0x8b) return new GZipStream(blob, CompressionMode.Decompress);
        if (read >= 4 && magic[0] == 0x28 && magic[1] == 0xb5 && magic[2] == 0x2f && magic[3] == 0xfd)
        {
            if (ZstandardStream is null) throw new NotSupportedException("the layer is compressed with zstd, which needs .NET 11 or later");
            return (Stream)Activator.CreateInstance(ZstandardStream, blob, CompressionMode.Decompress, false)!;
        }
        return blob;
    }

    /// <summary>The digest of a layer's tar (its diff ID) and the tar's size.</summary>
    public static async Task<(string DiffId, long Size)> ComputeDiffIdAsync(string blobPath, CancellationToken cancellationToken)
    {
        await using var blob = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using var tar = OpenTar(blob);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long total = 0;
            int read;
            while ((read = await tar.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }
            return (Digests.FromHash(hash.GetHashAndReset()), total);
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"the layer {Digests.Short(Path.GetFileName(blobPath))} is not a valid compressed stream: {e.Message}", e);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
