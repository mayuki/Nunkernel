using System.Text.Json.Nodes;

namespace Nunkernel.Containers.DockerApi;

/// <summary>
/// <c>/networks/...</c>: the engine's networks (driver <c>bridge</c>, the default <c>bridge</c> among them), and
/// Docker's <c>host</c> and <c>none</c>, which are listed and inspected but are not networks of the store.
/// </summary>
internal static class NetworkEndpoints
{
    public static void Map(Router router)
    {
        router.Map("GET", "/networks", ListAsync);
        router.Map("POST", "/networks/create", CreateAsync);
        router.Map("POST", "/networks/prune", PruneAsync);
        router.Map("GET", "/networks/{id}", InspectAsync);
        router.Map("POST", "/networks/{id}/connect", ConnectAsync);
        router.Map("POST", "/networks/{id}/disconnect", DisconnectAsync);
        router.Map("DELETE", "/networks/{id}", DeleteAsync);
    }

    private static readonly (string Name, string Id, string Driver)[] Pseudo = DockerShapes.PseudoNetworks;

    private static (string Name, string Id, string Driver)? FindPseudo(string nameOrId)
        => Pseudo.FirstOrDefault(p => p.Name == nameOrId || nameOrId.Length >= 3 && p.Id.StartsWith(nameOrId, StringComparison.Ordinal)) is { Name: not null } p ? p : null;

    private static NetworkInfo Get(ApiContext context)
    {
        string id = context.Route("id");
        if (FindPseudo(id) is { } pseudo && context.Engine.Networks.Find(id) is null)
            throw new DockerApiException(403, $"operation is not permitted on predefined {pseudo.Name} network");
        return context.Engine.Networks.Get(id);
    }

