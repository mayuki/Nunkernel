using System.Buffers;
using System.Security.Cryptography;
using Rulidot.Containers.Internal;

namespace Rulidot.Containers.Store;

/// <summary>A blob's content did not match its digest or size.</summary>
public sealed class DigestMismatchException(string message) : IOException(message);

/// <summary>
/// Content-addressed files (<c>blobs/sha256/HEX</c>): manifests, configs and layers as pulled. A blob is written to a
/// file of its own and moved in place once its digest and size check, so readers never see part of one.
/// </summary>
internal sealed class BlobStore(string directory)
{
    private const string TempSuffix = ".partial";

    public string Directory { get; } = directory;

    public string GetPath(string digest) => Path.Combine(Directory, "sha256", Digests.Hex(digest));

    public bool Exists(string digest) => Digests.IsSha256(digest) && File.Exists(GetPath(digest));

    public long GetSize(string digest) => new FileInfo(GetPath(digest)).Length;

    public byte[] ReadAllBytes(string digest) => File.ReadAllBytes(GetPath(digest));

    public Stream OpenRead(string digest) => new FileStream(GetPath(digest), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);

    /// <summary>Writes a blob already in memory, checking it.</summary>
    public void Write(string digest, byte[] content)
    {
        string actual = Digests.Sha256(content);
        if (actual != digest) throw new DigestMismatchException($"content has the digest {actual}, not {digest}");
        string path = GetPath(digest);
        if (File.Exists(path)) return;
        string temp = NewTempPath(path);
        File.WriteAllBytes(temp, content);
        Publish(temp, path);
    }

    /// <summary>Writes a blob from a stream, checking its digest and (when known) its size as it comes.</summary>
    /// <param name="progress">Called with the bytes written so far.</param>
    public async Task WriteAsync(string digest, long? size, Stream source, Action<long>? progress, CancellationToken cancellationToken)
    {
        string path = GetPath(digest);
        string temp = NewTempPath(path);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (size is { } expected && total > expected)
                        throw new DigestMismatchException($"{Digests.Short(digest)}: more than the {expected} bytes its descriptor says");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    progress?.Invoke(total);
                }
            }
            if (size is { } want && total != want)
                throw new DigestMismatchException($"{Digests.Short(digest)}: {total} bytes, not the {want} its descriptor says");
            string actual = Digests.FromHash(hash.GetHashAndReset());
            if (actual != digest) throw new DigestMismatchException($"blob {digest} has the digest {actual}");
            Publish(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Delete(string digest) => TryDelete(GetPath(digest));

    private static void Publish(string temp, string path)
    {
        try { File.Move(temp, path); }
        catch (IOException) when (File.Exists(path))
        {
            // A concurrent pull published the same digest. It may already be reading the blob.
            TryDelete(temp);
        }
    }

    /// <summary>The digests of the blobs kept.</summary>
    public IEnumerable<string> List()
    {
        string dir = Path.Combine(Directory, "sha256");
        if (!System.IO.Directory.Exists(dir)) yield break;
        foreach (string file in System.IO.Directory.EnumerateFiles(dir))
        {
            string name = Path.GetFileName(file);
            if (Digests.IsSha256(Digests.Sha256Prefix + name)) yield return Digests.Sha256Prefix + name;
        }
    }

    /// <summary>Deletes partial blobs left by pulls that stopped, older than an hour (a pull may be writing the newer ones).</summary>
    public void DeleteStalePartials()
    {
        string dir = Path.Combine(Directory, "sha256");
        if (!System.IO.Directory.Exists(dir)) return;
        foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*" + TempSuffix))
            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1)) TryDelete(file);
    }

    private static string NewTempPath(string path)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return $"{path}.{Guid.NewGuid():N}{TempSuffix}";
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
