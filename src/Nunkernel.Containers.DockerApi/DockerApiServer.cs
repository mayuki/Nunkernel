using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nunkernel.Containers.DockerApi.Http;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers.DockerApi;

/// <summary>Where and how the Docker Engine API is served.</summary>
public sealed record DockerApiOptions
{
    /// <summary>A Unix socket to listen on; default (not on Windows): <c>run/docker.sock</c> in the store. Empty: none.</summary>
    public string? UnixSocketPath { get; init; }

    /// <summary>A named pipe to listen on (Windows); default <c>nunkernel_engine</c> there. Empty: none.</summary>
    public string? NamedPipeName { get; init; }

    /// <summary>
    /// A TCP address to listen on, without TLS or authentication (anyone who reaches it controls the containers and
    /// what they mount of the host): loopback only, unless you mean it. Default: none.
    /// </summary>
    public IPEndPoint? TcpEndPoint { get; init; }

    /// <summary>
    /// The engine version reported by <c>/version</c> and <c>/info</c>. Default: a Docker version with a
    /// <c>-nunkernel</c> suffix, which tools that check for a minimum Docker version accept; the API version is what
    /// clients negotiate with.
    /// </summary>
    public string Version { get; init; } = DockerApiServer.DefaultVersion;

    /// <summary>Where the server's own messages go (connections that fail, the reaper); default: nowhere.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// Start the stopped containers whose restart policy brings them back when Docker's daemon starts (<c>always</c>,
    /// <c>unless-stopped</c> unless stopped by hand), as dockerd does; default true.
    /// </summary>
    public bool StartContainersByRestartPolicy { get; init; } = true;
}

/// <summary>
/// The Docker Engine API on an engine: what the <c>docker</c> CLI, Testcontainers and other Docker clients talk to
/// (<c>DOCKER_HOST=unix://...</c>, <c>npipe://...</c> or <c>tcp://...</c>). Containers run as the engine runs them
/// (in helper processes, with <see cref="ContainerEngineOptions.SandboxHelper"/>, so they outlive the server).
/// </summary>
public sealed class DockerApiServer : IAsyncDisposable
{
    /// <summary>The highest API version served (Docker 28.0); clients negotiate down to it.</summary>
    public const string ApiVersion = "1.48";

    /// <summary>The lowest API version clients may ask for.</summary>
    public const string MinApiVersion = "1.24";

    /// <summary>
    /// The engine version reported by default: Docker's that goes with <see cref="ApiVersion"/> (tools compare it: Aspire
    /// wants 28 or later), Nunkernel's own in <c>/version</c>'s components.
    /// </summary>
    public const string DefaultVersion = "28.0.4-nunkernel";

    private readonly HttpServer _http;
    private readonly ApiState _state;
    private readonly Router _router = new();
    private readonly string? _socketPath;

    private DockerApiServer(ContainerEngine engine, DockerApiOptions options, IReadOnlyList<string> endpoints, string? socketPath)
    {
        _state = new ApiState(engine, options);
        Endpoints = endpoints;
        _socketPath = socketPath;
        SystemEndpoints.Map(_router);
        ImageEndpoints.Map(_router);
        ContainerEndpoints.Map(_router);
        ExecEndpoints.Map(_router);
        VolumeEndpoints.Map(_router);
        NetworkEndpoints.Map(_router);
        _http = new HttpServer(HandleAsync, options.Log);
    }

    /// <summary>Where it listens, as <c>DOCKER_HOST</c> names it (<c>unix:///path</c>, <c>npipe:////./pipe/name</c>, <c>tcp://host:port</c>).</summary>
    public IReadOnlyList<string> Endpoints { get; }

