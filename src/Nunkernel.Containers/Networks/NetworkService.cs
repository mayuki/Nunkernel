using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nunkernel.Containers.Store;

namespace Nunkernel.Containers;

/// <summary>A container on a network: its address there, and the names other containers on it find it by besides its own.</summary>
public sealed record NetworkEndpoint(string ContainerId, string IPAddress, IReadOnlyList<string> Aliases);

/// <summary>A network of the store (Docker's user-defined bridge networks).</summary>
public sealed record NetworkInfo
{
    public required string Id { get; init; }
    public string ShortId => Id[..12];
    public required string Name { get; init; }
    public string Driver { get; init; } = "bridge";

    /// <summary>The subnet, in CIDR notation (<c>172.18.0.0/16</c>).</summary>
    public required string Subnet { get; init; }

    /// <summary>The gateway: TCP and UDP to it go to the host's loopback.</summary>
    public required string Gateway { get; init; }
    public DateTimeOffset Created { get; init; }
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>Its containers reach only each other (and the host through the gateway), not the outside.</summary>
    public bool Internal { get; init; }
    public bool Attachable { get; init; }
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<NetworkEndpoint> Endpoints { get; init; } = [];

    /// <summary>The subnet's prefix length.</summary>
    public int PrefixLength => int.Parse(Subnet[(Subnet.IndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>How a network is made.</summary>
public sealed record NetworkCreateOptions
{
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>The subnet (CIDR); default: the next free /16 of 172.18.0.0 to 172.31.0.0, then /20s of 192.168.0.0/16.</summary>
    public string? Subnet { get; init; }

    /// <summary>The gateway; default: the subnet's first address.</summary>
    public string? Gateway { get; init; }
    public bool Internal { get; init; }
    public bool Attachable { get; init; }
    public IReadOnlyDictionary<string, string>? Options { get; init; }
}

public sealed class NetworkNotFoundException(string nameOrId) : Exception($"network {nameOrId} not found")
{
    public string NameOrId { get; } = nameOrId;
}

/// <summary>A network name is taken, or a container is (or is not) on a network already.</summary>
public sealed class NetworkConflictException(string message) : Exception(message);

/// <summary>A network has running containers.</summary>
public sealed class NetworkInUseException(string message) : Exception(message);

/// <summary>An operation Docker's predefined networks do not allow (removing <c>bridge</c>, aliases on it).</summary>
public sealed class NetworkForbiddenException(string message) : Exception(message);

/// <summary>
/// The store's networks (<c>networks/networks.json</c>). A container on a network finds the others on it by name and
/// alias (user networks; <c>bridge</c> has no DNS), and reaches their ports at their addresses: its machine's network
/// resolves and connects them (see <see cref="ContainerNetworkBackend"/>). Docker's default network, <c>bridge</c>
/// (172.17.0.0/16), is one of them, made with the store: containers given no network are on it.
/// </summary>
public sealed partial class NetworkService
{
    /// <summary>Docker's default network.</summary>
    public const string BridgeName = "bridge";

    /// <summary>The names Docker keeps for its own networks.</summary>
    public static readonly IReadOnlyList<string> ReservedNames = [BridgeName, "host", "none", "default"];

    // The machines' own NAT (10.0.2.0/24) must not be a network's
    private static readonly (uint Net, uint Mask) MachineSubnet = (0x0A000200, 0xFFFFFF00);

    private readonly StoreFile<NetworkFile> _file;

    internal NetworkService(string storeDirectory)
    {
        _file = new StoreFile<NetworkFile>(Path.Combine(storeDirectory, "networks", "networks.json"), NetworkJson.Default.NetworkFile);
        if (!_file.Read().Networks.Any(n => n.Name == BridgeName))
            _file.UpdateAsync(file =>
            {
                if (!file.Networks.Any(n => n.Name == BridgeName))
                    file.Networks.Insert(0, new NetworkRecord
                    {
                        Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                        Name = BridgeName,
                        Subnet = "172.17.0.0/16",
                        Gateway = "172.17.0.1",
                        Created = DateTimeOffset.UtcNow,
                        Options = new()
                        {
                            ["com.docker.network.bridge.default_bridge"] = "true",
                            ["com.docker.network.bridge.enable_icc"] = "true",
                            ["com.docker.network.bridge.name"] = "nunkernel0",
                        },
                    });
                return 0;
            }).GetAwaiter().GetResult();
    }

    /// <summary>Docker's default network.</summary>
    public NetworkInfo Bridge => Get(BridgeName);

    /// <summary>Whether a container is running (set by the engine): networks with running containers are not removed.</summary>
    internal Func<string, bool> IsRunning { get; set; } = _ => false;

    /// <summary>The networks, oldest first.</summary>
    public IReadOnlyList<NetworkInfo> List() => [.. _file.Read().Networks.Select(ToInfo)];

    /// <summary>A network by name, ID or unique ID prefix.</summary>
    public NetworkInfo? Find(string nameOrId) => FindRecord(_file.Read(), nameOrId) is { } record ? ToInfo(record) : null;

    public NetworkInfo Get(string nameOrId) => Find(nameOrId) ?? throw new NetworkNotFoundException(nameOrId);

    /// <summary>The networks a container is on.</summary>
    public IReadOnlyList<NetworkInfo> ListFor(string containerId)
        => [.. _file.Read().Networks.Where(n => n.Endpoints.Any(e => e.ContainerId == containerId)).Select(ToInfo)];

    /// <summary>Makes a network.</summary>
    /// <exception cref="NetworkConflictException">The name is taken (or one of Docker's).</exception>
    public Task<NetworkInfo> CreateAsync(string name, NetworkCreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new NetworkCreateOptions();
        if (!NamePattern().IsMatch(name)) throw new FormatException($"invalid network name \"{name}\": only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed");
        if (ReservedNames.Contains(name)) throw new NetworkConflictException($"network with name {name} already exists");
        return _file.UpdateAsync(file =>
        {
            if (file.Networks.Any(n => n.Name == name)) throw new NetworkConflictException($"network with name {name} already exists");
            var (net, mask) = options.Subnet is { Length: > 0 } given ? ParseSubnet(given) : NextSubnet(file);
            if (Overlaps(net, mask, MachineSubnet.Net, MachineSubnet.Mask))
                throw new FormatException($"subnet {Format(net, mask)} overlaps the machines' own network, 10.0.2.0/24");
            foreach (var other in file.Networks)
            {
                var (otherNet, otherMask) = ParseSubnet(other.Subnet);
                if (Overlaps(net, mask, otherNet, otherMask))
                    throw new NetworkConflictException($"invalid pool request: Pool overlaps with other one on this address space ({other.Name}, {other.Subnet})");
            }
            uint gateway = options.Gateway is { Length: > 0 } g ? ToUInt(ParseAddress(g)) : net + 1;
            if ((gateway & mask) != net || gateway == net || gateway == (net | ~mask))
                throw new FormatException($"gateway {options.Gateway} is not an address of {Format(net, mask)}");
            var record = new NetworkRecord
            {
                Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                Name = name,
                Subnet = Format(net, mask),
                Gateway = ToAddress(gateway).ToString(),
                Created = DateTimeOffset.UtcNow,
                Labels = options.Labels is null ? [] : new Dictionary<string, string>(options.Labels),
                Internal = options.Internal,
                Attachable = options.Attachable,
                Options = options.Options is null ? [] : new Dictionary<string, string>(options.Options),
            };
            file.Networks.Add(record);
            return ToInfo(record);
        }, cancellationToken);
    }

    /// <summary>Removes a network; its stopped containers leave it.</summary>
    /// <exception cref="NetworkInUseException">A running container is on it.</exception>
    public Task RemoveAsync(string nameOrId, CancellationToken cancellationToken = default)
        => _file.UpdateAsync(file =>
        {
            var record = FindRecord(file, nameOrId) ?? throw new NetworkNotFoundException(nameOrId);
            if (record.Name == BridgeName) throw new NetworkForbiddenException($"{BridgeName} is a pre-defined network and cannot be removed");
            if (record.Endpoints.Any(e => IsRunning(e.ContainerId)))
                throw new NetworkInUseException($"error while removing network: network {record.Name} id {record.Id} has active endpoints");
            file.Networks.Remove(record);
            return 0;
        }, cancellationToken);

    /// <summary>Removes the networks no container is on (and that <paramref name="filter"/> accepts).</summary>
    /// <returns>The names of the networks removed.</returns>
    public Task<IReadOnlyList<string>> PruneAsync(Func<NetworkInfo, bool>? filter = null, CancellationToken cancellationToken = default)
        => _file.UpdateAsync<IReadOnlyList<string>>(file =>
        {
            var removed = file.Networks.Where(n => n.Name != BridgeName && n.Endpoints.Count == 0 && filter?.Invoke(ToInfo(n)) != false).ToList();
            foreach (var record in removed) file.Networks.Remove(record);
            return [.. removed.Select(n => n.Name)];
        }, cancellationToken);

    /// <summary>Puts a container on a network, at the given address or the first free one.</summary>
    /// <exception cref="NetworkConflictException">It is on the network already, or the address is taken.</exception>
    public Task<NetworkEndpoint> ConnectAsync(string nameOrId, string containerId, IReadOnlyList<string>? aliases = null, string? address = null, CancellationToken cancellationToken = default)
        => _file.UpdateAsync(file =>
        {
            var record = FindRecord(file, nameOrId) ?? throw new NetworkNotFoundException(nameOrId);
            if (record.Endpoints.Any(e => e.ContainerId == containerId))
                throw new NetworkConflictException($"endpoint with name {containerId[..12]} already exists in network {record.Name}");
            if (record.Name == BridgeName && aliases is { Count: > 0 })
                throw new NetworkForbiddenException("network-scoped alias is supported only for containers in user defined networks");
            var (net, mask) = ParseSubnet(record.Subnet);
            var used = record.Endpoints.Select(e => ToUInt(IPAddress.Parse(e.IPAddress))).Append(ToUInt(IPAddress.Parse(record.Gateway))).ToHashSet();
            uint ip;
            if (address is { Length: > 0 })
            {
                ip = ToUInt(ParseAddress(address));
                if ((ip & mask) != net || ip == net || ip == (net | ~mask)) throw new FormatException($"address {address} is not in {record.Subnet}");
                if (used.Contains(ip)) throw new NetworkConflictException($"Address already in use: {address}");
            }
            else
            {
                ip = net + 1;
                while (used.Contains(ip)) ip++;
                if (ip >= (net | ~mask)) throw new NetworkConflictException($"no free address left in {record.Subnet}");
            }
            var endpoint = new EndpointRecord { ContainerId = containerId, IPAddress = ToAddress(ip).ToString(), Aliases = [.. (aliases ?? []).Distinct()] };
            record.Endpoints.Add(endpoint);
            return new NetworkEndpoint(endpoint.ContainerId, endpoint.IPAddress, endpoint.Aliases);
        }, cancellationToken);

    /// <summary>Takes a container off a network.</summary>
    public Task DisconnectAsync(string nameOrId, string containerId, CancellationToken cancellationToken = default)
        => _file.UpdateAsync(file =>
        {
            var record = FindRecord(file, nameOrId) ?? throw new NetworkNotFoundException(nameOrId);
            if (record.Endpoints.RemoveAll(e => e.ContainerId == containerId) == 0)
                throw new NetworkConflictException($"container {containerId[..12]} is not connected to network {record.Name}");
            return 0;
        }, cancellationToken);

    /// <summary>Takes a removed container off every network.</summary>
    internal Task RemoveContainerAsync(string containerId)
    {
        if (!_file.Read().Networks.Any(n => n.Endpoints.Any(e => e.ContainerId == containerId))) return Task.CompletedTask;
        return _file.UpdateAsync(file =>
        {
            foreach (var network in file.Networks) network.Endpoints.RemoveAll(e => e.ContainerId == containerId);
            return 0;
        });
    }

    private static NetworkRecord? FindRecord(NetworkFile file, string nameOrId)
    {
        if (nameOrId.Length == 0) return null;
        return file.Networks.FirstOrDefault(n => n.Id == nameOrId)
            ?? file.Networks.FirstOrDefault(n => n.Name == nameOrId)
            ?? (file.Networks.Where(n => n.Id.StartsWith(nameOrId, StringComparison.Ordinal)).ToList() is [var only] ? only : null);
    }

    private static NetworkInfo ToInfo(NetworkRecord r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        Driver = r.Driver,
        Subnet = r.Subnet,
        Gateway = r.Gateway,
        Created = r.Created,
        Labels = new Dictionary<string, string>(r.Labels),
        Internal = r.Internal,
        Attachable = r.Attachable,
        Options = new Dictionary<string, string>(r.Options),
        Endpoints = [.. r.Endpoints.Select(e => new NetworkEndpoint(e.ContainerId, e.IPAddress, [.. e.Aliases]))],
    };

    // The next /16 of 172.18-31, then /20s of 192.168.0.0/16, that no network has
    private static (uint Net, uint Mask) NextSubnet(NetworkFile file)
    {
        var taken = file.Networks.Select(n => ParseSubnet(n.Subnet)).ToList();
        IEnumerable<(uint, uint)> Candidates()
        {
            for (uint b = 18; b <= 31; b++) yield return ((172u << 24) | (b << 16), 0xFFFF0000);
            for (uint c = 0; c < 256; c += 16) yield return ((192u << 24) | (168u << 16) | (c << 8), 0xFFFFF000);
        }
        foreach (var (net, mask) in Candidates())
            if (!taken.Any(t => Overlaps(net, mask, t.Net, t.Mask))) return (net, mask);
        throw new NetworkConflictException("could not find an available, non-overlapping IPv4 address pool among the defaults to assign to the network");
    }

    internal static (uint Net, uint Mask) ParseSubnet(string cidr)
    {
        int slash = cidr.IndexOf('/');
        if (slash < 0 || !int.TryParse(cidr.AsSpan(slash + 1), out int prefix) || prefix is < 8 or > 30)
            throw new FormatException($"invalid subnet {cidr}: an IPv4 CIDR with a prefix of 8 to 30");
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return (ToUInt(ParseAddress(cidr[..slash])) & mask, mask);
    }

    private static IPAddress ParseAddress(string text)
        => IPAddress.TryParse(text, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? address
            : throw new FormatException($"invalid IPv4 address {text}");

    private static bool Overlaps(uint net1, uint mask1, uint net2, uint mask2)
    {
        uint mask = mask1 & mask2;
        return (net1 & mask) == (net2 & mask);
    }

    internal static uint ToUInt(IPAddress address) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static IPAddress ToAddress(uint value)
    {
        byte[] bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }

    private static string Format(uint net, uint mask) => $"{ToAddress(net)}/{System.Numerics.BitOperations.PopCount(mask)}";

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial Regex NamePattern();
}

internal sealed class NetworkFile
{
    [JsonPropertyName("networks")] public List<NetworkRecord> Networks { get; set; } = [];
}

internal sealed class NetworkRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("driver")] public string Driver { get; set; } = "bridge";
    [JsonPropertyName("subnet")] public string Subnet { get; set; } = "";
    [JsonPropertyName("gateway")] public string Gateway { get; set; } = "";
    [JsonPropertyName("created")] public DateTimeOffset Created { get; set; }
    [JsonPropertyName("labels")] public Dictionary<string, string> Labels { get; set; } = [];
    [JsonPropertyName("internal")] public bool Internal { get; set; }
    [JsonPropertyName("attachable")] public bool Attachable { get; set; }
    [JsonPropertyName("options")] public Dictionary<string, string> Options { get; set; } = [];
    [JsonPropertyName("endpoints")] public List<EndpointRecord> Endpoints { get; set; } = [];
}

internal sealed class EndpointRecord
{
    [JsonPropertyName("containerId")] public string ContainerId { get; set; } = "";
    [JsonPropertyName("ipAddress")] public string IPAddress { get; set; } = "";
    [JsonPropertyName("aliases")] public List<string> Aliases { get; set; } = [];
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(NetworkFile))]
internal sealed partial class NetworkJson : JsonSerializerContext;
