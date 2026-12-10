using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Nunkernel.Containers.DockerApi.Http;

namespace Nunkernel.Containers.DockerApi;

/// <summary>The reapers the server runs in place of <c>testcontainers/ryuk</c> containers.</summary>
internal sealed class ReaperRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Reaper> _reapers = new();

    /// <summary>Whether an image is Testcontainers' Ryuk (any tag or registry).</summary>
    public static bool IsReaperImage(string image)
        => ImageReference.TryParse(image, out var reference) && reference.FamiliarName.EndsWith("testcontainers/ryuk", StringComparison.Ordinal);

    /// <summary>The image a reaper is said to run, when the store has no such image (the daemon serves Ryuk itself).</summary>
    public static JsonObject ImageInspect(string name)
    {
        string id = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("nunkernel-reaper")));
        var reference = ImageReference.Parse(name);
        return new JsonObject
        {
            ["Id"] = id,
            ["RepoTags"] = reference.Tag is { } ? new JsonArray(reference.FamiliarString.Split('@')[0]) : new JsonArray(),
            ["RepoDigests"] = reference.Digest is { } ? new JsonArray(reference.FamiliarName + "@" + reference.Digest) : new JsonArray(),
            ["Parent"] = "",
            ["Comment"] = "served by the Nunkernel daemon",
            ["Created"] = DockerShapes.Time(DateTimeOffset.UnixEpoch),
            ["Author"] = "",
            ["Config"] = new JsonObject
            {
                ["ExposedPorts"] = new JsonObject { [$"{Reaper.RyukPort}/tcp"] = new JsonObject() },
                ["Entrypoint"] = new JsonArray("/bin/ryuk"),
                ["Env"] = new JsonArray(),
                ["Labels"] = null,
            },
            ["Architecture"] = "arm64",
            ["Os"] = "linux",
            ["Size"] = 0,
            ["RootFS"] = new JsonObject { ["Type"] = "layers", ["Layers"] = new JsonArray() },
            ["Metadata"] = new JsonObject { ["LastTagTime"] = DockerShapes.Time(null) },
        };
    }

    public Reaper Create(JsonObject body, string? name, ApiState state)
    {
        var reaper = new Reaper(body, name, state, this);
        if (_reapers.Values.Any(r => r.Name == reaper.Name) || state.Engine.Containers.Find(reaper.Name) is not null)
            throw new ContainerConflictException($"Conflict. The container name \"/{reaper.Name}\" is already in use");
        _reapers[reaper.Id] = reaper;
        return reaper;
    }

    public Reaper? Find(string nameOrId)
    {
        string key = nameOrId.TrimStart('/');
        if (key.Length == 0) return null;
        if (_reapers.TryGetValue(key, out var byId)) return byId;
        return _reapers.Values.FirstOrDefault(r => r.Name == key)
            ?? (_reapers.Values.Where(r => r.Id.StartsWith(key, StringComparison.Ordinal)).ToList() is [var only] ? only : null);
    }

    public IReadOnlyList<Reaper> List() => [.. _reapers.Values];

    public void Remove(Reaper reaper) => _reapers.TryRemove(reaper.Id, out _);

    public async ValueTask DisposeAsync()
    {
        foreach (var reaper in _reapers.Values) await reaper.ExitAsync(reap: false);
    }
}

/// <summary>
/// Ryuk's protocol on a host port: each line (<c>label=KEY=VALUE</c>, several joined by <c>&amp;</c>) is a filter,
/// answered with <c>ACK</c>; once the last connection has been closed for the reconnection time-out (10 s), the
/// containers, volumes and images that match a filter are removed and the reaper ends. It ends too when nobody
/// connects within the connection time-out (60 s).
/// </summary>
internal sealed class Reaper
{
    public const int RyukPort = 8080;
    private readonly ApiState _state;
    private readonly ReaperRegistry _registry;
    private readonly Lock _lock = new();
    private readonly List<List<KeyValuePair<string, string>>> _filters = [];
    private readonly List<(DateTimeOffset Time, string Line)> _log = [];
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan _connectionTimeout, _reconnectionTimeout;
    private readonly int _requestedHostPort;
    private TcpListener? _listener;
    private CancellationTokenSource? _countdown;
    private int _connections;
    private bool _everConnected;

