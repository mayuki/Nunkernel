using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nunkernel.Containers.Sandboxes;
using Nunkernel.Containers.Store;

namespace Nunkernel.Containers;

/// <summary>A volume of the store.</summary>
/// <param name="Name">Its name (64 hexadecimal digits for an anonymous one).</param>
/// <param name="Created">When it was created.</param>
/// <param name="Labels">Its labels.</param>
/// <param name="Anonymous">Made for one container, without a name.</param>
/// <param name="DiskPath">Its disk image (an ext4 file system; made at its first use).</param>
public sealed record VolumeInfo(string Name, DateTimeOffset Created, IReadOnlyDictionary<string, string> Labels, bool Anonymous, string DiskPath)
{
    /// <summary>What its disk takes on the host (it is sparse), or null before its first use.</summary>
    public long? Size => File.Exists(DiskPath) ? DataDisk.AllocatedSize(DiskPath) : null;
}

/// <summary>No volume has that name.</summary>
public sealed class VolumeNotFoundException(string name) : Exception($"no such volume: {name}")
{
    public string Name { get; } = name;
}

/// <summary>A volume is in use by a container.</summary>
public sealed class VolumeInUseException(string message) : Exception(message);

/// <summary>
/// The volumes of an engine (<see cref="ContainerEngine.Volumes"/>): each an ext4 disk image of its own, attached to
/// the machine of the container that mounts it, so a volume is used by one running container at a time.
/// </summary>
public sealed partial class VolumeService
{
    private readonly string _directory;

    internal VolumeService(string storeDirectory) => _directory = Path.Combine(storeDirectory, "volumes");

    /// <summary>The containers that mount a volume (set by the engine).</summary>
    internal Func<string, IReadOnlyList<string>> UsedBy { get; set; } = _ => [];

    private string VolumeDirectory(string name) => Path.Combine(_directory, name);
    private StoreFile<VolumeRecord> RecordFile(string name) => new(Path.Combine(VolumeDirectory(name), "volume.json"), VolumeJson.Default.VolumeRecord);
    internal string DiskPath(string name) => Path.Combine(VolumeDirectory(name), "volume.img");
    internal string LockPath(string name) => Path.Combine(VolumeDirectory(name), "volume.lock");

    /// <summary>Creates a volume (its disk is made at its first use); an existing one of that name is returned as it is.</summary>
    public async Task<VolumeInfo> CreateAsync(string? name = null, IReadOnlyDictionary<string, string>? labels = null, CancellationToken cancellationToken = default)
        => await CreateAsync(name, labels, anonymous: name is null, cancellationToken);

    internal async Task<VolumeInfo> CreateAsync(string? name, IReadOnlyDictionary<string, string>? labels, bool anonymous, CancellationToken cancellationToken)
    {
        name ??= Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        if (!NamePattern().IsMatch(name))
            throw new FormatException($"invalid volume name \"{name}\": only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed");
        if (Find(name) is { } existing) return existing;
        Directory.CreateDirectory(VolumeDirectory(name));
        await RecordFile(name).UpdateAsync(r =>
        {
            if (r.Name.Length > 0) return 0;
            r.Name = name;
            r.Created = DateTimeOffset.UtcNow;
            r.Labels = labels is null ? [] : new Dictionary<string, string>(labels);
            r.Anonymous = anonymous;
            return 0;
        }, cancellationToken);
        return Get(name);
    }

    /// <summary>The volumes, newest first.</summary>
    public IReadOnlyList<VolumeInfo> List()
    {
        if (!Directory.Exists(_directory)) return [];
        return [.. Directory.EnumerateDirectories(_directory).Select(d => Find(Path.GetFileName(d))).OfType<VolumeInfo>().OrderByDescending(v => v.Created)];
    }

    public VolumeInfo? Find(string name)
    {
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || name is "." or "..") return null;
        string path = Path.Combine(VolumeDirectory(name), "volume.json");
        if (!File.Exists(path)) return null;
        VolumeRecord record;
        try { record = RecordFile(name).Read(); }
        catch (System.Text.Json.JsonException) { return null; }
        return record.Name.Length == 0 ? null : new VolumeInfo(record.Name, record.Created, record.Labels, record.Anonymous, DiskPath(name));
    }

    /// <exception cref="VolumeNotFoundException">No volume has that name.</exception>
    public VolumeInfo Get(string name) => Find(name) ?? throw new VolumeNotFoundException(name);

    /// <summary>The names of the containers (any state) that mount a volume.</summary>
    public IReadOnlyList<string> GetUsers(string name) => UsedBy(name);

    /// <summary>Removes a volume and its disk.</summary>
    /// <exception cref="VolumeInUseException">A container mounts it (Docker refuses that too, even with force).</exception>
    public Task RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        var volume = Get(name);
        if (UsedBy(volume.Name) is { Count: > 0 } users)
            throw new VolumeInUseException($"remove {name}: volume is in use - [{string.Join(", ", users)}]");
        Delete(volume.Name);
        return Task.CompletedTask;
    }

    internal void Delete(string name)
    {
        try
        {
            // A machine that has the disk holds its lock
            using (new FileStream(LockPath(name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        }
        catch (IOException)
        {
            throw new VolumeInUseException($"remove {name}: volume is in use by a running container");
        }
        Directory.Delete(VolumeDirectory(name), recursive: true);
    }

    /// <summary>Removes the volumes no container mounts: the anonymous ones, or with <paramref name="all"/> every one.</summary>
    /// <returns>The names removed and the bytes their disks took.</returns>
    public Task<(IReadOnlyList<string> Removed, long Reclaimed)> PruneAsync(bool all = false, Func<VolumeInfo, bool>? filter = null, CancellationToken cancellationToken = default)
    {
        var removed = new List<string>();
        long reclaimed = 0;
        foreach (var volume in List())
        {
            if (!all && !volume.Anonymous || filter?.Invoke(volume) == false || UsedBy(volume.Name).Count > 0) continue;
            long size = volume.Size ?? 0;
            try { Delete(volume.Name); }
            catch (Exception e) when (e is VolumeInUseException or IOException) { continue; }
            removed.Add(volume.Name);
            reclaimed += size;
        }
        return Task.FromResult<(IReadOnlyList<string>, long)>((removed, reclaimed));
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial Regex NamePattern();
}

internal sealed class VolumeRecord
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("created")] public DateTimeOffset Created { get; set; }
    [JsonPropertyName("labels")] public Dictionary<string, string> Labels { get; set; } = [];
    [JsonPropertyName("anonymous")] public bool Anonymous { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(VolumeRecord))]
internal sealed partial class VolumeJson : JsonSerializerContext;
