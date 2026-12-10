using System.Formats.Tar;
using System.Net;
using System.Reflection;
using System.Text;
using Nunkernel.Containers.Images;
using Nunkernel.Devices;
using Nunkernel.Host;
using Nunkernel.Networking;
using Nunkernel.Runtime.Wasm;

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
}

internal static class SandboxDefaults
{
    /// <summary>A container's memory when it asks for none: images like PostgreSQL need more than a bare machine's 256 MiB.</summary>
    public const int MemoryMiB = 1024;

    /// <summary>A container's disk (sparse: it takes what is written).</summary>
    public const long DiskSize = 16L << 30;
}


/// <summary>
/// A container's Linux machine: the bundled kernel on its base root (<c>kw.root=base</c>), the container's disk at
/// <c>/data</c>, a user-mode network of its own, and the shell agent (<c>Agent/agent.sh</c>) that unpacks the image's
/// layers into <c>/data/rootfs</c> and runs the container's processes in namespaces with that root.
/// </summary>
internal sealed class Sandbox : IAsyncDisposable
{
    private const string Busybox = "/bin/busybox";
    private const string AgentPath = "/run/kw-ctr/agent";
    private static readonly Lazy<(string Agent, string Exec)> Scripts = new(() => (ReadScript("agent.sh"), ReadScript("exec.sh")));
    private static readonly Lock TemplateLock = new();
    private static readonly Dictionary<string, byte[]> Templates = [];

    private readonly LinuxMachine _machine;
    private readonly NetStack _network;
    private readonly FileBlockDevice _disk;
    private readonly List<PortForward> _forwards = [];

    private Sandbox(LinuxMachine machine, NetStack network, FileBlockDevice disk)
    {
        _machine = machine;
        _network = network;
        _disk = disk;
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
        string kernel = options.KernelPath ?? LinuxMachine.FindKernel()
            ?? throw new FileNotFoundException("unkernel.wasm was not found: set NUNKERNEL_KERNEL, or run from the repository (kernel/unkernel.wasm)");
        if (!File.Exists(options.DiskPath)) CreateDisk(kernel, options.DiskPath, options.DiskSize);

        var network = new NetStack(new NetStackOptions { HostLoopback = true });
        FileBlockDevice? disk = null;
        LinuxMachine? machine = null;
        try
        {
            disk = new FileBlockDevice(options.DiskPath);
            machine = LinuxMachine.Create(new LinuxMachineOptions
            {
                KernelPath = kernel,
                MemoryMiB = options.MemoryMiB,
                Cpus = options.Cpus,
                ExtraCommandLine = "kw.root=base",
                Disks = [disk],
                Network = network,
                Precompile = options.Precompile,
                PrecompilerOptions = new KernelPrecompilerOptions { Progress = options.PrecompileProgress },
                EnableGuestCpu = options.GuestCpu,
                ConsoleCaptureLimit = 64 * 1024,
                Log = options.Log,
            });
            var sandbox = new Sandbox(machine, network, disk);
            await machine.StartAsync(cancellationToken);
            await sandbox.InstallAgentAsync(cancellationToken);
            return sandbox;
        }
        catch
        {
            if (machine is not null) await machine.DisposeAsync();
            disk?.Dispose();
            network.Dispose();
            throw;
        }
    }

    /// <summary>Makes a container's disk: the kernel's data disk template (ext4, labelled kwdata), made larger (sparse); the guest grows the file system to fill it.</summary>
    private static void CreateDisk(string kernelPath, string path, long size)
    {
        byte[] template;
        lock (TemplateLock)
        {
            if (!Templates.TryGetValue(kernelPath, out template!))
            {
                var module = WasmModule.Parse(File.ReadAllBytes(kernelPath));
                template = KernelHost.GetBundledDataDiskTemplate(module)
                    ?? throw new InvalidOperationException($"{kernelPath} has no data disk template to make a container's disk from");
                Templates[kernelPath] = template;
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        KwsparseImage.Parse(template).WriteImageFile(temp);
        using (var file = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
            if (file.Length < size) file.SetLength(size);
        File.Move(temp, path, overwrite: true);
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

    /// <summary>Writes the container's hosts, hostname and resolv.conf.</summary>
    public async Task SetupAsync(string hostname, IReadOnlyList<string> extraHosts, CancellationToken cancellationToken)
    {
        string hosts = string.Concat(extraHosts.Select(h => h + "\n"));
        ThrowIfFailed(await AgentAsync(["setup", hostname], Encoding.UTF8.GetBytes(hosts), cancellationToken), "setting the container up");
    }

    /// <summary>Unpacks the image's layers into the container's root, unless it was unpacked from this image before (on this disk).</summary>
    /// <returns>Whether it unpacked them now.</returns>
    public async Task<bool> PrepareRootAsync(ImageService images, ContainerImage image, CancellationToken cancellationToken)
    {
        var ready = await AgentAsync(["ready", image.Id], cancellationToken: cancellationToken);
        if (ready.ExitCode == 0) return false;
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

    /// <summary>Starts the container's main process.</summary>
    public async Task<GuestProcess> StartAsync(string hostname, ExecSpec exec, CancellationToken cancellationToken)
    {
        if (Main is not null) throw new InvalidOperationException("the container's main process has started already");
        Main = await _machine.SpawnAsync(Busybox, ["sh", AgentPath, "start", hostname, .. exec.ToArguments()], Root() with { Timeout = null }, cancellationToken);
        // The container's init is the start process's child (unshare forks it into the new PID namespace)
        for (int attempt = 0; attempt < 200 && !Main.Exited.IsCompleted; attempt++)
        {
            var children = await AgentAsync(["children", Main.Pid.ToString()], cancellationToken: cancellationToken);
            if (children.StandardOutput.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var first, ..] && int.TryParse(first, out int pid))
            {
                InitPid = pid;
                break;
            }
            await Task.Delay(10, cancellationToken);
        }
        return Main;
    }

    /// <summary>Starts another process in the running container (<c>docker exec</c>).</summary>
    public Task<GuestProcess> ExecAsync(ExecSpec exec, CancellationToken cancellationToken)
    {
        if (InitPid is not { } pid) throw new ContainerException("the container is not running");
        return _machine.SpawnAsync(Busybox, ["sh", AgentPath, "exec", pid.ToString(), .. exec.ToArguments()], Root() with { Timeout = null }, cancellationToken);
    }

    /// <summary>Sends a signal to the container's init.</summary>
    public async Task SignalAsync(string signal, CancellationToken cancellationToken)
    {
        if (InitPid is not { } pid || Main is null || Main.Exited.IsCompleted) return;
        string name = signal.StartsWith("SIG", StringComparison.OrdinalIgnoreCase) ? signal[3..] : signal;
        var result = await AgentAsync(["signal", name.ToUpperInvariant(), pid.ToString()], cancellationToken: cancellationToken);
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
        await _machine.DisposeAsync();
        _disk.Dispose();
        _network.Dispose();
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
