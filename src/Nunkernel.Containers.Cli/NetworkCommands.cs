using System.CommandLine;
using System.Text.Json.Nodes;

namespace Nunkernel.Containers.Cli;

/// <summary><c>nunc network ...</c>: networks, on which containers find each other by name and alias.</summary>
internal static class NetworkCommands
{
    public static Command Network() => new("network", "Manage networks (names and aliases that containers reach each other by)")
    {
        Create(), List(), Inspect("inspect"), Connect(), Disconnect(), Remove(), Prune(),
    };

    private static Command Create()
    {
        var name = new Argument<string>("NETWORK");
        var driver = new Option<string?>("--driver", "-d") { Description = "Only bridge" };
        var subnet = new Option<string?>("--subnet") { Description = "The subnet, in CIDR notation (default: the next free 172.18-31.0.0/16)" };
        var gateway = new Option<string?>("--gateway") { Description = "The gateway (the host, as the containers reach it; default: the subnet's first address)" };
        var @internal = new Option<bool>("--internal") { Description = "No access to the outside (the containers and the host only)" };
        var attachable = new Option<bool>("--attachable") { Description = "Accepted (every network is)" };
        var label = new Option<string[]>("--label") { Description = "Set a label (K=V)" };
        var opt = new Option<string[]>("--opt", "-o") { Description = "Driver options (K=V; kept, not used)" };
        var command = new Command("create", "Create a network") { name, driver, subnet, gateway, @internal, attachable, label, opt };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            if (parse.GetValue(driver) is { } d && d != "bridge") throw new NotSupportedException($"--driver {d}: only bridge networks");
            var network = await engine.Networks.CreateAsync(parse.GetValue(name)!, new NetworkCreateOptions
            {
                Subnet = parse.GetValue(subnet),
                Gateway = parse.GetValue(gateway),
                Internal = parse.GetValue(@internal),
                Attachable = parse.GetValue(attachable),
                Labels = Pairs(parse.GetValue(label)),
                Options = Pairs(parse.GetValue(opt)),
            }, cancellationToken);
            Console.WriteLine(network.Id);
            return 0;
        }, cancellationToken));
        return command;
    }

    private static Dictionary<string, string> Pairs(string[]? values)
    {
        var result = new Dictionary<string, string>();
        foreach (string value in values ?? [])
        {
            int eq = value.IndexOf('=');
            result[eq < 0 ? value : value[..eq]] = eq < 0 ? "" : value[(eq + 1)..];
        }
        return result;
    }

    private static Command List()
    {
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Print only IDs" };
        var filter = new Option<string[]>("--filter", "-f") { Description = "name=, id=, driver=, type=custom|builtin, label=K[=V], dangling=true|false" };
        var format = new Option<string?>("--format") { Description = "A Go template ({{.ID}}, {{.Name}}, {{.Driver}}, {{.Scope}}, {{.Labels}}), or json" };
        var noTrunc = new Option<bool>("--no-trunc") { Description = "Print whole IDs" };
        var command = new Command("ls", "List networks") { quiet, filter, format, noTrunc };
        command.Aliases.Add("list");
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "name", "id", "driver", "type", "scope", "label", "dangling");
            var rows = new List<(string Id, string Name, string Driver, bool Builtin, IReadOnlyDictionary<string, string> Labels, bool Dangling, DateTimeOffset Created, bool Internal)>();
            foreach (var n in engine.Networks.List())
            {
                bool builtin = n.Name == NetworkService.BridgeName;
                rows.Add((n.Id, n.Name, n.Driver, builtin, n.Labels, !builtin && n.Endpoints.Count == 0, n.Created, n.Internal));
            }
            foreach (var (name, id, driver) in DockerShapes.PseudoNetworks)
                rows.Add((id, name, driver, true, new Dictionary<string, string>(), false, DateTimeOffset.UnixEpoch, false));
            IEnumerable<(string Id, string Name, string Driver, bool Builtin, IReadOnlyDictionary<string, string> Labels, bool Dangling, DateTimeOffset Created, bool Internal)> list = rows;
            if (filters.TryGet("name", out var names)) list = list.Where(r => names.Any(x => r.Name.Contains(x, StringComparison.Ordinal)));
            if (filters.TryGet("id", out var ids)) list = list.Where(r => ids.Any(x => r.Id.StartsWith(x, StringComparison.Ordinal)));
            if (filters.TryGet("driver", out var drivers)) list = list.Where(r => drivers.Contains(r.Driver));
            if (filters.TryGet("type", out var types)) list = list.Where(r => types.Contains(r.Builtin ? "builtin" : "custom"));
            if (filters.TryGet("scope", out var scopes)) list = list.Where(r => scopes.Contains("local"));
            if (filters.TryGet("label", out var labels)) list = list.Where(r => labels.All(l => Filters.MatchesLabel(r.Labels, l)));
            if (filters.TryGet("dangling", out var dangling)) list = list.Where(r => dangling.All(d => r.Dangling == d is "true" or "1"));
            var result = list.ToList();
            bool whole = parse.GetValue(noTrunc);
            string Id(string id) => whole ? id : id[..12];
            if (parse.GetValue(quiet))
            {
                foreach (var r in result) Console.WriteLine(Id(r.Id));
                return Task.FromResult(0);
            }
            if (parse.GetValue(format) is { } template)
            {
                foreach (var r in result)
                {
                    var row = new JsonObject
                    {
                        ["CreatedAt"] = r.Created.ToString("yyyy-MM-dd HH:mm:ss.fffffff zzz", System.Globalization.CultureInfo.InvariantCulture),
                        ["Driver"] = r.Driver,
                        ["ID"] = Id(r.Id),
                        ["IPv4"] = "true",
                        ["IPv6"] = "false",
                        ["Internal"] = r.Internal ? "true" : "false",
                        ["Labels"] = string.Join(',', r.Labels.Select(l => $"{l.Key}={l.Value}")),
                        ["Name"] = r.Name,
                        ["Scope"] = "local",
                    };
                    Console.WriteLine(template == "json" ? row.ToJsonString() : Output.Format(template, row));
                }
                return Task.FromResult(0);
            }
            Output.Table(Console.Out, ["NETWORK ID", "NAME", "DRIVER", "SCOPE"], result.Select(r => (IReadOnlyList<string>)[Id(r.Id), r.Name, r.Driver, "local"]));
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command Inspect(string name)
    {
        var names = new Argument<string[]>("NETWORK") { Arity = ArgumentArity.OneOrMore };
        var format = new Option<string?>("--format", "-f") { Description = "A Go template ({{.Name}}, {{.Id}}, {{json .IPAM}})" };
        var command = new Command(name, "Show networks' details as JSON") { names, format };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var found = new JsonArray();
            int status = 0;
            foreach (string item in parse.GetValue(names)!)
            {
                if (Find(engine, item) is { } network) found.Add(network);
                else
                {
                    Cli.Error($"network {item} not found");
                    status = 1;
                }
            }
            if (parse.GetValue(format) is { } template)
                foreach (var node in found) Console.WriteLine(Output.Format(template, node));
            else
                Console.WriteLine(Output.Json(found));
            return Task.FromResult(status);
        }, cancellationToken));
        return command;
    }

    /// <summary>A network as <c>docker network inspect</c> shows it, by name or ID (host and none too); null when none has it.</summary>
    public static JsonObject? Find(ContainerEngine engine, string nameOrId)
    {
        if (engine.Networks.Find(nameOrId) is { } network) return DockerShapes.NetworkInspect(network, engine, withContainers: true);
        foreach (var (name, id, driver) in DockerShapes.PseudoNetworks)
            if (name == nameOrId || nameOrId.Length >= 3 && id.StartsWith(nameOrId, StringComparison.Ordinal)) return DockerShapes.PseudoNetwork(name, id, driver);
        return null;
    }

    private static Command Connect()
    {
        var network = new Argument<string>("NETWORK");
        var container = new Argument<string>("CONTAINER");
        var alias = new Option<string[]>("--alias") { Description = "A name the container is found by on the network" };
        var ip = new Option<string?>("--ip") { Description = "Its address on the network (default: the next free one)" };
        var command = new Command("connect", "Connect a container to a network") { network, container, alias, ip };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var target = engine.Containers.Get(parse.GetValue(container)!);
            if (target.Info.NetworkMode == "none")
                throw new ContainerConflictException("container cannot be connected to multiple networks with one of the networks in private (none) mode");
            await engine.Networks.ConnectAsync(parse.GetValue(network)!, target.Id, parse.GetValue(alias), parse.GetValue(ip), cancellationToken);
            return 0;
        }, cancellationToken));
        return command;
    }

    private static Command Disconnect()
    {
        var network = new Argument<string>("NETWORK");
        var container = new Argument<string>("CONTAINER");
        var force = new Option<bool>("--force", "-f") { Description = "No error for a container that is gone" };
        var command = new Command("disconnect", "Disconnect a container from a network") { network, container, force };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            if (engine.Containers.Find(parse.GetValue(container)!) is not { } target)
            {
                if (parse.GetValue(force)) return 0;
                throw new ContainerNotFoundException(parse.GetValue(container)!);
            }
            await engine.Networks.DisconnectAsync(parse.GetValue(network)!, target.Id, cancellationToken);
            return 0;
        }, cancellationToken));
        return command;
    }

    private static Command Remove()
    {
        var names = new Argument<string[]>("NETWORK") { Arity = ArgumentArity.OneOrMore };
        var force = new Option<bool>("--force", "-f") { Description = "No error for a network that is not there" };
        var command = new Command("rm", "Remove networks (not one a running container is on)") { names, force };
        command.Aliases.Add("remove");
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            int status = 0;
            foreach (string name in parse.GetValue(names)!)
            {
                try
                {
                    if (DockerShapes.PseudoNetworks.Any(p => p.Name == name)) throw new NetworkForbiddenException($"{name} is a pre-defined network and cannot be removed");
                    await engine.Networks.RemoveAsync(name, cancellationToken);
                    Console.WriteLine(name);
                }
                catch (NetworkNotFoundException) when (parse.GetValue(force)) { }
                catch (Exception e) when (e is NetworkNotFoundException or NetworkInUseException or NetworkForbiddenException)
                {
                    Cli.Error(e.Message);
                    status = 1;
                }
            }
            return status;
        }, cancellationToken));
        return command;
    }

    private static Command Prune()
    {
        var force = new Option<bool>("--force", "-f") { Description = "Do not ask" };
        var filter = new Option<string[]>("--filter") { Description = "label=K[=V], until=TIME|DURATION" };
        var command = new Command("prune", "Remove the networks no container is on") { force, filter };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "label", "until");
            if (!parse.GetValue(force) && !Cli.Confirm("WARNING! This will remove all custom networks not used by at least one container."))
                return 0;
            filters.TryGet("label", out var labels);
            DateTimeOffset? until = filters.TryGet("until", out var u) && u.Count > 0 ? DockerSpecs.ParseUntil(u[0]) : null;
            var removed = await engine.Networks.PruneAsync(n => labels.All(l => Filters.MatchesLabel(n.Labels, l)) && (until is null || n.Created < until), cancellationToken);
            if (removed.Count > 0)
            {
                Console.WriteLine("Deleted Networks:");
                foreach (string name in removed) Console.WriteLine(name);
            }
            return 0;
        }, cancellationToken));
        return command;
    }
}
