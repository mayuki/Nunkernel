using System.Text.Json.Nodes;

namespace Nunkernel.Containers.DockerApi;

/// <summary><c>/volumes/...</c>: the engine's volumes (each a disk of its own, driver <c>local</c>).</summary>
internal static class VolumeEndpoints
{
    public static void Map(Router router)
    {
        router.Map("GET", "/volumes", ListAsync);
        router.Map("POST", "/volumes/create", CreateAsync);
        router.Map("POST", "/volumes/prune", PruneAsync);
        router.Map("GET", "/volumes/{name}", c => c.JsonAsync(DockerShapes.VolumeInspect(c.Engine.Volumes.Get(c.Route("name")))));
        router.Map("DELETE", "/volumes/{name}", RemoveAsync);
        router.Map("PUT", "/volumes/{name}", c => throw new NotSupportedException("updating volumes is for cluster volumes"));
    }

    private static Task ListAsync(ApiContext context)
    {
        var filters = context.Filters().Only("name", "label", "label!", "dangling", "driver");
        var volumes = new JsonArray();
        foreach (var volume in context.Engine.Volumes.List())
        {
            if (!filters.Accepts("name", n => volume.Name.Contains(n, StringComparison.Ordinal))) continue;
            if (!filters.MatchesLabels(volume.Labels)) continue;
            if (!filters.Accepts("driver", d => d == "local")) continue;
            if (!filters.Accepts("dangling", d => (d is "true" or "1") == (context.Engine.Volumes.GetUsers(volume.Name).Count == 0))) continue;
            volumes.Add(DockerShapes.VolumeInspect(volume));
        }
        return context.JsonAsync(new JsonObject { ["Volumes"] = volumes, ["Warnings"] = new JsonArray() });
    }

    private static async Task CreateAsync(ApiContext context)
    {
        var body = await context.ReadJsonAsync();
        if (Json.Str(body, "Driver") is { Length: > 0 } driver && driver != "local")
            throw new NotSupportedException($"volume driver {driver} is not supported (only local)");
        if (Json.Obj(body, "DriverOpts") is { Count: > 0 })
            throw new NotSupportedException("volume driver options are not supported (each volume is a disk of its own)");
        string? name = Json.Str(body, "Name") is { Length: > 0 } n ? n : null;
        bool existed = name is not null && context.Engine.Volumes.Find(name) is not null;
        var volume = await context.Engine.Volumes.CreateAsync(name, Json.StringMap(body, "Labels"), CancellationToken.None);
        if (!existed) context.State.Events.Publish("volume", "create", volume.Name, new Dictionary<string, string> { ["driver"] = "local" });
        await context.JsonAsync(DockerShapes.VolumeInspect(volume), 201);
    }

    private static async Task RemoveAsync(ApiContext context)
    {
        string name = context.Route("name");
        // Docker refuses a volume in use even with force; force only makes a missing volume no error
        if (context.QueryBool("force") && context.Engine.Volumes.Find(name) is null)
        {
            await context.NoContentAsync();
            return;
        }
        var volume = context.Engine.Volumes.Get(name);
        await context.Engine.Volumes.RemoveAsync(volume.Name, CancellationToken.None);
        context.State.Events.Publish("volume", "destroy", volume.Name, new Dictionary<string, string> { ["driver"] = "local" });
        await context.NoContentAsync();
    }

    private static async Task PruneAsync(ApiContext context)
    {
        var filters = context.Filters().Only("label", "label!", "all");
        bool all = filters.Get("all").Any(a => a is "true" or "1");
        var (removed, reclaimed) = await context.Engine.Volumes.PruneAsync(all, v => filters.MatchesLabels(v.Labels), CancellationToken.None);
        foreach (string name in removed) context.State.Events.Publish("volume", "destroy", name, new Dictionary<string, string> { ["driver"] = "local" });
        await context.JsonAsync(new JsonObject { ["VolumesDeleted"] = removed.Count > 0 ? DockerShapes.Strings(removed) : null, ["SpaceReclaimed"] = reclaimed });
    }
}
