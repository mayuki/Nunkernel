using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Sandboxes;
using Nunkernel.Containers.Store;

namespace Nunkernel.Containers;

/// <summary>A container's name is taken, or it is running when it must not be.</summary>
public sealed class ContainerConflictException(string message) : Exception(message);

/// <summary>No container has that name or ID.</summary>
public sealed class ContainerNotFoundException(string nameOrId) : Exception($"no such container: {nameOrId}")
{
    public string NameOrId { get; } = nameOrId;
}

/// <summary>
/// The containers of an engine (<see cref="ContainerEngine.Containers"/>). A container runs in the process that
/// started it (its machine is that process's): this process's containers are controlled here; the others are seen
/// in the store.
/// </summary>
public sealed partial class ContainerService
{
    private const string DefaultPath = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    private static readonly long ProcessStart = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

    private readonly string _directory;
    private readonly ImageService _images;
    private readonly ContainerEngineOptions _options;
    private readonly StoreFile<ContainerNamesFile> _names;
    private readonly ConcurrentDictionary<string, RunningContainer> _running = new();

    internal ContainerService(string storeDirectory, ImageService images, ContainerEngineOptions options)
    {
        _directory = Path.Combine(storeDirectory, "containers");
        _images = images;
        _options = options;
        _names = new StoreFile<ContainerNamesFile>(Path.Combine(_directory, "names.json"), ContainerJson.Default.ContainerNamesFile);
        images.UsedBy = imageId => List(all: true).FirstOrDefault(c => c.ImageId == imageId)?.Name;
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
            if (!port.Protocol.Equals("tcp", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"{port.ContainerPort}/{port.Protocol}: only TCP ports are published");
            if (port.ContainerPort is < 1 or > 65535 || port.HostPort is < 0 or > 65535) throw new FormatException($"invalid port {port.ContainerPort}");
        }
        if (spec.Cpus is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(spec), "a container has 1 to 16 CPUs");
        if (spec.MemoryMiB is < 128) throw new ArgumentOutOfRangeException(nameof(spec), "a container has at least 128 MiB of memory");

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
        foreach (var port in spec.Ports)
            if (!exposed.Contains($"{port.ContainerPort}/tcp")) exposed.Add($"{port.ContainerPort}/tcp");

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
            },
            Host = new ContainerHostRecord
            {
                Ports = [.. spec.Ports],
                ExtraHosts = [.. spec.ExtraHosts],
                MemoryMiB = spec.MemoryMiB ?? SandboxDefaults.MemoryMiB,
                Cpus = spec.Cpus ?? 1,
                GuestCpu = spec.GuestCpu ?? _options.GuestCpu,
                AutoRemove = spec.AutoRemove,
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
        return new Container(this, id);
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
        foreach (string dir in Directory.EnumerateDirectories(_directory))
        {
            var info = TryInspect(Path.GetFileName(dir));
            if (info is not null && (all || info.Status == ContainerStatus.Running)) result.Add(info);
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

    /// <summary>Removes a container and its disk (a running one only with <paramref name="force"/>, which kills it).</summary>
    public Task RemoveAsync(string nameOrId, bool force = false, CancellationToken cancellationToken = default)
        => RemoveAsync(Get(nameOrId).Id, force, internalCall: true, cancellationToken);

    internal async Task RemoveAsync(string id, bool force, bool internalCall, CancellationToken cancellationToken)
    {
        var info = Inspect(id);
        if (info.Status == ContainerStatus.Running)
        {
            if (!force)
                throw new ContainerConflictException($"cannot remove container \"/{info.Name}\": container is running: stop the container before attempting removal or force remove");
            if (_running.ContainsKey(id)) await KillAsync(id, "SIGKILL", cancellationToken);
            else throw new ContainerConflictException($"cannot remove container \"/{info.Name}\": it runs in another process (pid {info.OwnerPid})");
            await WaitAsync(id, cancellationToken);
        }
        await DeleteAsync(id, info.Name);
    }

    private async Task DeleteAsync(string id, string name)
    {
        await _names.UpdateAsync(file =>
        {
            if (file.Names.TryGetValue(name, out string? owner) && owner == id) file.Names.Remove(name);
            return 0;
        });
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(ContainerDirectory(id))) Directory.Delete(ContainerDirectory(id), recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
        }
    }

    // ---- State ----

    private string ContainerDirectory(string id) => Path.Combine(_directory, id);
    private string RecordPath(string id) => Path.Combine(_directory, id, "container.json");
    internal string LogPath(string id) => Path.Combine(_directory, id, "log.jsonl");
    private StoreFile<ContainerRecord> RecordFile(string id) => new(RecordPath(id), ContainerJson.Default.ContainerRecord);

    internal ContainerInfo Inspect(string id) => TryInspect(id) ?? throw new ContainerNotFoundException(id);

    private ContainerInfo? TryInspect(string id)
    {
        if (!File.Exists(RecordPath(id))) return null;
        ContainerRecord record;
        try { record = RecordFile(id).Read(); }
        catch (System.Text.Json.JsonException) { return null; }
        if (record.Id.Length == 0) return null;
        if (record.State.Status != ContainerStatus.Running) return new ContainerInfo(record, record.State.Status, null);
        if (_running.ContainsKey(id) || OwnerAlive(record.State)) return new ContainerInfo(record, ContainerStatus.Running, null);
        // The process that ran it ended (and its machine with it)
        return new ContainerInfo(record, ContainerStatus.Exited, $"the process that ran it (pid {record.State.OwnerPid}) ended");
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

    private RunningContainer RequireRunningHere(string id)
    {
        if (_running.TryGetValue(id, out var running)) return running;
        var info = Inspect(id);
        throw info.Status == ContainerStatus.Running
            ? new ContainerConflictException($"container {info.Name} runs in another process (pid {info.OwnerPid})")
            : new ContainerConflictException($"container {info.Name} is not running");
    }

    // ---- Lifecycle ----

    internal async Task StartAsync(string id, ContainerOutputHandler? output, CancellationToken cancellationToken)
    {
        var info = Inspect(id);
        if (info.Status == ContainerStatus.Running) throw new ContainerConflictException($"container {info.Name} is already running");
        var record = RecordFile(id).Read();
        var image = _images.Find(record.ImageId) ?? throw new ImageNotFoundException(record.ImageId);

        Sandbox? sandbox = null;
        ContainerLog? log = null;
        try
        {
            sandbox = await Sandbox.BootAsync(new SandboxOptions
            {
                DiskPath = Path.Combine(ContainerDirectory(id), "rw.img"),
                KernelPath = _options.KernelPath,
                MemoryMiB = record.Host.MemoryMiB,
                Cpus = record.Host.Cpus,
                Precompile = _options.Precompile,
                GuestCpu = record.Host.GuestCpu,
                PrecompileProgress = _options.PrecompileProgress,
                Log = _options.Log,
            }, cancellationToken);
            await sandbox.SetupAsync(record.Config.Hostname, record.Host.ExtraHosts, cancellationToken);
            await sandbox.PrepareRootAsync(_images, image, cancellationToken);

            var published = new List<PublishedPort>();
            foreach (var binding in record.Host.Ports)
            {
                var address = binding.HostIp is { Length: > 0 } ip ? IPAddress.Parse(ip) : IPAddress.Any;
                try
                {
                    var forward = sandbox.Forward(binding.HostPort, binding.ContainerPort, address);
                    published.Add(new PublishedPort(binding.ContainerPort, "tcp", address.ToString(), forward.LocalEndPoint.Port));
                }
                catch (System.Net.Sockets.SocketException e)
                {
                    throw new ContainerException($"Bind for {address}:{binding.HostPort} failed: {(e.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse ? "port is already allocated" : e.Message)}", e);
                }
            }

            log = new ContainerLog(LogPath(id));
            var env = record.Config.Env.Any(e => e.StartsWith("HOSTNAME=", StringComparison.Ordinal))
                ? record.Config.Env
                : [.. record.Config.Env, "HOSTNAME=" + record.Config.Hostname];
            var main = await sandbox.StartAsync(record.Config.Hostname, new ExecSpec(record.Config.Args, env, record.Config.WorkingDir, record.Config.User), cancellationToken);
            if (!record.Config.OpenStdin) await main.StandardInput.DisposeAsync();

            var running = new RunningContainer(sandbox, main, log, output);
            _running[id] = running;
            await RecordFile(id).UpdateAsync(r =>
            {
                r.State = new ContainerStateRecord
                {
                    Status = ContainerStatus.Running,
                    StartedAt = DateTimeOffset.UtcNow,
                    OwnerPid = Environment.ProcessId,
                    OwnerStart = ProcessStart,
                    Ports = published,
                    RestartCount = r.State.RestartCount,
                };
                return 0;
            }, cancellationToken);
            running.Completion = RunAsync(id, running);
        }
        catch
        {
            _running.TryRemove(id, out _);
            log?.Dispose();
            if (sandbox is not null) await sandbox.DisposeAsync();
            throw;
        }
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
        try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        running.Log.Dispose();

        await RecordFile(id).UpdateAsync(r =>
        {
            r.State.Status = ContainerStatus.Exited;
            r.State.ExitCode = exit.ExitCode;
            r.State.Error = error;
            r.State.FinishedAt = DateTimeOffset.UtcNow;
            r.State.OwnerPid = null;
            r.State.OwnerStart = null;
            r.State.Ports = [];
            return 0;
        });
        await running.Sandbox.SyncAsync();
        await running.Sandbox.DisposeAsync();
        _running.TryRemove(id, out _);
        if (RecordFile(id).Read().Host.AutoRemove) await DeleteAsync(id, Inspect(id).Name);
        return exit;
    }

    private static async Task PumpAsync(Stream source, ContainerStream stream, RunningContainer running)
    {
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            running.Log.Write(stream, buffer.AsSpan(0, read));
            try { running.Output?.Invoke(stream, buffer.AsSpan(0, read)); }
            catch (Exception) { }
        }
    }

    internal async Task<ContainerExitStatus> WaitAsync(string id, CancellationToken cancellationToken)
    {
        if (_running.TryGetValue(id, out var running) && running.Completion is { } completion)
            return await completion.WaitAsync(cancellationToken);
        while (true)
        {
            var info = TryInspect(id);
            if (info is null) throw new ContainerNotFoundException(id);
            if (info.Status != ContainerStatus.Running) return new ContainerExitStatus(info.Status == ContainerStatus.Created ? 0 : info.ExitCode);
            await Task.Delay(250, cancellationToken);
        }
    }

    internal async Task StopAsync(string id, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (Inspect(id) is { Status: not ContainerStatus.Running }) return;
        var running = RequireRunningHere(id);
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
        var running = RequireRunningHere(id);
        await running.Sandbox.SignalAsync(signal, cancellationToken);
        bool kill = signal.TrimStart('-').ToUpperInvariant() is "KILL" or "SIGKILL" or "9";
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

    internal async Task<GuestProcess> StartExecAsync(string id, IReadOnlyList<string> command, ContainerExecOptions? options, CancellationToken cancellationToken)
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
        return await running.Sandbox.ExecAsync(new ExecSpec(command, env,
            options?.WorkingDirectory ?? record.Config.WorkingDir, options?.User ?? record.Config.User), cancellationToken);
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
}

/// <summary>A container this process runs: its machine, main process and log.</summary>
internal sealed class RunningContainer(Sandbox sandbox, GuestProcess main, ContainerLog log, ContainerOutputHandler? output)
{
    public Sandbox Sandbox { get; } = sandbox;
    public GuestProcess Main { get; } = main;
    public ContainerLog Log { get; } = log;
    public ContainerOutputHandler? Output { get; } = output;
    public Task<ContainerExitStatus>? Completion { get; set; }
}
