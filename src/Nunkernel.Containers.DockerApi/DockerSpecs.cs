using System.Globalization;
using System.Text.Json.Nodes;

namespace Nunkernel.Containers.DockerApi;

/// <summary>Docker's ways of saying what a container is (the API's create body, the CLI's flags), as specs.</summary>
public static class DockerSpecs
{
    /// <summary>Docker's <c>ConsoleSize</c>, <c>[height, width]</c>; null when absent or zero.</summary>
    public static TerminalSize? ParseConsoleSize(JsonArray? size)
        => size is [JsonValue h, JsonValue w] && h.TryGetValue(out long rows) && w.TryGetValue(out long columns) && rows is > 0 and <= 0xFFFF && columns is > 0 and <= 0xFFFF
            ? new TerminalSize((int)columns, (int)rows)
            : null;

    /// <summary>The least memory a machine gets: smaller requests are raised to it.</summary>
    public const int LeastMemoryMiB = 128;

    /// <summary>
    /// A <c>POST /containers/create</c> body as a spec. What a machine of its own makes meaningless (privileged,
    /// capabilities, cgroups) is accepted and ignored; <paramref name="warnings"/> gets what was changed.
    /// </summary>
    public static ContainerSpec FromCreateBody(JsonObject body, string? name, ContainerEngine engine, List<string> warnings)
    {
        string image = Json.Str(body, "Image") is { Length: > 0 } i ? i : throw new FormatException("no image given (Image)");
        var host = Json.Obj(body, "HostConfig");

        var exposed = new List<string>();
        if (Json.Obj(body, "ExposedPorts") is { } exposedPorts)
            foreach (var (port, _) in exposedPorts) exposed.Add(port);

        var ports = new List<PortBinding>();
        if (Json.Obj(host, "PortBindings") is { } bindings)
        {
            foreach (var (key, value) in bindings)
            {
                var (containerPort, protocol) = ParsePortKey(key);
                if (value is not JsonArray list || list.Count == 0)
                {
                    exposed.Add(key);
                    continue;
                }
                foreach (var binding in list.OfType<JsonObject>())
                    ports.Add(new PortBinding(containerPort, ParseHostPort(Json.Str(binding, "HostPort")), Json.Str(binding, "HostIp") is { Length: > 0 } ip ? ip : null, protocol));
            }
        }
        if (Json.Bool(host, "PublishAllPorts"))
        {
            // Every port the image or the body exposes, on a free host port
            var config = engine.Images.GetConfig(engine.Images.Get(image)).Config;
            foreach (string key in (config?.ExposedPorts?.Keys ?? []).Concat(exposed).Distinct())
            {
                var (containerPort, protocol) = ParsePortKey(key);
                if (protocol is "tcp" or "udp" && !ports.Any(p => p.ContainerPort == containerPort && p.Protocol == protocol)) ports.Add(new PortBinding(containerPort, Protocol: protocol));
            }
        }

        var mounts = new List<ContainerMount>();
        foreach (string bind in Json.Strings(host, "Binds") ?? []) mounts.Add(ParseBind(bind));
        foreach (var mount in Json.Array(host, "Mounts")?.OfType<JsonObject>() ?? [])
            mounts.Add(ParseMountObject(mount));
        if (Json.Obj(host, "Tmpfs") is { } tmpfs)
            foreach (var (target, options) in tmpfs) mounts.Add(ContainerMount.Tmpfs(target, options?.GetValue<string>() is { Length: > 0 } o ? o : null));
        // Config.Volumes: anonymous volumes, unless a mount is there already
        if (Json.Obj(body, "Volumes") is { } volumes)
            foreach (var (target, _) in volumes)
                if (!mounts.Any(m => m.Target.TrimEnd('/') == target.TrimEnd('/'))) mounts.Add(ContainerMount.Volume(null, target));

        int? memory = null;
        if (Json.Long(host, "Memory") is > 0 and var bytes)
        {
            memory = (int)Math.Ceiling(bytes / (1024.0 * 1024));
            if (memory < LeastMemoryMiB)
            {
                warnings.Add($"Memory {memory} MiB raised to {LeastMemoryMiB} MiB, the least a machine gets");
                memory = LeastMemoryMiB;
            }
        }
        int? cpus = null;
        if (Json.Long(host, "NanoCpus") is > 0 and var nano) cpus = (int)Math.Ceiling(nano / 1e9);
        else if (Json.Long(host, "CpuCount") is > 0 and var count) cpus = (int)count;
        if (cpus > 16)
        {
            warnings.Add($"{cpus} CPUs lowered to 16, the most a machine gets");
            cpus = 16;
        }

        var environment = new Dictionary<string, string>();
        foreach (string entry in Json.Strings(body, "Env") ?? [])
        {
            int eq = entry.IndexOf('=');
            if (eq > 0) environment[entry[..eq]] = entry[(eq + 1)..];
        }

        // The networks: HostConfig.NetworkMode, and NetworkingConfig's endpoints (with aliases, and an address asked for)
        var networks = new List<ContainerNetworkAttachment>();
        if (Json.Obj(Json.Obj(body, "NetworkingConfig"), "EndpointsConfig") is { } endpoints)
            foreach (var (network, value) in endpoints)
            {
                var endpoint = value as JsonObject;
                networks.Add(new ContainerNetworkAttachment(network, Json.Strings(endpoint, "Aliases"),
                    Json.Str(Json.Obj(endpoint, "IPAMConfig"), "IPv4Address") is { Length: > 0 } address ? address : null));
            }

        var entrypoint = Json.Strings(body, "Entrypoint");
        if (entrypoint is [""]) entrypoint = [];
        TimeSpan? stopTimeout = Json.Long(body, "StopTimeout") is { } seconds and >= 0 ? TimeSpan.FromSeconds(seconds) : null;

        return new ContainerSpec
        {
            Image = image,
            Name = name is { Length: > 0 } ? name.TrimStart('/') : null,
            Entrypoint = entrypoint,
            Command = Json.Strings(body, "Cmd"),
            Environment = environment,
            WorkingDirectory = Json.Str(body, "WorkingDir") is { Length: > 0 } w ? w : null,
            User = Json.Str(body, "User") is { Length: > 0 } u ? u : null,
            Hostname = Json.Str(body, "Hostname") is { Length: > 0 } h ? h : null,
            ExtraHosts = [.. (Json.Strings(host, "ExtraHosts") ?? []).Select(ParseExtraHost)],
            Ports = ports,
            ExposedPorts = exposed,
            Mounts = mounts,
            Labels = Json.StringMap(body, "Labels"),
            OpenStdin = Json.Bool(body, "OpenStdin"),
            Tty = Json.Bool(body, "Tty"),
            ConsoleSize = ParseConsoleSize(Json.Array(host, "ConsoleSize")),
            StopSignal = Json.Str(body, "StopSignal") is { Length: > 0 } signal ? signal : null,
            StopTimeout = stopTimeout,
            MemoryMiB = memory,
            Cpus = cpus,
            AutoRemove = Json.Bool(host, "AutoRemove"),
            RestartPolicy = ParseRestartPolicy(Json.Obj(host, "RestartPolicy")),
            HealthCheck = ParseHealthcheck(Json.Obj(body, "Healthcheck")),
            NetworkMode = Json.Str(host, "NetworkMode") is { Length: > 0 } mode ? mode : null,
            Networks = networks,
        };
    }

