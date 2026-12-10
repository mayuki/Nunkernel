using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nunkernel.Containers.Images;

namespace Nunkernel.Containers.DockerApi;

/// <summary>
/// The shapes of Docker's JSON, made from the engine's objects: what the Engine API returns and what
/// <c>docker inspect</c> prints.
/// </summary>
public static class DockerShapes
{
    /// <summary>An image (<c>GET /images/{name}/json</c>, <c>docker image inspect</c>).</summary>
    public static JsonObject ImageInspect(ContainerImage image, ImageConfigFile config)
    {
        var result = new JsonObject
        {
            ["Id"] = image.Id,
            ["RepoTags"] = Strings(image.RepoTags.Select(Familiar)),
            ["RepoDigests"] = Strings(image.RepoDigests.Select(Familiar)),
            ["Parent"] = "",
            ["Comment"] = config.History?.LastOrDefault()?.Comment ?? "",
            ["Created"] = config.Created ?? "",
            ["DockerVersion"] = "",
            ["Author"] = config.Author ?? "",
            ["Config"] = config.Config is null ? null : JsonSerializer.SerializeToNode(config.Config, DockerShapesJson.Default.ContainerConfig),
            ["Architecture"] = config.Architecture,
        };
        if (config.Variant is { Length: > 0 } variant) result["Variant"] = variant;
        result["Os"] = config.Os;
        result["Size"] = image.Size;
        result["VirtualSize"] = image.Size;
        result["GraphDriver"] = new JsonObject { ["Data"] = null, ["Name"] = "nunkernel" };
        result["RootFS"] = new JsonObject
        {
            ["Type"] = "layers",
            ["Layers"] = Strings(image.Layers.Select(l => l.DiffId)),
        };
        result["Metadata"] = new JsonObject { ["LastTagTime"] = Time(image.LastTagTime) };
        return result;
    }

    /// <summary>An image in a list (<c>GET /images/json</c>).</summary>
    public static JsonObject ImageSummary(ContainerImage image, ImageConfigFile config, int containers) => new()
    {
        ["Id"] = image.Id,
        ["ParentId"] = "",
        ["RepoTags"] = Strings(image.RepoTags.Select(Familiar)),
        ["RepoDigests"] = Strings(image.RepoDigests.Select(Familiar)),
        ["Created"] = image.Created?.ToUnixTimeSeconds() ?? 0,
        ["Size"] = image.Size,
        ["VirtualSize"] = image.Size,
        ["SharedSize"] = -1,
        ["Labels"] = Map(config.Config?.Labels),
        ["Containers"] = containers,
    };