    /// <summary>Starts serving the engine.</summary>
    /// <exception cref="IOException">The socket or pipe is in use by a server that answers.</exception>
    public static async Task<DockerApiServer> StartAsync(ContainerEngine engine, DockerApiOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new DockerApiOptions();
        var listeners = new List<Socket>();
        var endpoints = new List<string>();
        string? socketPath = options.UnixSocketPath ?? (OperatingSystem.IsWindows() ? null : Path.Combine(engine.StoreDirectory, "run", "docker.sock"));
        string? pipe = options.NamedPipeName ?? (OperatingSystem.IsWindows() ? "nunkernel_engine" : null);
        try
        {
            if (!string.IsNullOrEmpty(socketPath))
            {
                socketPath = Path.GetFullPath(socketPath);
                listeners.Add(await BindUnixSocketAsync(socketPath, cancellationToken));
                endpoints.Add("unix://" + socketPath.Replace('\\', '/'));
            }
            else
            {
                socketPath = null;
            }
            if (options.TcpEndPoint is { } tcp)
            {
                var socket = new Socket(tcp.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(tcp);
                socket.Listen(128);
                listeners.Add(socket);
                var bound = (IPEndPoint)socket.LocalEndPoint!;
                endpoints.Add($"tcp://{(bound.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{bound.Address}]" : bound.Address.ToString())}:{bound.Port}");
            }
        }
        catch
        {
            foreach (var listener in listeners) listener.Dispose();
            throw;
        }

        if (!string.IsNullOrEmpty(pipe) && OperatingSystem.IsWindows()) endpoints.Add($"npipe:////./pipe/{pipe}");
        var server = new DockerApiServer(engine, options, endpoints, socketPath);
        foreach (var listener in listeners) server._http.Listen(listener);
        if (!string.IsNullOrEmpty(pipe) && OperatingSystem.IsWindows()) server._http.ListenNamedPipe(pipe);
        if (options.StartContainersByRestartPolicy) server.RestartsDone = server.StartByRestartPolicyAsync();
        return server;
    }

    /// <summary>
    /// The start of the containers whose restart policy brings them back when the daemon starts
    /// (<see cref="DockerApiOptions.StartContainersByRestartPolicy"/>), in the background; their names.
    /// </summary>
    public Task<IReadOnlyList<string>> RestartsDone { get; private set; } = Task.FromResult<IReadOnlyList<string>>([]);

    private async Task<IReadOnlyList<string>> StartByRestartPolicyAsync()
    {
        await Task.Yield();
        var names = new List<string>();
        try
        {
            foreach (var container in await _state.Engine.Containers.StartByRestartPolicyAsync())
            {
                var info = container.Info;
                names.Add(info.Name);
                _state.Events.Publish("container", "start", container.Id, EventHub.ContainerAttributes(info));
                ContainerEndpoints.Watch(_state, container, info, []);
            }
        }
        catch (Exception e)
        {
            _state.Options.Log?.Invoke($"starting containers by their restart policies: {e.Message}");
        }
        return names;
    }

    private static async Task<Socket> BindUnixSocketAsync(string path, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            // A server that answers keeps it; a stale socket is replaced
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await probe.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);
                throw new IOException($"{path} is served already (another daemon on this store?)");
            }
            catch (SocketException)
            {
                File.Delete(path);
            }
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(128);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task HandleAsync(HttpContext http)
    {
        var response = http.Response;
        response.Headers["Api-Version"] = ApiVersion;
        response.Headers["Docker-Experimental"] = "false";
        response.Headers["Ostype"] = "linux";
        response.Headers["Server"] = $"Docker/{_state.Options.Version} (linux)";
        try
        {
            if (!await _router.DispatchAsync(http, _state))
                throw new DockerApiException(404, "page not found");
        }
        catch (Exception e) when (!response.HasStarted && e is not (IOException or ObjectDisposedException) && !(e is OperationCanceledException && http.Aborted.IsCancellationRequested))
        {
            var (status, message) = Describe(e);
            if (status >= 500) _state.Options.Log?.Invoke($"{http.Request.Method} {http.Request.Path}: {e}");
            byte[] body = Encoding.UTF8.GetBytes(new JsonObject { ["message"] = message }.ToJsonString(Json.Output) + "\n");
            await response.WriteAsync(status, "application/json", body);
        }
    }

    /// <summary>An exception as Docker's status and message (clients branch on 404 and 409, and match some texts).</summary>
    internal static (int Status, string Message) Describe(Exception e) => e switch
    {
        DockerApiException d => (d.StatusCode, d.Message),
        ContainerNotFoundException n => (404, $"No such container: {n.NameOrId}"),
        ImageNotFoundException n => (404, $"No such image: {n.NameOrId}"),
        VolumeNotFoundException => (404, e.Message.Replace("no such volume: ", "get ", StringComparison.Ordinal) + ": no such volume"),
        ContainerPathNotFoundException p => (404, $"Could not find the file {p.Path} in container"),
        NetworkNotFoundException => (404, e.Message),
        ContainerConflictException or VolumeInUseException or NetworkConflictException => (409, e.Message),
        NetworkInUseException or NetworkForbiddenException => (403, e.Message),
        ImagePlatformException => (404, e.Message),
        RegistryException r when r.Message.Contains("401") || r.Message.Contains("403") || r.Message.Contains("404") || r.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            => (404, $"pull access denied or repository does not exist: {r.Message}"),
        FormatException or ArgumentException or JsonException => (400, e.Message),
        NotSupportedException => (501, e.Message),
        _ => (500, e.Message),
    };

    public async ValueTask DisposeAsync()
    {
        await _http.DisposeAsync();
        await _state.DisposeAsync();
        if (_socketPath is not null)
        {
            try { File.Delete(_socketPath); }
            catch (IOException) { }
        }
    }

    internal static string AssemblyVersion
        => typeof(DockerApiServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}

