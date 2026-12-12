using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Rulidot.Containers.DockerApi.Http;

namespace Rulidot.Containers.DockerApi;

/// <summary><c>/containers/...</c>.</summary>
internal static class ContainerEndpoints
{
    public static void Map(Router router)
    {
        router.Map("GET", "/containers/json", ListAsync);
        router.Map("POST", "/containers/create", CreateAsync);
        router.Map("POST", "/containers/prune", PruneAsync);
        router.Map("GET", "/containers/{id}/json", InspectAsync);
        router.Map("POST", "/containers/{id}/start", StartAsync);
        router.Map("POST", "/containers/{id}/stop", StopAsync);
        router.Map("POST", "/containers/{id}/restart", RestartAsync);
        router.Map("POST", "/containers/{id}/kill", KillAsync);
        router.Map("POST", "/containers/{id}/wait", WaitAsync);
        router.Map("DELETE", "/containers/{id}", RemoveAsync);
        router.Map("GET", "/containers/{id}/logs", LogsAsync);
        router.Map("POST", "/containers/{id}/attach", AttachAsync);
        router.Map("HEAD", "/containers/{id}/archive", StatArchiveAsync);
        router.Map("GET", "/containers/{id}/archive", GetArchiveAsync);
        router.Map("PUT", "/containers/{id}/archive", PutArchiveAsync);
        router.Map("GET", "/containers/{id}/stats", StatsAsync);
        router.Map("GET", "/containers/{id}/top", TopAsync);
        router.Map("POST", "/containers/{id}/resize", ResizeAsync);
        router.Map("POST", "/containers/{id}/pause", c => throw new NotSupportedException("pausing containers is not supported yet"));
        router.Map("POST", "/containers/{id}/unpause", c => throw new NotSupportedException("pausing containers is not supported yet"));
        router.Map("POST", "/containers/{id}/rename", c => throw new NotSupportedException("renaming containers is not supported yet"));
        router.Map("POST", "/containers/{id}/update", UpdateAsync);
    }

    private static Container Get(ApiContext context) => context.Engine.Containers.Get(context.Route("id"));

    private static Reaper? FindReaper(ApiContext context) => context.State.Reapers.Find(context.Route("id"));

