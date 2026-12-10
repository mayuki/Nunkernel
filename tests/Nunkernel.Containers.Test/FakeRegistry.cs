using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nunkernel.Containers.Test;

/// <summary>
/// A registry in memory, served through an <see cref="HttpMessageHandler"/>: manifests and blobs of repositories,
/// with bearer tokens from <c>https://auth.test/token</c> (or basic authentication) when asked to.
/// </summary>
internal sealed class FakeRegistry : HttpMessageHandler
{
    public const string Host = "registry.test";
    private const string Token = "secret-token";

    private readonly ConcurrentDictionary<string, (string MediaType, byte[] Content)> _manifests = new();
    private readonly ConcurrentDictionary<string, byte[]> _blobs = new();

    /// <summary>Requests answered, as "METHOD path".</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Asks for a bearer token (anonymous unless <see cref="TokenCredentials"/> is set).</summary>
    public bool RequireToken { get; set; }

    /// <summary>The basic credentials the token endpoint wants (user:password), or null for anonymous tokens.</summary>
    public string? TokenCredentials { get; set; }

    /// <summary>Asks for basic authentication with these credentials (user:password) instead of tokens.</summary>
    public string? BasicCredentials { get; set; }

    /// <summary>Blobs served with a byte changed.</summary>
    public HashSet<string> Corrupt { get; } = [];

    public HttpClient CreateClient() => new(this) { Timeout = TimeSpan.FromSeconds(30) };

    public void AddManifest(string repository, string reference, string mediaType, byte[] content)
        => _manifests[$"{repository}:{reference}"] = (mediaType, content);

    public void AddBlob(byte[] content) => _blobs[Digest(content)] = content;

    public void RemoveTag(string repository, string tag) => _manifests.TryRemove($"{repository}:{tag}", out _);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.Host}{uri.AbsolutePath}");

        if (uri.Host == "auth.test")
        {
            if (TokenCredentials is not null && request.Headers.Authorization?.Parameter != Base64(TokenCredentials))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            return Task.FromResult(Json(HttpStatusCode.OK, new JsonObject { ["token"] = Token }));
        }
        if (uri.Host != Host || !uri.AbsolutePath.StartsWith("/v2/", StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        if (BasicCredentials is not null && !(request.Headers.Authorization is { Scheme: "Basic" } basic && basic.Parameter == Base64(BasicCredentials)))
        {
            var refused = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            refused.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Basic", "realm=\"fake\""));
            return Task.FromResult(refused);
        }
        string path = uri.AbsolutePath[4..];
        int kind = path.LastIndexOf("/manifests/", StringComparison.Ordinal) is >= 0 and var m ? m : path.LastIndexOf("/blobs/", StringComparison.Ordinal);
        if (kind < 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        string repository = path[..kind];
        if (RequireToken && request.Headers.Authorization is not { Scheme: "Bearer", Parameter: Token })
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer",
                $"realm=\"https://auth.test/token\",service=\"{Host}\",scope=\"repository:{repository}:pull\""));
            return Task.FromResult(challenge);
        }

        if (path[kind..].StartsWith("/manifests/", StringComparison.Ordinal))
        {
            string reference = path[(kind + "/manifests/".Length)..];
            if (!_manifests.TryGetValue($"{repository}:{reference}", out var manifest))
            {
                // By digest: any manifest of the repository with that digest
                manifest = _manifests.Where(e => e.Key.StartsWith(repository + ":", StringComparison.Ordinal) && Digest(e.Value.Content) == reference)
                    .Select(e => e.Value).FirstOrDefault();
                if (manifest.Content is null)
                    return Task.FromResult(Json(HttpStatusCode.NotFound, new JsonObject
                    {
                        ["errors"] = new JsonArray(new JsonObject { ["code"] = "MANIFEST_UNKNOWN", ["message"] = "manifest unknown" }),
                    }));
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifest.Content) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(manifest.MediaType);
            response.Headers.Add("Docker-Content-Digest", Digest(manifest.Content));
            return Task.FromResult(response);
        }

        string digest = path[(kind + "/blobs/".Length)..];
        if (!_blobs.TryGetValue(digest, out var blob)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (Corrupt.Contains(digest))
        {
            blob = (byte[])blob.Clone();
            blob[^1] ^= 0xff;
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(blob) });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return response;
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static string Digest(byte[] content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));
}