    /// <summary>A duration as Go writes one, as the <c>docker</c> CLI's flags take it: <c>30s</c>, <c>1m30s</c>, <c>500ms</c>, <c>1.5h</c>.</summary>
    /// <exception cref="FormatException">It is not one.</exception>
    public static TimeSpan ParseDuration(string text)
    {
        if (text == "0") return TimeSpan.Zero;
        var span = text.AsSpan();
        bool negative = span.StartsWith("-");
        if (negative || span.StartsWith("+")) span = span[1..];
        if (span.IsEmpty) throw new FormatException($"invalid duration \"{text}\"");
        double ticks = 0;
        while (!span.IsEmpty)
        {
            int number = 0;
            while (number < span.Length && (char.IsAsciiDigit(span[number]) || span[number] == '.')) number++;
            int unit = number;
            while (unit < span.Length && !char.IsAsciiDigit(span[unit]) && span[unit] != '.') unit++;
            if (number == 0 || unit == number || !double.TryParse(span[..number], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value))
                throw new FormatException($"invalid duration \"{text}\"");
            ticks += value * (span[number..unit] switch
            {
                "ns" => 0.01,
                "us" or "µs" or "μs" => 10,
                "ms" => TimeSpan.TicksPerMillisecond,
                "s" => TimeSpan.TicksPerSecond,
                "m" => TimeSpan.TicksPerMinute,
                "h" => TimeSpan.TicksPerHour,
                _ => throw new FormatException($"invalid duration \"{text}\": unknown unit \"{span[number..unit]}\""),
            });
            span = span[unit..];
        }
        return TimeSpan.FromTicks((long)(negative ? -ticks : ticks));
    }