    public Reaper(JsonObject body, string? name, ApiState state, ReaperRegistry registry)
    {
        _state = state;
        _registry = registry;
        Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Name = name is { Length: > 0 } ? name.TrimStart('/') : "reaper_" + Id[..12];
        Image = Json.Str(body, "Image")!;
        Labels = Json.StringMap(body, "Labels");
        var host = Json.Obj(body, "HostConfig");
        AutoRemove = Json.Bool(host, "AutoRemove");
        if (Json.Obj(host, "PortBindings")?[$"{RyukPort}/tcp"] is JsonArray { Count: > 0 } bindings && bindings[0] is JsonObject binding
            && int.TryParse(Json.Str(binding, "HostPort"), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            _requestedHostPort = port;
        var env = (Json.Strings(body, "Env") ?? []).Select(e => e.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        _connectionTimeout = Duration(env.GetValueOrDefault("RYUK_CONNECTION_TIMEOUT")) ?? TimeSpan.FromSeconds(60);
        _reconnectionTimeout = Duration(env.GetValueOrDefault("RYUK_RECONNECTION_TIMEOUT")) ?? TimeSpan.FromSeconds(10);
        Created = DateTimeOffset.UtcNow;
    }

    public string Id { get; }
    public string Name { get; }
    public string Image { get; }
    public Dictionary<string, string> Labels { get; }
    public bool AutoRemove { get; }
    public DateTimeOffset Created { get; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public ContainerStatus Status { get; private set; } = ContainerStatus.Created;
    public int ExitCode { get; private set; }
    public int? HostPort { get; private set; }

    public IReadOnlyList<(DateTimeOffset Time, string Line)> Log
    {
        get { lock (_lock) return [.. _log]; }
    }

    public Task<int> WaitAsync(CancellationToken cancellationToken) => Status == ContainerStatus.Created ? Task.FromResult(0) : _exited.Task.WaitAsync(cancellationToken);

    public void Start()
    {
        lock (_lock)
        {
            if (Status != ContainerStatus.Created) return;
            _listener = new TcpListener(IPAddress.Loopback, _requestedHostPort);
            _listener.Start();
            HostPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Status = ContainerStatus.Running;
            StartedAt = DateTimeOffset.UtcNow;
            Write($"level=INFO msg=starting connection_timeout={_connectionTimeout.TotalSeconds}s reconnection_timeout={_reconnectionTimeout.TotalSeconds}s port={RyukPort}");
            Write($"level=INFO msg=Started address=[::]:{RyukPort}");
        }
        _ = AcceptAsync(_listener);
        _ = Task.Run(async () =>
        {
            await Task.Delay(_connectionTimeout);
            bool idle;
            lock (_lock) idle = !_everConnected && Status == ContainerStatus.Running;
            if (idle)
            {
                Write("level=WARN msg=\"no connection within the connection timeout\"");
                await ExitAsync(reap: true);
            }
        });
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        lock (_lock)
        {
            _connections++;
            _everConnected = true;
            _countdown?.Cancel();
            _countdown = null;
        }
        Write($"level=INFO msg=\"client connected\" address={client.Client.RemoteEndPoint}");
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (line.Length == 0) continue;
                    var filter = HttpRequest.ParseQuery(line).SelectMany(p => p.Value.Select(v => KeyValuePair.Create(p.Key, v))).ToList();
                    lock (_lock) _filters.Add(filter);
                    Write($"level=INFO msg=\"adding filter\" args=\"{line}\"");
                    await stream.WriteAsync("ACK\n"u8.ToArray());
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }
        CancellationTokenSource? countdown = null;
        lock (_lock)
        {
            if (--_connections == 0 && Status == ContainerStatus.Running) _countdown = countdown = new CancellationTokenSource();
        }
        Write("level=INFO msg=\"client disconnected\"");
        if (countdown is null) return;
        try { await Task.Delay(_reconnectionTimeout, countdown.Token); }
        catch (OperationCanceledException) { return; }
        await ExitAsync(reap: true);
    }

    /// <summary>Removes what the filters match (when <paramref name="reap"/>), then ends.</summary>
    public async Task ExitAsync(bool reap, int exitCode = 0)
    {
        lock (_lock)
        {
            if (Status != ContainerStatus.Running) return;
            Status = ContainerStatus.Exited; // no more connections are served
        }
        _listener?.Stop();
        if (reap) await ReapAsync();
        lock (_lock)
        {
            ExitCode = exitCode;
            FinishedAt = DateTimeOffset.UtcNow;
        }
        Write("level=INFO msg=done");
        _state.Events.Publish("container", "die", Id, Attributes(exitCode));
        _exited.TrySetResult(exitCode);
        if (AutoRemove)
        {
            _registry.Remove(this);
            _state.Events.Publish("container", "destroy", Id, Attributes(null));
        }
    }

    private async Task ReapAsync()
    {
        List<List<KeyValuePair<string, string>>> filters;
        lock (_lock) filters = [.. _filters];
        var engine = _state.Engine;
        foreach (var filter in filters)
        {
            var labels = filter.Where(f => f.Key == "label").Select(f => f.Value).ToList();
            if (labels.Count == 0) continue; // a filter without labels would match everything
            bool Matches(IReadOnlyDictionary<string, string> l) => labels.All(f => DockerFilters.MatchesLabel(l, f));

            int containers = 0, networks = 0, volumes = 0, images = 0;
            foreach (var container in engine.Containers.List(all: true).Where(c => Matches(c.Labels)))
            {
                try
                {
                    await engine.Containers.RemoveAsync(container.Id, force: true, CancellationToken.None, removeVolumes: true);
                    _state.Events.Publish("container", "destroy", container.Id, EventHub.ContainerAttributes(container));
                    containers++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Write($"level=ERROR msg=\"remove container\" id={container.Id[..12]} error=\"{e.Message}\"");
                }
            }
            foreach (var reaper in _registry.List().Where(r => r != this && Matches(r.Labels))) await reaper.ExitAsync(reap: false);
            foreach (var network in engine.Networks.List().Where(n => n.Name != NetworkService.BridgeName && Matches(n.Labels)))
            {
                try
                {
                    await engine.Networks.RemoveAsync(network.Id);
                    _state.Events.Publish("network", "destroy", network.Id, new Dictionary<string, string> { ["name"] = network.Name, ["type"] = network.Driver });
                    networks++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Write($"level=ERROR msg=\"remove network\" id={network.ShortId} error=\"{e.Message}\"");
                }
            }
            foreach (var volume in engine.Volumes.List().Where(v => Matches(v.Labels)))
            {
                try
                {
                    await engine.Volumes.RemoveAsync(volume.Name);
                    _state.Events.Publish("volume", "destroy", volume.Name);
                    volumes++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Write($"level=ERROR msg=\"remove volume\" name={volume.Name} error=\"{e.Message}\"");
                }
            }
            foreach (var image in engine.Images.List().Where(i => Matches(engine.Images.GetConfig(i).Config?.Labels ?? new Dictionary<string, string>())))
            {
                try
                {
                    await engine.Images.RemoveAsync(image.Id, force: true);
                    images++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Write($"level=ERROR msg=\"remove image\" id={image.Id} error=\"{e.Message}\"");
                }
            }
            Write($"level=INFO msg=removed filter=\"{string.Join('&', filter.Select(f => $"{f.Key}={f.Value}"))}\" containers={containers} networks={networks} volumes={volumes} images={images}");
        }
    }

    public Dictionary<string, string> Attributes(int? exitCode)
    {
        var attributes = new Dictionary<string, string>(Labels) { ["name"] = Name, ["image"] = DockerShapes.Familiar(Image) };
        if (exitCode is { } code) attributes["exitCode"] = code.ToString(CultureInfo.InvariantCulture);
        return attributes;
    }

    private void Write(string line)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lock) _log.Add((now, $"time={now:yyyy-MM-ddTHH:mm:ss.fffZ} {line}\n"));
        _state.Options.Log?.Invoke($"reaper {Id[..12]}: {line}");
    }

    public JsonObject Inspect()
    {
        bool running = Status == ContainerStatus.Running;
        var ports = new JsonObject();
        if (running) ports[$"{RyukPort}/tcp"] = new JsonArray(new JsonObject { ["HostIp"] = "127.0.0.1", ["HostPort"] = HostPort!.Value.ToString(CultureInfo.InvariantCulture) });
        return new JsonObject
        {
            ["Id"] = Id,
            ["Created"] = DockerShapes.Time(Created),
            ["Path"] = "/bin/ryuk",
            ["Args"] = new JsonArray(),
            ["State"] = new JsonObject
            {
                ["Status"] = DockerShapes.State(Status),
                ["Running"] = running,
                ["Paused"] = false,
                ["Restarting"] = false,
                ["OOMKilled"] = false,
                ["Dead"] = false,
                ["Pid"] = running ? Environment.ProcessId : 0,
                ["ExitCode"] = ExitCode,
                ["Error"] = "",
                ["StartedAt"] = DockerShapes.Time(StartedAt),
                ["FinishedAt"] = DockerShapes.Time(FinishedAt),
            },
            ["Image"] = Image,
            ["Name"] = "/" + Name,
            ["RestartCount"] = 0,
            ["Driver"] = "nunkernel-reaper",
            ["Platform"] = "linux",
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "bridge", ["AutoRemove"] = AutoRemove },
            ["Mounts"] = new JsonArray(),
            ["Config"] = new JsonObject
            {
                ["Hostname"] = Id[..12],
                ["Image"] = Image,
                ["Labels"] = DockerShapes.Map(Labels),
                ["ExposedPorts"] = new JsonObject { [$"{RyukPort}/tcp"] = new JsonObject() },
                ["Tty"] = false,
                ["Env"] = new JsonArray(),
                ["Cmd"] = null,
                ["Entrypoint"] = new JsonArray("/bin/ryuk"),
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Ports"] = ports,
                ["IPAddress"] = "",
                ["Gateway"] = "",
                ["Networks"] = new JsonObject(),
            },
        };
    }