    private static Task ListAsync(ApiContext context)
    {
        var filters = context.Filters().Only("name", "id", "driver", "type", "scope", "label", "label!", "dangling");
        var engine = context.Engine;
        var result = new JsonArray();
        foreach (var network in engine.Networks.List())
        {
            bool builtin = network.Name == NetworkService.BridgeName;
            if (!filters.Accepts("name", n => network.Name.Contains(n, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("id", id => network.Id.StartsWith(id, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("driver", d => d == network.Driver)) continue;
            if (!filters.Accepts("type", t => t == (builtin ? "builtin" : "custom"))) continue;
            if (!filters.Accepts("scope", s => s == "local")) continue;
            if (!filters.MatchesLabels(network.Labels)) continue;
            if (!filters.Accepts("dangling", d => (d is "true" or "1") == (!builtin && network.Endpoints.Count == 0))) continue;
            result.Add(DockerShapes.NetworkInspect(network, context.Engine, withContainers: false));
        }
        foreach (var (name, id, driver) in Pseudo)
        {
            if (!filters.Accepts("name", n => name.Contains(n, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("id", i => id.StartsWith(i, StringComparison.Ordinal))) continue;
            if (!filters.Accepts("driver", d => d == driver)) continue;
            if (!filters.Accepts("type", t => t == "builtin")) continue;
            if (!filters.Accepts("scope", s => s == "local")) continue;
            if (!filters.MatchesLabels(new Dictionary<string, string>())) continue;
            if (!filters.Accepts("dangling", d => d is not ("true" or "1"))) continue;
            result.Add(DockerShapes.PseudoNetwork(name, id, driver));
        }
        return context.JsonAsync(result);
    }

    private static Task InspectAsync(ApiContext context)
    {
        string id = context.Route("id");
        if (context.Engine.Networks.Find(id) is { } network) return context.JsonAsync(DockerShapes.NetworkInspect(network, context.Engine, withContainers: true));
        if (FindPseudo(id) is { } pseudo) return context.JsonAsync(DockerShapes.PseudoNetwork(pseudo.Name, pseudo.Id, pseudo.Driver));
        throw new DockerApiException(404, $"network {id} not found");
    }

    private static async Task CreateAsync(ApiContext context)
    {
        var body = await context.ReadJsonAsync();
        string name = Json.Str(body, "Name") is { Length: > 0 } n ? n : throw new FormatException("network name is required (Name)");
        if (Json.Str(body, "Driver") is { Length: > 0 } driver && driver != "bridge")
            throw new NotSupportedException($"network driver {driver} is not supported (only bridge)");
        if (Json.Bool(body, "Ingress")) throw new NotSupportedException("ingress networks are for swarm");
        if (Json.Str(Json.Obj(body, "IPAM"), "Driver") is { Length: > 0 } ipam && ipam != "default")
            throw new NotSupportedException($"IPAM driver {ipam} is not supported (only default)");
        var configs = Json.Array(Json.Obj(body, "IPAM"), "Config")?.OfType<JsonObject>().ToList() ?? [];
        // One IPv4 pool: the first that is not IPv6
        var config = configs.FirstOrDefault(c => Json.Str(c, "Subnet") is not { } subnet || !subnet.Contains(':'));
        var network = await context.Engine.Networks.CreateAsync(name, new NetworkCreateOptions
        {
            Labels = Json.StringMap(body, "Labels"),
            Subnet = Json.Str(config, "Subnet") is { Length: > 0 } s ? s : null,
            Gateway = Json.Str(config, "Gateway") is { Length: > 0 } g ? g : null,
            Internal = Json.Bool(body, "Internal"),
            Attachable = Json.Bool(body, "Attachable"),
            Options = Json.StringMap(body, "Options"),
        }, CancellationToken.None);
        context.State.Events.Publish("network", "create", network.Id, new Dictionary<string, string> { ["name"] = network.Name, ["type"] = network.Driver });
        await context.JsonAsync(new JsonObject { ["Id"] = network.Id, ["Warning"] = "" }, 201);
    }

    private static async Task ConnectAsync(ApiContext context)
    {
        var network = Get(context);
        var body = await context.ReadJsonAsync();
        var container = context.Engine.Containers.Get(Json.Str(body, "Container") is { Length: > 0 } c ? c : throw new FormatException("no container given (Container)"));
        var info = container.Info;
        if (info.NetworkMode == "none")
            throw new DockerApiException(403, "container cannot be connected to multiple networks with one of the networks in private (none) mode");
        if (info.Networks.Any(n => n.NetworkId == network.Id))
            throw new DockerApiException(403, $"endpoint with name {info.Name} already exists in network {network.Name}");
        var endpoint = Json.Obj(body, "EndpointConfig");
        await context.Engine.Networks.ConnectAsync(network.Id, container.Id, Json.Strings(endpoint, "Aliases"),
            Json.Str(Json.Obj(endpoint, "IPAMConfig"), "IPv4Address") is { Length: > 0 } address ? address : null, CancellationToken.None);
        context.State.Events.Publish("network", "connect", network.Id, new Dictionary<string, string> { ["container"] = container.Id, ["name"] = network.Name, ["type"] = network.Driver });
        await context.NoContentAsync(200);
    }

    private static async Task DisconnectAsync(ApiContext context)
    {
        var network = Get(context);
        var body = await context.ReadJsonAsync();
        string nameOrId = Json.Str(body, "Container") is { Length: > 0 } c ? c : throw new FormatException("no container given (Container)");
        // Force: the container may be gone already
        if (context.Engine.Containers.Find(nameOrId) is not { } container)
        {
            if (!Json.Bool(body, "Force")) throw new ContainerNotFoundException(nameOrId);
            await context.NoContentAsync(200);
            return;
        }
        await context.Engine.Networks.DisconnectAsync(network.Id, container.Id, CancellationToken.None);
        context.State.Events.Publish("network", "disconnect", network.Id, new Dictionary<string, string> { ["container"] = container.Id, ["name"] = network.Name, ["type"] = network.Driver });
        await context.NoContentAsync(200);
    }

    private static async Task DeleteAsync(ApiContext context)
    {
        var network = Get(context);
        await context.Engine.Networks.RemoveAsync(network.Id, CancellationToken.None);
        context.State.Events.Publish("network", "destroy", network.Id, new Dictionary<string, string> { ["name"] = network.Name, ["type"] = network.Driver });
        await context.NoContentAsync();
    }

    private static async Task PruneAsync(ApiContext context)
    {
        var filters = context.Filters().Only("label", "label!", "until");
        DateTimeOffset? until = filters.Get("until").FirstOrDefault() is { } u ? DockerSpecs.ParseUntil(u) : null;
        var all = context.Engine.Networks.List().ToDictionary(n => n.Name);
        var removed = await context.Engine.Networks.PruneAsync(n => filters.MatchesLabels(n.Labels) && (until is null || n.Created < until), CancellationToken.None);
        foreach (string name in removed)
            context.State.Events.Publish("network", "destroy", all[name].Id, new Dictionary<string, string> { ["name"] = name, ["type"] = all[name].Driver });
        await context.JsonAsync(new JsonObject { ["NetworksDeleted"] = removed.Count > 0 ? DockerShapes.Strings(removed) : null });
    }
}
