using System.Text.Json.Serialization;

namespace Nunkernel.Containers;

/// <summary>A container as the store keeps it (<c>containers/ID/container.json</c>).</summary>
internal sealed class ContainerRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("created")] public DateTimeOffset Created { get; set; }
    [JsonPropertyName("image")] public string Image { get; set; } = "";
    [JsonPropertyName("imageId")] public string ImageId { get; set; } = "";
    [JsonPropertyName("config")] public ContainerConfigRecord Config { get; set; } = new();
    [JsonPropertyName("host")] public ContainerHostRecord Host { get; set; } = new();
    [JsonPropertyName("state")] public ContainerStateRecord State { get; set; } = new();
}

internal sealed class ContainerConfigRecord
{
    [JsonPropertyName("entrypoint")] public List<string> Entrypoint { get; set; } = [];
    [JsonPropertyName("cmd")] public List<string> Cmd { get; set; } = [];
    [JsonPropertyName("env")] public List<string> Env { get; set; } = [];
    [JsonPropertyName("workingDir")] public string WorkingDir { get; set; } = "/";
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("hostname")] public string Hostname { get; set; } = "";
    [JsonPropertyName("labels")] public Dictionary<string, string> Labels { get; set; } = [];
    [JsonPropertyName("exposedPorts")] public List<string> ExposedPorts { get; set; } = [];
    [JsonPropertyName("stopSignal")] public string StopSignal { get; set; } = "SIGTERM";
    [JsonPropertyName("stopTimeout")] public int StopTimeoutSeconds { get; set; } = 10;
    [JsonPropertyName("openStdin")] public bool OpenStdin { get; set; }
    [JsonPropertyName("tty")] public bool Tty { get; set; }

    /// <summary>The health check, the request's over the image's (null: none; <c>NONE</c> as given).</summary>
    [JsonPropertyName("healthCheck")] public ContainerHealthCheck? HealthCheck { get; set; }

    /// <summary>The image's shell for a <c>CMD-SHELL</c> health check (null: <c>/bin/sh -c</c>).</summary>
    [JsonPropertyName("shell")] public List<string>? Shell { get; set; }

    /// <summary>The main process's program and arguments: the entrypoint, then the command.</summary>
    [JsonIgnore] public IReadOnlyList<string> Args => [.. Entrypoint, .. Cmd];
}

internal sealed class ContainerHostRecord
{
    [JsonPropertyName("ports")] public List<PortBinding> Ports { get; set; } = [];
    [JsonPropertyName("extraHosts")] public List<string> ExtraHosts { get; set; } = [];
    [JsonPropertyName("memoryMiB")] public int MemoryMiB { get; set; }
    [JsonPropertyName("cpus")] public int Cpus { get; set; } = 1;
    [JsonPropertyName("guestCpu")] public bool GuestCpu { get; set; }
    [JsonPropertyName("autoRemove")] public bool AutoRemove { get; set; }
    [JsonPropertyName("mounts")] public List<MountRecord> Mounts { get; set; } = [];

    /// <summary>bridge, none, or the primary network's name.</summary>
    [JsonPropertyName("networkMode")] public string? NetworkMode { get; set; }

    /// <summary>The terminal's size when the main process starts (a container with a terminal).</summary>
    [JsonPropertyName("consoleSize")] public TerminalSize? ConsoleSize { get; set; }

    /// <summary>The restart policy (null: none).</summary>
    [JsonPropertyName("restartPolicy")] public ContainerRestartPolicy? RestartPolicy { get; set; }
}

internal sealed class MountRecord
{
    [JsonPropertyName("type")] public ContainerMountType Type { get; set; }

    /// <summary>The host path (bind) or the volume's name (volume).</summary>
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("readOnly")] public bool ReadOnly { get; set; }
    [JsonPropertyName("tmpfsOptions")] public string? TmpfsOptions { get; set; }

    /// <summary>An anonymous volume, made for this container.</summary>
    [JsonPropertyName("anonymous")] public bool Anonymous { get; set; }
}