/// <summary>An error with Docker's status code and message.</summary>
internal sealed class DockerApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>What the server keeps across requests: execs, events, the reaper, attachments waiting for a start.</summary>
internal sealed class ApiState(ContainerEngine engine, DockerApiOptions options) : IAsyncDisposable
{
    public ContainerEngine Engine => engine;
    public DockerApiOptions Options => options;
    public EventHub Events { get; } = new();
    public ConcurrentDictionary<string, ExecInstance> Execs { get; } = new();
    public ReaperRegistry Reapers { get; } = new();

    /// <summary>
    /// Clients attaching to a container before it started (<c>docker run</c> attaches, then starts): each is listed
    /// before its answer goes, so that the start the client sends once it has the answer finds it, and completes once
    /// the attachment is set up (null if it failed first).
    /// </summary>
    public ConcurrentDictionary<string, List<Task<PendingAttach?>>> PendingAttaches { get; } = new();

    /// <summary>The ends of the containers this server started: each completes after its <c>die</c> event.</summary>
    public ConcurrentDictionary<string, Task<ContainerExitStatus>> Watches { get; } = new();

    /// <summary>The last exit codes seen, for waits that outlast a container (<c>--rm</c>).</summary>
    public ConcurrentDictionary<string, int> ExitCodes { get; } = new();

    public async ValueTask DisposeAsync() => await Reapers.DisposeAsync();
}

/// <summary>Routes by method and path template (<c>{name}</c> one segment, <c>{name*}</c> several), with or without <c>/v1.NN</c>.</summary>
internal sealed class Router
{
    private readonly List<(string Method, System.Text.RegularExpressions.Regex Pattern, Func<ApiContext, Task> Handler)> _routes = [];

    public void Map(string method, string template, Func<ApiContext, Task> handler)
    {
        string pattern = "^" + System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Escape(template).Replace(@"\{", "{").Replace(@"\*", "*"),
            @"\{(\w+)(\*?)\}",
            m => m.Groups[2].Value == "*" ? $"(?<{m.Groups[1].Value}>.+)" : $"(?<{m.Groups[1].Value}>[^/]+)") + "/?$";
        _routes.Add((method, new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant), handler));
    }

    public async Task<bool> DispatchAsync(HttpContext http, ApiState state)
    {
        string path = http.Request.Path;
        var version = System.Text.RegularExpressions.Regex.Match(path, @"^/v(\d+\.\d+)(/.*)$");
        if (version.Success) path = version.Groups[2].Value;
        string method = http.Request.Method;
        foreach (var (routeMethod, pattern, handler) in _routes)
        {
            if (routeMethod != method && !(method == "HEAD" && routeMethod == "GET")) continue;
            var match = pattern.Match(path);
            if (!match.Success) continue;
            var values = new Dictionary<string, string>();
            foreach (var group in match.Groups.Keys.Where(k => !int.TryParse(k, out _))) values[group] = match.Groups[group].Value;
            await handler(new ApiContext(http, state, values));
            return true;
        }
        return false;
    }
}

/// <summary>A request to an endpoint, with what it needs to answer.</summary>
internal sealed class ApiContext(HttpContext http, ApiState state, IReadOnlyDictionary<string, string> route)
{
    public HttpContext Http => http;
    public HttpRequest Request => http.Request;
    public HttpResponse Response => http.Response;
    public CancellationToken Aborted => http.Aborted;
    public ApiState State => state;
    public ContainerEngine Engine => state.Engine;

    public string Route(string name) => route[name];

    /// <summary>A query parameter (its last value).</summary>
    public string? Query(string name) => Request.Query.TryGetValue(name, out var values) && values.Count > 0 ? values[^1] : null;

