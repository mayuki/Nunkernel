using System.Formats.Tar;
using Rulidot.Containers.Images;
using Rulidot.Containers.Registry;
using Rulidot.Containers.Store;

namespace Rulidot.Containers.Test;

public sealed class ImageServiceTests : IAsyncLifetime
{
    private const string Repository = "team/app";
    private const string Reference = FakeRegistry.Host + "/" + Repository;
    private readonly string _store = Path.Combine(Path.GetTempPath(), "rulidot-containers-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync()
        => _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
        });

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private ImageService Images => _engine.Images;

    [Fact]
    public async Task ConcurrentPullsKeepTheBlobThatIsAlreadyInUse()
    {
        var store = new BlobStore(Path.Combine(_store, "blobs"));
        byte[] content = "shared layer"u8.ToArray();
        string digest = FakeRegistry.Digest(content);
        string path = store.GetPath(digest);
        store.Write(digest, content);
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
        using var reader = store.OpenRead(digest);

        // A second pull finishes its download after the first has started reading the layer.
        using var source = new MemoryStream(content);
        await store.WriteAsync(digest, content.Length, source, null, TestContext.Current.CancellationToken);
        Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(path));
        Assert.Equal(content, store.ReadAllBytes(digest));
        Assert.Empty(Directory.GetFiles(store.Directory, "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task PullsTheArm64ManifestOfAnIndex()
    {
        var amd64 = FakeImage.Create(architecture: "amd64");
        var arm64 = FakeImage.Create(variant: "v8");
        amd64.Push(_registry, Repository, null);
        arm64.Push(_registry, Repository, null);
        byte[] index = FakeImage.Index(("linux/amd64", amd64), ("linux/arm64/v8", arm64));
        _registry.AddManifest(Repository, "1.0", "application/vnd.oci.image.index.v1+json", index);
        var events = new List<PullProgress>();

        var result = await Images.PullAsync(Reference + ":1.0", new SyncProgress<PullProgress>(events.Add), TestContext.Current.CancellationToken);

        Assert.True(result.Updated);
        Assert.Equal(FakeRegistry.Digest(index), result.Digest);
        var image = result.Image;
        Assert.Equal(arm64.Id, image.Id);
        Assert.Equal(arm64.ManifestDigest, image.ManifestDigest);
        Assert.Equal([$"{Reference}:1.0"], image.RepoTags);
        Assert.Equal([$"{Reference}@{FakeRegistry.Digest(index)}"], image.RepoDigests);
        Assert.Equal("arm64", image.Architecture);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1234567), image.Created);
        Assert.Equal(arm64.Layers.Sum(l => l.TarSize), image.Size);
        Assert.Equal(arm64.Layers.Select(l => l.DiffId), image.Layers.Select(l => l.DiffId));
        Assert.DoesNotContain(_registry.Requests, r => r.Contains(amd64.Id[7..]));
        Assert.Contains(events, e => e.Kind == PullProgressKind.Status && e.Message == $"1.0: Pulling from {Reference}");
        Assert.Equal(2, events.Count(e => e.Kind == PullProgressKind.Complete));

        var config = Images.GetConfig(image);
        Assert.Equal(["/usr/bin/app"], config.Config!.Cmd);
        Assert.Contains("8080/tcp", config.Config.ExposedPorts!.Keys);

        // The layer's tar, as a container's root is made from
        using var tar = new TarReader(Images.OpenLayerTar(image.Layers[0]));
        Assert.Equal("etc/hello", tar.GetNextEntry()!.Name);
    }

    [Fact]
    public async Task RefusesImagesWithoutAnArm64Variant()
    {
        var amd64 = FakeImage.Create(architecture: "amd64");
        amd64.Push(_registry, Repository, null);
        _registry.AddManifest(Repository, "x86", "application/vnd.oci.image.index.v1+json", FakeImage.Index(("linux/amd64", amd64)));
        var single = FakeImage.Create(architecture: "amd64");
        single.Push(_registry, Repository, "single");

        var fromIndex = await Assert.ThrowsAsync<ImagePlatformException>(() => Images.PullAsync(Reference + ":x86", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(["linux/amd64"], fromIndex.Available);
        Assert.Contains("no linux/arm64 variant", fromIndex.Message);
        var fromConfig = await Assert.ThrowsAsync<ImagePlatformException>(() => Images.PullAsync(Reference + ":single", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(["linux/amd64"], fromConfig.Available);
        Assert.Empty(Images.List());
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("none")]
    [InlineData("zstd")]
    public async Task UnpacksLayersOfEachCompression(string compression)
    {
        Assert.SkipWhen(compression == "zstd" && Type.GetType("System.IO.Compression.ZstandardStream, System.IO.Compression") is null, "zstd needs .NET 11");
        var image = FakeImage.Create(compression: compression);
        image.Push(_registry, Repository, "c");

        var result = await Images.PullAsync(Reference + ":c", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(image.Layers.Select(l => l.DiffId), result.Image.Layers.Select(l => l.DiffId));
    }

    [Fact]
    public async Task GetsATokenWhenTheRegistryAsksForOne()
    {
        _registry.RequireToken = true;
        _registry.TokenCredentials = "user:pass";
        FakeImage.Create().Push(_registry, Repository, "1");
        await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new FixedCredentials(new RegistryCredential { Username = "user", Password = "pass" }),
        }, TestContext.Current.CancellationToken);

        await engine.Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken);

        // One challenge, one token, then everything with it
        Assert.Single(_registry.Requests, r => r.StartsWith("GET auth.test", StringComparison.Ordinal));
        var refused = await Assert.ThrowsAsync<RegistryException>(() => Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("refused the credentials", refused.Message);
    }

    [Fact]
    public async Task UsesBasicAuthenticationWhenAsked()
    {
        _registry.BasicCredentials = "user:pass";
        FakeImage.Create().Push(_registry, Repository, "1");
        await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new FixedCredentials(new RegistryCredential { Username = "user", Password = "pass" }),
        }, TestContext.Current.CancellationToken);

        await engine.Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken);
        var denied = await Assert.ThrowsAsync<RegistryException>(() => Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("pull access denied", denied.Message);
    }

    [Fact]
    public async Task ChecksBlobsAgainstTheirDigests()
    {
        var image = FakeImage.Create();
        image.Push(_registry, Repository, "1");
        _registry.Corrupt.Add(FakeRegistry.Digest(image.Layers[1].Blob));

        await Assert.ThrowsAsync<DigestMismatchException>(() => Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Images.List());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_store, "blobs", "sha256"), "*.partial"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_store, "pulls")));
    }

    [Fact]
    public async Task ChecksLayersAgainstTheirDiffIds()
    {
        var image = FakeImage.Create(diffIdOverride: "sha256:" + new string('0', 64));
        image.Push(_registry, Repository, "1");

        var e = await Assert.ThrowsAsync<DigestMismatchException>(() => Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("unpacks to", e.Message);
        Assert.Empty(Images.List());
    }

    [Fact]
    public async Task ChecksAManifestPulledByDigest()
    {
        var image = FakeImage.Create();
        image.Push(_registry, Repository, "1");

        var result = await Images.PullAsync($"{Reference}@{image.ManifestDigest}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(result.Image.RepoTags);
        Assert.Equal([$"{Reference}@{image.ManifestDigest}"], result.Image.RepoDigests);
        Assert.NotNull(Images.Find($"{Reference}@{image.ManifestDigest}"));

        var notFound = await Assert.ThrowsAsync<RegistryException>(() => Images.PullAsync($"{Reference}@sha256:{new string('1', 64)}", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not found", notFound.Message);
        Assert.Equal("MANIFEST_UNKNOWN", notFound.Code);
    }

    [Fact]
    public async Task SkipsLayersAlreadyPulled()
    {
        var image = FakeImage.Create();
        image.Push(_registry, Repository, "1");
        await Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken);
        _registry.Requests.Clear();
        var events = new List<PullProgress>();

        var again = await Images.PullAsync(Reference + ":1", new SyncProgress<PullProgress>(events.Add), TestContext.Current.CancellationToken);

        Assert.False(again.Updated);
        Assert.DoesNotContain(_registry.Requests, r => r.Contains("/blobs/"));
        Assert.Equal(2, events.Count(e => e.Kind == PullProgressKind.AlreadyExists));
    }

    [Fact]
    public async Task MovesATagAndPrunesWhatItLeft()
    {
        var first = FakeImage.Create(cmd: ["first"]);
        first.Push(_registry, Repository, "latest");
        await Images.PullAsync(Reference, cancellationToken: TestContext.Current.CancellationToken);
        var second = FakeImage.Create(cmd: ["second"], layers: [new() { ["etc/other"] = "other\n" }]);
        second.Push(_registry, Repository, "latest");

        var result = await Images.PullAsync(Reference, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Updated);
        var old = Images.Get(first.Id);
        Assert.True(old.IsDangling);
        Assert.Equal([$"{Reference}:latest"], Images.Get(Reference).RepoTags);
        Assert.Equal(second.Id, Images.Get(Reference).Id);

        var pruned = await Images.PruneAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(pruned.Deleted, d => d.Deleted == first.Id);
        Assert.True(pruned.SpaceReclaimed > 0);
        Assert.Single(Images.List());
        Assert.False(File.Exists(Path.Combine(_store, "blobs", "sha256", first.Id[7..])));
        Assert.False(File.Exists(Path.Combine(_store, "blobs", "sha256", FakeRegistry.Digest(first.Layers[0].Blob)[7..])));
        Assert.True(File.Exists(Path.Combine(_store, "blobs", "sha256", second.Id[7..])));
    }

    [Fact]
    public async Task RemovesAsDockerRmiDoes()
    {
        var image = FakeImage.Create();
        image.Push(_registry, Repository, "1");
        await Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken);
        await Images.TagAsync(Reference + ":1", "localhost/mine:2", TestContext.Current.CancellationToken);
        Assert.Equal(2, Images.Get(image.Id).RepoTags.Count);

        // By ID with two tags: only when forced
        await Assert.ThrowsAsync<ImageConflictException>(() => Images.RemoveAsync(image.Id[7..19], cancellationToken: TestContext.Current.CancellationToken));

        // A tag of two: untagged
        var untagged = await Images.RemoveAsync("localhost/mine:2", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([new ImageDeleteResult("localhost/mine:2", null)], untagged);
        Assert.NotNull(Images.Find(image.Id));

        // The last tag: the image goes, and its blobs
        var deleted = await Images.RemoveAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(new ImageDeleteResult(null, image.Id), deleted);
        Assert.Contains(new ImageDeleteResult($"{Reference}:1", null), deleted);
        Assert.Empty(Images.List());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_store, "blobs", "sha256")));
        await Assert.ThrowsAsync<ImageNotFoundException>(() => Images.RemoveAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FindsImagesByIdPrefixTagAndDigest()
    {
        var image = FakeImage.Create();
        image.Push(_registry, Repository, "1");
        await Images.PullAsync(Reference + ":1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(image.Id, Images.Find(image.Id)?.Id);
        Assert.Equal(image.Id, Images.Find(image.Id[7..15])?.Id);
        Assert.Equal(image.Id, Images.Find(Reference + ":1")?.Id);
        Assert.Equal(image.Id, Images.Find($"{Reference}@{image.ManifestDigest}")?.Id);
        Assert.Null(Images.Find(Reference + ":2"));
        Assert.Null(Images.Find("sha256:" + new string('f', 64)));
        Assert.Null(Images.Find("Not A Reference"));
    }

    [Fact]
    public async Task SaysWhatARegistryAnswered()
    {
        var e = await Assert.ThrowsAsync<RegistryException>(() => Images.PullAsync(Reference + ":missing", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal($"manifest for {Reference}:missing not found: manifest unknown: manifest unknown", e.Message);
    }

    private sealed class FixedCredentials(RegistryCredential credential) : IRegistryCredentialProvider
    {
        public ValueTask<RegistryCredential?> GetCredentialAsync(string registry, CancellationToken cancellationToken) => ValueTask.FromResult<RegistryCredential?>(credential);
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        private readonly Lock _lock = new();

        public void Report(T value)
        {
            lock (_lock) report(value);
        }
    }
}
