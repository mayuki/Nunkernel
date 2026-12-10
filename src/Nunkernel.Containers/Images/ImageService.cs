using Nunkernel.Containers.Internal;
using Nunkernel.Containers.Registry;
using Nunkernel.Containers.Store;

namespace Nunkernel.Containers.Images;

/// <summary>The images of an engine: pulling, finding, tagging and removing them (<see cref="ContainerEngine.Images"/>).</summary>
public sealed class ImageService
{
    private const int ParallelDownloads = 3;
    private readonly RegistryClient _registry;
    private readonly BlobStore _blobs;
    private readonly StoreFile<ImageIndexFile> _index;
    private readonly string _pullsDirectory;

    internal ImageService(string storeDirectory, RegistryClient registry)
    {
        _registry = registry;
        _blobs = new BlobStore(Path.Combine(storeDirectory, "blobs"));
        _index = new StoreFile<ImageIndexFile>(Path.Combine(storeDirectory, "images.json"), StoreJson.Default.ImageIndexFile);
        _pullsDirectory = Path.Combine(storeDirectory, "pulls");
    }

    /// <summary>Says which container uses an image (by ID), if one does; set by the engine once it has containers.</summary>
    internal Func<string, string?>? UsedBy { get; set; }

    /// <summary>Pulls an image (its linux/arm64 variant) and tags it.</summary>
    /// <exception cref="FormatException">The reference is not valid.</exception>
    /// <exception cref="ImagePlatformException">The image has no linux/arm64 variant.</exception>
    /// <exception cref="RegistryException">The registry refused or failed.</exception>
    public Task<PullResult> PullAsync(string reference, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
        => PullAsync(ImageReference.Parse(reference), progress, cancellationToken);

    /// <summary>Pulls an image with the given credentials instead of the engine's (null: the engine's).</summary>
    /// <inheritdoc cref="PullAsync(string, IProgress{PullProgress}?, CancellationToken)"/>
    public async Task<PullResult> PullAsync(ImageReference reference, RegistryCredential? credential, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // Set in this async method's own flow: it reaches the pull's requests (and its parallel downloads), and the
        // caller's context is restored when it returns
        RegistryClient.UseCredential(credential);
        return await PullAsync(reference, progress, cancellationToken);
    }

    /// <inheritdoc cref="PullAsync(string, IProgress{PullProgress}?, CancellationToken)"/>
    public async Task<PullResult> PullAsync(ImageReference reference, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string requested = reference.Digest ?? reference.Tag ?? ImageReference.DefaultTag;
        var top = await _registry.GetManifestAsync(reference, requested, cancellationToken);
        if (reference.Digest is { } wanted && top.Digest != wanted)
            throw new DigestMismatchException($"{reference.FamiliarString}: the registry served a manifest with the digest {top.Digest}");

        var manifestResponse = top;
        string? indexDigest = null;
        if (MediaTypes.IsIndex(top.MediaType))
        {
            var index = OciJson.Parse(top.Content, OciJson.Default.ImageIndex, "image index");
            var chosen = ImagePlatform.Select(index) ?? throw new ImagePlatformException(reference.FamiliarString, ImagePlatform.Available(index));
            manifestResponse = await _registry.GetManifestAsync(reference, chosen.Digest, cancellationToken);
            if (manifestResponse.Digest != chosen.Digest)
                throw new DigestMismatchException($"{reference.FamiliarName}: the registry served a manifest with the digest {manifestResponse.Digest} for {chosen.Digest}");
            indexDigest = top.Digest;
        }
        if (MediaTypes.IsSchema1(manifestResponse.MediaType))
            throw new NotSupportedException($"{reference.FamiliarString} has a schema 1 manifest, which is no longer pulled: push it again with a current client");
        if (!MediaTypes.IsManifest(manifestResponse.MediaType))
            throw new NotSupportedException($"{reference.FamiliarString} is not an image (its manifest is {manifestResponse.MediaType ?? "of no known type"})");

        var manifest = OciJson.Parse(manifestResponse.Content, OciJson.Default.ImageManifest, "image manifest");
        if (manifest.Config is not { Digest.Length: > 0 } configDescriptor)
            throw new InvalidDataException($"{reference.FamiliarString}: the manifest names no config");
        foreach (var layer in manifest.Layers)
        {
            if (MediaTypes.IsForeignLayer(layer.MediaType))
                throw new NotSupportedException($"{reference.FamiliarString} has a non-distributable layer ({layer.MediaType}), which is not pulled");
            if (!MediaTypes.IsSupportedLayer(layer.MediaType))
                throw new NotSupportedException($"{reference.FamiliarString} has a layer of the unsupported type {layer.MediaType}");
            _ = Digests.Hex(layer.Digest);
        }

        progress?.Report(new PullProgress(PullProgressKind.Status, Message: $"{requested}: Pulling from {RepositoryForDisplay(reference)}"));

        // The blobs this pull writes, which garbage collection (in this process or another) keeps until it ends
        Directory.CreateDirectory(_pullsDirectory);
        string pullFile = Path.Combine(_pullsDirectory, $"{Guid.NewGuid():N}.txt");
        await File.WriteAllLinesAsync(pullFile,
            [manifestResponse.Digest, top.Digest, configDescriptor.Digest, .. manifest.Layers.Select(l => l.Digest)], cancellationToken);
        try
        {
            return await PullContentAsync(reference, top, indexDigest, manifestResponse, manifest, configDescriptor, progress, cancellationToken);
        }
        finally
        {
            File.Delete(pullFile);
        }
    }

    private async Task<PullResult> PullContentAsync(ImageReference reference, RegistryManifest top, string? indexDigest,
        RegistryManifest manifestResponse, ImageManifest manifest, Descriptor configDescriptor, IProgress<PullProgress>? progress, CancellationToken cancellationToken)
    {

        // The config: the image's ID, its platform and its layers' diff IDs
        if (!_blobs.Exists(configDescriptor.Digest))
        {
            using var response = await _registry.GetBlobAsync(reference, configDescriptor.Digest, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await _blobs.WriteAsync(configDescriptor.Digest, configDescriptor.Size, stream, null, cancellationToken);
        }
        var config = OciJson.Parse(_blobs.ReadAllBytes(configDescriptor.Digest), OciJson.Default.ImageConfigFile, "image config");
        if (!ImagePlatform.Matches(config.Os, config.Architecture, config.Variant))
            throw new ImagePlatformException(reference.FamiliarString, [new Platform { Os = config.Os, Architecture = config.Architecture, Variant = config.Variant }.ToString()]);
        var diffIds = config.RootFs?.DiffIds ?? [];
        if (diffIds.Count != manifest.Layers.Count)
            throw new InvalidDataException($"{reference.FamiliarString}: the manifest has {manifest.Layers.Count} layers and the config {diffIds.Count} diff IDs");

        // The layers, a few at a time, each checked against its digest and its diff ID
        var known = _index.Read().Layers;
        var layers = new LayerRecord[manifest.Layers.Count];
        for (int i = 0; i < layers.Length; i++)
            progress?.Report(new PullProgress(PullProgressKind.Waiting, Digests.Short(manifest.Layers[i].Digest)));
        await Parallel.ForEachAsync(Enumerable.Range(0, layers.Length),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelDownloads, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var descriptor = manifest.Layers[i];
                string id = Digests.Short(descriptor.Digest);
                if (_blobs.Exists(descriptor.Digest) && known.TryGetValue(descriptor.Digest, out var existing) && existing.DiffId == diffIds[i])
                {
                    layers[i] = existing;
                    progress?.Report(new PullProgress(PullProgressKind.AlreadyExists, id));
                    return;
                }
                if (!_blobs.Exists(descriptor.Digest))
                {
                    using var response = await _registry.GetBlobAsync(reference, descriptor.Digest, token);
                    await using var stream = await response.Content.ReadAsStreamAsync(token);
                    await _blobs.WriteAsync(descriptor.Digest, descriptor.Size, stream,
                        progress is null ? null : written => progress.Report(new PullProgress(PullProgressKind.Downloading, id, written, descriptor.Size)), token);
                }
                progress?.Report(new PullProgress(PullProgressKind.Verifying, id));
                var (diffId, unpacked) = await LayerCompression.ComputeDiffIdAsync(_blobs.GetPath(descriptor.Digest), token);
                if (diffId != diffIds[i])
                {
                    _blobs.Delete(descriptor.Digest);
                    throw new DigestMismatchException($"{reference.FamiliarString}: layer {id} unpacks to {diffId}, not the {diffIds[i]} its config says");
                }
                layers[i] = new LayerRecord(descriptor.MediaType ?? MediaTypes.OciLayerGzip, descriptor.Size, diffId, unpacked);
                progress?.Report(new PullProgress(PullProgressKind.Complete, id));
            });

        _blobs.Write(manifestResponse.Digest, manifestResponse.Content);
        if (indexDigest is not null) _blobs.Write(indexDigest, top.Content);

        string imageId = configDescriptor.Digest;
        string? tagReference = reference.Tag is { } tag && reference.Digest is null ? $"{reference.Name}:{tag}" : null;
        string digestReference = $"{reference.Name}@{top.Digest}";
        var now = DateTimeOffset.UtcNow;
        bool updated = await _index.UpdateAsync(file =>
        {
            for (int i = 0; i < layers.Length; i++) file.Layers[manifest.Layers[i].Digest] = layers[i];
            var record = file.Images.Find(r => r.Id == imageId);
            bool isNew = record is null;
            if (record is null)
            {
                record = new ImageRecord { Id = imageId, Pulled = now };
                file.Images.Add(record);
            }
            record.Manifest = manifestResponse.Digest;
            record.Layers = [.. manifest.Layers.Select(l => l.Digest)];
            record.Created = config.Created;
            record.Architecture = config.Architecture;
            record.Os = config.Os;
            record.Variant = config.Variant;
            if (indexDigest is not null && !record.Indexes.Contains(indexDigest)) record.Indexes.Add(indexDigest);
            if (!record.RepoDigests.Contains(digestReference)) record.RepoDigests.Add(digestReference);
            bool tagged = false;
            if (tagReference is not null && !record.RepoTags.Contains(tagReference))
            {
                foreach (var other in file.Images) other.RepoTags.Remove(tagReference);
                record.RepoTags.Add(tagReference);
                record.LastTagTime = now;
                tagged = true;
            }
            return isNew || tagged;
        }, cancellationToken);

        progress?.Report(new PullProgress(PullProgressKind.Status, Message: $"Digest: {top.Digest}"));
        var image = Find(imageId) ?? throw new InvalidOperationException("the image just pulled is not in the store");
        return new PullResult(image, top.Digest, updated);
    }

    private static string RepositoryForDisplay(ImageReference reference)
        => reference.Registry == ImageReference.DockerHub ? reference.Repository : reference.Name;

    /// <summary>The images, most recently pulled first.</summary>
    public IReadOnlyList<ContainerImage> List()
    {
        var file = _index.Read();
        return [.. file.Images.OrderByDescending(r => r.Pulled).Select(r => new ContainerImage(r, file.Layers))];
    }

    /// <summary>
    /// Finds an image as Docker does: by ID (<c>sha256:HEX</c> or a unique prefix of the hexadecimal digits), by tag
    /// (<c>redis:7</c>, normalized) or by digest (<c>redis@sha256:...</c>, as pulled or the manifest's).
    /// </summary>
    /// <returns>The image, or null.</returns>
    public ContainerImage? Find(string nameOrId)
    {
        var file = _index.Read();
        var record = FindRecord(file, nameOrId, out _);
        return record is null ? null : new ContainerImage(record, file.Layers);
    }

    /// <inheritdoc cref="Find"/>
    /// <exception cref="ImageNotFoundException">No image has that name or ID.</exception>
    public ContainerImage Get(string nameOrId) => Find(nameOrId) ?? throw new ImageNotFoundException(nameOrId);

    /// <summary>Reads an image's config (environment, entrypoint, command, ports, ...).</summary>
    public ImageConfigFile GetConfig(ContainerImage image)
        => OciJson.Parse(_blobs.ReadAllBytes(image.Id), OciJson.Default.ImageConfigFile, "image config");

    /// <summary>The bytes of an image's config as pulled.</summary>
    public byte[] GetConfigBytes(ContainerImage image) => _blobs.ReadAllBytes(image.Id);

    /// <summary>The file of a layer's blob (compressed as pulled).</summary>
    public string GetLayerPath(ImageLayer layer) => _blobs.GetPath(layer.Digest);

    /// <summary>Opens a layer's tar stream (decompressed).</summary>
    public Stream OpenLayerTar(ImageLayer layer) => LayerCompression.OpenTar(_blobs.OpenRead(layer.Digest));

    /// <summary>Tags an image (<c>docker tag SOURCE TARGET</c>).</summary>
    public async Task TagAsync(string source, string target, CancellationToken cancellationToken = default)
    {
        var reference = ImageReference.Parse(target);
        if (reference.Digest is not null) throw new FormatException($"a tag cannot have a digest: {target}");
        string tagReference = $"{reference.Name}:{reference.Tag}";
        await _index.UpdateAsync(file =>
        {
            var record = FindRecord(file, source, out _) ?? throw new ImageNotFoundException(source);
            if (record.RepoTags.Contains(tagReference)) return 0;
            foreach (var other in file.Images) other.RepoTags.Remove(tagReference);
            record.RepoTags.Add(tagReference);
            record.LastTagTime = DateTimeOffset.UtcNow;
            return 0;
        }, cancellationToken);
    }

    /// <summary>
    /// Removes an image as <c>docker rmi</c> does: a tag of an image with others is untagged; the last tag, or the
    /// image's ID or digest, deletes the image (by ID, an image with several tags only with <paramref name="force"/>).
    /// Blobs no image uses any more are deleted.
    /// </summary>
    /// <exception cref="ImageNotFoundException">No image has that name or ID.</exception>
    /// <exception cref="ImageConflictException">The image has several tags (by ID, without force) or a container uses it.</exception>
    public async Task<IReadOnlyList<ImageDeleteResult>> RemoveAsync(string nameOrId, bool force = false, CancellationToken cancellationToken = default)
    {
        var results = await _index.UpdateAsync(file =>
        {
            var record = FindRecord(file, nameOrId, out var matched) ?? throw new ImageNotFoundException(nameOrId);
            var results = new List<ImageDeleteResult>();
            if (matched is { } tag && record.RepoTags.Count > 1)
            {
                record.RepoTags.Remove(tag);
                results.Add(new ImageDeleteResult(Familiar(tag), null));
                return results;
            }
            if (matched is null && record.RepoTags.Count > 1 && !force)
                throw new ImageConflictException($"unable to delete {Digests.Short(record.Id)} (must be forced): the image has several tags ({string.Join(", ", record.RepoTags.Select(Familiar))})");
            if (UsedBy?.Invoke(record.Id) is { } container && !force)
                throw new ImageConflictException($"unable to delete {Familiar(matched ?? record.Id)}: container {container} uses image {Digests.Short(record.Id)}");
            DeleteRecord(file, record, results);
            return results;
        }, cancellationToken);
        await CollectGarbageAsync(cancellationToken);
        return results;
    }

    /// <summary>Removes images with no tags (<paramref name="all"/>: every image no container uses), as <c>docker image prune</c>.</summary>
    public async Task<ImagePruneResult> PruneAsync(bool all = false, CancellationToken cancellationToken = default)
    {
        long before = BlobBytes();
        var results = await _index.UpdateAsync(file =>
        {
            var results = new List<ImageDeleteResult>();
            foreach (var record in file.Images.ToArray())
                if ((all || record.RepoTags.Count == 0) && UsedBy?.Invoke(record.Id) is null)
                    DeleteRecord(file, record, results);
            return results;
        }, cancellationToken);
        await CollectGarbageAsync(cancellationToken);
        _blobs.DeleteStalePartials();
        return new ImagePruneResult(results, Math.Max(0, before - BlobBytes()));
    }

    private static void DeleteRecord(ImageIndexFile file, ImageRecord record, List<ImageDeleteResult> results)
    {
        foreach (string tag in record.RepoTags) results.Add(new ImageDeleteResult(Familiar(tag), null));
        foreach (string digest in record.RepoDigests) results.Add(new ImageDeleteResult(Familiar(digest), null));
        results.Add(new ImageDeleteResult(null, record.Id));
        file.Images.Remove(record);
    }

    /// <summary>Deletes the blobs and layer records no image refers to.</summary>
    private Task CollectGarbageAsync(CancellationToken cancellationToken)
        => _index.UpdateAsync(file =>
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (Directory.Exists(_pullsDirectory))
            {
                foreach (string pull in Directory.EnumerateFiles(_pullsDirectory, "*.txt"))
                {
                    // A pull that is still going (one that died a day ago is not)
                    if (File.GetLastWriteTimeUtc(pull) < DateTime.UtcNow.AddDays(-1)) { File.Delete(pull); continue; }
                    try { used.UnionWith(File.ReadAllLines(pull)); }
                    catch (IOException) { }
                }
            }
            foreach (var record in file.Images)
            {
                used.Add(record.Id);
                used.Add(record.Manifest);
                used.UnionWith(record.Indexes);
                used.UnionWith(record.Layers);
            }
            foreach (string layer in file.Layers.Keys.Where(k => !used.Contains(k)).ToArray()) file.Layers.Remove(layer);
            // Under the lock, so that no pull records an image whose blobs this deletes
            foreach (string blob in _blobs.List().Where(b => !used.Contains(b)).ToArray()) _blobs.Delete(blob);
            return 0;
        }, cancellationToken);

