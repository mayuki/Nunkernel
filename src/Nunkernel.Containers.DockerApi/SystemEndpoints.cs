using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nunkernel.Containers.DockerApi;

/// <summary><c>/_ping</c>, <c>/version</c>, <c>/info</c>, <c>/events</c>, <c>/system/df</c>.</summary>
internal static class SystemEndpoints
{
    public static void Map(Router router)
    {
        router.Map("GET", "/_ping", PingAsync);
        router.Map("HEAD", "/_ping", PingAsync);
        router.Map("GET", "/version", VersionAsync);
        router.Map("GET", "/info", InfoAsync);
        router.Map("GET", "/events", EventsAsync);
        router.Map("GET", "/system/df", DiskUsageAsync);
    }

    private static Task PingAsync(ApiContext context)
    {
        context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
        context.Response.Headers["Pragma"] = "no-cache";
        context.Response.Headers["Builder-Version"] = "";
        return context.TextAsync("OK");
    }

    private static Task VersionAsync(ApiContext context)
    {
        string version = context.State.Options.Version;
        string kernel = context.Engine.KernelRelease ?? "unknown";
        return context.JsonAsync(new JsonObject
        {
            ["Platform"] = new JsonObject { ["Name"] = "Nunkernel Engine" },
            ["Components"] = new JsonArray(new JsonObject
            {
                ["Name"] = "Engine",
                ["Version"] = version,
                ["Details"] = new JsonObject
                {
                    ["ApiVersion"] = DockerApiServer.ApiVersion,
                    ["Arch"] = "arm64",
                    ["BuildTime"] = "",
                    ["Experimental"] = "false",
                    ["GitCommit"] = "",
                    ["GoVersion"] = "",
                    ["KernelVersion"] = kernel,
                    ["MinAPIVersion"] = DockerApiServer.MinApiVersion,
                    ["Os"] = "linux",
                },
            }, new JsonObject
            {
                ["Name"] = "Nunkernel",
                ["Version"] = DockerApiServer.AssemblyVersion,
                ["Details"] = new JsonObject { ["Runtime"] = $".NET {Environment.Version}" },
            }),
            ["Version"] = version,
            ["ApiVersion"] = DockerApiServer.ApiVersion,
            ["MinAPIVersion"] = DockerApiServer.MinApiVersion,
            ["GitCommit"] = "",
            ["GoVersion"] = "",
            ["Os"] = "linux",
            ["Arch"] = "arm64",
            ["KernelVersion"] = kernel,
            ["BuildTime"] = "",
        });
    }

    private static Task InfoAsync(ApiContext context)
    {
        var engine = context.Engine;
        var containers = engine.Containers.List(all: true);
        int running = containers.Count(c => c.Status == ContainerStatus.Running) + context.State.Reapers.List().Count(r => r.Status == ContainerStatus.Running);
        int total = containers.Count + context.State.Reapers.List().Count;
        long memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return context.JsonAsync(new JsonObject
        {
            ["ID"] = StoreId(engine.StoreDirectory),
            ["Containers"] = total,
            ["ContainersRunning"] = running,
            ["ContainersPaused"] = 0,
            ["ContainersStopped"] = total - running,
            ["Images"] = engine.Images.List().Count,
            ["Driver"] = "nunkernel",
            ["DriverStatus"] = new JsonArray(),
            ["Plugins"] = new JsonObject
            {
                ["Volume"] = new JsonArray("local"),
                ["Network"] = new JsonArray("bridge"),
                ["Authorization"] = null,
                ["Log"] = new JsonArray("json-file"),
            },
            ["MemoryLimit"] = true,
            ["SwapLimit"] = false,
            ["CpuCfsPeriod"] = false,
            ["CpuCfsQuota"] = false,
            ["CPUShares"] = false,
            ["CPUSet"] = false,
            ["PidsLimit"] = false,
            ["IPv4Forwarding"] = true,
            ["Debug"] = false,
            ["NFd"] = 0,
            ["OomKillDisable"] = false,
            ["NGoroutines"] = 0,
            ["SystemTime"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture),
            ["LoggingDriver"] = "json-file",
            ["CgroupDriver"] = "none",
            ["CgroupVersion"] = "2",
            ["NEventsListener"] = 0,
            ["KernelVersion"] = engine.KernelRelease ?? "unknown",
            ["OperatingSystem"] = "Nunkernel",
            ["OSVersion"] = DockerApiServer.AssemblyVersion,
            ["OSType"] = "linux",
            ["Architecture"] = "aarch64",
            ["IndexServerAddress"] = "https://index.docker.io/v1/",
            ["RegistryConfig"] = new JsonObject
            {
                ["IndexConfigs"] = new JsonObject
                {
                    ["docker.io"] = new JsonObject { ["Name"] = "docker.io", ["Mirrors"] = new JsonArray(), ["Secure"] = true, ["Official"] = true },
                },
                ["InsecureRegistryCIDRs"] = new JsonArray("127.0.0.0/8"),
                ["Mirrors"] = new JsonArray(),
            },
            ["NCPU"] = Environment.ProcessorCount,
            ["MemTotal"] = memory,
            ["GenericResources"] = null,
            ["DockerRootDir"] = engine.StoreDirectory,
            ["HttpProxy"] = Environment.GetEnvironmentVariable("HTTP_PROXY") ?? "",
            ["HttpsProxy"] = Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? "",
            ["NoProxy"] = Environment.GetEnvironmentVariable("NO_PROXY") ?? "",
            ["Name"] = Environment.MachineName,
            ["Labels"] = new JsonArray(),
            ["ExperimentalBuild"] = false,
            ["ServerVersion"] = context.State.Options.Version,
            ["Runtimes"] = new JsonObject { ["nunkernel"] = new JsonObject { ["path"] = "nunkernel" } },
            ["DefaultRuntime"] = "nunkernel",
            ["Swarm"] = new JsonObject
            {
                ["NodeID"] = "",
                ["NodeAddr"] = "",
                ["LocalNodeState"] = "inactive",
                ["ControlAvailable"] = false,
                ["Error"] = "",
                ["RemoteManagers"] = null,
            },
            ["LiveRestoreEnabled"] = true,
            ["Isolation"] = "",
            ["InitBinary"] = "",
            ["SecurityOptions"] = new JsonArray(),
            ["Warnings"] = null,
        });
    }

