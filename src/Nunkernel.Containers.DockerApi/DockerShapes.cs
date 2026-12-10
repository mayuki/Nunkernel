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
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Created"] = Time(c.Created),
            ["Path"] = args.Count > 0 ? args[0] : "",
            ["Args"] = Strings(args.Skip(1)),
            ["State"] = new JsonObject
            {
                ["Status"] = State(c.Status),
                ["Running"] = running,
                ["Paused"] = false,
                ["Restarting"] = false,
                ["OOMKilled"] = false,
                ["Dead"] = false,
                ["Pid"] = running ? c.OwnerPid ?? 0 : 0,
                ["ExitCode"] = c.ExitCode,
                ["Error"] = c.Error ?? "",
                ["StartedAt"] = Time(c.StartedAt),
                ["FinishedAt"] = Time(c.FinishedAt),
            },
            ["Image"] = c.ImageId,
            ["ResolvConfPath"] = "",
            ["HostnamePath"] = "",
            ["HostsPath"] = "",
            ["LogPath"] = "",
            ["Name"] = "/" + c.Name,
            ["RestartCount"] = 0,
            ["Driver"] = "nunkernel",
            ["Platform"] = "linux",
            ["MountLabel"] = "",
            ["ProcessLabel"] = "",
            ["AppArmorProfile"] = "",
            ["ExecIDs"] = null,
            ["HostConfig"] = new JsonObject
            {
                ["NetworkMode"] = "bridge",
                ["PortBindings"] = bindings,
                ["RestartPolicy"] = new JsonObject { ["Name"] = "no", ["MaximumRetryCount"] = 0 },
                ["AutoRemove"] = c.AutoRemove,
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
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Bridge"] = "",
                ["SandboxID"] = "",
                ["Ports"] = running ? PortsOf(c) : new JsonObject(),
                ["Gateway"] = running ? Gateway : "",
                ["IPAddress"] = running ? Address : "",
                ["IPPrefixLen"] = running ? 24 : 0,
                ["MacAddress"] = "",
                ["Networks"] = new JsonObject { ["bridge"] = BridgeEndpoint(running) },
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
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "bridge" },
            ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject { ["bridge"] = BridgeEndpoint(running) } },
            ["Mounts"] = MountsOf(c, engine),
        };
    }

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

    /// <summary>Docker's six container states.</summary>
    public static string State(ContainerStatus status) => status switch
    {
        ContainerStatus.Running => "running",
        ContainerStatus.Exited => "exited",
        _ => "created",
    };

    /// <summary>What <c>docker ps</c> says of a container's state: <c>Up 5 minutes</c>, <c>Exited (0) 2 hours ago</c>, <c>Created</c>.</summary>
    public static string StatusText(ContainerInfo c) => c.Status switch
    {
        ContainerStatus.Running => $"Up {HumanDuration(DateTimeOffset.UtcNow - (c.StartedAt ?? c.Created))}",
        ContainerStatus.Exited => $"Exited ({c.ExitCode}) {HumanDuration(DateTimeOffset.UtcNow - (c.FinishedAt ?? c.Created))} ago",
        _ => "Created",
    };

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

    // The machine's own network, as user-mode NAT gives it
    internal const string Address = "10.0.2.15", Gateway = "10.0.2.2";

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

    private static JsonObject BridgeEndpoint(bool running) => new()
    {
        ["IPAMConfig"] = null,
        ["Links"] = null,
        ["Aliases"] = null,
        ["NetworkID"] = BridgeNetworkId,
        ["EndpointID"] = "",
        ["Gateway"] = running ? Gateway : "",
        ["IPAddress"] = running ? Address : "",
        ["IPPrefixLen"] = running ? 24 : 0,
        ["IPv6Gateway"] = "",
        ["GlobalIPv6Address"] = "",
        ["GlobalIPv6PrefixLen"] = 0,
        ["MacAddress"] = "",
    };

    /// <summary>The ID of the default network, <c>bridge</c> (each machine's own NAT until networks come).</summary>
    public const string BridgeNetworkId = "6e756e6b65726e656c2062726964676520000000000000000000000000000001";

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
