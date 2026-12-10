using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Internal;
using Nunkernel.Containers.Sandboxes;
using Nunkernel.Containers.Store;
using Nunkernel.Networking;

namespace Nunkernel.Containers;

/// <summary>A container's name is taken, or it is running when it must not be.</summary>
public sealed class ContainerConflictException(string message) : Exception(message);

/// <summary>No container has that name or ID.</summary>
public sealed class ContainerNotFoundException(string nameOrId) : Exception($"no such container: {nameOrId}")
{
    public string NameOrId { get; } = nameOrId;
}

/// <summary>
/// The containers of an engine (<see cref="ContainerEngine.Containers"/>). A container's machine runs in the process
/// that starts it, or, with <see cref="ContainerEngineOptions.SandboxHelper"/>, in a helper process of its own, which
/// any engine on the store reaches through its socket.
/// </summary>
public sealed partial class ContainerService
{
    private const string DefaultPath = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    private static readonly long ProcessStart = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

    private readonly string _store;
    private readonly string _directory;
    private readonly ImageService _images;
    private readonly VolumeService _volumes;
    private readonly NetworkService _networks;
    private readonly ContainerEngineOptions _options;
    private readonly StoreFile<ContainerNamesFile> _names;
    private readonly ConcurrentDictionary<string, RunningContainer> _running = new();
    private readonly ConcurrentDictionary<string, ContainerAttachment> _attached = new();
    private readonly ConcurrentDictionary<string, PendingRestart> _restarts = new();
    private readonly ConcurrentDictionary<string, TimeSpan> _backoff = new();
    private volatile bool _shuttingDown;
    private readonly HelperPool? _helperPool;

    internal ContainerService(string storeDirectory, ImageService images, VolumeService volumes, NetworkService networks, ContainerEngineOptions options)
    {
        _volumes = volumes;
        _networks = networks;
        networks.IsRunning = id => TryInspect(id, [])?.Status == ContainerStatus.Running;
        volumes.UsedBy = name => [.. List(all: true).Where(c => c.Mounts.Any(m => m.Type == ContainerMountType.Volume && m.Source == name)).Select(c => c.Name)];
        _store = storeDirectory;
        _directory = Path.Combine(storeDirectory, "containers");
        _images = images;
        _options = options;
        _names = new StoreFile<ContainerNamesFile>(Path.Combine(_directory, "names.json"), ContainerJson.Default.ContainerNamesFile);
        images.UsedBy = imageId => List(all: true).FirstOrDefault(c => c.ImageId == imageId)?.Name;
        if (options is { SandboxHelper: { } helper, WarmSandboxHelpers: > 0 and var warm })
        {
            _helperPool = new HelperPool(helper, storeDirectory, options, warm);
            _helperPool.Fill();
        }
    }

    /// <summary>Creates a container from an image (pulled before); its machine boots when it is started.</summary>
    /// <exception cref="ImageNotFoundException">The image is not in the store.</exception>
    /// <exception cref="ContainerConflictException">The name is taken.</exception>
    public async Task<Container> CreateAsync(ContainerSpec spec, CancellationToken cancellationToken = default)
    {
        var image = _images.Get(spec.Image);
        var config = _images.GetConfig(image).Config ?? new ContainerConfig();
        if (spec.Name is { } requested && !NamePattern().IsMatch(requested))
            throw new FormatException($"invalid container name \"{requested}\": only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed");
        foreach (var port in spec.Ports)
        {
            if (port.Protocol.ToLowerInvariant() is not ("tcp" or "udp"))
                throw new NotSupportedException($"{port.ContainerPort}/{port.Protocol}: only TCP and UDP ports are published");
            if (port.ContainerPort is < 1 or > 65535 || port.HostPort is < 0 or > 65535) throw new FormatException($"invalid port {port.ContainerPort}");
        }
        var ports = spec.Ports.Select(p => p with { Protocol = p.Protocol.ToLowerInvariant() }).ToList();
        if (spec.Cpus is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(spec), "a container has 1 to 16 CPUs");
        var mounts = new List<MountRecord>();
        foreach (var mount in spec.Mounts)
        {
            string target = mount.Target.Length > 1 ? mount.Target.TrimEnd('/') : mount.Target;
            if (!target.StartsWith('/') || target == "/" || target.AsSpan().IndexOfAny("\t\n\0") >= 0 || target.Split('/').Contains(".."))
                throw new FormatException($"invalid mount target \"{mount.Target}\": an absolute path other than /");
            if (mounts.Any(m => m.Target == target)) throw new FormatException($"duplicate mount point: {target}");
            var mountRecord = new MountRecord { Type = mount.Type, Target = target, ReadOnly = mount.ReadOnly };
            switch (mount.Type)
            {
                case ContainerMountType.Bind:
                    if (mount.Source is not { Length: > 0 } host) throw new FormatException($"a bind mount on {target} needs a host path");
                    host = Path.GetFullPath(host);
                    if (!Directory.Exists(host) && !File.Exists(host)) throw new ContainerException($"invalid mount config: bind source path does not exist: {host}");
                    mountRecord.Source = host;
                    break;
                case ContainerMountType.Volume:
                    var volume = await _volumes.CreateAsync(mount.Source, null, anonymous: mount.Source is null, cancellationToken);
                    mountRecord.Source = volume.Name;
                    mountRecord.Anonymous = volume.Anonymous && mount.Source is null;
                    break;
                case ContainerMountType.Tmpfs:
                    if (mount.TmpfsOptions?.AsSpan().IndexOfAny("\t\n\0") >= 0) throw new FormatException($"invalid tmpfs options for {target}");
                    mountRecord.TmpfsOptions = mount.TmpfsOptions;
                    break;
            }
            mounts.Add(mountRecord);
        }
        if (spec.MemoryMiB is < 128) throw new ArgumentOutOfRangeException(nameof(spec), "a container has at least 128 MiB of memory");
        spec.ConsoleSize?.Validate("console size");
        var restartPolicy = (spec.RestartPolicy ?? ContainerRestartPolicy.No).Validate();
        if (spec.AutoRemove && restartPolicy.Mode != ContainerRestartMode.No)
            throw new FormatException("can't create 'AutoRemove' container with restart policy");
        var imageHealthCheck = FromImage(config.Healthcheck);
        var healthCheck = spec.HealthCheck is { } requestedCheck ? requestedCheck.Validate().Over(imageHealthCheck) : imageHealthCheck;
        if (healthCheck is { Test: null or [] }) healthCheck = null;
        var (networkMode, joins) = PlanNetworks(spec);

        List<string> entrypoint, cmd;
        if (spec.Entrypoint is not null)
        {
            entrypoint = [.. spec.Entrypoint];
            cmd = [.. spec.Command ?? []];
        }
        else
        {
            entrypoint = [.. config.Entrypoint ?? []];
            cmd = spec.Command is { Count: > 0 } command ? [.. command] : [.. config.Cmd ?? []];
        }
        if (entrypoint.Count + cmd.Count == 0) throw new ContainerException("no command specified");

        var env = new List<string>(config.Env ?? []);
        foreach (var (key, value) in spec.Environment)
        {
            if (key.Length == 0 || key.Contains('=')) throw new FormatException($"invalid environment variable name \"{key}\"");
            int existing = env.FindIndex(e => e.StartsWith(key + "=", StringComparison.Ordinal) || e == key);
            if (existing >= 0) env[existing] = $"{key}={value}";
            else env.Add($"{key}={value}");
        }
        if (!env.Any(e => e.StartsWith("PATH=", StringComparison.Ordinal))) env.Insert(0, DefaultPath);

        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var labels = new Dictionary<string, string>(config.Labels ?? new Dictionary<string, string>());
        foreach (var (key, value) in spec.Labels) labels[key] = value;
        var exposed = new List<string>(config.ExposedPorts?.Keys ?? []);
        foreach (string port in spec.ExposedPorts)
        {
            string normalized = port.Contains('/') ? port.ToLowerInvariant() : $"{port}/tcp";
            if (!PortSpecPattern().IsMatch(normalized)) throw new FormatException($"invalid exposed port \"{port}\"");
            if (!exposed.Contains(normalized)) exposed.Add(normalized);
        }
        foreach (var port in ports)
            if (!exposed.Contains($"{port.ContainerPort}/{port.Protocol}")) exposed.Add($"{port.ContainerPort}/{port.Protocol}");

        var record = new ContainerRecord
        {
            Id = id,
            Created = DateTimeOffset.UtcNow,
            Image = spec.Image,
            ImageId = image.Id,
            Config = new ContainerConfigRecord
            {
                Entrypoint = entrypoint,
                Cmd = cmd,
                Env = env,
                WorkingDir = spec.WorkingDirectory is { Length: > 0 } w ? w : config.WorkingDir is { Length: > 0 } iw ? iw : "/",
                User = spec.User ?? config.User ?? "",
                Hostname = spec.Hostname ?? id[..12],
                Labels = labels,
                ExposedPorts = exposed,
                StopSignal = spec.StopSignal ?? config.StopSignal ?? "SIGTERM",
                StopTimeoutSeconds = (int)(spec.StopTimeout ?? TimeSpan.FromSeconds(10)).TotalSeconds,
                OpenStdin = spec.OpenStdin,
                Tty = spec.Tty,
                HealthCheck = healthCheck,
                Shell = config.Shell is { Count: > 0 } shell ? [.. shell] : null,
            },
            Host = new ContainerHostRecord
            {
                Ports = ports,
                ExtraHosts = [.. spec.ExtraHosts],
                MemoryMiB = spec.MemoryMiB ?? SandboxDefaults.MemoryMiB,
                Cpus = spec.Cpus ?? 1,
                GuestCpu = spec.GuestCpu ?? _options.GuestCpu,
                AutoRemove = spec.AutoRemove,
                Mounts = mounts,
                NetworkMode = networkMode,
                ConsoleSize = spec.Tty ? spec.ConsoleSize : null,
                RestartPolicy = restartPolicy.Mode == ContainerRestartMode.No ? null : restartPolicy,
            },
            State = new ContainerStateRecord { Status = ContainerStatus.Created },
        };

        // The name, unique among the containers (under the names file's lock)
        await _names.UpdateAsync(file =>
        {
            string name = spec.Name ?? NewName(file);
            if (file.Names.TryGetValue(name, out string? other) && Directory.Exists(ContainerDirectory(other)))
                throw new ContainerConflictException($"the container name \"/{name}\" is already in use by container \"{other}\": remove (or rename) that container to be able to reuse that name");
            file.Names[name] = id;
            record.Name = name;
            Directory.CreateDirectory(ContainerDirectory(id));
            RecordFile(id).UpdateAsync(r => CopyInto(record, r)).GetAwaiter().GetResult();
            return 0;
        }, cancellationToken);
        try
        {
            foreach (var join in joins) await _networks.ConnectAsync(join.Network.Id, id, join.Aliases, join.Address, cancellationToken);
        }
        catch
        {
            await DeleteAsync(id, record.Name, removeVolumes: true);
            throw;
        }
        return new Container(this, id);
    }

