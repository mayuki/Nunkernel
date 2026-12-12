using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rulidot;

/// <summary>One image of a release's distros.json.</summary>
public sealed record DistroIndexEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("image")] string Image);

/// <summary>A release's distros.json: the distro images that go with a base bundle (unkernel.wasm).</summary>
public sealed record DistroIndex(
    [property: JsonPropertyName("abi")] int? Abi,
    [property: JsonPropertyName("base")] string? Base,
    [property: JsonPropertyName("distros")] IReadOnlyList<DistroIndexEntry> Distros);

/// <summary>What <see cref="DistroImages.FetchAsync"/> is doing.</summary>
public sealed record DistroFetchProgress(string Stage, string Name, long Loaded = 0, long? Total = null);

public sealed record DistroFetchOptions
{
    /// <summary>
    /// The release directory holding distros.json and the images. Default: RULIDOT_RELEASE_URL, else the upstream
    /// GitHub release that matches the pinned kernel (<see cref="DistroImages.DefaultReleaseUrl"/>).
    /// </summary>
    public string? ReleaseUrl { get; init; }
    /// <summary>Where images are kept (a directory per release under it). Default: <see cref="DistroImages.DefaultCacheDirectory"/>.</summary>
    public string? CacheDirectory { get; init; }
    public Action<DistroFetchProgress>? Progress { get; init; }
    public HttpClient? HttpClient { get; init; }
}

/// <summary>
/// Distro images (upstream's alpine and debian): read-only erofs file systems labelled kwroot that the bundled base
/// initramfs mounts as the lower layer of an overlay root. They are published with each upstream release and are
/// downloaded once into a cache directory, checked against the release's distros.json (size and SHA-256).
/// </summary>
public static class DistroImages
{
    /// <summary>
    /// The upstream release pinned in upstream/manifest.json (release): the one whose base initramfs the repository's
    /// kernel carries, which is what the images go with.
    /// </summary>
    public const string DefaultReleaseUrl = "https://github.com/pithings/unkernel/releases/download/v0.3.0-261207-8a09fc1/";

    /// <summary>RULIDOT_CACHE_DIR, else the user's cache directory (XDG_CACHE_HOME or ~/.cache, %LOCALAPPDATA% on Windows).</summary>
    public static string DefaultCacheDirectory
    {
        get
        {
            if (Environment.GetEnvironmentVariable("RULIDOT_CACHE_DIR") is { Length: > 0 } dir) return Path.GetFullPath(dir);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rulidot", "cache");
            string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            string root = xdg is { Length: > 0 } && Path.IsPathRooted(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            return Path.Combine(root, "rulidot");
        }
    }

    private static string ReleaseUrl(DistroFetchOptions? options)
    {
        string url = options?.ReleaseUrl ?? Environment.GetEnvironmentVariable("RULIDOT_RELEASE_URL") ?? DefaultReleaseUrl;
        return url.EndsWith('/') ? url : url + "/";
    }

    /// <summary>The release's distros.json (read from the cache when the network fails).</summary>
    public static async Task<DistroIndex> GetIndexAsync(DistroFetchOptions? options = null, CancellationToken cancellationToken = default)
    {
        string release = ReleaseUrl(options);
        string cache = ReleaseCache(release, options);
        string cached = Path.Combine(cache, "distros.json");
        var http = options?.HttpClient ?? SharedHttp.Value;
        try
        {
            byte[] json = await http.GetByteArrayAsync(release + "distros.json", cancellationToken).ConfigureAwait(false);
            var index = Parse(json);
            Directory.CreateDirectory(cache);
            await WriteAtomicallyAsync(cached, json, cancellationToken).ConfigureAwait(false);
            return index;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (File.Exists(cached)) return Parse(await File.ReadAllBytesAsync(cached, cancellationToken).ConfigureAwait(false));
            throw new IOException($"cannot read {release}distros.json and there is no cached copy: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The local path of the distro image <paramref name="name"/> (alpine, debian, ...), downloading and verifying it
    /// on first use.
    /// </summary>
    public static async Task<string> FetchAsync(string name, DistroFetchOptions? options = null, CancellationToken cancellationToken = default)
    {
        options?.Progress?.Invoke(new DistroFetchProgress("index", name));
        var index = await GetIndexAsync(options, cancellationToken).ConfigureAwait(false);
        var entry = index.Distros.FirstOrDefault(d => d.Name == name)
            ?? throw new ArgumentException($"no distro image \"{name}\" (known: {string.Join(", ", index.Distros.Select(d => d.Name))})", nameof(name));
        if (entry.File.Contains('/') || entry.File.Contains('\\') || entry.File.StartsWith('.'))
            throw new InvalidDataException($"distros.json: bad file name {entry.File}");

        string release = ReleaseUrl(options);
        string cache = ReleaseCache(release, options);
        Directory.CreateDirectory(cache);
        string path = Path.Combine(cache, entry.File);
        string Done()
        {
            options?.Progress?.Invoke(new DistroFetchProgress("done", name, entry.Size, entry.Size));
            return path;
        }
        if (File.Exists(path) && await IsVerifiedAsync(path, entry, cancellationToken).ConfigureAwait(false)) return Done();

        string temp = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            var http = options?.HttpClient ?? SharedHttp.Value;
            using var response = await http.GetAsync(release + entry.File, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long loaded = 0;
            await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                int n;
                while ((n = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    loaded += n;
                    options?.Progress?.Invoke(new DistroFetchProgress("download", name, loaded, entry.Size));
                }
            }
            string hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (loaded != entry.Size || hash != entry.Sha256)
                throw new InvalidDataException($"{entry.File}: got {loaded} bytes with SHA-256 {hash}, expected {entry.Size} bytes with {entry.Sha256}");
            try
            {
                File.Move(temp, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another fetch may have published the image and a machine may already have it open.
                // Only replace a stale or corrupt copy.
                if (await IsVerifiedAsync(path, entry, cancellationToken).ConfigureAwait(false)) return Done();
                File.Move(temp, path, overwrite: true);
            }
            await WriteAtomicallyAsync(path + ".verified", Encoding.UTF8.GetBytes(Stamp(path, entry)), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(temp);
        }
        return Done();
    }

    // A cached image is hashed in full once; the sidecar records the size, mtime and hash it was checked with
    private static async Task<bool> IsVerifiedAsync(string path, DistroIndexEntry entry, CancellationToken cancellationToken)
    {
        string sidecar = path + ".verified";
        if (File.Exists(sidecar) && await File.ReadAllTextAsync(sidecar, cancellationToken).ConfigureAwait(false) == Stamp(path, entry)) return true;
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Size) return false;
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        if (hash != entry.Sha256) return false;
        await WriteAtomicallyAsync(sidecar, Encoding.UTF8.GetBytes(Stamp(path, entry)), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string Stamp(string path, DistroIndexEntry entry)
    {
        var info = new FileInfo(path);
        return $"size={info.Length} mtime={info.LastWriteTimeUtc.Ticks} sha256={entry.Sha256}\n";
    }

    private static string ReleaseCache(string release, DistroFetchOptions? options)
    {
        string root = options?.CacheDirectory ?? DefaultCacheDirectory;
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(release)))[..16];
        return Path.Combine(root, "distros", id);
    }

    private static DistroIndex Parse(byte[] json)
        => JsonSerializer.Deserialize<DistroIndex>(json) ?? throw new InvalidDataException("distros.json is empty");

    private static async Task WriteAtomicallyAsync(string path, byte[] data, CancellationToken cancellationToken)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient { Timeout = TimeSpan.FromMinutes(30) });
}