    private static Task ListAsync(ApiContext context)
    {
        var filters = context.Filters().Only("id", "name", "label", "label!", "status", "ancestor", "network", "volume", "exited", "before", "since", "health", "is-task", "expose", "publish");
        bool all = context.QueryBool("all") || filters.Has("status") || filters.Has("exited");
        long? limit = context.QueryLong("limit");
        var engine = context.Engine;
        var rows = new List<(DateTimeOffset Created, JsonObject Row)>();
        foreach (var c in engine.Containers.List(all))
        {
            if (!filters.Accepts("id", id => c.Id.StartsWith(id, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("name", name => MatchesName(c.Name, name))) continue;
            if (!filters.MatchesLabels(c.Labels)) continue;
            if (!filters.Accepts("status", s => s == DockerShapes.State(c.Status))) continue;
            if (!filters.Accepts("exited", e => c.Status == ContainerStatus.Exited && e == c.ExitCode.ToString(CultureInfo.InvariantCulture))) continue;
            if (!filters.Accepts("ancestor", a => DockerShapes.Familiar(c.Image) == DockerShapes.Familiar(a) || c.ImageId.StartsWith(a.StartsWith("sha256:", StringComparison.Ordinal) ? a : "sha256:" + a, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("network", n => c.Networks.Any(x => x.Name == n || x.NetworkId.StartsWith(n, StringComparison.Ordinal)) || n == c.NetworkMode)) continue;
            if (!filters.Accepts("volume", v => c.Mounts.Any(m => m.Source == v || m.Target == v))) continue;
            if (!filters.Accepts("health", h => h == DockerShapes.HealthStatus(c.Health))) continue;
            rows.Add((c.Created, DockerShapes.ContainerSummary(c, engine)));
        }
        foreach (var reaper in context.State.Reapers.List())
        {
            if (!all && reaper.Status != ContainerStatus.Running) continue;
            if (!filters.Accepts("id", id => reaper.Id.StartsWith(id, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("name", name => MatchesName(reaper.Name, name))) continue;
            if (!filters.MatchesLabels(reaper.Labels)) continue;
            if (!filters.Accepts("status", s => s == DockerShapes.State(reaper.Status))) continue;
            rows.Add((reaper.Created, reaper.Summary()));
        }
        var ordered = rows.OrderByDescending(r => r.Created).Select(r => (JsonNode)r.Row);
        if (limit is > 0 and var n) ordered = ordered.Take((int)n);
        return context.JsonAsync(new JsonArray([.. ordered]));
    }

    // name=x matches names containing x, or a regular expression (^x$), with or without the leading slash
    private static bool MatchesName(string name, string filter)
    {
        try { return System.Text.RegularExpressions.Regex.IsMatch("/" + name, filter.StartsWith('^') && !filter.StartsWith("^/", StringComparison.Ordinal) ? "^/" + filter[1..] : filter); }
        catch (ArgumentException) { return ("/" + name).Contains(filter, StringComparison.Ordinal); }
    }

    private static async Task CreateAsync(ApiContext context)
    {
        var body = await context.ReadJsonAsync();
        string? name = context.Query("name");
        if (context.Query("platform") is { Length: > 0 } platform && !ImageEndpoints.IsGuestPlatform(platform))
            throw new DockerApiException(400, $"only linux/arm64 images run here (asked for {platform})");
        string image = Json.Str(body, "Image") ?? "";
        if (ReaperRegistry.IsReaperImage(image))
        {
            var reaper = context.State.Reapers.Create(body, name, context.State);
            context.State.Events.Publish("container", "create", reaper.Id, reaper.Attributes(null));
            await context.JsonAsync(new JsonObject { ["Id"] = reaper.Id, ["Warnings"] = new JsonArray() }, 201);
            return;
        }
        var warnings = new List<string>();
        var spec = DockerSpecs.FromCreateBody(body, name, context.Engine, warnings);
        var container = await context.Engine.Containers.CreateAsync(spec, CancellationToken.None);
        context.State.Events.Publish("container", "create", container.Id, EventHub.ContainerAttributes(container.Info));
        await context.JsonAsync(new JsonObject { ["Id"] = container.Id, ["Warnings"] = DockerShapes.Strings(warnings) }, 201);
    }

    private static Task InspectAsync(ApiContext context)
    {
        if (FindReaper(context) is { } reaper) return context.JsonAsync(reaper.Inspect());
        return context.JsonAsync(DockerShapes.ContainerInspect(Get(context).Info, context.Engine));
    }

    private static async Task StartAsync(ApiContext context)
    {
        if (FindReaper(context) is { } reaper)
        {
            if (reaper.Status != ContainerStatus.Created) throw new DockerApiException(reaper.Status == ContainerStatus.Running ? 304 : 409, "the reaper has run already");
            reaper.Start();
            context.State.Events.Publish("container", "start", reaper.Id, reaper.Attributes(null));
            await context.NoContentAsync();
            return;
        }
        var container = Get(context);
        if (container.Info.Status is ContainerStatus.Running or ContainerStatus.Restarting)
        {
            await context.NoContentAsync(304);
            return;
        }
        await StartContainerAsync(context.State, container);
        await context.NoContentAsync();
    }

    /// <summary>Starts a container, with the clients attached to it before (their output from the first byte), and watches for its end.</summary>
    internal static async Task StartContainerAsync(ApiState state, Container container)
    {
        Task<PendingAttach?>[] attaching = [];
        if (state.PendingAttaches.TryRemove(container.Id, out var list))
            lock (list) attaching = [.. list];
        // Those still setting up (their answers just sent) are waited for, a while
        var pending = new List<PendingAttach>();
        foreach (var attach in attaching)
        {
            try
            {
                if (await attach.WaitAsync(TimeSpan.FromSeconds(30)) is { } ready) pending.Add(ready);
            }
            catch (TimeoutException)
            {
            }
        }
        ContainerOutputHandler? output = pending.Count == 0 ? null : (stream, data) =>
        {
            byte[] copy = data.ToArray();
            foreach (var attach in pending) attach.Send(stream, copy);
        };
        try
        {
            await container.StartAsync(output, CancellationToken.None);
        }
        catch
        {
            foreach (var attach in pending) attach.Complete();
            throw;
        }
        var info = container.Info;
        state.Events.Publish("container", "start", container.Id, EventHub.ContainerAttributes(info));
        foreach (var attach in pending) attach.ConnectInput(container.StandardInput);
        Watch(state, container, info, pending);
    }

    /// <summary>
    /// Watches a running container: each end of its main process as <c>die</c> (and <c>start</c> when its restart
    /// policy starts it again), the end of the clients attached before it started, <c>destroy</c> for <c>--rm</c>,
    /// and its health as <c>health_status</c>. <see cref="ApiState.Watches"/> has the run going on's end.
    /// </summary>
    internal static void Watch(ApiState state, Container container, ContainerInfo info, List<PendingAttach> attached)
    {
        var run = new TaskCompletionSource<ContainerExitStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.Watches[container.Id] = run.Task;
        _ = Task.Run(async () =>
        {
            using var stop = new CancellationTokenSource();
            var healthSeen = new HealthSeen(info.Health);
            var health = info.HealthCheck is { IsEnabled: true } ? WatchHealthAsync(state, container, info, healthSeen, stop.Token) : Task.CompletedTask;
            // A run is known by when it started: one that the restart policy starts and that ends between two looks
            // is still seen
            var startedAt = info.StartedAt;
            try
            {
                for (bool first = true; ; first = false)
                {
                    ContainerExitStatus exit;
                    try { exit = first ? await container.WaitAsync(CancellationToken.None) : await RunEndAsync(container, startedAt); }
                    catch (ContainerNotFoundException) { exit = new ContainerExitStatus(state.ExitCodes.GetValueOrDefault(container.Id)); }
                    catch (Exception) { exit = new ContainerExitStatus(255); }
                    state.ExitCodes[container.Id] = exit.ExitCode;
                    // The changes of health in the run, before its end
                    if (info.HealthCheck is { IsEnabled: true }) PublishHealth(state, container, info, healthSeen);
                    state.Events.Publish("container", "die", container.Id, EventHub.ContainerAttributes(info, exit.ExitCode));
                    foreach (var attach in attached) attach.Complete();
                    attached = [];
                    if (await NextRunAsync(container, startedAt) is { } next)
                    {
                        // The next run's end, before this one's is told (a next-exit wait then waits for it)
                        var nextRun = new TaskCompletionSource<ContainerExitStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                        state.Watches[container.Id] = nextRun.Task;
                        run.TrySetResult(exit);
                        run = nextRun;
                        startedAt = next;
                        state.Events.Publish("container", "start", container.Id, EventHub.ContainerAttributes(info));
                        continue;
                    }
                    run.TrySetResult(exit);
                    break;
                }
            }
            finally
            {
                await stop.CancelAsync();
                await health;
            }
            if (info.AutoRemove)
            {
                for (int i = 0; i < 100 && state.Engine.Containers.Find(container.Id) is not null; i++) await Task.Delay(100);
                if (state.Engine.Containers.Find(container.Id) is null)
                    state.Events.Publish("container", "destroy", container.Id, EventHub.ContainerAttributes(info));
            }
        });
    }

    // The end of the run that started at startedAt (or of the last, when others have come and gone since)
    private static async Task<ContainerExitStatus> RunEndAsync(Container container, DateTimeOffset? startedAt)
    {
        while (true)
        {
            var info = container.Info;
            if (info.StartedAt != startedAt || info.Status != ContainerStatus.Running && info.FinishedAt >= startedAt)
                return new ContainerExitStatus(info.ExitCode);
            await Task.Delay(100);
        }
    }

    // After the end of the run that started at startedAt: when the restart policy started the next (which may have
    // ended since), or null when it does not start one
    private static async Task<DateTimeOffset?> NextRunAsync(Container container, DateTimeOffset? startedAt)
    {
        while (true)
        {
            ContainerInfo info;
            try { info = container.Info; }
            catch (ContainerNotFoundException) { return null; }
            if (info.StartedAt is { } started && started != startedAt) return started;
            if (info.Status != ContainerStatus.Restarting) return null;
            await Task.Delay(100);
        }
    }

    // Each change of health found by the checks (healthy or unhealthy) as health_status
    private static async Task WatchHealthAsync(ApiState state, Container container, ContainerInfo info, HealthSeen seen, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                PublishHealth(state, container, info, seen);
                await Task.Delay(250, cancellationToken);
            }
            catch (OperationCanceledException) { return; }
            catch (ContainerNotFoundException) { return; }
        }
    }

    // The changes since the last look (the record keeps the last five, so those that came and went between two
    // looks are told too)
    private static void PublishHealth(ApiState state, Container container, ContainerInfo info, HealthSeen seen)
    {
        ContainerHealth? health;
        try { health = container.Info.Health; }
        catch (ContainerNotFoundException) { return; }
        if (health is null) return;
        lock (seen)
        {
            foreach (var change in health.Changes.Where(c => c.Number > seen.Told))
            {
                state.Events.Publish("container", $"health_status: {DockerShapes.HealthStatus(health with { Status = change.Status })}", container.Id, EventHub.ContainerAttributes(info));
                seen.Told = change.Number;
            }
        }
    }

    // Which changes of health have been told (those before the watch started are not)
    private sealed class HealthSeen(ContainerHealth? health)
    {
        public int Told { get; set; } = health?.Changes.LastOrDefault()?.Number ?? 0;
    }

    private static async Task StopAsync(ApiContext context)
    {
        if (FindReaper(context) is { } reaper)
        {
            if (reaper.Status != ContainerStatus.Running) { await context.NoContentAsync(304); return; }
            await reaper.ExitAsync(reap: true);
            await context.NoContentAsync();
            return;
        }
        var container = Get(context);
        var info = container.Info;
        if (info.Status is not (ContainerStatus.Running or ContainerStatus.Restarting))
        {
            await context.NoContentAsync(304);
            return;
        }
        await StopContainerAsync(context, container, info);
        await context.NoContentAsync();
    }

    private static async Task StopContainerAsync(ApiContext context, Container container, ContainerInfo info)
    {
        if (info.Status == ContainerStatus.Restarting)
        {
            // Its restart called off (or the run it has started meanwhile stopped)
            await container.StopAsync(info.StopTimeout, CancellationToken.None);
            context.State.Events.Publish("container", "stop", container.Id, EventHub.ContainerAttributes(info));
            return;
        }
        long? seconds = context.QueryLong("t") ?? context.QueryLong("timeout");
        TimeSpan timeout = seconds is { } s ? s < 0 ? TimeSpan.FromDays(1) : TimeSpan.FromSeconds(s) : info.StopTimeout;
        string signal = context.Query("signal") is { Length: > 0 } given ? given : info.StopSignal;
        context.State.Events.Publish("container", "kill", container.Id, new Dictionary<string, string>(EventHub.ContainerAttributes(info)) { ["signal"] = signal });
        if (signal == info.StopSignal)
        {
            await container.StopAsync(timeout, CancellationToken.None);
        }
        else
        {
            await container.KillAsync(signal, CancellationToken.None);
            try { await container.WaitAsync(CancellationToken.None).WaitAsync(timeout); }
            catch (TimeoutException) { await container.KillAsync("SIGKILL", CancellationToken.None); }
        }
        await WaitForExitAsync(context.State, container);
        context.State.Events.Publish("container", "stop", container.Id, EventHub.ContainerAttributes(info));
    }

    // The end of a container this server watches includes its events; others: the engine's wait
    private static async Task<int> WaitForExitAsync(ApiState state, Container container, CancellationToken cancellationToken = default)
    {
        if (state.Watches.TryGetValue(container.Id, out var watch)) return (await watch.WaitAsync(cancellationToken)).ExitCode;
        return (await container.WaitAsync(cancellationToken)).ExitCode;
    }

    private static async Task RestartAsync(ApiContext context)
    {
        if (FindReaper(context) is not null) throw new NotSupportedException("the reaper cannot be restarted");
        var container = Get(context);
        var info = container.Info;
        if (info.Status is ContainerStatus.Running or ContainerStatus.Restarting) await StopContainerAsync(context, container, info);
        await StartContainerAsync(context.State, container);
        context.State.Events.Publish("container", "restart", container.Id, EventHub.ContainerAttributes(info));
        await context.NoContentAsync();
    }

    private static async Task KillAsync(ApiContext context)
    {
        string signal = context.Query("signal") is { Length: > 0 } s ? s : "SIGKILL";
        if (FindReaper(context) is { } reaper)
        {
            if (reaper.Status != ContainerStatus.Running) throw new DockerApiException(409, $"Container {reaper.Id} is not running");
            await reaper.ExitAsync(reap: false, exitCode: 137);
            await context.NoContentAsync();
            return;
        }
        var container = Get(context);
        var info = container.Info;
        if (info.Status == ContainerStatus.Restarting) throw new DockerApiException(409, $"Container {container.Id} is restarting, wait until the container is running");
        if (info.Status != ContainerStatus.Running) throw new DockerApiException(409, $"Container {container.Id} is not running");
        await container.KillAsync(signal, CancellationToken.None);
        context.State.Events.Publish("container", "kill", container.Id, new Dictionary<string, string>(EventHub.ContainerAttributes(info)) { ["signal"] = signal });
        await context.NoContentAsync();
    }

    private static async Task WaitAsync(ApiContext context)
    {
        string condition = context.Query("condition") is { Length: > 0 } c ? c : "not-running";
        if (condition is not ("not-running" or "next-exit" or "removed")) throw new FormatException($"invalid condition: {condition}");
        if (FindReaper(context) is { } reaper)
        {
            var reaperOutput = await context.Response.StartStreamAsync(200, "application/json");
            context.Http.MonitorDisconnect();
            int reaperCode = await reaper.WaitAsync(context.Aborted);
            await reaperOutput.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["StatusCode"] = reaperCode, ["Error"] = null }.ToJsonString(Json.Output) + "\n"), context.Aborted);
            return;
        }
        var container = Get(context);
        var state = context.State;
        // The headers go first: a client that waits, then starts (docker run), knows the wait is in place
        var output = await context.Response.StartStreamAsync(200, "application/json");
        context.Http.MonitorDisconnect();
        var aborted = context.Aborted;
        int code = await (condition switch
        {
            "next-exit" => WaitForNextExitAsync(state, container, aborted),
            "removed" => WaitForRemovalAsync(state, container, aborted),
            _ => WaitUntilNotRunningAsync(state, container, aborted),
        });
        await output.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["StatusCode"] = code, ["Error"] = null }.ToJsonString(Json.Output) + "\n"), aborted);
    }

    // not-running: at once for a container that is not running (a created one: 0), else at its end
    private static async Task<int> WaitUntilNotRunningAsync(ApiState state, Container container, CancellationToken cancellationToken)
    {
        try
        {
            var info = container.Info;
            if (info.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)) return info.Status == ContainerStatus.Exited ? info.ExitCode : 0;
            return await WaitForExitAsync(state, container, cancellationToken);
        }
        catch (ContainerNotFoundException)
        {
            return state.ExitCodes.GetValueOrDefault(container.Id);
        }
    }

    // next-exit: the end of the run that comes next (or the one going on)
    private static async Task<int> WaitForNextExitAsync(ApiState state, Container container, CancellationToken cancellationToken)
    {
        try
        {
            var previous = state.Watches.GetValueOrDefault(container.Id);
            while (true)
            {
                if (state.Watches.TryGetValue(container.Id, out var watch) && watch != previous) return (await watch.WaitAsync(cancellationToken)).ExitCode;
                if (container.Info.Status == ContainerStatus.Running) return await WaitForExitAsync(state, container, cancellationToken);
                await Task.Delay(100, cancellationToken);
            }
        }
        catch (ContainerNotFoundException)
        {
            return state.ExitCodes.GetValueOrDefault(container.Id);
        }
    }

    // removed: the container's removal (docker run --rm waits so), with the exit code of its last run
    private static async Task<int> WaitForRemovalAsync(ApiState state, Container container, CancellationToken cancellationToken)
    {
        int code = 0;
        while (state.Engine.Containers.Find(container.Id) is { } found)
        {
            try
            {
                var info = found.Info;
                if (state.Watches.TryGetValue(container.Id, out var watch) && (info.Status == ContainerStatus.Running || !watch.IsCompleted))
                    code = (await watch.WaitAsync(cancellationToken)).ExitCode;
                else if (info.Status == ContainerStatus.Running)
                    code = await WaitForExitAsync(state, container, cancellationToken);
                else
                {
                    if (info.Status == ContainerStatus.Exited) code = info.ExitCode;
                    await Task.Delay(100, cancellationToken);
                }
            }
            catch (ContainerNotFoundException)
            {
                break;
            }
        }
        // AutoRemove can delete the record between polls, before the helper reports its exit.
        if (state.Watches.TryGetValue(container.Id, out var finalRun))
            return (await finalRun.WaitAsync(cancellationToken)).ExitCode;
        return state.ExitCodes.TryGetValue(container.Id, out int last) ? last : code;
    }

    private static async Task RemoveAsync(ApiContext context)
    {
        bool force = context.QueryBool("force");
        if (FindReaper(context) is { } reaper)
        {
            if (reaper.Status == ContainerStatus.Running)
            {
                if (!force) throw new DockerApiException(409, $"You cannot remove a running container {reaper.Id}. Stop the container before attempting removal or force remove");
                await reaper.ExitAsync(reap: false, exitCode: 137);
            }
            context.State.Reapers.Remove(reaper);
            context.State.Events.Publish("container", "destroy", reaper.Id, reaper.Attributes(null));
            await context.NoContentAsync();
            return;
        }
        var container = Get(context);
        var info = container.Info;
        if (info.Status is ContainerStatus.Running or ContainerStatus.Restarting && !force)
            throw new DockerApiException(409, $"You cannot remove a {(info.Status == ContainerStatus.Running ? "running" : "restarting")} container {container.Id}. Stop the container before attempting removal or force remove");
        await context.Engine.Containers.RemoveAsync(container.Id, force, CancellationToken.None, context.QueryBool("v"));
        context.State.Watches.TryRemove(container.Id, out _);
        foreach (var exec in context.State.Execs.Values.Where(e => e.ContainerId == container.Id).ToList()) context.State.Execs.TryRemove(exec.Id, out _);
        context.State.Events.Publish("container", "destroy", container.Id, EventHub.ContainerAttributes(info));
        await context.NoContentAsync();
    }

    // docker update: the restart policy; the resources a machine has cannot change while it runs
    private static async Task UpdateAsync(ApiContext context)
    {
        var body = await context.ReadJsonAsync();
        if (FindReaper(context) is not null) throw new NotSupportedException("the reaper cannot be updated");
        var container = Get(context);
        var warnings = new JsonArray();
        foreach (var (key, value) in body)
        {
            if (key.Equals("RestartPolicy", StringComparison.OrdinalIgnoreCase)) continue;
            // The docker CLI sends every resource, zero when not given
            bool zero = value is null || value is JsonValue v && (v.TryGetValue(out long n) && n == 0 || v.TryGetValue(out string? s) && s.Length == 0 || v.TryGetValue(out bool b) && !b)
                || value is JsonArray { Count: 0 } || value is JsonObject { Count: 0 };
            if (!zero) throw new NotSupportedException($"updating {key} is not supported: only the restart policy can be updated");
        }
        if (DockerSpecs.ParseRestartPolicy(Json.Obj(body, "RestartPolicy")) is { } policy && Json.Str(Json.Obj(body, "RestartPolicy"), "Name") is { Length: > 0 })
            await container.UpdateRestartPolicyAsync(policy, CancellationToken.None);
        context.State.Events.Publish("container", "update", container.Id, EventHub.ContainerAttributes(container.Info));
        await context.JsonAsync(new JsonObject { ["Warnings"] = warnings });
    }

    private static async Task LogsAsync(ApiContext context)
    {
        bool stdout = context.QueryBool("stdout"), stderr = context.QueryBool("stderr");
        if (!stdout && !stderr) throw new DockerApiException(400, "Bad parameters: you must choose at least one stream");
        bool follow = context.QueryBool("follow"), timestamps = context.QueryBool("timestamps");
        long? since = SystemEndpoints.ParseNanos(context.Query("since"));
        long? until = context.Query("until") is "0" ? null : SystemEndpoints.ParseNanos(context.Query("until"));
        string tail = context.Query("tail") is { Length: > 0 } t ? t : "all";
        int? tailCount = tail == "all" ? null : int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw new FormatException($"invalid tail: {tail}");

        if (FindReaper(context) is { } reaper)
        {
            var reaperFramer = new StreamFramer(await context.Response.StartStreamAsync(200, StreamFramer.ContentTypeFor(false)), multiplexed: true);
            var lines = reaper.Log.Where(l => InRange(l.Time)).ToList();
            if (tailCount is { } rt) lines = lines.TakeLast(rt).ToList();
            foreach (var (time, line) in lines)
                await reaperFramer.WriteAsync(StreamFramer.Stdout, Encoding.UTF8.GetBytes(timestamps ? $"{Timestamp(time)} {line}" : line), context.Aborted);
            return;
        }

        var container = Get(context);
        var info = container.Info;
        var framer = new StreamFramer(await context.Response.StartStreamAsync(200, StreamFramer.ContentTypeFor(info.Tty)), multiplexed: !info.Tty);
        if (follow) context.Http.MonitorDisconnect();
        int skip = 0;
        if (tailCount is { } count)
        {
            var existing = new List<ContainerLogEntry>();
            await foreach (var entry in container.GetLogsAsync(follow: false, context.Aborted)) existing.Add(entry);
            skip = existing.Count;
            foreach (var entry in existing.Where(Wanted).TakeLast(count)) await WriteAsync(entry);
            if (!follow) return;
        }
        try
        {
            await foreach (var entry in container.GetLogsAsync(follow, context.Aborted))
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }
                if (until is { } end && Nanos(entry.Time) > end) break;
                if (Wanted(entry)) await WriteAsync(entry);
            }
        }
        catch (ContainerNotFoundException) when (follow)
        {
        }

        bool Wanted(ContainerLogEntry entry)
            => (entry.Stream == ContainerStream.StandardError ? stderr : stdout) && InRange(entry.Time);

        Task WriteAsync(ContainerLogEntry entry)
            => framer.WriteAsync(entry.Stream == ContainerStream.StandardError ? StreamFramer.Stderr : StreamFramer.Stdout,
                Encoding.UTF8.GetBytes(timestamps ? $"{Timestamp(entry.Time)} {entry.Text}" : entry.Text), context.Aborted);

        bool InRange(DateTimeOffset time) => (since is null || Nanos(time) >= since) && (until is null || Nanos(time) <= until);
    }

    private static long Nanos(DateTimeOffset time) => (time - DateTimeOffset.UnixEpoch).Ticks * 100;

    /// <summary>Go's RFC 3339 with nanoseconds: the fraction without its trailing zeros.</summary>
    internal static string Timestamp(DateTimeOffset time)
    {
        string fraction = time.UtcDateTime.ToString("fffffff", CultureInfo.InvariantCulture).TrimEnd('0');
        return time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + (fraction.Length > 0 ? "." + fraction : "") + "Z";
    }

    // The main process's terminal: h and w; nothing for a container without one, or that is not running
    private static async Task ResizeAsync(ApiContext context)
    {
        long rows = context.QueryLong("h") ?? 0, columns = context.QueryLong("w") ?? 0;
        if (rows is < 0 or > 0xFFFF || columns is < 0 or > 0xFFFF) throw new FormatException($"invalid terminal size {columns}x{rows}");
        if (FindReaper(context) is null)
        {
            var container = Get(context);
            if (rows > 0 && columns > 0) await container.ResizeAsync((int)columns, (int)rows, CancellationToken.None);
        }
        await context.NoContentAsync(200);
    }

    private static async Task AttachAsync(ApiContext context)
    {
        bool stream = context.QueryBool("stream"), logs = context.QueryBool("logs");
        bool stdin = context.QueryBool("stdin"), stdout = context.QueryBool("stdout"), stderr = context.QueryBool("stderr");
        if (FindReaper(context) is { } reaper)
        {
            var hijackedReaper = await context.Response.HijackAsync(StreamFramer.ContentTypeFor(false));
            var reaperFramer = new StreamFramer(hijackedReaper, multiplexed: true);
            if (logs && stdout) foreach (var (_, line) in reaper.Log) await reaperFramer.WriteAsync(StreamFramer.Stdout, Encoding.UTF8.GetBytes(line));
            if (stream) await reaper.WaitAsync(context.Aborted);
            hijackedReaper.CloseWrite();
            return;
        }

        var container = Get(context);
        var info = container.Info;
        if (info.Status == ContainerStatus.Exited && stream && !logs) throw new DockerApiException(409, "You cannot attach to a stopped container, start it first");
        byte[] detachKeys = DetachKeys.Parse(context.Query("detachKeys"));
        // Before its start (docker run): the start sends its output from the first byte. Listed before the answer
        // goes, as the client starts the container once it has it.
        TaskCompletionSource<PendingAttach?>? before = null;
        if (stream && info.Status == ContainerStatus.Created)
        {
            before = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = before.Task;
            context.State.PendingAttaches.AddOrUpdate(container.Id, _ => [task], (_, list) => { lock (list) list.Add(task); return list; });
        }
        try
        {
            var hijacked = await context.Response.HijackAsync(StreamFramer.ContentTypeFor(info.Tty));
            var framer = new StreamFramer(hijacked, multiplexed: !info.Tty);
            if (logs)
            {
                await foreach (var entry in container.GetLogsAsync(follow: false, context.Aborted))
                    if (entry.Stream == ContainerStream.StandardError ? stderr : stdout)
                        await framer.WriteAsync(entry.Stream == ContainerStream.StandardError ? StreamFramer.Stderr : StreamFramer.Stdout, Encoding.UTF8.GetBytes(entry.Text), context.Aborted);
            }
            if (!stream || info.Status == ContainerStatus.Exited)
            {
                hijacked.CloseWrite();
                return;
            }

            var attach = new PendingAttach(framer, hijacked, stdin && info.OpenStdin, stdout, stderr, info.Tty, detachKeys);
            if (before is not null)
            {
                before.SetResult(attach);
                await attach.Completion.WaitAsync(context.Aborted);
            }
            else
            {
                await using var attachment = await container.AttachAsync((s, data) => attach.Send(s, data.ToArray()), attach.WantsInput, context.Aborted);
                attach.ConnectInput(attachment.StandardInput);
                await Task.WhenAny(attachment.ExitedOrDetached, attach.Completion).WaitAsync(context.Aborted);
                attach.Complete();
                await attach.Completion.WaitAsync(context.Aborted);
            }
            hijacked.CloseWrite();
        }
        finally
        {
            before?.TrySetResult(null);
        }
    }

    private static async Task StatArchiveAsync(ApiContext context)
    {
        var stat = await StatAsync(context);
        context.Response.Headers["X-Docker-Container-Path-Stat"] = stat;
        await context.NoContentAsync(200);
    }

    private static async Task GetArchiveAsync(ApiContext context)
    {
        string path = context.Query("path") is { Length: > 0 } p ? p : throw new DockerApiException(400, "path is required");
        context.Response.Headers["X-Docker-Container-Path-Stat"] = await StatAsync(context);
        await using var tar = await Get(context).CopyFromAsync(path, context.Aborted);
        var output = await context.Response.StartStreamAsync(200, "application/x-tar");
        await tar.CopyToAsync(output, 1 << 16, context.Aborted);
    }

    // X-Docker-Container-Path-Stat: base64 of {name, size, mode (Go's os.FileMode), mtime, linkTarget}
    private static async Task<string> StatAsync(ApiContext context)
    {
        if (FindReaper(context) is not null) throw new NotSupportedException("the reaper has no files");
        string path = context.Query("path") is { Length: > 0 } p ? p : throw new DockerApiException(400, "path is required");
        var stat = await Get(context).StatPathAsync(path, context.Aborted);
        var json = new JsonObject
        {
            ["name"] = stat.Name,
            ["size"] = stat.Size,
            ["mode"] = GoFileMode(stat.Mode),
            ["mtime"] = stat.Modified.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["linkTarget"] = stat.LinkTarget ?? "",
        };
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToJsonString(Json.Output)));
    }

    internal static uint GoFileMode(int unix)
    {
        uint mode = (uint)(unix & 0x1FF);
        mode |= (unix & 0xF000) switch
        {
            0x4000 => 1u << 31, // ModeDir
            0xA000 => 1u << 27, // ModeSymlink
            0x6000 => 1u << 26, // ModeDevice
            0x2000 => (1u << 26) | (1u << 21), // ModeDevice | ModeCharDevice
            0x1000 => 1u << 25, // ModeNamedPipe
            0xC000 => 1u << 24, // ModeSocket
            _ => 0u,
        };
        if ((unix & 0x800) != 0) mode |= 1u << 23; // ModeSetuid
        if ((unix & 0x400) != 0) mode |= 1u << 22; // ModeSetgid
        if ((unix & 0x200) != 0) mode |= 1u << 20; // ModeSticky
        return mode;
    }

    private static async Task PutArchiveAsync(ApiContext context)
    {
        if (FindReaper(context) is not null) throw new NotSupportedException("the reaper has no files");
        string path = context.Query("path") is { Length: > 0 } p ? p : throw new DockerApiException(400, "path is required");
        await Get(context).CopyToAsync(path, context.Request.Body, CancellationToken.None);
        await context.NoContentAsync(200);
    }

    private static async Task StatsAsync(ApiContext context)
    {
        if (FindReaper(context) is not null) throw new NotSupportedException("the reaper has no statistics");
        var container = Get(context);
        bool stream = context.QueryBool("stream", fallback: true) && !context.QueryBool("one-shot");
        var output = await context.Response.StartStreamAsync(200, "application/json");
        context.Http.MonitorDisconnect();
        do
        {
            var info = container.Info;
            await output.WriteAsync(Encoding.UTF8.GetBytes(Stats(info).ToJsonString(Json.Output) + "\n"), context.Aborted);
            if (!stream || info.Status != ContainerStatus.Running) break;
            await Task.Delay(1000, context.Aborted);
        }
        while (true);
    }

    // What is known without the guest's cgroups: the machine's limits
    private static JsonObject Stats(ContainerInfo info)
    {
        static JsonObject Cpu(ContainerInfo info) => new()
        {
            ["cpu_usage"] = new JsonObject { ["total_usage"] = 0, ["usage_in_kernelmode"] = 0, ["usage_in_usermode"] = 0 },
            ["system_cpu_usage"] = 0,
            ["online_cpus"] = info.Cpus,
            ["throttling_data"] = new JsonObject { ["periods"] = 0, ["throttled_periods"] = 0, ["throttled_time"] = 0 },
        };
        return new JsonObject
        {
            ["read"] = DockerShapes.Time(DateTimeOffset.UtcNow),
            ["preread"] = DockerShapes.Time(null),
            ["pids_stats"] = new JsonObject(),
            ["blkio_stats"] = new JsonObject(),
            ["num_procs"] = 0,
            ["storage_stats"] = new JsonObject(),
            ["cpu_stats"] = Cpu(info),
            ["precpu_stats"] = Cpu(info),
            ["memory_stats"] = new JsonObject { ["usage"] = 0, ["limit"] = (long)info.MemoryMiB * 1024 * 1024 },
            ["name"] = "/" + info.Name,
            ["id"] = info.Id,
            ["networks"] = new JsonObject { ["eth0"] = new JsonObject { ["rx_bytes"] = 0, ["rx_packets"] = 0, ["tx_bytes"] = 0, ["tx_packets"] = 0 } },
        };
    }

    private static async Task TopAsync(ApiContext context)
    {
        var container = Get(context);
        if (container.Info.Status != ContainerStatus.Running) throw new DockerApiException(409, $"Container {container.Id} is not running");
        // The agent's busybox is in every container's /dev/.kw
        var result = await container.ExecAsync(["/dev/.kw/busybox", "ps", "-o", "pid,user,time,args"], new ContainerExecOptions { User = "0:0" }, context.Aborted);
        string[] lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var processes = new JsonArray();
        foreach (string line in lines.Skip(1))
        {
            string[] fields = line.Trim().Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 4 && !fields[3].StartsWith("/dev/.kw/busybox ps", StringComparison.Ordinal)) processes.Add(DockerShapes.Strings(fields));
        }
        await context.JsonAsync(new JsonObject { ["Titles"] = new JsonArray("PID", "USER", "TIME", "COMMAND"), ["Processes"] = processes });
    }

    private static async Task PruneAsync(ApiContext context)
    {
        var filters = context.Filters().Only("label", "label!", "until");
        long? until = SystemEndpoints.ParseNanos(filters.Get("until").FirstOrDefault());
        var deleted = new JsonArray();
        foreach (var c in context.Engine.Containers.List(all: true).Where(c => c.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)))
        {
            if (!filters.MatchesLabels(c.Labels)) continue;
            if (until is { } end && Nanos(c.Created) > end) continue;
            await context.Engine.Containers.RemoveAsync(c.Id, cancellationToken: CancellationToken.None);
            context.State.Events.Publish("container", "destroy", c.Id, EventHub.ContainerAttributes(c));
            deleted.Add(c.Id);
        }
        foreach (var reaper in context.State.Reapers.List().Where(r => r.Status == ContainerStatus.Exited && filters.MatchesLabels(r.Labels)))
        {
            context.State.Reapers.Remove(reaper);
            deleted.Add(reaper.Id);
        }
        await context.JsonAsync(new JsonObject { ["ContainersDeleted"] = deleted.Count > 0 ? deleted : null, ["SpaceReclaimed"] = 0 });
    }
}