    /// <summary>
    /// The networks a container joins, its primary one first, and its network mode: <c>none</c>, or the primary
    /// network's name (<c>bridge</c> when none is given).
    /// </summary>
    private (string Mode, List<(NetworkInfo Network, IReadOnlyList<string> Aliases, string? Address)> Joins) PlanNetworks(ContainerSpec spec)
    {
        string? mode = spec.NetworkMode is { Length: > 0 } given && given != "default" ? given : null;
        if (mode == "host")
            throw new NotSupportedException("network mode host is not supported: a container is a machine of its own (it reaches the host at host.docker.internal, and publishes its ports with -p)");
        if (mode?.StartsWith("container:", StringComparison.Ordinal) == true)
            throw new NotSupportedException($"network mode {mode} is not supported: a container is a machine of its own");
        if (mode == "none")
        {
            if (spec.Networks.Any(n => n.Network != "none"))
                throw new FormatException("container cannot be connected to multiple networks with one of the networks in private (none) mode");
            return ("none", []);
        }
        var joins = new List<(NetworkInfo Network, IReadOnlyList<string> Aliases, string? Address)>();
        foreach (var attachment in spec.Networks)
        {
            // "default" is the bridge (the docker CLI names it so in NetworkingConfig)
            var network = _networks.Get(attachment.Network == "default" ? NetworkService.BridgeName : attachment.Network);
            if (joins.Any(j => j.Network.Id == network.Id)) continue;
            joins.Add((network, [.. (attachment.Aliases ?? []).Where(a => a.Length > 0).Distinct()], attachment.IPAddress is { Length: > 0 } ip ? ip : null));
        }
        if (mode is not null)
        {
            var primary = _networks.Get(mode);
            int at = joins.FindIndex(j => j.Network.Id == primary.Id);
            var join = at >= 0 ? joins[at] : (primary, [], null);
            if (at >= 0) joins.RemoveAt(at);
            joins.Insert(0, join);
        }
        else if (joins.Count == 0)
        {
            joins.Add((_networks.Bridge, [], null));
        }
        return (joins[0].Network.Name, joins);
    }

    /// <summary>An image's health check (durations in nanoseconds), as a container's.</summary>
    private static ContainerHealthCheck? FromImage(HealthConfig? config)
    {
        if (config is null) return null;
        static TimeSpan? Duration(long? nanoseconds) => nanoseconds is > 0 and var n ? TimeSpan.FromTicks(n / 100) : null;
        return new ContainerHealthCheck
        {
            Test = config.Test is { Count: > 0 } test ? [.. test] : null,
            Interval = Duration(config.Interval),
            Timeout = Duration(config.Timeout),
            StartPeriod = Duration(config.StartPeriod),
            StartInterval = Duration(config.StartInterval),
            Retries = config.Retries is > 0 ? config.Retries : null,
        };
    }

    private static int CopyInto(ContainerRecord from, ContainerRecord to)
    {
        to.Id = from.Id; to.Name = from.Name; to.Created = from.Created; to.Image = from.Image; to.ImageId = from.ImageId;
        to.Config = from.Config; to.Host = from.Host; to.State = from.State;
        return 0;
    }

    /// <summary>The containers, newest first (<paramref name="all"/>: stopped ones too).</summary>
    public IReadOnlyList<ContainerInfo> List(bool all = false)
    {
        if (!Directory.Exists(_directory)) return [];
        var result = new List<ContainerInfo>();
        var networks = _networks.List();
        foreach (string dir in Directory.EnumerateDirectories(_directory))
        {
            var info = TryInspect(Path.GetFileName(dir), networks);
            if (info is not null && (all || info.Status is ContainerStatus.Running or ContainerStatus.Restarting)) result.Add(info);
        }
        return [.. result.OrderByDescending(c => c.Created)];
    }

    /// <summary>Finds a container by its name, its ID or a unique beginning of its ID.</summary>
    public Container? Find(string nameOrId)
    {
        string name = nameOrId.TrimStart('/');
        if (name.Length == 0) return null;
        if (_names.Read().Names.TryGetValue(name, out string? byName) && File.Exists(RecordPath(byName))) return new Container(this, byName);
        if (name.AsSpan().ContainsAnyExcept("0123456789abcdef") || !Directory.Exists(_directory)) return null;
        var matches = Directory.EnumerateDirectories(_directory, name + "*").Select(Path.GetFileName).Where(id => File.Exists(RecordPath(id!))).Take(2).ToArray();
        return matches.Length switch
        {
            1 => new Container(this, matches[0]!),
            0 => null,
            _ => throw new ContainerConflictException($"{nameOrId} is the beginning of several containers' IDs"),
        };
    }

    /// <inheritdoc cref="Find"/>
    /// <exception cref="ContainerNotFoundException">No container has that name or ID.</exception>
    public Container Get(string nameOrId) => Find(nameOrId) ?? throw new ContainerNotFoundException(nameOrId);