internal sealed class ContainerStateRecord
{
    [JsonPropertyName("status")] public ContainerStatus Status { get; set; }
    [JsonPropertyName("exitCode")] public int ExitCode { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("startedAt")] public DateTimeOffset? StartedAt { get; set; }
    [JsonPropertyName("finishedAt")] public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>The restarts by its restart policy since it was last started by hand.</summary>
    [JsonPropertyName("restartCount")] public int RestartCount { get; set; }

    /// <summary>It was stopped (or killed) by hand since its last start: <c>unless-stopped</c> leaves it so.</summary>
    [JsonPropertyName("manuallyStopped")] public bool ManuallyStopped { get; set; }

    /// <summary>What its health checks found (kept after it stops, as Docker's).</summary>
    [JsonPropertyName("health")] public ContainerHealth? Health { get; set; }

    /// <summary>The host process that runs the container's machine, and when it started (so a reused PID is not taken for it).</summary>
    [JsonPropertyName("ownerPid")] public int? OwnerPid { get; set; }
    [JsonPropertyName("ownerStart")] public long? OwnerStart { get; set; }

    /// <summary>Where the ports are published while it runs.</summary>
    [JsonPropertyName("ports")] public List<PublishedPort> Ports { get; set; } = [];

    /// <summary>The control socket of the helper process that runs it, if one does.</summary>
    [JsonPropertyName("socket")] public string? Socket { get; set; }
}

/// <summary>The names of the containers, for finding them and keeping names unique (<c>containers/names.json</c>).</summary>
internal sealed class ContainerNamesFile
{
    [JsonPropertyName("names")] public Dictionary<string, string> Names { get; set; } = [];
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true,
    UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ContainerRecord))]
[JsonSerializable(typeof(ContainerNamesFile))]
internal sealed partial class ContainerJson : JsonSerializerContext;

/// <summary>A container's state and config at a moment.</summary>
public sealed class ContainerInfo
{
    internal ContainerInfo(ContainerRecord record, ContainerStatus status, string? error, IReadOnlyList<NetworkInfo> networks)
    {
        Id = record.Id;
        Name = record.Name;
        Created = record.Created;
        Image = record.Image;
        ImageId = record.ImageId;
        Entrypoint = [.. record.Config.Entrypoint];
        Command = [.. record.Config.Cmd];
        Environment = [.. record.Config.Env];
        WorkingDirectory = record.Config.WorkingDir;
        User = record.Config.User;
        Hostname = record.Config.Hostname;
        Labels = new Dictionary<string, string>(record.Config.Labels);
        ExposedPorts = [.. record.Config.ExposedPorts];
        StopSignal = record.Config.StopSignal;
        StopTimeout = TimeSpan.FromSeconds(record.Config.StopTimeoutSeconds);
        OpenStdin = record.Config.OpenStdin;
        Tty = record.Config.Tty;
        ConsoleSize = record.Host.ConsoleSize;
        PortBindings = [.. record.Host.Ports];
        MemoryMiB = record.Host.MemoryMiB;
        Cpus = record.Host.Cpus;
        AutoRemove = record.Host.AutoRemove;
        RestartPolicy = record.Host.RestartPolicy ?? ContainerRestartPolicy.No;
        HealthCheck = record.Config.HealthCheck;
        Health = record.Config.HealthCheck is { IsEnabled: true } ? record.State.Health : null;
        RestartCount = record.State.RestartCount;
        ManuallyStopped = record.State.ManuallyStopped;
        Mounts = [.. record.Host.Mounts.Select(m => new ContainerMount(m.Type, m.Source, m.Target, m.ReadOnly, m.TmpfsOptions))];
        Status = status;
        ExitCode = record.State.ExitCode;
        Error = error ?? record.State.Error;
        StartedAt = record.State.StartedAt;
        FinishedAt = record.State.FinishedAt;
        Ports = status == ContainerStatus.Running ? [.. record.State.Ports] : [];
        OwnerPid = status is ContainerStatus.Running or ContainerStatus.Restarting ? record.State.OwnerPid : null;
        NetworkMode = record.Host.NetworkMode ?? NetworkService.BridgeName;
        var joined = new List<ContainerNetwork>();
        foreach (var network in networks)
        {
            if (network.Endpoints.FirstOrDefault(e => e.ContainerId == record.Id) is not { } endpoint) continue;
            IReadOnlyList<string> dnsNames = network.Name == NetworkService.BridgeName ? [] : [record.Name, .. endpoint.Aliases.Where(a => a != record.Name), record.Id[..12]];
            joined.Add(new ContainerNetwork(network.Id, network.Name, endpoint.IPAddress, network.PrefixLength, network.Gateway, endpoint.Aliases, dnsNames));
        }
        // The primary network first
        Networks = [.. joined.OrderBy(n => n.Name == NetworkMode || n.NetworkId == NetworkMode ? 0 : 1)];
    }

