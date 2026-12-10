using System.Text.Json.Nodes;

namespace Nunkernel.Containers.DockerApi;

/// <summary>
/// <c>/networks/...</c>: for now only <c>bridge</c>, which stands for each machine's own NAT (containers reach the
/// host and the internet, and each other through published ports on the host). User networks come later.
/// </summary>
internal static class NetworkEndpoints
{
    public static void Map(Router router)
    {
        router.Map("GET", "/networks", ListAsync);
        router.Map("GET", "/networks/{id}", InspectAsync);
        router.Map("POST", "/networks/create", c => throw new NotSupportedException("user networks are not supported yet (containers reach each other through published ports on the host)"));
        router.Map("POST", "/networks/{id}/connect", c => throw new NotSupportedException("user networks are not supported yet"));
        router.Map("POST", "/networks/{id}/disconnect", c => throw new NotSupportedException("user networks are not supported yet"));
        router.Map("POST", "/networks/prune", c => c.JsonAsync(new JsonObject { ["NetworksDeleted"] = null }));
        router.Map("DELETE", "/networks/{id}", DeleteAsync);
    }

    private static bool IsBridge(string id) => id is "bridge" || id.Length >= 3 && DockerShapes.BridgeNetworkId.StartsWith(id, StringComparison.Ordinal);

    private static Task ListAsync(ApiContext context)
    {
        var filters = context.Filters().Only("name", "id", "driver", "type", "scope", "label", "label!", "dangling");
        bool matches = filters.Accepts("name", n => "bridge".Contains(n, StringComparison.Ordinal))
            && filters.Accepts("id", id => DockerShapes.BridgeNetworkId.StartsWith(id, StringComparison.Ordinal))
            && filters.Accepts("driver", d => d == "bridge")
            && filters.Accepts("type", t => t == "builtin")
            && filters.Accepts("scope", s => s == "local")
            && filters.MatchesLabels(new Dictionary<string, string>())
            && !filters.Has("dangling");
        return context.JsonAsync(matches ? new JsonArray(Bridge(context, withContainers: false)) : new JsonArray());
    }

    private static Task InspectAsync(ApiContext context)
    {
        string id = context.Route("id");
        if (!IsBridge(id)) throw new DockerApiException(404, $"network {id} not found");
        return context.JsonAsync(Bridge(context, withContainers: true));
    }

    private static Task DeleteAsync(ApiContext context)
    {
        string id = context.Route("id");
        if (IsBridge(id)) throw new DockerApiException(403, "bridge is a pre-defined network and cannot be removed");
        throw new DockerApiException(404, $"network {id} not found");
    }

    private static JsonObject Bridge(ApiContext context, bool withContainers)
    {
        var containers = new JsonObject();
        if (withContainers)
        {
            foreach (var c in context.Engine.Containers.List())
                containers[c.Id] = new JsonObject
                {
                    ["Name"] = c.Name,
                    ["EndpointID"] = "",
                    ["MacAddress"] = "",
                    ["IPv4Address"] = DockerShapes.Address + "/24",
                    ["IPv6Address"] = "",
                };
        }
        return new JsonObject
        {
            ["Name"] = "bridge",
            ["Id"] = DockerShapes.BridgeNetworkId,
            ["Created"] = DockerShapes.Time(DateTimeOffset.UnixEpoch),
            ["Scope"] = "local",
            ["Driver"] = "bridge",
            ["EnableIPv4"] = true,
            ["EnableIPv6"] = false,
            ["IPAM"] = new JsonObject
            {
                ["Driver"] = "default",
                ["Options"] = null,
                ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = "10.0.2.0/24", ["Gateway"] = DockerShapes.Gateway }),
            },
            ["Internal"] = false,
            ["Attachable"] = false,
            ["Ingress"] = false,
            ["ConfigFrom"] = new JsonObject { ["Network"] = "" },
            ["ConfigOnly"] = false,
            ["Containers"] = containers,
            ["Options"] = new JsonObject { ["com.docker.network.bridge.default_bridge"] = "true", ["com.docker.network.bridge.name"] = "nunkernel0" },
            ["Labels"] = new JsonObject(),
        };
    }
}
