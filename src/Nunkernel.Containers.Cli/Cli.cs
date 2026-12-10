using System.Globalization;
using System.Text.Json.Nodes;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers.Cli;

/// <summary>What the commands share: opening the engine, errors, questions.</summary>
internal static class Cli
{
    /// <summary>Runs a command against the engine, turning the errors a user can act on into a message and exit code 1.</summary>
    public static async Task<int> RunAsync(Func<ContainerEngine, Task<int>> action, CancellationToken cancellationToken)
    {
        try
        {
            await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
            {
                PrecompileProgress = PrecompileProgress(),
                // Each container's machine in a helper process (nunc __sandbox), so that it outlives the command;
                // NUNKERNEL_CONTAINERS_IN_PROCESS=1 keeps them in this process (no -d then)
                SandboxHelper = Environment.GetEnvironmentVariable("NUNKERNEL_CONTAINERS_IN_PROCESS") is "1" or "true"
                    ? null
                    : SandboxHelperCommand.ForCurrentProcess("__sandbox"),
            }, cancellationToken);
            return await action(engine);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception e) when (e is ImageNotFoundException or ImageConflictException or ImagePlatformException or RegistryException
            or FormatException or NotSupportedException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Error(e.Message);
            return 1;
        }
        catch (Exception e) when (e is ContainerNotFoundException or ContainerConflictException or ContainerException
            or ContainerPathNotFoundException or VolumeNotFoundException or VolumeInUseException)
        {
            Error(e.Message);
            return 1;
        }
        catch (HttpRequestException e)
        {
            Error($"cannot reach the registry: {e.Message}");
            return 1;
        }
    }

    public static void Error(string message) => Console.Error.WriteLine($"Error: {message}");

    // The first container of a kernel and Nunkernel build precompiles the kernel (seconds to a minute): say so
    private static Action<KernelPrecompileProgress> PrecompileProgress()
    {
        long lastPercent = -1;
        var stopwatch = new System.Diagnostics.Stopwatch();
        return p =>
        {
            switch (p.Stage)
            {
                case "download" when p.Total is > 0:
                    long percent = p.Loaded * 100 / p.Total.Value;
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    Console.Error.Write($"\rDownloading crossgen2: {percent}% of {p.Total.Value / 1048576.0:F1} MiB");
                    if (p.Loaded == p.Total) Console.Error.WriteLine();
                    break;
                case "compile":
                    stopwatch.Start();
                    Console.Error.WriteLine("Precompiling the kernel to native code (once per kernel and Nunkernel build)");
                    break;
                case "done" when stopwatch.IsRunning:
                    Console.Error.WriteLine($"Precompiled in {stopwatch.Elapsed.TotalSeconds:F1} s");
                    break;
            }
        };
    }

    /// <summary>Asks a yes/no question on the terminal (no answer is no).</summary>
    public static bool Confirm(string warning)
    {
        Console.Write($"{warning}\nAre you sure you want to continue? [y/N] ");
        string? answer = Console.ReadLine();
        return answer?.Trim().ToLowerInvariant() is "y" or "yes";
    }
}

/// <summary>Where Ctrl+C and SIGTERM go: to the command's cancellation, or to a container in the foreground.</summary>
internal static class Interrupts
{
    public static volatile Action<System.Runtime.InteropServices.PosixSignal>? Handler;
}

/// <summary>Docker's <c>--filter KEY=VALUE</c>s.</summary>
internal sealed class Filters
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

    public static Filters Parse(string[]? filters, params string[] known)
    {
        var result = new Filters();
        foreach (string filter in filters ?? [])
        {
            int eq = filter.IndexOf('=');
            if (eq <= 0) throw new FormatException($"bad format of filter (expected name=value): {filter}");
            string key = filter[..eq];
            if (!known.Contains(key)) throw new FormatException($"invalid filter '{key}'");
            if (!result._values.TryGetValue(key, out var list)) result._values[key] = list = [];
            list.Add(filter[(eq + 1)..]);
        }
        return result;
    }

    public bool TryGet(string key, out IReadOnlyList<string> values)
    {
        bool found = _values.TryGetValue(key, out var list);
        values = list ?? [];
        return found;
    }

    /// <summary>Whether labels match a <c>label=</c> filter: <c>KEY</c> (present) or <c>KEY=VALUE</c>.</summary>
    public static bool MatchesLabel(IReadOnlyDictionary<string, string> labels, string filter)
    {
        int eq = filter.IndexOf('=');
        return eq < 0 ? labels.ContainsKey(filter) : labels.TryGetValue(filter[..eq], out var value) && value == filter[(eq + 1)..];
    }
}