    public string Id { get; }
    public string ShortId => Id[..12];
    public string Name { get; }
    public DateTimeOffset Created { get; }

    /// <summary>The image as it was given.</summary>
    public string Image { get; }
    public string ImageId { get; }
    public IReadOnlyList<string> Entrypoint { get; }
    public IReadOnlyList<string> Command { get; }

    /// <summary>The main process's program and arguments.</summary>
    public IReadOnlyList<string> Args => [.. Entrypoint, .. Command];
    public IReadOnlyList<string> Environment { get; }
    public string WorkingDirectory { get; }
    public string User { get; }
    public string Hostname { get; }
    public IReadOnlyDictionary<string, string> Labels { get; }
    public IReadOnlyList<string> ExposedPorts { get; }
    public string StopSignal { get; }
    public TimeSpan StopTimeout { get; }
    public bool OpenStdin { get; }

    /// <summary>The main process runs on a terminal (see <see cref="ContainerSpec.Tty"/>).</summary>
    public bool Tty { get; }

    /// <summary>The terminal's size when the main process starts, if one was given.</summary>
    public TerminalSize? ConsoleSize { get; }
    public IReadOnlyList<PortBinding> PortBindings { get; }
    public int MemoryMiB { get; }
    public int Cpus { get; }
    public bool AutoRemove { get; }

    /// <summary>When it is started again after its main process ends.</summary>
    public ContainerRestartPolicy RestartPolicy { get; }

    /// <summary>The restarts by its restart policy since it was last started by hand.</summary>
    public int RestartCount { get; }

    /// <summary>It was stopped or killed by hand since its last start.</summary>
    public bool ManuallyStopped { get; }

    /// <summary>Its health check (the request's over the image's), if it has one; <c>NONE</c> when it was turned off.</summary>
    public ContainerHealthCheck? HealthCheck { get; }

    /// <summary>What its health checks found, once it has started with one; null without one.</summary>
    public ContainerHealth? Health { get; }
    public IReadOnlyList<ContainerMount> Mounts { get; }
    public ContainerStatus Status { get; }

    /// <summary>The main process's exit code (128 + N for signal N), once it has exited.</summary>
    public int ExitCode { get; }
    public string? Error { get; }
    public DateTimeOffset? StartedAt { get; }
    public DateTimeOffset? FinishedAt { get; }

    /// <summary>Where its ports are published, while it runs.</summary>
    public IReadOnlyList<PublishedPort> Ports { get; }

    /// <summary>The host process that runs it, while it runs (or waits to restart it).</summary>
    public int? OwnerPid { get; }

    /// <summary><c>bridge</c>, <c>none</c>, or its primary network's name.</summary>
    public string NetworkMode { get; }

    /// <summary>The networks it is on, its primary one first.</summary>
    public IReadOnlyList<ContainerNetwork> Networks { get; }
}
