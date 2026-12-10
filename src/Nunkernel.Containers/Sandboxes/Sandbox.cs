using System.Formats.Tar;
using System.Net;
using System.Reflection;
using System.Text;
using Nunkernel.Containers.Images;
using Nunkernel.Devices;
using Nunkernel.Networking;

namespace Nunkernel.Containers.Sandboxes;

/// <summary>How a sandbox's machine is made.</summary>
internal sealed record SandboxOptions
{
    /// <summary>The container's disk (made from the kernel's data disk template when missing).</summary>
    public required string DiskPath { get; init; }
    public long DiskSize { get; init; } = SandboxDefaults.DiskSize;
    public string? KernelPath { get; init; }
    public int MemoryMiB { get; init; } = SandboxDefaults.MemoryMiB;
    public int Cpus { get; init; } = 1;
    public bool Precompile { get; init; } = true;
    public bool GuestCpu { get; init; }
    public Action<KernelPrecompileProgress>? PrecompileProgress { get; init; }
    public Action<string>? Log { get; init; }

    /// <summary>The volumes' disks, attached after the container's (wdb, wdc, ...; made from the template when missing).</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];

    /// <summary>
    /// The erofs images of the image's layers, lowest first (<see cref="ImageService.GetLayerImagesAsync"/>), attached
    /// as one disk after the volumes' for the container's root; none: the root is unpacked on the container's disk.
    /// </summary>
    public IReadOnlyList<string> Layers { get; init; } = [];

    /// <summary>The machine network's transport (owned by the sandbox); default: this machine's sockets.</summary>
    public INetworkBackend? NetworkBackend { get; init; }
}

/// <summary>A mount in the container: tmpfs, a host directory or file (bind), or a volume (by its index in <see cref="SandboxOptions.Volumes"/>).</summary>
internal sealed record SandboxMount(ContainerMountType Type, string Target, bool ReadOnly, string? HostPath = null, int Volume = -1, string? TmpfsOptions = null);

internal static class SandboxDefaults
{
    /// <summary>A container's memory when it asks for none: images like PostgreSQL need more than a bare machine's 256 MiB.</summary>
    public const int MemoryMiB = 1024;

    /// <summary>A container's disk (sparse: it takes what is written).</summary>
    public const long DiskSize = 16L << 30;
}


/// <summary>
/// A container's Linux machine: the bundled kernel on its base root (<c>kw.root=base</c>), the container's disk at
/// <c>/data</c>, a user-mode network of its own, and the shell agent (<c>Agent/agent.sh</c>) that makes the
/// container's root at <c>/data/rootfs</c> (the image's layers under an overlay, or unpacked there) and runs the
/// container's processes in namespaces with that root.
/// </summary>
internal sealed class Sandbox : IAsyncDisposable
{
    private const string Busybox = "/bin/busybox";
    private const string AgentPath = "/run/kw-ctr/agent";
    private const string VolumeLabel = "kwvol";
    private static readonly Lazy<(string Agent, string Exec)> Scripts = new(() => (ReadScript("agent.sh"), ReadScript("exec.sh")));

    private readonly LinuxMachine _machine;
    private readonly NetStack _network;
    private readonly INetworkBackend? _backend;
    private readonly IBlockDevice[] _disks;
    private readonly (string Device, long[] Offsets)? _layers;
    private readonly List<PortForward> _forwards = [];
    private readonly List<UdpPortForward> _udpForwards = [];
    private readonly List<GuestMount> _mounts = [];

    private Sandbox(LinuxMachine machine, NetStack network, INetworkBackend? backend, IBlockDevice[] disks, (string, long[])? layers)
    {
        _machine = machine;
        _network = network;
        _backend = backend;
        _disks = disks;
        _layers = layers;
    }

    public LinuxMachine Machine => _machine;

    /// <summary>The container's main process, once started.</summary>
    public GuestProcess? Main { get; private set; }