    public JsonObject Summary()
    {
        bool running = Status == ContainerStatus.Running;
        var ports = new JsonArray();
        ports.Add(running
            ? new JsonObject { ["IP"] = "127.0.0.1", ["PrivatePort"] = RyukPort, ["PublicPort"] = HostPort, ["Type"] = "tcp" }
            : new JsonObject { ["PrivatePort"] = RyukPort, ["Type"] = "tcp" });
        return new JsonObject
        {
            ["Id"] = Id,
            ["Names"] = new JsonArray("/" + Name),
            ["Image"] = Image,
            ["ImageID"] = "",
            ["Command"] = "/bin/ryuk",
            ["Created"] = Created.ToUnixTimeSeconds(),
            ["Ports"] = ports,
            ["Labels"] = DockerShapes.Map(Labels),
            ["State"] = DockerShapes.State(Status),
            ["Status"] = Status switch
            {
                ContainerStatus.Running => $"Up {DockerShapes.HumanDuration(DateTimeOffset.UtcNow - StartedAt!.Value)}",
                ContainerStatus.Exited => $"Exited ({ExitCode}) {DockerShapes.HumanDuration(DateTimeOffset.UtcNow - FinishedAt!.Value)} ago",
                _ => "Created",
            },
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "bridge" },
            ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject() },
            ["Mounts"] = new JsonArray(),
        };
    }

    // Go durations as Ryuk reads them: 10s, 1m, 1m30s, 500ms
    private static TimeSpan? Duration(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var match = System.Text.RegularExpressions.Regex.Matches(text, @"(\d+(?:\.\d+)?)(ms|s|m|h)");
        if (match.Count == 0) return null;
        double ms = 0;
        foreach (System.Text.RegularExpressions.Match m in match)
        {
            double n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            ms += m.Groups[2].Value switch { "ms" => n, "s" => n * 1000, "m" => n * 60_000, _ => n * 3_600_000 };
        }
        return TimeSpan.FromMilliseconds(ms);
    }
}