    /// <summary>Docker's <c>RestartPolicy</c> (<c>Name</c>, <c>MaximumRetryCount</c>); null when absent.</summary>
    public static ContainerRestartPolicy? ParseRestartPolicy(JsonObject? policy)
        => policy is null ? null : ContainerRestartPolicy.FromName(Json.Str(policy, "Name"), (int)(Json.Long(policy, "MaximumRetryCount") ?? 0));

    /// <summary>Docker's <c>Healthcheck</c> (durations in nanoseconds; zero: the image's); null when absent.</summary>
    public static ContainerHealthCheck? ParseHealthcheck(JsonObject? check)
    {
        if (check is null) return null;
        static TimeSpan? Duration(JsonObject o, string name) => Json.Long(o, name) switch
        {
            null or 0 => null,
            < 0 => throw new FormatException($"{name} in Healthcheck cannot be negative"),
            var n => TimeSpan.FromTicks(n.Value / 100),
        };
        return new ContainerHealthCheck
        {
            Test = Json.Strings(check, "Test") is { Count: > 0 } test ? test : null,
            Interval = Duration(check, "Interval"),
            Timeout = Duration(check, "Timeout"),
            StartPeriod = Duration(check, "StartPeriod"),
            StartInterval = Duration(check, "StartInterval"),
            Retries = Json.Long(check, "Retries") is { } retries and not 0 ? (int)retries : null,
        };
    }

    /// <summary>
    /// A bind as <c>-v</c> and <c>HostConfig.Binds</c> give it: <c>[SOURCE:]TARGET[:OPTIONS]</c>, the source a host
    /// path (made when missing, as Docker does for these) or a volume's name, none for an anonymous volume.
    /// </summary>
    public static ContainerMount ParseBind(string text)
    {
        string source = "", rest = text;
        // C:\dir:/target on Windows
        if (text.Length > 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/')
        {
            int colon = text.IndexOf(':', 2);
            if (colon < 0) throw new FormatException($"invalid volume specification: {text}");
            source = text[..colon];
            rest = text[(colon + 1)..];
        }
        else if (text.IndexOf(':') is var first and > 0)
        {
            source = text[..first];
            rest = text[(first + 1)..];
        }
        string[] parts = rest.Split(':');
        if (parts.Length > 2 || parts[0].Length == 0) throw new FormatException($"invalid volume specification: {text}");
        string target = parts[0];
        string[] options = parts.Length > 1 ? parts[1].Split(',') : [];
        bool readOnly = options.Contains("ro");
        foreach (string option in options)
            if (option is not ("ro" or "rw" or "z" or "Z" or "consistent" or "cached" or "delegated" or "nocopy" or "rprivate" or "private" or "rshared" or "shared" or "rslave" or "slave"))
                throw new FormatException($"invalid volume option {option} in {text}");
        if (source.Length == 0) return ContainerMount.Volume(null, target, readOnly);
        if (IsHostPath(source))
        {
            string hostPath = Path.GetFullPath(source.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), source.TrimStart('~', '/', '\\')) : source);
            if (!File.Exists(hostPath)) Directory.CreateDirectory(hostPath);
            return ContainerMount.Bind(hostPath, target, readOnly);
        }
        return ContainerMount.Volume(source, target, readOnly);
    }

    private static bool IsHostPath(string source)
        => source.StartsWith('/') || source.StartsWith('.') || source.StartsWith('~') || source.StartsWith('\\')
            || source.Length > 2 && char.IsAsciiLetter(source[0]) && source[1] == ':';

    /// <summary>A <c>HostConfig.Mounts</c> entry: bind (the source must exist), volume or tmpfs.</summary>
    public static ContainerMount ParseMountObject(JsonObject mount)
    {
        string type = (Json.Str(mount, "Type") ?? "volume").ToLowerInvariant();
        string target = Json.Str(mount, "Target") is { Length: > 0 } t ? t : throw new FormatException("invalid mount config: Target must not be empty");
        string? source = Json.Str(mount, "Source") is { Length: > 0 } s ? s : null;
        bool readOnly = Json.Bool(mount, "ReadOnly");
        return type switch
        {
            "bind" => ContainerMount.Bind(source ?? throw new FormatException($"invalid mount config for type \"bind\": field Source must not be empty"), target, readOnly),
            "volume" => ContainerMount.Volume(source, target, readOnly),
            "tmpfs" => ContainerMount.Tmpfs(target, TmpfsOptions(Json.Obj(mount, "TmpfsOptions"))),
            _ => throw new NotSupportedException($"mount type \"{type}\" is not supported (bind, volume and tmpfs are)"),
        };
    }

    private static string? TmpfsOptions(JsonObject? options)
    {
        if (options is null) return null;
        var parts = new List<string>();
        if (Json.Long(options, "SizeBytes") is > 0 and var size) parts.Add($"size={size}");
        if (Json.Long(options, "Mode") is > 0 and var mode) parts.Add($"mode={Convert.ToString(mode, 8)}");
        return parts.Count > 0 ? string.Join(',', parts) : null;
    }

    /// <summary>An extra host, <c>NAME:IP</c> (<c>host-gateway</c>: the host as the machine reaches it), as a hosts line.</summary>
    public static string ParseExtraHost(string text)
    {
        int colon = text.IndexOf(':');
        if (colon <= 0) throw new FormatException($"invalid extra host {text}: HOST:IP");
        string ip = text[(colon + 1)..].Trim('[', ']');
        if (ip == "host-gateway") ip = DockerShapes.Gateway;
        return $"{ip} {text[..colon]}";
    }

    /// <summary>A prune's <c>until</c>: a time (Unix seconds or RFC 3339), or a Go duration before now (<c>24h</c>, <c>1h30m</c>).</summary>
    public static DateTimeOffset ParseUntil(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"^(?:(\d+(?:\.\d+)?)(h|m|s|ms))+$");
        if (match.Success)
        {
            var span = TimeSpan.Zero;
            for (int i = 0; i < match.Groups[1].Captures.Count; i++)
            {
                double value = double.Parse(match.Groups[1].Captures[i].Value, CultureInfo.InvariantCulture);
                span += match.Groups[2].Captures[i].Value switch
                {
                    "h" => TimeSpan.FromHours(value),
                    "m" => TimeSpan.FromMinutes(value),
                    "s" => TimeSpan.FromSeconds(value),
                    _ => TimeSpan.FromMilliseconds(value),
                };
            }
            return DateTimeOffset.UtcNow - span;
        }
        return DateTimeOffset.UnixEpoch.AddTicks(SystemEndpoints.ParseNanos(text)!.Value / 100);
    }

    private static (int Port, string Protocol) ParsePortKey(string key)
    {
        string[] parts = key.Split('/');
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new FormatException($"invalid port {key}");
        return (port, parts.Length > 1 ? parts[1].ToLowerInvariant() : "tcp");
    }

    private static int ParseHostPort(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (text.Contains('-')) text = text[..text.IndexOf('-')]; // a range: its first port
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 0 and <= 65535
            ? port
            : throw new FormatException($"invalid host port {text}");
    }
}