    /// <summary>
    /// Removes a container and its disk (a running one only with <paramref name="force"/>, which kills it), and with
    /// <paramref name="removeVolumes"/> its anonymous volumes.
    /// </summary>
    public Task RemoveAsync(string nameOrId, bool force = false, CancellationToken cancellationToken = default, bool removeVolumes = false)
        => RemoveAsync(Get(nameOrId).Id, force, removeVolumes, cancellationToken);

    internal async Task RemoveAsync(string id, bool force, bool removeVolumes, CancellationToken cancellationToken)
    {
        var info = Inspect(id);
        if (info.Status is ContainerStatus.Running or ContainerStatus.Restarting)
        {
            if (!force)
                throw new ContainerConflictException($"cannot remove container \"/{info.Name}\": container is {(info.Status == ContainerStatus.Running ? "running" : "restarting")}: stop the container before attempting removal or force remove");
            try
            {
                if (info.Status == ContainerStatus.Restarting) await StopAsync(id, TimeSpan.Zero, cancellationToken);
                if (Inspect(id).Status == ContainerStatus.Running)
                {
                    await KillAsync(id, "SIGKILL", cancellationToken);
                    await WaitAsync(id, cancellationToken);
                }
            }
            catch (ContainerNotFoundException)
            {
                // It went at its end (AutoRemove), its volumes with it
            }
        }
        await DeleteAsync(id, info.Name, removeVolumes);
    }

