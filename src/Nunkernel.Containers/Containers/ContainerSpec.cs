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

    /// <summary>Ports the container says it listens on (<c>8080/tcp</c>), besides the image's and the published ones.</summary>
    public IReadOnlyList<string> ExposedPorts { get; init; } = [];

    /// <summary>Volumes, host directories (or files) and tmpfs mounts.</summary>
    public IReadOnlyList<ContainerMount> Mounts { get; init; } = [];

    /// <summary>Labels.</summary>
    public Dictionary<string, string> Labels { get; init; } = [];

    /// <summary>Keep the main process's standard input open (<c>-i</c>).</summary>
    public bool OpenStdin { get; init; }

    /// <summary>
    /// Run the main process on a pseudo-terminal (<c>-t</c>): what it writes to stdout and stderr is one stream
    /// (<see cref="ContainerStream.StandardOutput"/>), its input goes through the terminal (Ctrl-C is SIGINT for its
    /// foreground process group), its environment has <c>TERM=xterm</c> unless it sets TERM, and
    /// <see cref="Container.ResizeAsync"/> changes the terminal's size. Closing its standard input does not end its
    /// input (a terminal has none).
    /// </summary>
    public bool Tty { get; init; }

    /// <summary>The size of the main process's terminal when it starts (<see cref="Tty"/>); default 80 by 24.</summary>
    public TerminalSize? ConsoleSize { get; init; }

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

    /// <summary>Remove the container when its main process ends (<c>--rm</c>; not with a <see cref="RestartPolicy"/>).</summary>
    public bool AutoRemove { get; init; }

    /// <summary>When the container is started again after its main process ends; default never.</summary>
    public ContainerRestartPolicy? RestartPolicy { get; init; }

    /// <summary>
    /// The health check, over the image's (fields left null are the image's); <see cref="ContainerHealthCheck.None"/>
    /// for none; default: the image's.
    /// </summary>
    public ContainerHealthCheck? HealthCheck { get; init; }

    /// <summary>
    /// The network mode: null or <c>bridge</c> (Docker's default network), <c>none</c> (no network), or a network's name
    /// or ID, its primary network. Null with <see cref="Networks"/> given: the first of them is.
    /// </summary>
    public string? NetworkMode { get; init; }

    /// <summary>The networks it joins (at create), with the aliases other containers on each find it by.</summary>
    public IReadOnlyList<ContainerNetworkAttachment> Networks { get; init; } = [];
}

/// <summary>A network a container joins: its name or ID, the container's aliases on it, and its address there (default: the next free one).</summary>
public sealed record ContainerNetworkAttachment(string Network, IReadOnlyList<string>? Aliases = null, string? IPAddress = null);

/// <summary>A network a container is on, as inspect shows it.</summary>
/// <param name="DnsNames">The names it is found by on the network (none on <c>bridge</c>, which has no DNS).</param>
public sealed record ContainerNetwork(string NetworkId, string Name, string IPAddress, int PrefixLength, string Gateway, IReadOnlyList<string> Aliases, IReadOnlyList<string> DnsNames);

/// <summary>What a <see cref="ContainerMount"/> mounts.</summary>
public enum ContainerMountType
{
    /// <summary>A host directory or file (over 9P).</summary>
    Bind,

    /// <summary>A volume of the store (an ext4 disk of its own; one running container at a time).</summary>
    Volume,

    /// <summary>A tmpfs.</summary>
    Tmpfs,
}

/// <summary>A mount in a container.</summary>
/// <param name="Type">What is mounted.</param>
/// <param name="Source">The host path (bind), the volume's name (volume; null for a new anonymous volume), or null (tmpfs).</param>
/// <param name="Target">Where, in the container (an absolute path).</param>
/// <param name="ReadOnly">Read-only.</param>
/// <param name="TmpfsOptions">A tmpfs's mount options (<c>size=64m,mode=1777</c>).</param>
public sealed record ContainerMount(ContainerMountType Type, string? Source, string Target, bool ReadOnly = false, string? TmpfsOptions = null)
{
    /// <summary>A host directory or file (it must exist).</summary>
    public static ContainerMount Bind(string hostPath, string target, bool readOnly = false) => new(ContainerMountType.Bind, hostPath, target, readOnly);

    /// <summary>A volume (created when missing; null: a new anonymous one, removed with the container when asked to).</summary>
    public static ContainerMount Volume(string? name, string target, bool readOnly = false) => new(ContainerMountType.Volume, name, target, readOnly);

    /// <summary>A tmpfs.</summary>
    public static ContainerMount Tmpfs(string target, string? options = null) => new(ContainerMountType.Tmpfs, null, target, TmpfsOptions: options);
}

/// <summary>A path in a container, as <c>docker cp</c> sees it.</summary>
/// <param name="Name">Its last element.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Mode">Its Unix mode, type bits included (<c>S_IFDIR</c> 0x4000, <c>S_IFLNK</c> 0xA000, ...).</param>
/// <param name="Modified">When it was last modified.</param>
/// <param name="LinkTarget">Where it points, if it is a symbolic link.</param>
public sealed record ContainerPathStat(string Name, long Size, int Mode, DateTimeOffset Modified, string? LinkTarget)
{
    public bool IsDirectory => (Mode & 0xF000) == 0x4000;
}

/// <summary>A path is not in a container.</summary>
public sealed class ContainerPathNotFoundException(string path) : Exception($"no such file or directory in the container: {path}")
{
    public string Path { get; } = path;
}

/// <summary>A port of a container published on the host.</summary>
/// <param name="ContainerPort">The container's port.</param>
/// <param name="HostPort">The host's port; 0 picks a free one.</param>
/// <param name="HostIp">The host address to listen on; default: all (<c>0.0.0.0</c>, as Docker).</param>
/// <param name="Protocol"><c>tcp</c> or <c>udp</c> (datagrams reach the container from its network's gateway).</param>
public sealed record PortBinding(int ContainerPort, int HostPort = 0, string? HostIp = null, string Protocol = "tcp");

/// <summary>The size of a terminal, in characters.</summary>
public sealed record TerminalSize(int Columns, int Rows)
{
    /// <summary>A terminal's size when none is given.</summary>
    public static TerminalSize Default { get; } = new(80, 24);

    internal TerminalSize Validate(string what)
        => Columns is >= 1 and <= 0xFFFF && Rows is >= 1 and <= 0xFFFF ? this : throw new FormatException($"invalid {what}: {Columns}x{Rows}");
}

/// <summary>A process to run in a running container (<c>docker exec</c>).</summary>
public sealed record ContainerExecOptions
{
    /// <summary>Environment variables, over the container's.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>The working directory; default: the container's.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>The user; default: the container's.</summary>
    public string? User { get; init; }

    /// <summary>
    /// Run it on a pseudo-terminal (<c>docker exec -t</c>): its stdout and stderr are one stream (on
    /// <see cref="ContainerProcess.StandardOutput"/>), <c>TERM=xterm</c> unless the environment sets TERM, and
    /// <see cref="ContainerProcess.ResizeAsync"/> changes the size.
    /// </summary>
    public bool Tty { get; init; }

    /// <summary>The terminal's size when it starts (<see cref="Tty"/>); default 80 by 24.</summary>
    public TerminalSize? ConsoleSize { get; init; }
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

    /// <summary>Its main process ended and its restart policy starts it again (after a delay).</summary>
    Restarting,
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