/// <summary>No credentials for any registry (the tests must not read the machine's Docker config).</summary>
internal sealed class NoCredentials : Nunkernel.Containers.Registry.IRegistryCredentialProvider
{
    public ValueTask<Nunkernel.Containers.Registry.RegistryCredential?> GetCredentialAsync(string registry, CancellationToken cancellationToken)
        => ValueTask.FromResult<Nunkernel.Containers.Registry.RegistryCredential?>(null);
}

/// <summary>Builds images for <see cref="FakeRegistry"/>: layers from files, a config, a manifest, an index.</summary>
internal sealed class FakeImage
{
    public required byte[] Config { get; init; }
    public required byte[] Manifest { get; init; }
    public required IReadOnlyList<(byte[] Blob, string DiffId, long TarSize)> Layers { get; init; }

    public string Id => FakeRegistry.Digest(Config);
    public string ManifestDigest => FakeRegistry.Digest(Manifest);

    /// <summary>An image whose layers each hold the given files (path → content).</summary>
    public static FakeImage Create(string architecture = "arm64", string? variant = null, string compression = "gzip",
        IReadOnlyList<Dictionary<string, string>>? layers = null, string? diffIdOverride = null, string[]? cmd = null)
    {
        layers ??= [new() { ["etc/hello"] = "hello\n" }, new() { ["usr/bin/app"] = "#!/bin/sh\necho app\n" }];
        var built = layers.Select(files => BuildLayer(files, compression)).ToList();
        var config = new JsonObject
        {
            ["created"] = "2026-11-02T03:04:05.123456789Z",
            ["architecture"] = architecture,
            ["os"] = "linux",
            ["config"] = new JsonObject
            {
                ["Env"] = new JsonArray("PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"),
                ["Cmd"] = new JsonArray([.. (cmd ?? ["/usr/bin/app"]).Select(c => (JsonNode)c)]),
                ["WorkingDir"] = "/",
                ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
                ["Labels"] = new JsonObject { ["org.example"] = "yes" },
            },
            ["rootfs"] = new JsonObject
            {
                ["type"] = "layers",
                ["diff_ids"] = new JsonArray([.. built.Select((l, i) => (JsonNode)(i == 0 && diffIdOverride is not null ? diffIdOverride : l.DiffId))]),
            },
        };
        if (variant is not null) config["variant"] = variant;
        byte[] configBytes = Encoding.UTF8.GetBytes(config.ToJsonString());
        string layerType = compression switch
        {
            "gzip" => "application/vnd.oci.image.layer.v1.tar+gzip",
            "zstd" => "application/vnd.oci.image.layer.v1.tar+zstd",
            _ => "application/vnd.oci.image.layer.v1.tar",
        };
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
            ["config"] = Descriptor("application/vnd.oci.image.config.v1+json", configBytes),
            ["layers"] = new JsonArray([.. built.Select(l => (JsonNode)Descriptor(layerType, l.Blob))]),
        };
        return new FakeImage
        {
            Config = configBytes,
            Manifest = Encoding.UTF8.GetBytes(manifest.ToJsonString()),
            Layers = built,
        };
    }

    /// <summary>An image of the given layers (uncompressed tars, gzipped here) with a container config.</summary>
    public static FakeImage FromTars(IReadOnlyList<byte[]> tars, JsonObject containerConfig)
    {
        var built = tars.Select(tar => (Blob: Compress(tar, s => new GZipStream(s, CompressionLevel.Fastest, leaveOpen: true)), DiffId: FakeRegistry.Digest(tar), TarSize: (long)tar.Length)).ToList();
        var config = new JsonObject
        {
            ["created"] = "2026-11-02T03:04:05Z",
            ["architecture"] = "arm64",
            ["os"] = "linux",
            ["config"] = containerConfig,
            ["rootfs"] = new JsonObject
            {
                ["type"] = "layers",
                ["diff_ids"] = new JsonArray([.. built.Select(l => (JsonNode)l.DiffId)]),
            },
        };
        byte[] configBytes = Encoding.UTF8.GetBytes(config.ToJsonString());
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
            ["config"] = Descriptor("application/vnd.oci.image.config.v1+json", configBytes),
            ["layers"] = new JsonArray([.. built.Select(l => (JsonNode)Descriptor("application/vnd.oci.image.layer.v1.tar+gzip", l.Blob))]),
        };
        return new FakeImage { Config = configBytes, Manifest = Encoding.UTF8.GetBytes(manifest.ToJsonString()), Layers = built };
    }

    /// <summary>Puts the image's blobs in the registry and its manifest under a tag (unless null).</summary>
    public void Push(FakeRegistry registry, string repository, string? tag)
    {
        registry.AddBlob(Config);
        foreach (var layer in Layers) registry.AddBlob(layer.Blob);
        registry.AddManifest(repository, tag ?? ManifestDigest, "application/vnd.oci.image.manifest.v1+json", Manifest);
    }

    /// <summary>An index of images by platform ("linux/amd64", "linux/arm64/v8"), with an attestation for good measure.</summary>
    public static byte[] Index(params (string Platform, FakeImage Image)[] images)
    {
        var manifests = new JsonArray();
        foreach (var (platform, image) in images)
        {
            string[] parts = platform.Split('/');
            var descriptor = Descriptor("application/vnd.oci.image.manifest.v1+json", image.Manifest);
            descriptor["platform"] = new JsonObject { ["os"] = parts[0], ["architecture"] = parts[1] };
            if (parts.Length > 2) descriptor["platform"]!["variant"] = parts[2];
            manifests.Add(descriptor);
            var attestation = Descriptor("application/vnd.oci.image.manifest.v1+json", Encoding.UTF8.GetBytes("{}"));
            attestation["platform"] = new JsonObject { ["os"] = "unknown", ["architecture"] = "unknown" };
            attestation["annotations"] = new JsonObject { ["vnd.docker.reference.type"] = "attestation-manifest" };
            manifests.Add(attestation);
        }
        return Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.index.v1+json",
            ["manifests"] = manifests,
        }.ToJsonString());
    }

    private static JsonObject Descriptor(string mediaType, byte[] content) => new()
    {
        ["mediaType"] = mediaType,
        ["digest"] = FakeRegistry.Digest(content),
        ["size"] = content.Length,
    };

    private static (byte[] Blob, string DiffId, long TarSize) BuildLayer(Dictionary<string, string> files, string compression)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };
                writer.WriteEntry(entry);
            }
        }
        byte[] tarBytes = tar.ToArray();
        byte[] blob = compression switch
        {
            "gzip" => Compress(tarBytes, s => new GZipStream(s, CompressionLevel.Fastest, leaveOpen: true)),
            "zstd" => Compress(tarBytes, s => (Stream)Activator.CreateInstance(
                Type.GetType("System.IO.Compression.ZstandardStream, System.IO.Compression")!, s, CompressionMode.Compress, true)!),
            _ => tarBytes,
        };
        return (blob, FakeRegistry.Digest(tarBytes), tarBytes.Length);
    }

    private static byte[] Compress(byte[] data, Func<Stream, Stream> open)
    {
        var output = new MemoryStream();
        using (var compressor = open(output)) compressor.Write(data);
        return output.ToArray();
    }
}

/// <summary>Builds a layer's tar: directories, files (with modes) and symbolic links, in order.</summary>
internal sealed class TarBuilder
{
    private readonly MemoryStream _tar = new();
    private readonly TarWriter _writer;

    public TarBuilder() => _writer = new TarWriter(_tar, TarEntryFormat.Pax, leaveOpen: true);

    public TarBuilder Directory(string path, UnixFileMode mode = (UnixFileMode)0b111_101_101)
    {
        _writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, path.TrimEnd('/') + "/") { Mode = mode });
        return this;
    }

    public TarBuilder File(string path, string content, UnixFileMode mode = (UnixFileMode)0b110_100_100)
        => File(path, Encoding.UTF8.GetBytes(content), mode);

    public TarBuilder File(string path, byte[] content, UnixFileMode mode = (UnixFileMode)0b110_100_100, int uid = 0, int gid = 0)
    {
        _writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(content), Mode = mode, Uid = uid, Gid = gid });
        return this;
    }

    public TarBuilder Symlink(string path, string target)
    {
        _writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, path) { LinkName = target, Mode = (UnixFileMode)0b111_111_111 });
        return this;
    }

    public byte[] ToArray()
    {
        _writer.Dispose();
        return _tar.ToArray();
    }
}