    private async Task DeleteAsync(string id, string name, bool removeVolumes)
    {
        var anonymous = removeVolumes && File.Exists(RecordPath(id))
            ? RecordFile(id).Read().Host.Mounts.Where(m => m.Anonymous && m.Source is not null).Select(m => m.Source!).ToList()
            : [];
        await _names.UpdateAsync(file =>
        {
            if (file.Names.TryGetValue(name, out string? owner) && owner == id) file.Names.Remove(name);
            return 0;
        });
        await _networks.RemoveContainerAsync(id);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(ContainerDirectory(id))) Directory.Delete(ContainerDirectory(id), recursive: true);
                break;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
        }
        foreach (string volume in anonymous)
        {
            try { _volumes.Delete(volume); }
            catch (Exception e) when (e is VolumeInUseException or IOException) { }
        }
    }

    // ---- State ----

    private string ContainerDirectory(string id) => Path.Combine(_directory, id);
    private string RecordPath(string id) => Path.Combine(_directory, id, "container.json");
    internal string LogPath(string id) => Path.Combine(_directory, id, "log.jsonl");
    private StoreFile<ContainerRecord> RecordFile(string id) => new(RecordPath(id), ContainerJson.Default.ContainerRecord);

    internal ContainerInfo Inspect(string id) => TryInspect(id) ?? throw new ContainerNotFoundException(id);

    /// <param name="networks">The networks (to find the container's in); default: read now.</param>
    private ContainerInfo? TryInspect(string id, IReadOnlyList<NetworkInfo>? networks = null)
    {
        if (!File.Exists(RecordPath(id))) return null;
        ContainerRecord record;
        try { record = RecordFile(id).Read(); }
        catch (System.Text.Json.JsonException) { return null; }
        if (record.Id.Length == 0) return null;
        networks ??= _networks.ListFor(id);
        if (record.State.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)) return new ContainerInfo(record, record.State.Status, null, networks);
        if (_running.ContainsKey(id) || _restarts.ContainsKey(id) || OwnerAlive(record.State)) return new ContainerInfo(record, record.State.Status, null, networks);
        // The process that ran it ended (and its machine with it)
        return new ContainerInfo(record, ContainerStatus.Exited, $"the process that ran it (pid {record.State.OwnerPid}) ended", networks);
    }

    /// <summary>A container's name and whether it runs (for its peers' networks), or null when it is gone.</summary>
    internal (string Name, bool Running)? Peer(string id) => TryInspect(id, []) is { } info ? (info.Name, info.Status == ContainerStatus.Running) : null;

    /// <summary>Connects to a port of a running container's guest (127.0.0.1:PORT in it), wherever its machine runs.</summary>
    /// <exception cref="GuestProcessException">ECONNREFUSED: nothing listens there.</exception>
    internal async Task<PeerConnection> ConnectPortAsync(string id, int port, CancellationToken cancellationToken)
    {
        if (_running.TryGetValue(id, out var running))
        {
            var socket = await running.Sandbox.Machine.ConnectGuestAsync(port, TimeSpan.FromSeconds(20), cancellationToken);
            return new PeerConnection(socket, socket.ShutdownSend);
        }
        return await HelperClient.ConnectPortAsync(HelperSocketOf(id)!, port, cancellationToken);
    }

    /// <summary>
    /// A UDP flow into a port of a container's guest from <paramref name="source"/> (another container's address on a
    /// network and its port), wherever the container runs; null when that flow is open already.
    /// </summary>
    internal async Task<IPeerDatagrams?> OpenPeerUdpAsync(string id, IPEndPoint source, int port, INetworkDatagramEvents events, CancellationToken cancellationToken)
    {
        if (_running.TryGetValue(id, out var running))
            return running.Sandbox.OpenInboundUdp(source, port, events) is { } flow ? new LocalPeerDatagrams(flow) : null;
        string socket = HelperSocketOf(id) ?? throw new ContainerConflictException($"container {id[..12]} is restarting");
        return await HelperClient.OpenUdpAsync(socket, source, port, events, cancellationToken);
    }

    private static bool OwnerAlive(ContainerStateRecord state)
    {
        if (state.OwnerPid is not { } pid) return false;
        if (pid == Environment.ProcessId) return false;    // this process: only if it is in _running
        try
        {
            using var process = Process.GetProcessById(pid);
            return state.OwnerStart is not { } start || Math.Abs(process.StartTime.ToUniversalTime().Ticks - start) < TimeSpan.TicksPerSecond;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal RunningContainer? GetRunning(string id) => _running.GetValueOrDefault(id);

    /// <summary>This process runs the container, or waits to restart it.</summary>
    internal bool RunsHere(string id) => _running.ContainsKey(id) || _restarts.ContainsKey(id);

    /// <summary>The socket of the helper that runs a container, or null when this process runs it.</summary>
    /// <exception cref="ContainerConflictException">It is not running, or another process runs it without a helper.</exception>
    private string? HelperSocketOf(string id)
    {
        if (_running.ContainsKey(id) || _restarts.ContainsKey(id)) return null;
        var info = Inspect(id);
        if (info.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)) throw new ContainerConflictException($"container {info.Name} is not running");
        return RecordFile(id).Read().State.Socket
            ?? throw new ContainerConflictException($"container {info.Name} runs in another process (pid {info.OwnerPid}) that does not serve it");
    }

    private RunningContainer RequireRunningHere(string id)
        => _running.TryGetValue(id, out var running) ? running : throw new ContainerConflictException($"container {Inspect(id).Name} is not running in this process");

    /// <summary>The main process's standard input, when the container keeps it open and this process runs or started it.</summary>
    internal Stream? GetStandardInput(string id)
        => _running.TryGetValue(id, out var running) ? running.Main.StandardInput : _attached.GetValueOrDefault(id)?.StandardInput;

    /// <summary>The socket of a helper process, recorded in the state of the container it runs (set in the helper).</summary>
    internal string? HelperSocketPath { get; set; }

    /// <summary>Where the output of a run started by the restart policy goes besides the log (set in the helper).</summary>
    internal ContainerOutputHandler? RestartOutput { get; set; }

    /// <summary>No restarts from now on (the engine is being disposed).</summary>
    internal void ShutDown() => _shuttingDown = true;

    /// <summary>The helper processes kept ready (<see cref="ContainerEngineOptions.WarmSandboxHelpers"/>), or null.</summary>
    internal HelperPool? HelperPool => _helperPool;

    /// <summary>Ends the helpers kept ready (those with a container end once it stops).</summary>
    internal async Task DisposeHelperPoolAsync()
    {
        if (_helperPool is not null) await _helperPool.DisposeAsync();
    }

    /// <summary>
    /// Boots a machine as a container's and takes it apart, so that the containers this process starts next take its
    /// kernel instead of loading one (a helper process kept ready).
    /// </summary>
    internal async Task WarmUpAsync(Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        string disk = Path.Combine(_store, "run", $"warm-up-{Environment.ProcessId}.img");
        Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
        try
        {
            await using var sandbox = await Sandbox.BootAsync(new SandboxOptions
            {
                DiskPath = disk,
                KernelPath = _options.KernelPath,
                MemoryMiB = 256,
                Precompile = _options.Precompile,
                GuestCpu = _options.GuestCpu,
                PrecompileProgress = progress,
                Log = _options.Log,
            }, cancellationToken);
        }
        finally
        {
            try { File.Delete(disk); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---- Lifecycle ----

    internal async Task StartAsync(string id, ContainerOutputHandler? output, CancellationToken cancellationToken)
    {
        if (_options.SandboxHelper is not { } helper)
        {
            await StartHereAsync(id, output, cancellationToken);
            return;
        }
        var info = Inspect(id);
        if (info.Status == ContainerStatus.Running) throw new ContainerConflictException($"container {info.Name} is already running");
        if (info.Status == ContainerStatus.Restarting) throw new ContainerConflictException($"container {info.Name} is restarting (its restart policy starts it)");
        string socket = _helperPool is { } pool
            ? await pool.BindAsync(id, cancellationToken)
            : await HelperClient.LaunchAsync(helper, _store, id, _options, cancellationToken);
        // Attached before the start, so that no output is missed
        ContainerAttachment? attachment = output is not null || info.OpenStdin
            ? await HelperClient.AttachAsync(socket, info.OpenStdin, output, cancellationToken, terminal: info.Tty)
            : null;
        try
        {
            await HelperClient.RequestAsync(socket, new HelperRequest { Op = "start" }, _options.PrecompileProgress, cancellationToken);
        }
        catch
        {
            if (attachment is not null) await attachment.DisposeAsync();
            throw;
        }
        finally
        {
            _helperPool?.Replace();
        }
        if (attachment is not null && _attached.TryRemove(id, out var previous)) await previous.DisposeAsync();
        if (attachment is not null) _attached[id] = attachment;
    }

    /// <summary>Starts a container in this process (its machine is this process's).</summary>
    /// <param name="byPolicy">A restart by its restart policy (which keeps the restart count), not a start by hand.</param>
    internal async Task StartHereAsync(string id, ContainerOutputHandler? output, CancellationToken cancellationToken, bool byPolicy = false)
    {
        var info = Inspect(id);
        if (info.Status == ContainerStatus.Running) throw new ContainerConflictException($"container {info.Name} is already running");
        if (info.Status == ContainerStatus.Restarting && !byPolicy) throw new ContainerConflictException($"container {info.Name} is restarting (its restart policy starts it)");
        var record = RecordFile(id).Read();
        var image = _images.Find(record.ImageId) ?? throw new ImageNotFoundException(record.ImageId);

        Sandbox? sandbox = null;
        ContainerLog? log = null;
        var locks = new List<FileStream>();
        try
        {
            locks.AddRange(LockDisks(id, record));
            // Its address on its primary network, for its hosts file
            var networks = _networks.ListFor(id);
            string? hostsAddress = (networks.FirstOrDefault(n => n.Name == record.Host.NetworkMode) ?? networks.FirstOrDefault())?
                .Endpoints.First(e => e.ContainerId == id).IPAddress;
            var volumes = record.Host.Mounts.Where(m => m.Type == ContainerMountType.Volume).Select(m => m.Source!).Distinct().ToList();
            var layers = await RootLayersAsync(id, image, cancellationToken);
            sandbox = await Sandbox.BootAsync(new SandboxOptions
            {
                Volumes = [.. volumes.Select(_volumes.DiskPath)],
                Layers = layers,
                DiskPath = Path.Combine(ContainerDirectory(id), "rw.img"),
                KernelPath = _options.KernelPath,
                MemoryMiB = record.Host.MemoryMiB,
                Cpus = record.Host.Cpus,
                Precompile = _options.Precompile,
                GuestCpu = record.Host.GuestCpu,
                PrecompileProgress = _options.PrecompileProgress,
                Log = _options.Log,
                NetworkBackend = new ContainerNetworkBackend(this, _networks, id, noNetwork: record.Host.NetworkMode == "none"),
            }, cancellationToken);
            await sandbox.SetupAsync(record.Config.Hostname, record.Host.ExtraHosts, hostsAddress, cancellationToken);
            await sandbox.MountAsync([.. record.Host.Mounts.Select(m => new SandboxMount(m.Type, m.Target, m.ReadOnly, m.Source,
                m.Type == ContainerMountType.Volume ? volumes.IndexOf(m.Source!) : -1, m.TmpfsOptions))], cancellationToken);
            await sandbox.PrepareRootAsync(_images, image, cancellationToken);
            await ApplyArchivesAsync(id, sandbox, cancellationToken);

            var published = new List<PublishedPort>();
            foreach (var binding in record.Host.Ports)
            {
                var address = binding.HostIp is { Length: > 0 } ip ? IPAddress.Parse(ip) : IPAddress.Any;
                try
                {
                    // TCP over vsock to the guest's loopback; UDP through its network stack, from the gateway
                    int hostPort = binding.Protocol == "udp"
                        ? sandbox.ForwardUdp(binding.HostPort, binding.ContainerPort, address).LocalEndPoint.Port
                        : sandbox.Forward(binding.HostPort, binding.ContainerPort, address).LocalEndPoint.Port;
                    published.Add(new PublishedPort(binding.ContainerPort, binding.Protocol, address.ToString(), hostPort));
                }
                catch (System.Net.Sockets.SocketException e)
                {
                    throw new ContainerException($"Bind for {address}:{binding.HostPort} failed: {(e.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse ? "port is already allocated" : e.Message)}", e);
                }
            }

            log = new ContainerLog(LogPath(id));
            var env = new List<string>(record.Config.Env);
            if (!env.Any(e => e.StartsWith("HOSTNAME=", StringComparison.Ordinal))) env.Add("HOSTNAME=" + record.Config.Hostname);
            if (record.Config.Tty && !env.Any(e => e.StartsWith("TERM=", StringComparison.Ordinal))) env.Add("TERM=xterm");
            var terminal = record.Config.Tty ? record.Host.ConsoleSize ?? TerminalSize.Default : null;
            var main = await sandbox.StartAsync(record.Config.Hostname, new ExecSpec(record.Config.Args, env, record.Config.WorkingDir, record.Config.User),
                terminal is null ? null : new GuestTerminal(terminal.Columns, terminal.Rows), cancellationToken);
            if (!record.Config.OpenStdin) await main.StandardInput.DisposeAsync();

            var running = new RunningContainer(sandbox, main, log, output) { Locks = locks };
            _running[id] = running;
            var startedAt = DateTimeOffset.UtcNow;
            var previousHealth = await RecordFile(id).UpdateAsync(r =>
            {
                var health = r.State.Health;
                r.State = new ContainerStateRecord
                {
                    Status = ContainerStatus.Running,
                    StartedAt = startedAt,
                    OwnerPid = Environment.ProcessId,
                    OwnerStart = ProcessStart,
                    Ports = published,
                    // A start by hand starts the count again, as Docker's
                    RestartCount = byPolicy ? r.State.RestartCount : 0,
                    Socket = HelperSocketPath,
                    Health = health,
                };
                return health;
            }, cancellationToken);
            if (record.Config.HealthCheck is { IsEnabled: true } check)
            {
                running.Health = new HealthMonitor(check, record.Config.Shell, previousHealth, startedAt,
                    (command, token) => StartGuestExecAsync(id, command, null, token),
                    change => RecordFile(id).UpdateAsync(r => { r.State.Health = change(r.State.Health); return 0; }));
                await running.Health.StartAsync();
            }
            running.Completion = RunAsync(id, running);
        }
        catch
        {
            _running.TryRemove(id, out _);
            log?.Dispose();
            if (sandbox is not null) await sandbox.DisposeAsync();
            foreach (var held in locks) held.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Takes the locks of the disks a container's machine attaches: its own (one machine at a time) and its volumes'
    /// (one running container at a time each). They are held until the machine is gone.
    /// </summary>
    private List<FileStream> LockDisks(string id, ContainerRecord record)
    {
        var locks = new List<FileStream>();
        try
        {
            try { locks.Add(new FileStream(Path.Combine(ContainerDirectory(id), "machine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) { throw new ContainerConflictException($"container {record.Name} has a machine already (it is starting, running or being copied from)"); }
            foreach (string volume in record.Host.Mounts.Where(m => m.Type == ContainerMountType.Volume).Select(m => m.Source!).Distinct())
            {
                if (_volumes.Find(volume) is null) throw new VolumeNotFoundException(volume);
                try { locks.Add(new FileStream(_volumes.LockPath(volume), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
                catch (IOException)
                {
                    throw new VolumeInUseException($"volume {volume} is in use by another running container (a volume is a disk: one running container at a time)");
                }
            }
            return locks;
        }
        catch
        {
            foreach (var held in locks) held.Dispose();
            throw;
        }
    }

    // ---- Archives ----

    private string ArchiveDirectory(string id) => Path.Combine(ContainerDirectory(id), "archives");

    /// <summary>The archives copied into a container while it was not running, extracted at its next start, in order.</summary>
    private async Task ApplyArchivesAsync(string id, Sandbox sandbox, CancellationToken cancellationToken)
    {
        string directory = ArchiveDirectory(id);
        if (!Directory.Exists(directory)) return;
        foreach (string tar in Directory.GetFiles(directory, "*.tar").Order(StringComparer.Ordinal))
        {
            string path = await File.ReadAllTextAsync(Path.ChangeExtension(tar, ".path"), cancellationToken);
            await using (var stream = File.OpenRead(tar)) await sandbox.ExtractAsync(path, stream, cancellationToken);
            File.Delete(tar);
            File.Delete(Path.ChangeExtension(tar, ".path"));
        }
    }

    private const string ContainerBusybox = "/dev/.kw/busybox";
    private static readonly ContainerExecOptions AsRoot = new() { User = "0:0", WorkingDirectory = "/" };

    internal async Task CopyToAsync(string id, string path, Stream tar, CancellationToken cancellationToken)
    {
        path = NormalizePath(path);
        if (Inspect(id).Status == ContainerStatus.Running)
        {
            await using var process = await StartExecAsync(id, [ContainerBusybox, "sh", "-c",
                $"[ -d \"$1\" ] || {{ [ -e \"$1\" ] && echo \"not a directory: $1\" >&2; exit 3; }}; exec {ContainerBusybox} tar -x -f - -C \"$1\"", "sh", path],
                AsRoot, cancellationToken);
            var stderr = new MemoryStream();
            var output = Task.WhenAll(process.StandardOutput.CopyToAsync(Stream.Null, cancellationToken), process.StandardError.CopyToAsync(stderr, cancellationToken));
            try
            {
                await using (process.StandardInput) await tar.CopyToAsync(process.StandardInput, 1 << 20, cancellationToken);
            }
            catch (Exception e) when (e is IOException or GuestProcessException) { }
            var status = await process.Exited.WaitAsync(cancellationToken);
            await output;
            string error = System.Text.Encoding.UTF8.GetString(stderr.ToArray()).Trim();
            if (status.ExitCode == 3 && error.Length == 0) throw new ContainerPathNotFoundException(path);
            if (status.ExitCode != 0) throw new ContainerException($"copying into {path}: {error}");
            return;
        }
        // Not running: kept for its next start (or a copy from it, which applies them first), the directory made then if missing
        string directory = ArchiveDirectory(id);
        Directory.CreateDirectory(directory);
        string name = Path.Combine(directory, $"{DateTime.UtcNow.Ticks:D20}-{Random.Shared.Next(100000):D5}");
        await using (var file = File.Create(name + ".tar.tmp")) await tar.CopyToAsync(file, cancellationToken);
        await File.WriteAllTextAsync(name + ".path", path, cancellationToken);
        File.Move(name + ".tar.tmp", name + ".tar");
    }

    internal async Task<Stream> CopyFromAsync(string id, string path, CancellationToken cancellationToken)
    {
        path = NormalizePath(path);
        if (Inspect(id).Status == ContainerStatus.Running)
        {
            await StatPathAsync(id, path, cancellationToken);
            var process = await StartExecAsync(id, [ContainerBusybox, "sh", "-c",
                $"p=${{1%/}}; [ -n \"$p\" ] || p=/; if [ \"$p\" = / ]; then cd / && exec {ContainerBusybox} tar -c -f - .; fi; cd \"${{p%/*}}/\" && exec {ContainerBusybox} tar -c -f - \"${{p##*/}}\"",
                "sh", path], AsRoot, cancellationToken);
            await process.StandardInput.DisposeAsync();
            _ = process.StandardError.CopyToAsync(Stream.Null, CancellationToken.None);
            return new OwningStream(process.StandardOutput, process);
        }
        // Not running: a machine for the copy; the tar goes to a temporary file first
        string temp = Path.Combine(Path.GetTempPath(), $"nunkernel-cp-{Guid.NewGuid():N}.tar");
        var file = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        try
        {
            await RunOfflineAsync(id, sandbox => sandbox.ArchiveAsync(path, file, cancellationToken), cancellationToken);
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    internal async Task<ContainerPathStat> StatPathAsync(string id, string path, CancellationToken cancellationToken)
    {
        path = NormalizePath(path);
        string output;
        if (Inspect(id).Status == ContainerStatus.Running)
        {
            var result = await (await ContainerFor(id)).ExecAsync([ContainerBusybox, "sh", "-c",
                $"[ -e \"$1\" ] || [ -L \"$1\" ] || exit 1; {ContainerBusybox} stat -c '%s %f %Y' -- \"$1\" && {{ {ContainerBusybox} readlink -- \"$1\" || true; }}", "sh", path],
                AsRoot, cancellationToken);
            if (result.ExitCode != 0) throw new ContainerPathNotFoundException(path);
            output = result.StandardOutput;
        }
        else
        {
            output = await RunOfflineAsync(id, sandbox => sandbox.StatAsync(path, cancellationToken), cancellationToken);
        }
        string[] lines = output.Split('\n');
        string[] fields = lines[0].Trim().Split(' ');
        if (fields.Length < 3) throw new ContainerException($"stat {path}: {output.Trim()}");
        string name = path == "/" ? "/" : path.TrimEnd('/').Split('/')[^1];
        return new ContainerPathStat(name, long.Parse(fields[0]), Convert.ToInt32(fields[1], 16),
            DateTimeOffset.FromUnixTimeSeconds(long.Parse(fields[2])), lines.Length > 1 && lines[1].Length > 0 ? lines[1] : null);
    }

    private Task<Container> ContainerFor(string id) => Task.FromResult(new Container(this, id));

    private static string NormalizePath(string path)
    {
        if (!path.StartsWith('/')) path = "/" + path;
        if (path.AsSpan().IndexOfAny("\n\0") >= 0) throw new FormatException($"invalid path {path}");
        return path;
    }

    /// <summary>Boots a machine on a container that is not running (without its entrypoint) for an operation on its root.</summary>
    private async Task<T> RunOfflineAsync<T>(string id, Func<Sandbox, Task<T>> operation, CancellationToken cancellationToken)
    {
        var record = RecordFile(id).Read();
        var image = _images.Find(record.ImageId) ?? throw new ImageNotFoundException(record.ImageId);
        var locks = new List<FileStream>();
        try
        {
            try { locks.Add(new FileStream(Path.Combine(ContainerDirectory(id), "machine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) { throw new ContainerConflictException($"container {record.Name} has a machine already (it is starting or running)"); }
            if (Inspect(id).Status == ContainerStatus.Running) throw new ContainerConflictException($"container {record.Name} is running");
            var layers = await RootLayersAsync(id, image, cancellationToken);
            await using var sandbox = await Sandbox.BootAsync(new SandboxOptions
            {
                Layers = layers,
                DiskPath = Path.Combine(ContainerDirectory(id), "rw.img"),
                KernelPath = _options.KernelPath,
                MemoryMiB = 256,
                Precompile = _options.Precompile,
                GuestCpu = record.Host.GuestCpu,
                PrecompileProgress = _options.PrecompileProgress,
                Log = _options.Log,
            }, cancellationToken);
            await sandbox.PrepareRootAsync(_images, image, cancellationToken);
            await ApplyArchivesAsync(id, sandbox, cancellationToken);
            var result = await operation(sandbox);
            await sandbox.SyncAsync();
            return result;
        }
        finally
        {
            foreach (var held in locks) held.Dispose();
        }
    }

    private Task RunOfflineAsync(string id, Func<Sandbox, Task> operation, CancellationToken cancellationToken)
        => RunOfflineAsync(id, async sandbox => { await operation(sandbox); return 0; }, cancellationToken);

    /// <summary>
    /// The erofs images of the image's layers that a container's root is made of (attached to its machine), or none
    /// when its root is unpacked on its disk: a container made before layers were shared (it has a disk already, and
    /// no <c>layers</c> file), one made without <see cref="ContainerEngineOptions.ShareImageLayers"/>, or one whose
    /// image has a layer that cannot be an erofs image. Its <c>layers</c> file says which, from its first start on.
    /// </summary>
    private async Task<IReadOnlyList<string>> RootLayersAsync(string id, ContainerImage image, CancellationToken cancellationToken)
    {
        string marker = Path.Combine(ContainerDirectory(id), "layers");
        if (File.Exists(marker))
            return await _images.GetLayerImagesAsync(image, null, cancellationToken)
                ?? throw new ContainerException($"the layers of image {Digests.Short(image.Id)} cannot be made erofs images, which the container's root is made of");
        if (!_options.ShareImageLayers || image.Layers.Count == 0 || File.Exists(Path.Combine(ContainerDirectory(id), "rw.img"))) return [];
        if (await _images.GetLayerImagesAsync(image, null, cancellationToken) is not { } layers) return [];
        await File.WriteAllTextAsync(marker, image.Id + "\n", cancellationToken);
        return layers;
    }

    // Pumps the main process's output until it exits, then records the exit and stops the machine
    private async Task<ContainerExitStatus> RunAsync(string id, RunningContainer running)
    {
        var main = running.Main;
        var stdout = PumpAsync(main.StandardOutput, ContainerStream.StandardOutput, running);
        var stderr = PumpAsync(main.StandardError, ContainerStream.StandardError, running);
        ContainerExitStatus exit;
        string? error = null;
        try
        {
            var status = await Task.WhenAny(main.Exited, running.Sandbox.Machine.Completion) == main.Exited
                ? await main.Exited
                : throw new ContainerException($"the container's machine ended: {running.Sandbox.Machine.ExitResult?.Reason}");
            exit = new ContainerExitStatus(status.ShellExitCode, status.Signal);
        }
        catch (Exception e)
        {
            exit = new ContainerExitStatus(255);
            error = e.Message;
        }
        if (running.Health is { } health) await health.StopAsync();
        try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        running.Log.Dispose();

        // Its disks are synced and let go before it is exited: whoever waits for that can start it again, or use its volumes
        try
        {
            await running.Sandbox.SyncAsync();
            await running.Sandbox.DisposeAsync();
        }
        catch (Exception e)
        {
            error ??= $"stopping its machine: {e.Message}";
        }
        finally
        {
            foreach (var held in running.Locks) held.Dispose();
        }
        // Its restart policy (as it is now: an update may have changed it) says whether it starts again
        PendingRestart? restart = null;
        TimeSpan delay = default;
        if (!running.ExitOnNext && !_shuttingDown && File.Exists(RecordPath(id)) && ShouldRestart(RecordFile(id).Read(), exit, error))
        {
            // 100 ms, doubled for each restart in a row up to a minute; from 100 ms again after a run of 10 s
            var ran = DateTimeOffset.UtcNow - running.StartedAt;
            var previous = ran >= TimeSpan.FromSeconds(10) ? TimeSpan.Zero : _backoff.GetValueOrDefault(id);
            delay = previous == TimeSpan.Zero ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromTicks(Math.Min(previous.Ticks * 2, TimeSpan.TicksPerMinute));
            _backoff[id] = delay;
            restart = new PendingRestart();
            _restarts[id] = restart;
        }
        else
        {
            _backoff.TryRemove(id, out _);
        }
        try
        {
            await RecordFile(id).UpdateAsync(r =>
            {
                r.State.Status = restart is null ? ContainerStatus.Exited : ContainerStatus.Restarting;
                r.State.ExitCode = exit.ExitCode;
                r.State.Error = error;
                r.State.FinishedAt = DateTimeOffset.UtcNow;
                r.State.Ports = [];
                if (restart is null)
                {
                    r.State.OwnerPid = null;
                    r.State.OwnerStart = null;
                    r.State.Socket = null;
                }
                else
                {
                    r.State.RestartCount++;
                }
                return 0;
            });
        }
        catch (Exception) when (restart is not null)
        {
            _restarts.TryRemove(id, out _);
            restart = null;
        }
        _running.TryRemove(id, out _);
        if (restart is not null)
        {
            _ = RestartLaterAsync(id, restart, delay);
            return exit;
        }
        // A forced removal may have deleted it meanwhile
        if (TryInspect(id) is { AutoRemove: true } finished) await DeleteAsync(id, finished.Name, removeVolumes: true);
        return exit;
    }

    /// <summary>Docker's restart policies: whether a container whose main process ended starts again.</summary>
    private static bool ShouldRestart(ContainerRecord record, ContainerExitStatus exit, string? error)
    {
        var policy = record.Host.RestartPolicy ?? ContainerRestartPolicy.No;
        return policy.Mode switch
        {
            ContainerRestartMode.Always => true,
            ContainerRestartMode.UnlessStopped => !record.State.ManuallyStopped,
            ContainerRestartMode.OnFailure => (exit.ExitCode != 0 || error is not null)
                && (policy.MaximumRetryCount == 0 || record.State.RestartCount < policy.MaximumRetryCount),
            _ => false,
        };
    }

    /// <summary>A restart by the restart policy, after its delay, unless it is called off (a stop) meanwhile.</summary>
    private async Task RestartLaterAsync(string id, PendingRestart restart, TimeSpan delay)
    {
        bool started = false;
        try
        {
            await Task.Delay(delay, restart.Cancellation.Token);
            if (_shuttingDown) throw new OperationCanceledException();
            await StartHereAsync(id, RestartOutput, CancellationToken.None, byPolicy: true);
            started = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            // It cannot start (a port taken, an image removed): it stays exited, with the reason
            try
            {
                if (File.Exists(RecordPath(id)))
                    await RecordFile(id).UpdateAsync(r =>
                    {
                        r.State.Status = ContainerStatus.Exited;
                        r.State.Error = $"restarting it failed: {e.Message}";
                        r.State.OwnerPid = null;
                        r.State.OwnerStart = null;
                        r.State.Socket = null;
                        return 0;
                    });
            }
            catch (Exception) { }
        }
        finally
        {
            _restarts.TryRemove(KeyValuePair.Create(id, restart));
            restart.Done.TrySetResult(started);
        }
    }

    /// <summary>
    /// Calls off the restart this process waits to make: true when it was called off (the container is then exited),
    /// false when there was none or it has started meanwhile.
    /// </summary>
    private async Task<bool> CancelRestartAsync(string id)
    {
        if (!_restarts.TryGetValue(id, out var restart)) return false;
        await restart.Cancellation.CancelAsync();
        if (await restart.Done.Task) return false;
        if (File.Exists(RecordPath(id)))
            await RecordFile(id).UpdateAsync(r =>
            {
                if (r.State.Status == ContainerStatus.Restarting)
                {
                    r.State.Status = ContainerStatus.Exited;
                    r.State.OwnerPid = null;
                    r.State.OwnerStart = null;
                    r.State.Socket = null;
                }
                r.State.ManuallyStopped = true;
                return 0;
            });
        _backoff.TryRemove(id, out _);
        return true;
    }

    /// <summary>Calls off the restarts this process waits to make (the engine is being disposed).</summary>
    internal async Task CancelRestartsAsync()
    {
        foreach (string id in _restarts.Keys) await CancelRestartAsync(id);
    }

    /// <summary>
    /// Waits for the restart this process is to make of a container: true once it runs here again (whether the
    /// restart has come or comes later), false when it does not (none was due, it was called off, or it failed).
    /// </summary>
    internal async Task<bool> WaitForRestartAsync(string id)
    {
        if (_restarts.TryGetValue(id, out var restart)) await restart.Done.Task;
        return RunsHere(id);
    }

    /// <summary>
    /// Starts the containers whose restart policy brings them back when Docker's daemon starts: <c>always</c>,
    /// <c>unless-stopped</c> unless they were stopped by hand, and <c>on-failure</c> after a failure with retries
    /// left. A container that does not start is left as it is.
    /// </summary>
    /// <returns>The containers it started.</returns>
    public async Task<IReadOnlyList<Container>> StartByRestartPolicyAsync(CancellationToken cancellationToken = default)
    {
        var started = new List<Container>();
        foreach (var info in List(all: true))
        {
            if (info.Status != ContainerStatus.Exited) continue;
            var policy = info.RestartPolicy;
            bool wanted = policy.Mode switch
            {
                ContainerRestartMode.Always => true,
                ContainerRestartMode.UnlessStopped => !info.ManuallyStopped,
                ContainerRestartMode.OnFailure => (info.ExitCode != 0 || info.Error is not null) && !info.ManuallyStopped
                    && (policy.MaximumRetryCount == 0 || info.RestartCount < policy.MaximumRetryCount),
                _ => false,
            };
            if (!wanted) continue;
            var container = new Container(this, info.Id);
            try
            {
                await container.StartAsync(cancellationToken: cancellationToken);
                started.Add(container);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _options.Log?.Invoke($"container {info.Name} was not started by its restart policy: {e.Message}");
            }
        }
        return started;
    }

    /// <summary>Changes a container's restart policy (<c>docker update --restart</c>); a running one's next end follows it.</summary>
    internal Task UpdateRestartPolicyAsync(string id, ContainerRestartPolicy policy, CancellationToken cancellationToken)
    {
        policy.Validate();
        return RecordFile(id).UpdateAsync(r =>
        {
            if (r.Host.AutoRemove && policy.Mode != ContainerRestartMode.No)
                throw new FormatException("Restart policy cannot be updated because AutoRemove is enabled for the container");
            r.Host.RestartPolicy = policy.Mode == ContainerRestartMode.No ? null : policy;
            return 0;
        }, cancellationToken);
    }

    /// <summary>A stop or kill by hand: <c>unless-stopped</c> keeps it stopped when the daemon starts.</summary>
    private async Task MarkStoppedAsync(string id, RunningContainer? running, bool exitOnNext)
    {
        if (running is not null && exitOnNext) running.ExitOnNext = true;
        try { await RecordFile(id).UpdateAsync(r => { r.State.ManuallyStopped = true; return 0; }); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { }
    }

    /// <summary>A signal's name without <c>SIG</c> (<c>9</c> and <c>SIGKILL</c> are <c>KILL</c>), to compare signals.</summary>
    private static string SignalName(string signal)
    {
        string name = signal.TrimStart('-').ToUpperInvariant();
        if (name.StartsWith("SIG", StringComparison.Ordinal)) name = name[3..];
        return name switch { "1" => "HUP", "2" => "INT", "3" => "QUIT", "9" => "KILL", "10" => "USR1", "12" => "USR2", "15" => "TERM", _ => name };
    }

    private static async Task PumpAsync(Stream source, ContainerStream stream, RunningContainer running)
    {
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            running.Log.Write(stream, buffer.AsSpan(0, read));
            foreach (var output in running.Outputs)
            {
                try { output(stream, buffer.AsSpan(0, read)); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>Waits for the end of the main process's run (one that its restart policy follows with another included).</summary>
    internal async Task<ContainerExitStatus> WaitAsync(string id, CancellationToken cancellationToken)
    {
        if (_running.TryGetValue(id, out var running) && running.Completion is { } completion)
            return await completion.WaitAsync(cancellationToken);
        // Restarting here: the end of the next run
        if (_restarts.TryGetValue(id, out var restart) && await restart.Done.Task.WaitAsync(cancellationToken)
            && _running.TryGetValue(id, out var again) && again.Completion is { } next)
            return await next.WaitAsync(cancellationToken);
        if (_attached.TryGetValue(id, out var attachment) && await attachment.ExitedOrDetached.WaitAsync(cancellationToken) is { } exit)
        {
            if (_attached.TryRemove(KeyValuePair.Create(id, attachment))) await attachment.DisposeAsync();
            // The helper has recorded the exit when it reports it; wait for its end to show
            for (int i = 0; i < 40 && TryInspect(id)?.Status == ContainerStatus.Running; i++) await Task.Delay(50, cancellationToken);
            return exit;
        }
        // Another process runs it: until it is no longer running, or a run of it ended (and it restarts)
        DateTimeOffset? finished = null;
        for (bool first = true; ; first = false)
        {
            var info = TryInspect(id);
            if (info is null) throw new ContainerNotFoundException(id);
            if (info.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)) return new ContainerExitStatus(info.Status == ContainerStatus.Created ? 0 : info.ExitCode);
            if (first) finished = info.FinishedAt;
            else if (info.FinishedAt != finished) return new ContainerExitStatus(info.ExitCode);
            await Task.Delay(250, cancellationToken);
        }
    }

    internal async Task StopAsync(string id, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (Inspect(id) is { Status: not (ContainerStatus.Running or ContainerStatus.Restarting) }) return;
        if (HelperSocketOf(id) is { } socket)
        {
            await HelperClient.RequestAsync(socket, new HelperRequest { Op = "stop", TimeoutSeconds = timeout?.TotalSeconds }, null, cancellationToken);
            // Until it is exited (a stop ends its restarts)
            while (TryInspect(id) is { Status: ContainerStatus.Running or ContainerStatus.Restarting })
                await WaitAsync(id, cancellationToken);
            return;
        }
        // A restart that was to come is called off; one that has started is stopped
        if (await CancelRestartAsync(id) || !_running.ContainsKey(id)) return;
        var running = RequireRunningHere(id);
        await MarkStoppedAsync(id, running, exitOnNext: true);
        var record = RecordFile(id).Read();
        var wait = timeout ?? TimeSpan.FromSeconds(record.Config.StopTimeoutSeconds);
        try { await running.Sandbox.SignalAsync(record.Config.StopSignal, cancellationToken); }
        catch (ContainerException) { }
        if (!await ExitsWithinAsync(running, wait, cancellationToken)) await KillAsync(id, "SIGKILL", cancellationToken);
        // Stopped once its end is recorded
        if (running.Completion is { } completion) await completion.WaitAsync(cancellationToken);
    }

    internal async Task KillAsync(string id, string signal, CancellationToken cancellationToken)
    {
        if (Inspect(id) is { Status: ContainerStatus.Restarting } restarting)
            throw new ContainerConflictException($"container {restarting.Name} is restarting, wait until the container is running");
        if (HelperSocketOf(id) is { } socket)
        {
            await HelperClient.RequestAsync(socket, new HelperRequest { Op = "kill", Signal = signal }, null, cancellationToken);
            return;
        }
        var running = RequireRunningHere(id);
        bool kill = SignalName(signal) == "KILL";
        // SIGKILL or the stop signal ends the restarts, as Docker's kill does; any signal by hand counts as a stop for unless-stopped
        await MarkStoppedAsync(id, running, exitOnNext: kill || SignalName(signal) == SignalName(RecordFile(id).Read().Config.StopSignal));
        await running.Sandbox.SignalAsync(signal, cancellationToken);
        // SIGKILL that does not end it in a few seconds: the machine is powered off
        if (kill && !await ExitsWithinAsync(running, TimeSpan.FromSeconds(5), cancellationToken))
            await running.Sandbox.Machine.StopAsync();
        if (kill && running.Completion is { } completion) await completion.WaitAsync(cancellationToken);
    }

    private static async Task<bool> ExitsWithinAsync(RunningContainer running, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await running.Main.Exited.WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (GuestProcessException)
        {
            return true;
        }
    }

    internal async Task<ContainerProcess> StartExecAsync(string id, IReadOnlyList<string> command, ContainerExecOptions? options, CancellationToken cancellationToken)
    {
        if (command.Count == 0) throw new ArgumentException("no command", nameof(command));
        if (HelperSocketOf(id) is { } socket)
            return await HelperClient.ExecAsync(socket, new HelperRequest
            {
                Op = "exec",
                Command = [.. command],
                Environment = options?.Environment?.ToDictionary(),
                WorkingDirectory = options?.WorkingDirectory,
                User = options?.User,
                Stdin = true,
                Tty = options?.Tty ?? false,
                Columns = options?.ConsoleSize?.Columns ?? 0,
                Rows = options?.ConsoleSize?.Rows ?? 0,
            }, cancellationToken);
        return ContainerProcess.FromGuest(await StartGuestExecAsync(id, command, options, cancellationToken));
    }

    internal async Task ResizeAsync(string id, TerminalSize size, CancellationToken cancellationToken)
    {
        if (Inspect(id) is { Status: not ContainerStatus.Running } or { Tty: false }) return;
        if (HelperSocketOf(id) is { } socket)
        {
            await HelperClient.RequestAsync(socket, new HelperRequest { Op = "resize", Columns = size.Columns, Rows = size.Rows }, null, cancellationToken);
            return;
        }
        if (GetRunning(id) is { Main: { IsTerminal: true, Exited.IsCompleted: false } main })
        {
            try { await main.ResizeAsync(size.Columns, size.Rows, cancellationToken); }
            catch (Exception e) when (e is Nunkernel.Devices.VsockException or ObjectDisposedException) { } // it ended meanwhile
        }
    }

    /// <summary>Starts a process in a container this process runs.</summary>
    internal async Task<GuestProcess> StartGuestExecAsync(string id, IReadOnlyList<string> command, ContainerExecOptions? options, CancellationToken cancellationToken)
    {
        if (command.Count == 0) throw new ArgumentException("no command", nameof(command));
        var running = RequireRunningHere(id);
        var record = RecordFile(id).Read();
        var env = new List<string>(record.Config.Env);
        if (!env.Any(e => e.StartsWith("HOSTNAME=", StringComparison.Ordinal))) env.Add("HOSTNAME=" + record.Config.Hostname);
        foreach (var (key, value) in options?.Environment ?? new Dictionary<string, string>())
        {
            int existing = env.FindIndex(e => e.StartsWith(key + "=", StringComparison.Ordinal));
            if (existing >= 0) env[existing] = $"{key}={value}";
            else env.Add($"{key}={value}");
        }
        GuestTerminal? terminal = null;
        if (options?.Tty == true)
        {
            if (!env.Any(e => e.StartsWith("TERM=", StringComparison.Ordinal))) env.Add("TERM=xterm");
            var size = options.ConsoleSize?.Validate("console size") ?? TerminalSize.Default;
            terminal = new GuestTerminal(size.Columns, size.Rows);
        }
        return await running.Sandbox.ExecAsync(new ExecSpec(command, env,
            options?.WorkingDirectory ?? record.Config.WorkingDir, options?.User ?? record.Config.User), terminal, cancellationToken);
    }

    internal async Task<ContainerAttachment> AttachAsync(string id, ContainerOutputHandler? output, bool stdin, CancellationToken cancellationToken)
    {
        if (HelperSocketOf(id) is { } socket)
            return await HelperClient.AttachAsync(socket, stdin && Inspect(id).OpenStdin, output, cancellationToken, terminal: Inspect(id).Tty);
        var running = RequireRunningHere(id);
        if (output is not null) running.AddOutput(output);
        async Task<ContainerExitStatus?> ExitedAsync() => running.Completion is { } completion ? await completion : null;
        return new ContainerAttachment(stdin && Inspect(id).OpenStdin ? running.Main.StandardInput : null, ExitedAsync(), () =>
        {
            if (output is not null) running.RemoveOutput(output);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Detaches from the containers this engine started in helpers (they go on).</summary>
    internal async ValueTask DetachAllAsync()
    {
        foreach (var id in _attached.Keys)
            if (_attached.TryRemove(id, out var attachment)) await attachment.DisposeAsync();
    }

    private static string NewName(ContainerNamesFile file)
    {
        for (int attempt = 0; ; attempt++)
        {
            string name = $"{Adjectives[Random.Shared.Next(Adjectives.Length)]}_{Nouns[Random.Shared.Next(Nouns.Length)]}";
            if (attempt > 10) name += Random.Shared.Next(10);
            if (!file.Names.ContainsKey(name)) return name;
        }
    }

    private static readonly string[] Adjectives =
    [
        "brave", "calm", "clever", "eager", "fancy", "gentle", "happy", "jolly", "keen", "lucid", "merry", "nimble",
        "proud", "quick", "quiet", "sharp", "silly", "sleepy", "steady", "sunny", "swift", "tender", "vivid", "witty",
    ];

    private static readonly string[] Nouns =
    [
        "aurora", "badger", "comet", "delta", "ember", "falcon", "garnet", "harbor", "island", "jasper", "kestrel",
        "lagoon", "meadow", "nebula", "orchid", "pebble", "quartz", "raven", "summit", "tundra", "willow", "zephyr",
    ];

    // Docker's container names
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]+$")]
    private static partial Regex NamePattern();

    // An exposed port: PORT/PROTOCOL
    [GeneratedRegex("^[0-9]{1,5}/(tcp|udp|sctp)$")]
    private static partial Regex PortSpecPattern();
}

/// <summary>A container this process runs: its machine, main process and log.</summary>
internal sealed class RunningContainer(Sandbox sandbox, GuestProcess main, ContainerLog log, ContainerOutputHandler? output)
{
    private readonly Lock _lock = new();
    private ContainerOutputHandler[] _outputs = output is null ? [] : [output];

    /// <summary>Where the main process's output goes besides the log.</summary>
    public ContainerOutputHandler[] Outputs => Volatile.Read(ref _outputs);

    public void AddOutput(ContainerOutputHandler handler)
    {
        lock (_lock) _outputs = [.. _outputs, handler];
    }

    public void RemoveOutput(ContainerOutputHandler handler)
    {
        lock (_lock) _outputs = [.. _outputs.Where(h => h != handler)];
    }

    public Sandbox Sandbox { get; } = sandbox;
    public GuestProcess Main { get; } = main;
    public ContainerLog Log { get; } = log;
    public Task<ContainerExitStatus>? Completion { get; set; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Its health checks, if it has them.</summary>
    public HealthMonitor? Health { get; set; }

    /// <summary>It was stopped (or killed) by hand: its restart policy does not start it again when this run ends.</summary>
    public volatile bool ExitOnNext;

    /// <summary>The disks' locks, held while the machine has them.</summary>
    public List<FileStream> Locks { get; init; } = [];
}

/// <summary>A restart a process is to make, by a container's restart policy.</summary>
internal sealed class PendingRestart
{
    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>True once the container runs again; false when the restart was called off or failed.</summary>
    public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A stream that disposes what produces it (an exec's process) with it.</summary>
internal sealed class OwningStream(Stream inner, IAsyncDisposable owner) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await owner.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