/// <summary>Reading JSON as Docker's Go server does: names in any case, a string where a list may be.</summary>
internal static class Json
{
    public static readonly JsonNodeOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    /// <summary>How responses are written: as Go's encoder does, without escaping <c>+</c>, <c>&lt;</c> or non-ASCII text.</summary>
    public static readonly System.Text.Json.JsonSerializerOptions Output = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<JsonObject> ReadObjectAsync(Stream body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await body.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length == 0) return new JsonObject(CaseInsensitive);
        try
        {
            return JsonNode.Parse(buffer.ToArray(), CaseInsensitive) switch
            {
                JsonObject o => o,
                null => new JsonObject(CaseInsensitive),
                _ => throw new FormatException("the body is not a JSON object"),
            };
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new FormatException($"invalid JSON: {e.Message}", e);
        }
    }

    public static JsonObject? Obj(JsonObject? o, string name) => o?[name] as JsonObject;

    public static JsonArray? Array(JsonObject? o, string name) => o?[name] as JsonArray;

    public static string? Str(JsonObject? o, string name) => o?[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static bool Bool(JsonObject? o, string name) => o?[name] is JsonValue v && v.TryGetValue(out bool b) && b;

    public static long? Long(JsonObject? o, string name)
        => o?[name] is JsonValue v ? v.TryGetValue(out long l) ? l : v.TryGetValue(out double d) ? (long)d : null : null;

    /// <summary>A list of strings, or one string as a list of it (Go's <c>StrSlice</c>); null when absent.</summary>
    public static List<string>? Strings(JsonObject? o, string name) => o?[name] switch
    {
        JsonArray a => [.. a.Select(n => n?.GetValue<string>() ?? "")],
        JsonValue v when v.TryGetValue(out string? s) => [s],
        _ => null,
    };

    public static Dictionary<string, string> StringMap(JsonObject? o, string name)
    {
        var result = new Dictionary<string, string>();
        if (Obj(o, name) is { } map)
            foreach (var (key, value) in map)
                if (value is JsonValue v && v.TryGetValue(out string? s)) result[key] = s;
        return result;
    }
}
