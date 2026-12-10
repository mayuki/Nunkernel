using System.Text.Json.Serialization;

namespace Nunkernel.Containers;

/// <summary>What a container is made from: an image and what to change of its config (Docker's <c>create</c>).</summary>
public sealed record ContainerSpec
{
    /// <summary>The image (name, tag, digest or ID); it must have been pulled.</summary>
    public required string Image { get; init; }

    /// <summary>The container's name (Docker's rules: letters, digits, <c>_ . -</c>); default: one made up.</summary>
    public string? Name { get; init; }

    /// <summary>The entrypoint instead of the image's (empty: none); when set, the image's command is not used either.</summary>
    public IReadOnlyList<string>? Entrypoint { get; init; }

    /// <summary>The command instead of the image's.</summary>
    public IReadOnlyList<string>? Command { get; init; }

    /// <summary>Environment variables, over the image's.</summary>
    public Dictionary<string, string> Environment { get; init; } = [];

    /// <summary>The working directory instead of the image's.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>The user instead of the image's: name, UID, name:group or UID:GID.</summary>
    public string? User { get; init; }

    /// <summary>The hostname; default: the first 12 digits of the container's ID.</summary>
    public string? Hostname { get; init; }

    /// <summary>Lines for <c>/etc/hosts</c> (<c>IP NAME</c>), besides localhost and the container's own name.</summary>
    public IReadOnlyList<string> ExtraHosts { get; init; } = [];

    /// <summary>Ports published on the host.</summary>
    public IReadOnlyList<PortBinding> Ports { get; init; } = [];

    /// <summary>Labels.</summary>
    public Dictionary<string, string> Labels { get; init; } = [];

    /// <summary>Keep the main process's standard input open (<c>-i</c>).</summary>
    public bool OpenStdin { get; init; }

    /// <summary>The signal <see cref="Container.StopAsync"/> sends first; default: the image's, else SIGTERM.</summary>
    public string? StopSignal { get; init; }

    /// <summary>How long a stop waits before SIGKILL; default 10 s.</summary>
    public TimeSpan? StopTimeout { get; init; }

    /// <summary>The machine's memory; default 1 GiB.</summary>
    public int? MemoryMiB { get; init; }

    /// <summary>The machine's CPUs (at most 16); default 1.</summary>
    public int? Cpus { get; init; }

    /// <summary>Run the guest's code on the host's own engine (<see cref="LinuxMachineOptions.EnableGuestCpu"/>); default: the engine's.</summary>
    public bool? GuestCpu { get; init; }

    /// <summary>Remove the container when its main process ends (<c>--rm</c>).</summary>
    public bool AutoRemove { get; init; }
}

/// <summary>A port of a container published on the host.</summary>
/// <param name="ContainerPort">The container's port.</param>
/// <param name="HostPort">The host's port; 0 picks a free one.</param>
/// <param name="HostIp">The host address to listen on; default: all (<c>0.0.0.0</c>, as Docker).</param>
/// <param name="Protocol">Only <c>tcp</c>.</param>
public sealed record PortBinding(int ContainerPort, int HostPort = 0, string? HostIp = null, string Protocol = "tcp");

/// <summary>A process to run in a running container (<c>docker exec</c>).</summary>
public sealed record ContainerExecOptions
{
    /// <summary>Environment variables, over the container's.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>The working directory; default: the container's.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>The user; default: the container's.</summary>
    public string? User { get; init; }
}

/// <summary>What a process run in a container printed and ended with.</summary>
public sealed record ContainerExecResult(int ExitCode, byte[] StandardOutputBytes, byte[] StandardErrorBytes)
{
    public string StandardOutput => System.Text.Encoding.UTF8.GetString(StandardOutputBytes);
    public string StandardError => System.Text.Encoding.UTF8.GetString(StandardErrorBytes);
}

/// <summary>Which of a container's streams output came on.</summary>
public enum ContainerStream
{
    StandardOutput = 1,
    StandardError = 2,
}

/// <summary>Output of a container's main process, as it comes.</summary>
public delegate void ContainerOutputHandler(ContainerStream stream, ReadOnlySpan<byte> data);

/// <summary>A line of a container's log.</summary>
public sealed record ContainerLogEntry(DateTimeOffset Time, ContainerStream Stream, string Text);

public enum ContainerStatus
{
    Created,
    Running,
    Exited,
}

/// <summary>A published port and where it is published.</summary>
public sealed record PublishedPort(
    [property: JsonPropertyName("containerPort")] int ContainerPort,
    [property: JsonPropertyName("protocol")] string Protocol,
    [property: JsonPropertyName("hostIp")] string HostIp,
    [property: JsonPropertyName("hostPort")] int HostPort);

/// <summary>What a process in a container ended with.</summary>
/// <param name="ExitCode">Its exit code, or 128 + the signal that killed it (as a shell and Docker say).</param>
/// <param name="Signal">The signal that killed it, if one did.</param>
public sealed record ContainerExitStatus(int ExitCode, string? Signal = null);

/// <summary>A container could not be made, started or reached as asked.</summary>
public sealed class ContainerException(string message, Exception? inner = null) : Exception(message, inner);