/// <summary>
/// A client attached to a container's streams: what it is sent, and its input to the container. With a terminal, the
/// end of the client's input, or the detach keys in it, end the attachment (as Docker does: a terminal has no end of
/// input to pass on); without one, the end of its input closes the container's.
/// </summary>
internal sealed class PendingAttach(StreamFramer framer, HijackedStream connection, bool wantsInput, bool stdout, bool stderr, bool tty = false, byte[]? detachKeys = null)
{
    private readonly Channel<(ContainerStream Stream, byte[] Data)> _output = Channel.CreateUnbounded<(ContainerStream, byte[])>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _writer;

    public bool WantsInput => wantsInput;

    /// <summary>Done once the output is written after the container's end (or the client went away).</summary>
    public Task Completion
    {
        get
        {
            EnsureWriter();
            return _completion.Task;
        }
    }

    public void Send(ContainerStream stream, byte[] data)
    {
        if (stream == ContainerStream.StandardError ? stderr : stdout) _output.Writer.TryWrite((stream, data));
        EnsureWriter();
    }

    public void Complete()
    {
        _output.Writer.TryComplete();
        EnsureWriter();
    }

    /// <summary>Copies what the client sends into the container's standard input (closed at the client's end, or the attachment ended for a terminal).</summary>
    public void ConnectInput(Stream? input)
    {
        if (!wantsInput || input is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (tty) await DetachKeys.CopyAsync(connection, input, detachKeys ?? DetachKeys.Parse(null));
                else await connection.CopyToAsync(input);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
            }
            finally
            {
                if (tty) Complete();
                else
                {
                    try { await input.DisposeAsync(); }
                    catch (Exception) { }
                }
            }
        });
    }

    private void EnsureWriter()
    {
        lock (_output)
        {
            _writer ??= Task.Run(async () =>
            {
                try
                {
                    await foreach (var (stream, data) in _output.Reader.ReadAllAsync())
                        await framer.WriteAsync(stream == ContainerStream.StandardError ? StreamFramer.Stderr : StreamFramer.Stdout, data);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                }
                _completion.TrySetResult();
            });
        }
    }
}