    /// <summary>The guest PID of the container's init (PID 1 in its namespace), once started.</summary>
    public int? InitPid { get; private set; }

    /// <summary>The ports forwarded from the host, by container port.</summary>
    public IReadOnlyList<PortForward> Forwards => _forwards;

    /// <summary>Boots a sandbox and waits for its agent.</summary>
    public static async Task<Sandbox> BootAsync(SandboxOptions options, CancellationToken cancellationToken)
    {
        NetStack? network = null;
        var disks = new List<IBlockDevice>();
        LinuxMachine? machine = null;
        try
        {
            string kernel = options.KernelPath ?? LinuxMachine.FindKernel()
                ?? throw new FileNotFoundException("unkernel.wasm was not found: set NUNKERNEL_KERNEL, or run from the repository (kernel/unkernel.wasm)");
            if (!File.Exists(options.DiskPath)) DataDisk.Create(kernel, options.DiskPath, options.DiskSize);
            int maxVolumes = options.Layers.Count > 0 ? 14 : 15;
            if (options.Volumes.Count > maxVolumes)
                throw new ContainerException($"a container has at most {maxVolumes} volumes (a machine has 16 disks{(options.Layers.Count > 0 ? ", and its image's layers take one" : "")})");
            bool[] fresh = [.. options.Volumes.Select(v => !File.Exists(v))];
            for (int i = 0; i < fresh.Length; i++)
                if (fresh[i]) DataDisk.Create(kernel, options.Volumes[i], SandboxDefaults.DiskSize, VolumeLabel);

            network = new NetStack(new NetStackOptions { HostLoopback = true, Backend = options.NetworkBackend });
            foreach (string path in (string[])[options.DiskPath, .. options.Volumes]) disks.Add(new FileBlockDevice(path));
            (string, long[])? layers = null;
            if (options.Layers.Count > 0)
            {
                var layerDisk = new LayerDisk(options.Layers);
                disks.Add(layerDisk);
                layers = ($"/dev/wd{(char)('a' + disks.Count - 1)}", [.. layerDisk.Offsets]);
            }
            machine = LinuxMachine.Create(new LinuxMachineOptions
            {
                KernelPath = kernel,
                MemoryMiB = options.MemoryMiB,
                Cpus = options.Cpus,
                ExtraCommandLine = "kw.root=base",
                Disks = [.. disks],
                Network = network,
                Precompile = options.Precompile,
                PrecompilerOptions = new KernelPrecompilerOptions { Progress = options.PrecompileProgress },
                EnableGuestCpu = options.GuestCpu,
                ConsoleCaptureLimit = 64 * 1024,
                Log = options.Log,
            });
            var sandbox = new Sandbox(machine, network, options.NetworkBackend, [.. disks], layers);
            await machine.StartAsync(cancellationToken);
            await sandbox.InstallAgentAsync(cancellationToken);
            // The volumes' disks, mounted in the machine (the container's init binds them into its root)
            for (int i = 0; i < fresh.Length; i++)
                ThrowIfFailed(await sandbox.AgentAsync(["volume", $"/dev/wd{(char)('b' + i)}", i.ToString(), fresh[i] ? "1" : "0"], cancellationToken: cancellationToken),
                    $"mounting volume {Path.GetFileName(Path.GetDirectoryName(options.Volumes[i]))}");
            return sandbox;
        }
        catch
        {
            if (machine is not null) await machine.DisposeAsync();
            foreach (var disk in disks) disk.Dispose();
            network?.Dispose();
            options.NetworkBackend?.Dispose();
            throw;
        }
    }

    private async Task InstallAgentAsync(CancellationToken cancellationToken)
    {
        var (agent, exec) = Scripts.Value;
        var result = await _machine.ExecuteAsync(Busybox, ["sh", "-c", "mkdir -p /run/kw-ctr && cat > /run/kw-ctr/agent"],
            Root(Encoding.UTF8.GetBytes(agent), TimeSpan.FromMinutes(2)), cancellationToken);
        ThrowIfFailed(result, "installing the agent");
        result = await _machine.ExecuteAsync(Busybox, ["sh", "-c", "cat > /run/kw-ctr/exec.sh"], Root(Encoding.UTF8.GetBytes(exec)), cancellationToken);
        ThrowIfFailed(result, "installing the agent");
    }

    private static string ReadScript(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("agent/" + name)
            ?? throw new InvalidOperationException($"the agent's {name} is not in the assembly");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    private static GuestProcessOptions Root(ReadOnlyMemory<byte> input = default, TimeSpan? timeout = null)
        => new() { User = "root", WorkingDirectory = "/", StandardInput = input, Timeout = timeout ?? TimeSpan.FromSeconds(60) };

    private Task<GuestExecResult> AgentAsync(string[] args, ReadOnlyMemory<byte> input = default, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        => _machine.ExecuteAsync(Busybox, ["sh", AgentPath, .. args], Root(input, timeout), cancellationToken);

    private static void ThrowIfFailed(GuestExecResult result, string what)
    {
        if (result.ExitCode == 0) return;
        string detail = (result.StandardError.Trim() is { Length: > 0 } e ? e : result.StandardOutput.Trim());
        throw new ContainerException($"{what} failed ({(result.ExitCode is { } c ? $"exit code {c}" : $"signal {result.Status.Signal}")}){(detail.Length > 0 ? ": " + detail : "")}");
    }

    /// <summary>
    /// Writes the container's hosts, hostname and resolv.conf; its <paramref name="address"/> (on its primary network)
    /// is its hostname's in the hosts file, and the machine's too, on its loopback, so that the container can bind it.
    /// </summary>
    public async Task SetupAsync(string hostname, IReadOnlyList<string> extraHosts, string? address, CancellationToken cancellationToken)
    {
        string hosts = string.Concat(extraHosts.Select(h => h + "\n"));
        ThrowIfFailed(await AgentAsync(["setup", hostname, address ?? ""], Encoding.UTF8.GetBytes(hosts), cancellationToken), "setting the container up");
    }

    /// <summary>
    /// Makes the container's mounts: host directories over 9p (a file's directory, for a file), then the list the
    /// container's init mounts from (tmpfs, binds, volumes).
    /// </summary>
    public async Task MountAsync(IReadOnlyList<SandboxMount> mounts, CancellationToken cancellationToken)
    {
        var lines = new StringBuilder();
        for (int i = 0; i < mounts.Count; i++)
        {
            var mount = mounts[i];
            string options = mount.ReadOnly ? "ro" : "rw";
            switch (mount.Type)
            {
                case ContainerMountType.Tmpfs:
                    lines.Append($"tmpfs\t-\t{mount.Target}\t{(mount.TmpfsOptions is { Length: > 0 } o ? o : "rw,nosuid,nodev")}{(mount.ReadOnly ? ",ro" : "")}\n");
                    break;
                case ContainerMountType.Bind:
                    string host = Path.GetFullPath(mount.HostPath!);
                    bool file = File.Exists(host);
                    string guest = $"/run/kw-ctr/bind/{i}";
                    try { _mounts.Add(await _machine.MountAsync(file ? Path.GetDirectoryName(host)! : host, guest, mount.ReadOnly, cancellationToken)); }
                    catch (GuestMountException e) { throw new ContainerException($"mounting {host}: {e.Message}", e); }
                    lines.Append($"bind\t{(file ? guest + "/" + Path.GetFileName(host) : guest)}\t{mount.Target}\t{options}\n");
                    break;
                case ContainerMountType.Volume:
                    lines.Append($"volume\t/run/kw-ctr/vol/{mount.Volume}\t{mount.Target}\t{options}\n");
                    break;
            }
        }
        ThrowIfFailed(await AgentAsync(["mounts"], Encoding.UTF8.GetBytes(lines.ToString()), cancellationToken), "writing the container's mounts");
    }

    /// <summary>Extracts a tar into a directory of the container's root (the container not running: its root at <c>/data/rootfs</c>).</summary>
    public async Task ExtractAsync(string path, Stream tar, CancellationToken cancellationToken)
    {
        await using var process = await _machine.SpawnAsync(Busybox, ["sh", AgentPath, "extract", path], Root() with { Timeout = null }, cancellationToken);
        var stderr = new MemoryStream();
        var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
        var copyOut = process.StandardOutput.CopyToAsync(Stream.Null, cancellationToken);
        Exception? writeError = null;
        try
        {
            await using (process.StandardInput) await tar.CopyToAsync(process.StandardInput, 1 << 20, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            writeError = e;
        }
        var status = await process.Exited.WaitAsync(cancellationToken);
        await Task.WhenAll(copyErr, copyOut);
        if (status.ExitCode != 0) throw new ContainerException($"copying into {path}: {Encoding.UTF8.GetString(stderr.ToArray()).Trim()}");
        if (writeError is not null) throw new ContainerException($"copying into {path}: {writeError.Message}", writeError);
    }

    /// <summary>A path's tar from the container's root (not running), written to <paramref name="destination"/>.</summary>
    public async Task ArchiveAsync(string path, Stream destination, CancellationToken cancellationToken)
    {
        await using var process = await _machine.SpawnAsync(Busybox, ["sh", AgentPath, "archive", path], Root() with { Timeout = null }, cancellationToken);
        await process.StandardInput.DisposeAsync();
        var stderr = new MemoryStream();
        await Task.WhenAll(process.StandardOutput.CopyToAsync(destination, cancellationToken), process.StandardError.CopyToAsync(stderr, cancellationToken));
        var status = await process.Exited.WaitAsync(cancellationToken);
        if (status.ExitCode == 3 && stderr.Length == 0) throw new ContainerPathNotFoundException(path);
        if (status.ExitCode != 0) throw new ContainerException($"copying {path}: {Encoding.UTF8.GetString(stderr.ToArray()).Trim()}");
    }

    /// <summary>A path's stat line (<c>SIZE MODE-HEX MTIME</c>, then the link target) in the container's root (not running).</summary>
    public async Task<string> StatAsync(string path, CancellationToken cancellationToken)
    {
        var result = await AgentAsync(["stat", path], cancellationToken: cancellationToken);
        if (result.ExitCode != 0) throw new ContainerPathNotFoundException(path);
        return result.StandardOutput;
    }

    /// <summary>
    /// Makes the container's root: mounts the image's layers (<see cref="SandboxOptions.Layers"/>) under the overlay
    /// whose upper directory is on the container's disk, or unpacks them into the root on that disk, unless they were
    /// unpacked from this image before (as they were for the containers made before layers were shared).
    /// </summary>
    /// <returns>Whether the root was made now (not the disk's from before).</returns>
    public async Task<bool> PrepareRootAsync(ImageService images, ContainerImage image, CancellationToken cancellationToken)
    {
        var ready = await AgentAsync(["ready", image.Id], cancellationToken: cancellationToken);
        if (ready.ExitCode == 0) return false;
        if (_layers is var (device, offsets))
        {
            ThrowIfFailed(await AgentAsync(["layers", device, .. offsets.Select(o => o.ToString())], cancellationToken: cancellationToken), "mounting the image's layers");
            return ready.ExitCode != 4;
        }
        if (ready.ExitCode == 4) throw new ContainerException("the container's root is its image's layers, which its machine does not have");
        foreach (var layer in image.Layers)
        {
            // OCI whiteouts: what the layer removes from those below goes before it is unpacked, the whiteout files after
            var whiteouts = ReadWhiteouts(images, layer);
            if (whiteouts.Before.Length > 0)
                ThrowIfFailed(await AgentAsync(["whiteouts"], Encoding.UTF8.GetBytes(whiteouts.Before), cancellationToken, TimeSpan.FromMinutes(10)), "applying a layer's whiteouts");

            await using (var process = await _machine.SpawnAsync(Busybox, ["sh", AgentPath, "unpack"], Root(), cancellationToken))
            {
                var stderr = new MemoryStream();
                var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
                var copyOut = process.StandardOutput.CopyToAsync(Stream.Null, cancellationToken);
                Exception? writeError = null;
                try
                {
                    await using (var tar = images.OpenLayerTar(layer))
                    await using (process.StandardInput)
                        await tar.CopyToAsync(process.StandardInput, 1 << 20, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // tar may have ended early: its exit status and message say why
                    writeError = e;
                }
                var status = await process.Exited.WaitAsync(cancellationToken);
                await Task.WhenAll(copyErr, copyOut);
                if (status.ExitCode != 0)
                    throw new ContainerException($"unpacking layer {layer.Digest[7..19]} failed: {Encoding.UTF8.GetString(stderr.ToArray()).Trim()}");
                if (writeError is not null)
                    throw new ContainerException($"unpacking layer {layer.Digest[7..19]} failed: {writeError.Message}", writeError);
            }

            if (whiteouts.After.Length > 0)
                ThrowIfFailed(await AgentAsync(["whiteouts"], Encoding.UTF8.GetBytes(whiteouts.After), cancellationToken, TimeSpan.FromMinutes(10)), "removing a layer's whiteout files");
        }
        ThrowIfFailed(await AgentAsync(["mark", image.Id], cancellationToken: cancellationToken), "finishing the root");
        return true;
    }

    /// <summary>A layer's whiteouts as agent lines: <c>d PATH</c> and <c>o DIR</c> before it is unpacked, <c>r PATH</c> after.</summary>
    private static (string Before, string After) ReadWhiteouts(ImageService images, ImageLayer layer)
    {
        var before = new StringBuilder();
        var after = new StringBuilder();
        using var tar = images.OpenLayerTar(layer);
        using var reader = new TarReader(tar);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            string name = entry.Name;
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            name = name.TrimStart('/');
            int slash = name.TrimEnd('/').LastIndexOf('/');
            string dir = slash < 0 ? "" : name[..slash];
            string file = slash < 0 ? name : name[(slash + 1)..];
            if (!file.StartsWith(".wh.", StringComparison.Ordinal) || name.Contains('\n')) continue;
            if (file == ".wh..wh..opq") before.Append("o ").Append(dir.Length == 0 ? "." : dir).Append('\n');
            else if (!file.StartsWith(".wh..wh.", StringComparison.Ordinal))
                before.Append("d ").Append(dir.Length == 0 ? "" : dir + "/").Append(file[4..]).Append('\n');
            after.Append("r ").Append(name).Append('\n');
        }
        return (before.ToString(), after.ToString());
    }

    /// <summary>Forwards a host port to a port of the container (0 picks a free one).</summary>
    public PortForward Forward(int hostPort, int containerPort, IPAddress bindAddress)
    {
        var forward = _machine.ForwardPort(hostPort, containerPort, bindAddress);
        _forwards.Add(forward);
        return forward;
    }

    /// <summary>
    /// A UDP flow into the guest's <paramref name="port"/> from <paramref name="source"/> (another container's address
    /// on a network and its port, as the guest sees it); null when that flow is open already.
    /// </summary>
    public INetworkDatagramSocket? OpenInboundUdp(IPEndPoint source, int port, INetworkDatagramEvents events)
        => _network.OpenInboundUdp(source, port, events);

    /// <summary>Forwards a host UDP port to a UDP port of the container (0 picks a free one), through its machine's network stack.</summary>
    public UdpPortForward ForwardUdp(int hostPort, int containerPort, IPAddress bindAddress)
    {
        var forward = _machine.ForwardUdpPort(hostPort, containerPort, bindAddress);
        _udpForwards.Add(forward);
        return forward;
    }

    /// <summary>Starts the container's main process, on pipes or on a terminal of its own.</summary>
    public async Task<GuestProcess> StartAsync(string hostname, ExecSpec exec, GuestTerminal? terminal, CancellationToken cancellationToken)
    {
        if (Main is not null) throw new InvalidOperationException("the container's main process has started already");
        Main = await _machine.SpawnAsync(Busybox, ["sh", AgentPath, "start", hostname, .. exec.ToArguments()], Root() with { Timeout = null, Terminal = terminal }, cancellationToken);
        // Started once its init is in the container's root (after its mounts, and a new volume's copy-up), as
        // docker start returns once exec can run in it; not if it ended before
        var init = await AgentAsync(["init-pid", Main.Pid.ToString()], cancellationToken: cancellationToken, timeout: TimeSpan.FromMinutes(10));
        if (init.ExitCode == 0 && int.TryParse(init.StandardOutput.Trim(), out int pid)) InitPid = pid;
        return Main;
    }

    /// <summary>Starts another process in the running container (<c>docker exec</c>), on pipes or on a terminal of its own.</summary>
    public Task<GuestProcess> ExecAsync(ExecSpec exec, GuestTerminal? terminal, CancellationToken cancellationToken)
    {
        if (InitPid is not { } pid) throw new ContainerException("the container is not running");
        return _machine.SpawnAsync(Busybox, ["sh", AgentPath, "exec", pid.ToString(), .. exec.ToArguments()], Root() with { Timeout = null, Terminal = terminal }, cancellationToken);
    }

    /// <summary>Sends a signal to the container's init.</summary>
    public async Task SignalAsync(string signal, CancellationToken cancellationToken)
    {
        if (InitPid is not { } pid || Main is null || Main.Exited.IsCompleted) return;
        string name = signal.StartsWith("SIG", StringComparison.OrdinalIgnoreCase) ? signal[3..] : signal;
        GuestExecResult result;
        try
        {
            result = await AgentAsync(["signal", name.ToUpperInvariant(), pid.ToString()], cancellationToken: cancellationToken);
        }
        catch (Exception e) when (e is GuestProcessException or InvalidOperationException or ObjectDisposedException
            && (Main.Exited.IsCompleted || _machine.State != LinuxMachineState.Running))
        {
            return; // the signal ended it, and its machine was stopped before the agent's answer came
        }
        if (result.ExitCode != 0 && !Main.Exited.IsCompleted)
            throw new ContainerException($"sending SIG{name} failed: {result.StandardError.Trim()}");
    }

    /// <summary>Flushes the container's disk (before the machine is stopped, which does not shut the guest down).</summary>
    public async Task SyncAsync()
    {
        try
        {
            if (_machine.State == LinuxMachineState.Running)
                await _machine.ExecuteAsync(Busybox, ["sync"], Root(timeout: TimeSpan.FromSeconds(30)));
        }
        catch (Exception e) when (e is GuestProcessException or TimeoutException or InvalidOperationException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var forward in _forwards) forward.Dispose();
        _forwards.Clear();
        foreach (var forward in _udpForwards) forward.Dispose();
        _udpForwards.Clear();
        _mounts.Clear();
        await _machine.DisposeAsync();
        foreach (var disk in _disks) disk.Dispose();
        _network.Dispose();
        _backend?.Dispose();
    }
}

/// <summary>A process to run in a container: what the agent's exec.sh takes.</summary>
/// <param name="Command">The program and its arguments (the program looked up in the environment's PATH).</param>
/// <param name="Environment">The environment, exactly (<c>NAME=VALUE</c>).</param>
/// <param name="WorkingDirectory">The working directory.</param>
/// <param name="User">Docker's user: name, UID, name:group or UID:GID; empty for root.</param>
internal sealed record ExecSpec(IReadOnlyList<string> Command, IReadOnlyList<string> Environment, string WorkingDirectory, string User)
{
    public string[] ToArguments() => [WorkingDirectory, User, Environment.Count.ToString(), .. Environment, "--", .. Command];
}