    private long BlobBytes()
    {
        long total = 0;
        foreach (string digest in _blobs.List())
        {
            try { total += _blobs.GetSize(digest); }
            catch (IOException) { }
        }
        return total;
    }

    private static string Familiar(string reference)
        => ImageReference.TryParse(reference, out var parsed) ? parsed.FamiliarString : reference;

    /// <summary>The image a name or ID refers to; <paramref name="matchedTag"/> is the tag when it was found by one.</summary>
    private static ImageRecord? FindRecord(ImageIndexFile file, string nameOrId, out string? matchedTag)
    {
        matchedTag = null;
        if (string.IsNullOrEmpty(nameOrId)) return null;

        // An ID: sha256:HEX, or hexadecimal digits that begin exactly one image's ID
        string? hex = nameOrId.StartsWith(Digests.Sha256Prefix, StringComparison.Ordinal) ? nameOrId[7..]
            : nameOrId.Length <= 64 && !nameOrId.AsSpan().ContainsAnyExcept("0123456789abcdef") ? nameOrId : null;
        if (hex is { Length: > 0 })
        {
            var byId = file.Images.Where(r => r.Id.AsSpan(7).StartsWith(hex, StringComparison.Ordinal)).Take(2).ToArray();
            if (byId.Length == 1) return byId[0];
            if (byId.Length > 1) throw new ImageConflictException($"{nameOrId} is the beginning of several images' IDs");
            if (nameOrId.StartsWith(Digests.Sha256Prefix, StringComparison.Ordinal)) return null;
        }

        if (!ImageReference.TryParse(nameOrId, out var reference)) return null;
        if (reference.Digest is { } digest)
        {
            string byDigest = $"{reference.Name}@{digest}";
            return file.Images.Find(r => r.RepoDigests.Contains(byDigest))
                ?? file.Images.Find(r => r.Manifest == digest && r.RepoDigests.Any(d => d.StartsWith(reference.Name + "@", StringComparison.Ordinal)));
        }
        string tag = $"{reference.Name}:{reference.Tag}";
        var tagged = file.Images.Find(r => r.RepoTags.Contains(tag));
        if (tagged is not null) matchedTag = tag;
        return tagged;
    }
}
