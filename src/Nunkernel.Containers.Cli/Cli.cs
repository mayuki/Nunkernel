using System.Globalization;
using System.Text.Json.Nodes;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers.Cli;

/// <summary>What the commands share: opening the engine, errors, questions.</summary>
internal static class Cli
{
    /// <summary>Runs a command against the engine, turning the errors a user can act on into a message and exit code 1.</summary>
    /// <param name="warmHelpers">How many helper processes to keep ready (the daemon's).</param>
    public static async Task<int> RunAsync(Func<ContainerEngine, Task<int>> action, CancellationToken cancellationToken, int warmHelpers = 0)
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
                WarmSandboxHelpers = warmHelpers,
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
            or ContainerPathNotFoundException or VolumeNotFoundException or VolumeInUseException
            or NetworkNotFoundException or NetworkConflictException or NetworkInUseException or NetworkForbiddenException)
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

/// <summary>Rows of the list commands, under the names <c>--format</c> knows.</summary>
internal static class CliRows
{
    /// <summary>A line of <c>docker ps</c>, under the names <c>--format</c> knows (<c>{{.ID}}</c>, <c>{{.Status}}</c>, ...).</summary>
    public static JsonObject ContainerRow(ContainerInfo c, ContainerEngine engine, bool full)
    {
        string command = string.Join(' ', c.Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        command = full || command.Length <= 20 ? $"\"{command}\"" : $"\"{command[..19]}…\"";
        string status = c.Status switch
        {
            ContainerStatus.Running => $"Up {Output.Duration(DateTimeOffset.UtcNow - (c.StartedAt ?? c.Created))}" + c.Health?.Status switch
            {
                ContainerHealthStatus.Starting => " (health: starting)",
                ContainerHealthStatus.Healthy => " (healthy)",
                ContainerHealthStatus.Unhealthy => " (unhealthy)",
                _ => "",
            },
            ContainerStatus.Restarting => $"Restarting ({c.ExitCode}) {Output.Ago(c.FinishedAt ?? c.Created)}",
            ContainerStatus.Exited => $"Exited ({c.ExitCode}) {Output.Ago(c.FinishedAt ?? c.Created)}",
            _ => "Created",
        };
        string ports = c.Status == ContainerStatus.Running
            ? string.Join(", ", c.Ports.Select(p => $"{p.HostIp}:{p.HostPort}->{p.ContainerPort}/{p.Protocol}"))
            : "";
        // The image as given, or its ID when the tag now names another image (as docker ps does)
        string image = engine.Images.Find(c.Image)?.Id == c.ImageId ? DockerShapes.Familiar(c.Image) : c.ImageId[7..19];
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
}