    /// <summary>A container (<c>GET /containers/{id}/json</c>, <c>docker container inspect</c>).</summary>
    public static JsonObject ContainerInspect(ContainerInfo c, ContainerEngine? engine = null)
    {
        bool running = c.Status == ContainerStatus.Running;
        bool restarting = c.Status == ContainerStatus.Restarting;
        var exposed = new JsonObject();
        foreach (string port in c.ExposedPorts) exposed[port] = new JsonObject();
        var bindings = new JsonObject();
        foreach (var group in c.PortBindings.GroupBy(p => $"{p.ContainerPort}/{p.Protocol}"))
            bindings[group.Key] = new JsonArray([.. group.Select(p => (JsonNode)new JsonObject
            {
                ["HostIp"] = p.HostIp ?? "",
                ["HostPort"] = p.HostPort == 0 ? "" : p.HostPort.ToString(CultureInfo.InvariantCulture),
            })]);
        var args = c.Args;
        var bridge = running ? c.Networks.FirstOrDefault(n => n.Name == NetworkService.BridgeName) : null;
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Created"] = Time(c.Created),
            ["Path"] = args.Count > 0 ? args[0] : "",
            ["Args"] = Strings(args.Skip(1)),
            ["State"] = new JsonObject
            {
                ["Status"] = State(c.Status),
                // Docker counts a restarting container as running
                ["Running"] = running || restarting,
                ["Paused"] = false,
                ["Restarting"] = restarting,
                ["OOMKilled"] = false,
                ["Dead"] = false,
                ["Pid"] = running ? c.OwnerPid ?? 0 : 0,
                ["ExitCode"] = c.ExitCode,
                ["Error"] = c.Error ?? "",
                ["StartedAt"] = Time(c.StartedAt),
                ["FinishedAt"] = Time(c.FinishedAt),
                ["Health"] = c.Health is { } health ? Health(health) : null,
            },
            ["Image"] = c.ImageId,
            ["ResolvConfPath"] = "",
            ["HostnamePath"] = "",
            ["HostsPath"] = "",
            ["LogPath"] = "",
            ["Name"] = "/" + c.Name,
            ["RestartCount"] = c.RestartCount,
            ["Driver"] = "nunkernel",
            ["Platform"] = "linux",
            ["MountLabel"] = "",
            ["ProcessLabel"] = "",
            ["AppArmorProfile"] = "",
            ["ExecIDs"] = null,
            ["HostConfig"] = new JsonObject
            {
                ["NetworkMode"] = c.NetworkMode,
                ["PortBindings"] = bindings,
                ["RestartPolicy"] = new JsonObject { ["Name"] = c.RestartPolicy.Name, ["MaximumRetryCount"] = c.RestartPolicy.MaximumRetryCount },
                ["AutoRemove"] = c.AutoRemove,
                ["ConsoleSize"] = new JsonArray(c.ConsoleSize?.Rows ?? 0, c.ConsoleSize?.Columns ?? 0),
                ["Memory"] = (long)c.MemoryMiB * 1024 * 1024,
                ["NanoCpus"] = (long)c.Cpus * 1_000_000_000,
                ["Privileged"] = false,
                ["Runtime"] = "nunkernel",
                ["Binds"] = Strings(c.Mounts.Where(m => m.Type == ContainerMountType.Bind).Select(m => $"{m.Source}:{m.Target}{(m.ReadOnly ? ":ro" : "")}")),
                ["Tmpfs"] = new JsonObject([.. c.Mounts.Where(m => m.Type == ContainerMountType.Tmpfs).Select(m => KeyValuePair.Create(m.Target, (JsonNode?)(m.TmpfsOptions ?? "")))]),
                ["LogConfig"] = new JsonObject { ["Type"] = "json-file", ["Config"] = new JsonObject() },
            },
            ["Mounts"] = MountsOf(c, engine),
            ["Config"] = new JsonObject
            {
                ["Hostname"] = c.Hostname,
                ["Domainname"] = "",
                ["User"] = c.User,
                ["AttachStdin"] = false,
                ["AttachStdout"] = true,
                ["AttachStderr"] = true,
                ["ExposedPorts"] = exposed.Count > 0 ? exposed : null,
                ["Tty"] = c.Tty,
                ["OpenStdin"] = c.OpenStdin,
                ["StdinOnce"] = false,
                ["Env"] = Strings(c.Environment),
                ["Cmd"] = c.Command.Count > 0 ? Strings(c.Command) : null,
                ["Image"] = Familiar(c.Image),
                ["Volumes"] = null,
                ["WorkingDir"] = c.WorkingDirectory,
                ["Entrypoint"] = c.Entrypoint.Count > 0 ? Strings(c.Entrypoint) : null,
                ["OnBuild"] = null,
                ["Labels"] = Map(c.Labels),
                ["StopSignal"] = c.StopSignal,
                ["StopTimeout"] = (int)c.StopTimeout.TotalSeconds,
                ["Healthcheck"] = c.HealthCheck is { } check ? Healthcheck(check) : null,
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Bridge"] = "",
                ["SandboxID"] = "",
                ["SandboxKey"] = "",
                ["Ports"] = running ? PortsOf(c) : new JsonObject(),
                ["HairpinMode"] = false,
                ["LinkLocalIPv6Address"] = "",
                ["LinkLocalIPv6PrefixLen"] = 0,
                ["SecondaryIPAddresses"] = null,
                ["SecondaryIPv6Addresses"] = null,
                // The default bridge's address, as Docker still gives it here
                ["EndpointID"] = bridge is null ? "" : EndpointId(bridge.NetworkId, c.Id),
                ["Gateway"] = bridge?.Gateway ?? "",
                ["GlobalIPv6Address"] = "",
                ["GlobalIPv6PrefixLen"] = 0,
                ["IPAddress"] = bridge?.IPAddress ?? "",
                ["IPPrefixLen"] = bridge?.PrefixLength ?? 0,
                ["IPv6Gateway"] = "",
                ["MacAddress"] = bridge is null ? "" : MacAddress(bridge.IPAddress),
                ["Networks"] = NetworksOf(c),
            },
        };
    }

    /// <summary>A container in a list (<c>GET /containers/json</c>).</summary>
    public static JsonObject ContainerSummary(ContainerInfo c, ContainerEngine? engine = null)
    {
        bool running = c.Status == ContainerStatus.Running;
        var ports = new JsonArray();
        foreach (string exposed in c.ExposedPorts)
        {
            string[] parts = exposed.Split('/');
            int port = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var published = running ? c.Ports.Where(p => p.ContainerPort == port && p.Protocol == parts[1]).ToList() : [];
            if (published.Count == 0) ports.Add(new JsonObject { ["PrivatePort"] = port, ["Type"] = parts[1] });
            foreach (var p in published)
                ports.Add(new JsonObject { ["IP"] = p.HostIp, ["PrivatePort"] = port, ["PublicPort"] = p.HostPort, ["Type"] = p.Protocol });
        }
        // The image as given, or its ID when the name now names another image (as Docker lists it)
        string image = engine?.Images.Find(c.Image)?.Id is { } id && id != c.ImageId ? c.ImageId : Familiar(c.Image);
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Names"] = new JsonArray("/" + c.Name),
            ["Image"] = image,
            ["ImageID"] = c.ImageId,
            ["Command"] = string.Join(' ', c.Args),
            ["Created"] = c.Created.ToUnixTimeSeconds(),
            ["Ports"] = ports,
            ["Labels"] = Map(c.Labels),
            ["State"] = State(c.Status),
            ["Status"] = StatusText(c),
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = c.NetworkMode },
            ["NetworkSettings"] = new JsonObject { ["Networks"] = NetworksOf(c) },
            ["Mounts"] = MountsOf(c, engine),
        };
    }

    /// <summary>A network (<c>GET /networks/{id}</c>, <c>docker network inspect</c>); with its running containers' endpoints for inspect.</summary>
    public static JsonObject NetworkInspect(NetworkInfo network, ContainerEngine engine, bool withContainers)
    {
        var containers = new JsonObject();
        if (withContainers)
            foreach (var endpoint in network.Endpoints)
                if (engine.Containers.Find(endpoint.ContainerId)?.Info is { Status: ContainerStatus.Running } c)
                    containers[c.Id] = new JsonObject
                    {
                        ["Name"] = c.Name,
                        ["EndpointID"] = EndpointId(network.Id, c.Id),
                        ["MacAddress"] = MacAddress(endpoint.IPAddress),
                        ["IPv4Address"] = $"{endpoint.IPAddress}/{network.PrefixLength}",
                        ["IPv6Address"] = "",
                    };
        return new JsonObject
        {
            ["Name"] = network.Name,
            ["Id"] = network.Id,
            ["Created"] = Time(network.Created),
            ["Scope"] = "local",
            ["Driver"] = network.Driver,
            ["EnableIPv4"] = true,
            ["EnableIPv6"] = false,
            ["IPAM"] = new JsonObject
            {
                ["Driver"] = "default",
                ["Options"] = null,
                ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = network.Subnet, ["Gateway"] = network.Gateway }),
            },
            ["Internal"] = network.Internal,
            ["Attachable"] = network.Attachable,
            ["Ingress"] = false,
            ["ConfigFrom"] = new JsonObject { ["Network"] = "" },
            ["ConfigOnly"] = false,
            ["Containers"] = containers,
            ["Options"] = Map(network.Options),
            ["Labels"] = Map(network.Labels),
        };
    }

    /// <summary>Docker's networks that are not networks of the store, <c>host</c> and <c>none</c>: (name, ID, driver).</summary>
    public static readonly (string Name, string Id, string Driver)[] PseudoNetworks =
    [
        ("host", HostNetworkId, "host"),
        ("none", NoneNetworkId, "null"),
    ];

    /// <summary><c>host</c> or <c>none</c>, as Docker shows them.</summary>
    public static JsonObject PseudoNetwork(string name, string id, string driver) => new()
    {
        ["Name"] = name,
        ["Id"] = id,
        ["Created"] = Time(DateTimeOffset.UnixEpoch),
        ["Scope"] = "local",
        ["Driver"] = driver,
        ["EnableIPv4"] = true,
        ["EnableIPv6"] = false,
        ["IPAM"] = new JsonObject { ["Driver"] = "default", ["Options"] = null, ["Config"] = new JsonArray() },
        ["Internal"] = false,
        ["Attachable"] = false,
        ["Ingress"] = false,
        ["ConfigFrom"] = new JsonObject { ["Network"] = "" },
        ["ConfigOnly"] = false,
        ["Containers"] = new JsonObject(),
        ["Options"] = new JsonObject(),
        ["Labels"] = new JsonObject(),
    };

    /// <summary>A volume (<c>GET /volumes/{name}</c>, <c>docker volume inspect</c>).</summary>
    public static JsonObject VolumeInspect(VolumeInfo v) => new()
    {
        ["CreatedAt"] = v.Created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        ["Driver"] = "local",
        ["Labels"] = v.Labels.Count > 0 ? Map(v.Labels) : null,
        ["Mountpoint"] = v.DiskPath,
        ["Name"] = v.Name,
        ["Options"] = null,
        ["Scope"] = "local",
    };

    /// <summary>Docker's container states (those of them a container here has).</summary>
    public static string State(ContainerStatus status) => status switch
    {
        ContainerStatus.Running => "running",
        ContainerStatus.Exited => "exited",
        ContainerStatus.Restarting => "restarting",
        _ => "created",
    };

    /// <summary>
    /// What <c>docker ps</c> says of a container's state: <c>Up 5 minutes (healthy)</c>, <c>Restarting (1) 2 seconds
    /// ago</c>, <c>Exited (0) 2 hours ago</c>, <c>Created</c>.
    /// </summary>
    public static string StatusText(ContainerInfo c) => c.Status switch
    {
        ContainerStatus.Running => $"Up {HumanDuration(DateTimeOffset.UtcNow - (c.StartedAt ?? c.Created))}{HealthText(c.Health)}",
        ContainerStatus.Restarting => $"Restarting ({c.ExitCode}) {HumanDuration(DateTimeOffset.UtcNow - (c.FinishedAt ?? c.Created))} ago",
        ContainerStatus.Exited => $"Exited ({c.ExitCode}) {HumanDuration(DateTimeOffset.UtcNow - (c.FinishedAt ?? c.Created))} ago",
        _ => "Created",
    };

    private static string HealthText(ContainerHealth? health) => health?.Status switch
    {
        ContainerHealthStatus.Starting => " (health: starting)",
        ContainerHealthStatus.Healthy => " (healthy)",
        ContainerHealthStatus.Unhealthy => " (unhealthy)",
        _ => "",
    };

    /// <summary>Docker's name of a health status: <c>starting</c>, <c>healthy</c>, <c>unhealthy</c>; <c>none</c> without a health check.</summary>
    public static string HealthStatus(ContainerHealth? health) => health?.Status switch
    {
        ContainerHealthStatus.Starting => "starting",
        ContainerHealthStatus.Healthy => "healthy",
        ContainerHealthStatus.Unhealthy => "unhealthy",
        _ => "none",
    };

    /// <summary><c>State.Health</c>.</summary>
    public static JsonObject Health(ContainerHealth health) => new()
    {
        ["Status"] = HealthStatus(health),
        ["FailingStreak"] = health.FailingStreak,
        ["Log"] = new JsonArray([.. health.Log.Select(p => (JsonNode)new JsonObject
        {
            ["Start"] = Time(p.Start),
            ["End"] = Time(p.End),
            ["ExitCode"] = p.ExitCode,
            ["Output"] = p.Output,
        })]),
    };

    /// <summary><c>Config.Healthcheck</c> (durations in nanoseconds; zero: Docker's default).</summary>
    public static JsonObject Healthcheck(ContainerHealthCheck check)
    {
        static long Nanos(TimeSpan? value) => (value ?? TimeSpan.Zero).Ticks * 100;
        var json = new JsonObject { ["Test"] = Strings(check.Test ?? []) };
        if (check.Interval is not null) json["Interval"] = Nanos(check.Interval);
        if (check.Timeout is not null) json["Timeout"] = Nanos(check.Timeout);
        if (check.StartPeriod is not null) json["StartPeriod"] = Nanos(check.StartPeriod);
        if (check.StartInterval is not null) json["StartInterval"] = Nanos(check.StartInterval);
        if (check.Retries is not null) json["Retries"] = check.Retries;
        return json;
    }

    /// <summary>A duration as Docker says it (Go's <c>units.HumanDuration</c>).</summary>
    public static string HumanDuration(TimeSpan span)
    {
        double seconds = span.TotalSeconds;
        int minutes = (int)span.TotalMinutes;
        int hours = (int)(span.TotalHours + 0.5);
        return seconds switch
        {
            < 1 => "Less than a second",
            < 2 => "1 second",
            < 60 => $"{(int)seconds} seconds",
            _ when minutes == 1 => "About a minute",
            _ when minutes < 60 => $"{minutes} minutes",
            _ when hours == 1 => "About an hour",
            _ when hours < 48 => $"{hours} hours",
            _ when hours < 24 * 7 * 2 => $"{hours / 24} days",
            _ when hours < 24 * 30 * 2 => $"{hours / 24 / 7} weeks",
            _ when hours < 24 * 365 * 2 => $"{hours / 24 / 30} months",
            _ => $"{hours / 24 / 365} years",
        };
    }

    /// <summary>A reference as Docker shows it (<c>redis:7</c> for <c>docker.io/library/redis:7</c>).</summary>
    public static string Familiar(string reference)
        => ImageReference.TryParse(reference, out var parsed) ? parsed.FamiliarString : reference;

    /// <summary>A time as Docker writes it (RFC 3339, UTC, nanoseconds); the zero time when there is none.</summary>
    public static string Time(DateTimeOffset? time)
        => time is { } t ? t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture) : "0001-01-01T00:00:00Z";

    /// <summary>The host as a container's machine reaches it (its NAT's gateway; <c>host-gateway</c>, <c>host.docker.internal</c>).</summary>
    internal const string Gateway = "10.0.2.2";

    private static JsonObject PortsOf(ContainerInfo c)
    {
        var ports = new JsonObject();
        foreach (string exposed in c.ExposedPorts) ports[exposed] = null;
        foreach (var group in c.Ports.GroupBy(p => $"{p.ContainerPort}/{p.Protocol}"))
            ports[group.Key] = new JsonArray([.. group.Select(p => (JsonNode)new JsonObject
            {
                ["HostIp"] = p.HostIp,
                ["HostPort"] = p.HostPort.ToString(CultureInfo.InvariantCulture),
            })]);
        return ports;
    }

    // The container's networks (Docker's EndpointSettings), their addresses while it runs, as Docker's endpoints are
    private static JsonObject NetworksOf(ContainerInfo c)
    {
        bool running = c.Status == ContainerStatus.Running;
        var networks = new JsonObject();
        if (c.NetworkMode == "none")
            networks["none"] = Endpoint(NoneNetworkId, "", "", "", 0, null, null);
        foreach (var n in c.Networks)
            networks[n.Name] = running
                ? Endpoint(n.NetworkId, EndpointId(n.NetworkId, c.Id), n.IPAddress, n.Gateway, n.PrefixLength, n.Aliases, n.DnsNames)
                : Endpoint(n.NetworkId, "", "", "", 0, n.Aliases, null);
        return networks;
    }

    private static JsonObject Endpoint(string networkId, string endpointId, string address, string gateway, int prefixLength, IReadOnlyList<string>? aliases, IReadOnlyList<string>? dnsNames) => new()
    {
        ["IPAMConfig"] = null,
        ["Links"] = null,
        ["Aliases"] = aliases is { Count: > 0 } ? Strings(aliases) : null,
        ["MacAddress"] = address.Length > 0 ? MacAddress(address) : "",
        ["DriverOpts"] = null,
        ["GwPriority"] = 0,
        ["NetworkID"] = networkId,
        ["EndpointID"] = endpointId,
        ["Gateway"] = gateway,
        ["IPAddress"] = address,
        ["IPPrefixLen"] = prefixLength,
        ["IPv6Gateway"] = "",
        ["GlobalIPv6Address"] = "",
        ["GlobalIPv6PrefixLen"] = 0,
        ["DNSNames"] = dnsNames is { Count: > 0 } ? Strings(dnsNames) : null,
    };

    /// <summary>A container's endpoint on a network: an ID made from both.</summary>
    internal static string EndpointId(string networkId, string containerId)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(networkId + "/" + containerId)));

    /// <summary>The MAC address Docker gives an address: 02:42 and its four bytes.</summary>
    internal static string MacAddress(string address)
        => "02:42:" + string.Join(':', System.Net.IPAddress.Parse(address).GetAddressBytes().Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

    /// <summary>The IDs of Docker's two networks that are not networks of the store: <c>host</c> and <c>none</c> (listed, never joined).</summary>
    public const string HostNetworkId = "eb42066038bc79690e56811cd908be27441bd7d8f5e6759a3e24d87057e0380f",
        NoneNetworkId = "df0d7e17014f6193cc3e55133163559f0fdae08c6dbb4947e73ca69a1ac96a40";

    private static JsonArray MountsOf(ContainerInfo c, ContainerEngine? engine) => new([.. c.Mounts.Select(m => (JsonNode)(m.Type switch
    {
        ContainerMountType.Volume => new JsonObject
        {
            ["Type"] = "volume",
            ["Name"] = m.Source,
            ["Source"] = engine?.Volumes.Find(m.Source ?? "")?.DiskPath ?? "",
            ["Destination"] = m.Target,
            ["Driver"] = "local",
            ["Mode"] = m.ReadOnly ? "ro" : "z",
            ["RW"] = !m.ReadOnly,
            ["Propagation"] = "",
        },
        ContainerMountType.Bind => new JsonObject
        {
            ["Type"] = "bind",
            ["Source"] = m.Source,
            ["Destination"] = m.Target,
            ["Mode"] = m.ReadOnly ? "ro" : "",
            ["RW"] = !m.ReadOnly,
            ["Propagation"] = "rprivate",
        },
        _ => new JsonObject
        {
            ["Type"] = "tmpfs",
            ["Source"] = "",
            ["Destination"] = m.Target,
            ["Mode"] = m.TmpfsOptions ?? "",
            ["RW"] = !m.ReadOnly,
            ["Propagation"] = "",
        },
    }))]);

    internal static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    internal static JsonObject Map(IEnumerable<KeyValuePair<string, string>>? values)
        => new([.. (values ?? []).Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))]);
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ContainerConfig))]
internal sealed partial class DockerShapesJson : JsonSerializerContext;