/// <summary>The shapes of Docker's JSON (what <c>docker inspect</c> prints), made from the engine's objects.</summary>
internal static class DockerShapes
{
    public static JsonObject ImageInspect(ContainerImage image, ImageConfigFile config)
    {
        var result = new JsonObject
        {
            ["Id"] = image.Id,
            ["RepoTags"] = new JsonArray([.. image.RepoTags.Select(t => (JsonNode)Familiar(t))]),
            ["RepoDigests"] = new JsonArray([.. image.RepoDigests.Select(d => (JsonNode)Familiar(d))]),
            ["Parent"] = "",
            ["Comment"] = config.History?.LastOrDefault()?.Comment ?? "",
            ["Created"] = config.Created ?? "",
            ["DockerVersion"] = "",
            ["Author"] = config.Author ?? "",
            ["Config"] = config.Config is null ? null : JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(config.Config, CliJson.Default.ContainerConfig)),
            ["Architecture"] = config.Architecture,
        };
        if (config.Variant is { Length: > 0 } variant) result["Variant"] = variant;
        result["Os"] = config.Os;
        result["Size"] = image.Size;
        result["GraphDriver"] = new JsonObject { ["Data"] = null, ["Name"] = "nunkernel" };
        result["RootFS"] = new JsonObject
        {
            ["Type"] = "layers",
            ["Layers"] = new JsonArray([.. image.Layers.Select(l => (JsonNode)l.DiffId)]),
        };
        result["Metadata"] = new JsonObject
        {
            ["LastTagTime"] = (image.LastTagTime ?? DateTimeOffset.MinValue).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
        };
        return result;
    }

    /// <summary>What <c>docker container inspect</c> prints for a container.</summary>
    public static JsonObject ContainerInspect(ContainerInfo c, ContainerEngine? engine = null)
    {
        static string Time(DateTimeOffset? time) => (time ?? DateTimeOffset.MinValue).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
        static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);
        bool running = c.Status == ContainerStatus.Running;
        var exposed = new JsonObject();
        foreach (string port in c.ExposedPorts) exposed[port] = new JsonObject();
        var bindings = new JsonObject();
        foreach (var group in c.PortBindings.GroupBy(p => $"{p.ContainerPort}/{p.Protocol}"))
            bindings[group.Key] = new JsonArray([.. group.Select(p => (JsonNode)new JsonObject
            {
                ["HostIp"] = p.HostIp ?? "",
                ["HostPort"] = p.HostPort == 0 ? "" : p.HostPort.ToString(CultureInfo.InvariantCulture),
            })]);
        var ports = new JsonObject();
        foreach (var group in c.Ports.GroupBy(p => $"{p.ContainerPort}/{p.Protocol}"))
            ports[group.Key] = new JsonArray([.. group.Select(p => (JsonNode)new JsonObject
            {
                ["HostIp"] = p.HostIp,
                ["HostPort"] = p.HostPort.ToString(CultureInfo.InvariantCulture),
            })]);
        var args = c.Args;
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Created"] = Time(c.Created),
            ["Path"] = args.Count > 0 ? args[0] : "",
            ["Args"] = Strings(args.Skip(1)),
            ["State"] = new JsonObject
            {
                ["Status"] = c.Status.ToString().ToLowerInvariant(),
                ["Running"] = running,
                ["Paused"] = false,
                ["Restarting"] = false,
                ["OOMKilled"] = false,
                ["Dead"] = false,
                ["Pid"] = running ? c.OwnerPid ?? 0 : 0,
                ["ExitCode"] = c.ExitCode,
                ["Error"] = c.Error ?? "",
                ["StartedAt"] = Time(c.StartedAt),
                ["FinishedAt"] = Time(c.FinishedAt),
            },
            ["Image"] = c.ImageId,
            ["ResolvConfPath"] = "",
            ["HostnamePath"] = "",
            ["HostsPath"] = "",
            ["LogPath"] = "",
            ["Name"] = "/" + c.Name,
            ["RestartCount"] = 0,
            ["Driver"] = "nunkernel",
            ["Platform"] = "linux",
            ["MountLabel"] = "",
            ["ProcessLabel"] = "",
            ["AppArmorProfile"] = "",
            ["HostConfig"] = new JsonObject
            {
                ["NetworkMode"] = "bridge",
                ["PortBindings"] = bindings,
                ["RestartPolicy"] = new JsonObject { ["Name"] = "no", ["MaximumRetryCount"] = 0 },
                ["AutoRemove"] = c.AutoRemove,
                ["Memory"] = (long)c.MemoryMiB * 1024 * 1024,
                ["NanoCpus"] = (long)c.Cpus * 1_000_000_000,
                ["Runtime"] = "nunkernel",
                ["Binds"] = new JsonArray([.. c.Mounts.Where(m => m.Type == ContainerMountType.Bind).Select(m => (JsonNode)$"{m.Source}:{m.Target}{(m.ReadOnly ? ":ro" : "")}")]),
                ["Tmpfs"] = new JsonObject([.. c.Mounts.Where(m => m.Type == ContainerMountType.Tmpfs).Select(m => KeyValuePair.Create(m.Target, (JsonNode?)(m.TmpfsOptions ?? "")))]),
            },
            ["Mounts"] = MountsOf(c, engine),
            ["Config"] = new JsonObject
            {
                ["Hostname"] = c.Hostname,
                ["Domainname"] = "",
                ["User"] = c.User,
                ["AttachStdin"] = false,
                ["AttachStdout"] = true,
                ["AttachStderr"] = true,
                ["ExposedPorts"] = exposed.Count > 0 ? exposed : null,
                ["Tty"] = false,
                ["OpenStdin"] = c.OpenStdin,
                ["StdinOnce"] = false,
                ["Env"] = Strings(c.Environment),
                ["Cmd"] = c.Command.Count > 0 ? Strings(c.Command) : null,
                ["Image"] = Familiar(c.Image),
                ["Volumes"] = null,
                ["WorkingDir"] = c.WorkingDirectory,
                ["Entrypoint"] = c.Entrypoint.Count > 0 ? Strings(c.Entrypoint) : null,
                ["OnBuild"] = null,
                ["Labels"] = new JsonObject([.. c.Labels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))]),
                ["StopSignal"] = c.StopSignal,
                ["StopTimeout"] = (int)c.StopTimeout.TotalSeconds,
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Ports"] = ports,
                ["Gateway"] = running ? "10.0.2.2" : "",
                ["IPAddress"] = running ? "10.0.2.15" : "",
                ["IPPrefixLen"] = running ? 24 : 0,
                ["MacAddress"] = "",
                ["Networks"] = new JsonObject
                {
                    ["bridge"] = new JsonObject
                    {
                        ["Gateway"] = running ? "10.0.2.2" : "",
                        ["IPAddress"] = running ? "10.0.2.15" : "",
                        ["IPPrefixLen"] = running ? 24 : 0,
                        ["Aliases"] = null,
                    },
                },
            },
        };
    }

    /// <summary>What <c>docker volume inspect</c> prints.</summary>
    public static JsonObject VolumeInspect(VolumeInfo v) => new()
    {
        ["CreatedAt"] = v.Created.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
        ["Driver"] = "local",
        ["Labels"] = v.Labels.Count > 0 ? new JsonObject([.. v.Labels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))]) : null,
        ["Mountpoint"] = v.DiskPath,
        ["Name"] = v.Name,
        ["Options"] = null,
        ["Scope"] = "local",
    };

    private static JsonArray MountsOf(ContainerInfo c, ContainerEngine? engine) => new([.. c.Mounts.Select(m => (JsonNode)(m.Type switch
    {
        ContainerMountType.Volume => new JsonObject
        {
            ["Type"] = "volume",
            ["Name"] = m.Source,
            ["Source"] = engine?.Volumes.Find(m.Source ?? "")?.DiskPath ?? "",
            ["Destination"] = m.Target,
            ["Driver"] = "local",
            ["Mode"] = m.ReadOnly ? "ro" : "z",
            ["RW"] = !m.ReadOnly,
            ["Propagation"] = "",
        },
        ContainerMountType.Bind => new JsonObject
        {
            ["Type"] = "bind",
            ["Source"] = m.Source,
            ["Destination"] = m.Target,
            ["Mode"] = m.ReadOnly ? "ro" : "",
            ["RW"] = !m.ReadOnly,
            ["Propagation"] = "rprivate",
        },
        _ => new JsonObject
        {
            ["Type"] = "tmpfs",
            ["Source"] = "",
            ["Destination"] = m.Target,
            ["Mode"] = m.TmpfsOptions ?? "",
            ["RW"] = !m.ReadOnly,
            ["Propagation"] = "",
        },
    }))]);

    /// <summary>A line of <c>docker ps</c>, under the names <c>--format</c> knows (<c>{{.ID}}</c>, <c>{{.Status}}</c>, ...).</summary>
    public static JsonObject ContainerRow(ContainerInfo c, ContainerEngine engine, bool full)
    {
        string command = string.Join(' ', c.Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        command = full || command.Length <= 20 ? $"\"{command}\"" : $"\"{command[..19]}…\"";
        string status = c.Status switch
        {
            ContainerStatus.Running => $"Up {Output.Duration(DateTimeOffset.UtcNow - (c.StartedAt ?? c.Created))}",
            ContainerStatus.Exited => $"Exited ({c.ExitCode}) {Output.Ago(c.FinishedAt ?? c.Created)}",
            _ => "Created",
        };
        string ports = c.Status == ContainerStatus.Running
            ? string.Join(", ", c.Ports.Select(p => $"{p.HostIp}:{p.HostPort}->{p.ContainerPort}/{p.Protocol}"))
            : "";
        // The image as given, or its ID when the tag now names another image (as docker ps does)
        string image = engine.Images.Find(c.Image)?.Id == c.ImageId ? Familiar(c.Image) : c.ImageId[7..19];
        return new JsonObject
        {
            ["Command"] = command,
            ["CreatedAt"] = c.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            ["ID"] = full ? c.Id : c.ShortId,
            ["Image"] = image,
            ["Labels"] = string.Join(',', c.Labels.Select(l => $"{l.Key}={l.Value}")),
            ["LocalVolumes"] = c.Mounts.Count(m => m.Type == ContainerMountType.Volume).ToString(CultureInfo.InvariantCulture),
            ["Mounts"] = string.Join(',', c.Mounts.Where(m => m.Type != ContainerMountType.Tmpfs).Select(m => m.Type == ContainerMountType.Volume && m.Source?.Length == 64 ? m.Source[..12] + "…" : m.Source)),
            ["Names"] = c.Name,
            ["Networks"] = "bridge",
            ["Ports"] = ports,
            ["RunningFor"] = Output.Ago(c.Created),
            ["Size"] = "N/A",
            ["State"] = c.Status.ToString().ToLowerInvariant(),
            ["Status"] = status,
        };
    }

    private static string Familiar(string reference)
        => ImageReference.TryParse(reference, out var parsed) ? parsed.FamiliarString : reference;
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ContainerConfig))]
internal sealed partial class CliJson : System.Text.Json.Serialization.JsonSerializerContext;