    /// <summary>A Go-style boolean query parameter: <c>1</c>, <c>true</c>, <c>True</c>; absent or empty: <paramref name="fallback"/>.</summary>
    public bool QueryBool(string name, bool fallback = false)
        => Query(name) is { Length: > 0 } value ? value is "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) : fallback;

    public long? QueryLong(string name)
        => Query(name) is { Length: > 0 } value
            ? long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long n) ? n : throw new FormatException($"invalid {name}: {value}")
            : null;

    public DockerFilters Filters() => DockerFilters.Parse(Query("filters"));

    public Task<JsonObject> ReadJsonAsync() => Json.ReadObjectAsync(Request.Body, Aborted);

    public Task JsonAsync(JsonNode? node, int status = 200)
        => Response.WriteAsync(status, "application/json", Encoding.UTF8.GetBytes((node?.ToJsonString(Json.Output) ?? "null") + "\n"));

    public Task NoContentAsync(int status = 204) => Response.WriteAsync(status, null, ReadOnlyMemory<byte>.Empty);

    public Task TextAsync(string text, int status = 200, string contentType = "text/plain; charset=utf-8")
        => Response.WriteAsync(status, contentType, Encoding.UTF8.GetBytes(text));

    /// <summary>The credentials of an <c>X-Registry-Auth</c> header (base64url JSON), when it has any.</summary>
    public RegistryCredential? RegistryAuth()
    {
        if (Request.Header("X-Registry-Auth") is not { Length: > 0 } header) return null;
        try
        {
            string base64 = header.Trim().Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            if (JsonNode.Parse(Convert.FromBase64String(base64), Json.CaseInsensitive) is not JsonObject auth) return null;
            string? user = Json.Str(auth, "username"), password = Json.Str(auth, "password"), identity = Json.Str(auth, "identitytoken"), registry = Json.Str(auth, "registrytoken");
            if (Json.Str(auth, "auth") is { Length: > 0 } basic && user is null)
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(basic));
                int colon = decoded.IndexOf(':');
                if (colon > 0) (user, password) = (decoded[..colon], decoded[(colon + 1)..]);
            }
            if (string.IsNullOrEmpty(user) && string.IsNullOrEmpty(identity) && string.IsNullOrEmpty(registry)) return null;
            return new RegistryCredential
            {
                Username = string.IsNullOrEmpty(user) ? null : user,
                Password = string.IsNullOrEmpty(password) ? null : password,
                IdentityToken = string.IsNullOrEmpty(identity) ? null : identity,
                RegistryToken = string.IsNullOrEmpty(registry) ? null : registry,
            };
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>The <c>filters</c> query parameter: <c>{"label":{"a=b":true}}</c>, or the older <c>{"label":["a=b"]}</c>.</summary>
internal sealed class DockerFilters
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

    public static DockerFilters Parse(string? json)
    {
        var result = new DockerFilters();
        if (string.IsNullOrWhiteSpace(json)) return result;
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException e) { throw new FormatException($"invalid filters: {e.Message}"); }
        if (root is not JsonObject filters) throw new FormatException("invalid filters: not an object");
        foreach (var (key, value) in filters)
        {
            var list = result._values[key] = [];
            switch (value)
            {
                case JsonObject map:
                    foreach (var (item, enabled) in map)
                        if (enabled is not JsonValue v || !v.TryGetValue(out bool b) || b) list.Add(item);
                    break;
                case JsonArray array:
                    list.AddRange(array.Select(n => n?.GetValue<string>() ?? ""));
                    break;
                case JsonValue single when single.TryGetValue(out string? s):
                    list.Add(s);
                    break;
            }
        }
        return result;
    }

    public IReadOnlyList<string> Get(string key) => _values.GetValueOrDefault(key) ?? [];

    public bool Has(string key) => _values.TryGetValue(key, out var list) && list.Count > 0;

    /// <summary>Refuses filters this endpoint does not know, as Docker does.</summary>
    public DockerFilters Only(params string[] known)
    {
        foreach (string key in _values.Keys)
            if (!known.Contains(key)) throw new FormatException($"invalid filter '{key}'");
        return this;
    }

    /// <summary>Whether labels match every <c>label</c> filter (<c>KEY</c> or <c>KEY=VALUE</c>) and no <c>label!</c> one.</summary>
    public bool MatchesLabels(IReadOnlyDictionary<string, string> labels)
        => Get("label").All(f => MatchesLabel(labels, f)) && !Get("label!").Any(f => MatchesLabel(labels, f));

    public static bool MatchesLabel(IReadOnlyDictionary<string, string> labels, string filter)
    {
        int eq = filter.IndexOf('=');
        return eq < 0 ? labels.ContainsKey(filter) : labels.TryGetValue(filter[..eq], out var value) && value == filter[(eq + 1)..];
    }

    /// <summary>Whether a value is one of a filter's values, when the filter is given.</summary>
    public bool Accepts(string key, Func<string, bool> matches) => !Has(key) || Get(key).Any(matches);
}