    private static async Task EventsAsync(ApiContext context)
    {
        var filters = context.Filters();
        long? since = ParseNanos(context.Query("since"));
        long? until = ParseNanos(context.Query("until"));
        var (past, live, subscription) = context.State.Events.Subscribe(since);
        using (subscription)
        {
            var output = await context.Response.StartStreamAsync(200, "application/json");
            context.Http.MonitorDisconnect();
            foreach (var e in past)
                if (until is null || e["timeNano"]!.GetValue<long>() <= until) await WriteIfMatchingAsync(e);
            if (until is { } end && end <= (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks * 100) return;
            using var timeout = until is { } u ? new CancellationTokenSource(TimeSpan.FromTicks(Math.Max(0, u / 100 - (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks))) : new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, context.Aborted);
            try
            {
                await foreach (var e in live.ReadAllAsync(linked.Token)) await WriteIfMatchingAsync(e);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !context.Aborted.IsCancellationRequested)
            {
            }

            async Task WriteIfMatchingAsync(JsonObject e)
            {
                string type = e["Type"]!.GetValue<string>(), action = e["Action"]!.GetValue<string>();
                var actor = (JsonObject)e["Actor"]!;
                string id = actor["ID"]!.GetValue<string>();
                var attributes = ((JsonObject)actor["Attributes"]!).ToDictionary(p => p.Key, p => p.Value?.GetValue<string>() ?? "");
                if (!filters.Accepts("type", t => t == type)) return;
                if (!filters.Accepts("event", a => a == action || action.StartsWith(a + ":", StringComparison.Ordinal))) return;
                if (type == "container" && !filters.Accepts("container", c => id.StartsWith(c, StringComparison.Ordinal) || attributes.GetValueOrDefault("name") == c)) return;
                if (filters.Has("container") && type != "container") return;
                if (type == "image" && !filters.Accepts("image", i => id == i || attributes.GetValueOrDefault("name") == i)) return;
                if (type == "volume" && !filters.Accepts("volume", v => id == v)) return;
                if (!filters.MatchesLabels(attributes)) return;
                await output.WriteAsync(Encoding.UTF8.GetBytes(e.ToJsonString(Json.Output) + "\n"), context.Aborted);
            }
        }
    }

    private static Task DiskUsageAsync(ApiContext context)
    {
        var engine = context.Engine;
        var containers = engine.Containers.List(all: true);
        var images = new JsonArray();
        foreach (var image in engine.Images.List())
            images.Add(DockerShapes.ImageSummary(image, engine.Images.GetConfig(image), containers.Count(c => c.ImageId == image.Id)));
        var volumes = new JsonArray();
        foreach (var volume in engine.Volumes.List())
        {
            var shape = DockerShapes.VolumeInspect(volume);
            shape["UsageData"] = new JsonObject { ["Size"] = volume.Size ?? -1, ["RefCount"] = engine.Volumes.GetUsers(volume.Name).Count };
            volumes.Add(shape);
        }
        return context.JsonAsync(new JsonObject
        {
            ["LayersSize"] = engine.Images.List().Sum(i => i.ContentSize),
            ["Images"] = images,
            ["Containers"] = new JsonArray([.. containers.Select(c => (JsonNode)DockerShapes.ContainerSummary(c, engine))]),
            ["Volumes"] = volumes,
            ["BuildCache"] = new JsonArray(),
        });
    }

    /// <summary>A Docker timestamp parameter: Unix seconds (with a fraction), or an RFC 3339 time, in nanoseconds.</summary>
    internal static long? ParseNanos(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds)) return (long)(seconds * 1_000_000_000m);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return (time - DateTimeOffset.UnixEpoch).Ticks * 100;
        throw new FormatException($"invalid time {text}");
    }


    private static string StoreId(string store)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(store));
        return string.Join(':', Enumerable.Range(0, 12).Select(i => Convert.ToBase64String(hash, i * 2, 2)[..3].ToUpperInvariant()));
    }
}