/// <summary>Docker's stream framing: an 8-byte header per write (stream type, then the length), or raw for a TTY.</summary>
internal sealed class StreamFramer(Stream stream, bool multiplexed)
{
    public const byte Stdin = 0, Stdout = 1, Stderr = 2;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string ContentType => multiplexed ? "application/vnd.docker.multiplexed-stream" : "application/vnd.docker.raw-stream";

    public async Task WriteAsync(byte streamType, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0) return;
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (multiplexed)
            {
                byte[] frame = new byte[8 + data.Length];
                frame[0] = streamType;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)data.Length);
                data.Span.CopyTo(frame.AsSpan(8));
                await stream.WriteAsync(frame, cancellationToken);
            }
            else
            {
                await stream.WriteAsync(data, cancellationToken);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public static string ContentTypeFor(bool tty) => tty ? "application/vnd.docker.raw-stream" : "application/vnd.docker.multiplexed-stream";
}

/// <summary>The engine's events as Docker reports them (<c>GET /events</c>), with the last few kept for <c>since</c>.</summary>
internal sealed class EventHub
{
    private const int Kept = 512;
    private readonly Lock _lock = new();
    private readonly LinkedList<JsonObject> _recent = new();
    private readonly List<System.Threading.Channels.Channel<JsonObject>> _subscribers = [];

    public void Publish(string type, string action, string id, IReadOnlyDictionary<string, string>? attributes = null)
    {
        var now = DateTimeOffset.UtcNow;
        long nanos = (now - DateTimeOffset.UnixEpoch).Ticks * 100;
        var actorAttributes = new JsonObject();
        foreach (var (key, value) in attributes ?? new Dictionary<string, string>()) actorAttributes[key] = value;
        var e = new JsonObject();
        if (type is "container" or "image")
        {
            e["status"] = action;
            e["id"] = id;
            if (type == "container" && attributes?.GetValueOrDefault("image") is { } image) e["from"] = image;
        }
        e["Type"] = type;
        e["Action"] = action;
        e["Actor"] = new JsonObject { ["ID"] = id, ["Attributes"] = actorAttributes };
        e["scope"] = "local";
        e["time"] = now.ToUnixTimeSeconds();
        e["timeNano"] = nanos;
        lock (_lock)
        {
            _recent.AddLast(e);
            if (_recent.Count > Kept) _recent.RemoveFirst();
            foreach (var subscriber in _subscribers) subscriber.Writer.TryWrite(e);
        }
    }

    /// <summary>The kept events from <paramref name="sinceNanos"/> on (none when null), then the new ones until disposed.</summary>
    public (IReadOnlyList<JsonObject> Past, System.Threading.Channels.ChannelReader<JsonObject> Live, IDisposable Subscription) Subscribe(long? sinceNanos)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<JsonObject>();
        lock (_lock)
        {
            var past = sinceNanos is { } since ? _recent.Where(e => e["timeNano"]!.GetValue<long>() >= since).Select(e => (JsonObject)e.DeepClone()).ToList() : [];
            _subscribers.Add(channel);
            return (past, channel.Reader, new Unsubscribe(this, channel));
        }
    }

    private sealed class Unsubscribe(EventHub hub, System.Threading.Channels.Channel<JsonObject> channel) : IDisposable
    {
        public void Dispose()
        {
            lock (hub._lock) hub._subscribers.Remove(channel);
            channel.Writer.TryComplete();
        }
    }

    /// <summary>A container's attributes for its events: name, image, labels.</summary>
    public static Dictionary<string, string> ContainerAttributes(ContainerInfo c, int? exitCode = null)
    {
        var attributes = new Dictionary<string, string>(c.Labels) { ["name"] = c.Name, ["image"] = DockerShapes.Familiar(c.Image) };
        if (exitCode is { } code) attributes["exitCode"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return attributes;
    }
}
