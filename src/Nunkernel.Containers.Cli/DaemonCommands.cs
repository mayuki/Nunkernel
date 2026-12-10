using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;

namespace Nunkernel.Containers.Cli;

/// <summary><c>daemon</c>: the Docker Engine API on the store, and <c>context</c>: how Docker clients reach it.</summary>
internal static class DaemonCommands
{
    public static Command Daemon()
    {
        var socket = new Option<string?>("--socket", "-H")
        {
            Description = "The Unix socket to listen on (default: run/docker.sock in the store; \"\" for none) or, on Windows, the pipe name (default: nunkernel_engine)",
        };
        var tcp = new Option<string?>("--tcp")
        {
            Description = "Also listen on TCP, plain HTTP without authentication: PORT (on 127.0.0.1) or ADDRESS:PORT",
        };
        var debug = new Option<bool>("--debug", "-D") { Description = "Print the server's own messages (failed requests, the reaper)" };
        var warm = new Option<int>("--warm-helpers")
        {
            Description = "How many helper processes to keep ready, with the kernel loaded, for the next containers (0: start one for each container)",
            DefaultValueFactory = _ => 1,
        };
        warm.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<int>() is < 0 or > 16) result.AddError("--warm-helpers must be from 0 to 16");
        });
        var command = new Command("daemon", "Serve the Docker Engine API (for the docker CLI, Testcontainers and Aspire) in the foreground")
        {
            socket, tcp, debug, warm,
        };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            string? given = parse.GetValue(socket);
            var options = new DockerApiOptions
            {
                UnixSocketPath = OperatingSystem.IsWindows() ? "" : given,
                NamedPipeName = OperatingSystem.IsWindows() ? given : null,
                TcpEndPoint = parse.GetValue(tcp) is { } endpoint ? ParseEndPoint(endpoint) : null,
                Log = parse.GetValue(debug) ? message => Console.Error.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {message}") : null,
            };
            await using var server = await DockerApiServer.StartAsync(engine, options, cancellationToken);
            Console.WriteLine($"Serving the Docker Engine API {DockerApiServer.ApiVersion} for {engine.StoreDirectory}");
            foreach (string listening in server.Endpoints) Console.WriteLine($"  DOCKER_HOST={listening}");
            if (server.Endpoints.Count > 0)
                Console.WriteLine(OperatingSystem.IsWindows()
                    ? $"Use it with: $env:DOCKER_HOST = \"{server.Endpoints[0]}\""
                    : $"Use it with: export DOCKER_HOST={server.Endpoints[0]}");
            Console.WriteLine("Containers go on after the daemon ends (Ctrl+C to end it).");
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            return 0;
        }, cancellationToken, parse.GetValue(warm)));
        return command;
    }

    public static Command Context()
    {
        var command = new Command("context", "Print how Docker clients reach the daemon of this store (DOCKER_HOST, or a docker context)");
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            string host = OperatingSystem.IsWindows()
                ? "npipe:////./pipe/nunkernel_engine"
                : "unix://" + Path.Combine(engine.StoreDirectory, "run", "docker.sock");
            Console.WriteLine($"DOCKER_HOST={host}");
            Console.WriteLine();
            Console.WriteLine("Start the daemon (nunc daemon), then either set DOCKER_HOST as above, or make a docker context:");
            Console.WriteLine($"  docker context create nunkernel --docker host={host}");
            Console.WriteLine("  docker context use nunkernel");
            Console.WriteLine("Testcontainers reads DOCKER_HOST too; the daemon serves its Ryuk (resource reaper) itself.");
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command System() => new Command("system", "The engine: information, disk use, clean-up")
    {
        Info(), DiskUsage(), Prune(),
    };

    public static Command Info(string name = "info")
    {
        var command = new Command(name, "Show what the engine has and where it keeps it");
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var containers = engine.Containers.List(all: true);
            Console.WriteLine($"Store: {engine.StoreDirectory}");
            Console.WriteLine($"Containers: {containers.Count}");
            Console.WriteLine($" Running: {containers.Count(c => c.Status == ContainerStatus.Running)}");
            Console.WriteLine($" Stopped: {containers.Count(c => c.Status is not (ContainerStatus.Running or ContainerStatus.Restarting))}");
            Console.WriteLine($"Images: {engine.Images.List().Count}");
            Console.WriteLine($"Volumes: {engine.Volumes.List().Count}");
            Console.WriteLine($"Platform: linux/arm64, each container in a Linux machine of its own");
            Console.WriteLine($"Host: {RuntimeInformation.OSDescription}, {Environment.ProcessorCount} CPUs, .NET {Environment.Version}");
            string socket = Path.Combine(engine.StoreDirectory, "run", "docker.sock");
            Console.WriteLine(OperatingSystem.IsWindows() || !File.Exists(socket)
                ? "Daemon: not running for this store (nunc daemon)"
                : $"Daemon socket: unix://{socket}");
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command DiskUsage()
    {
        var verbose = new Option<bool>("--verbose", "-v") { Description = "Show each image, container and volume" };
        var command = new Command("df", "Show the disk the engine uses") { verbose };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var containers = engine.Containers.List(all: true);
            var images = engine.Images.List();
            var volumes = engine.Volumes.List();
            var usedImages = images.Where(i => containers.Any(c => c.ImageId == i.Id)).ToList();
            long imageSize = images.Sum(i => i.Size), imageReclaimable = imageSize - usedImages.Sum(i => i.Size);
            var usedVolumes = volumes.Where(v => engine.Volumes.GetUsers(v.Name).Count > 0).ToList();
            long volumeSize = volumes.Sum(v => v.Size ?? 0), volumeReclaimable = volumeSize - usedVolumes.Sum(v => v.Size ?? 0);
            static string Part(long part, long total) => $"{Output.Size(part)} ({(total > 0 ? part * 100 / total : 0)}%)";
            Output.Table(Console.Out, ["TYPE", "TOTAL", "ACTIVE", "SIZE", "RECLAIMABLE"],
            [
                ["Images", images.Count.ToString(CultureInfo.InvariantCulture), usedImages.Count.ToString(CultureInfo.InvariantCulture), Output.Size(imageSize), Part(imageReclaimable, imageSize)],
                ["Containers", containers.Count.ToString(CultureInfo.InvariantCulture), containers.Count(c => c.Status == ContainerStatus.Running).ToString(CultureInfo.InvariantCulture), "N/A", "N/A"],
                ["Local Volumes", volumes.Count.ToString(CultureInfo.InvariantCulture), usedVolumes.Count.ToString(CultureInfo.InvariantCulture), Output.Size(volumeSize), Part(volumeReclaimable, volumeSize)],
                ["Build Cache", "0", "0", "0B", "0B"],
            ]);
            if (parse.GetValue(verbose))
            {
                Console.WriteLine();
                Console.WriteLine("Images space usage:");
                Console.WriteLine();
                Output.Table(Console.Out, ["REPOSITORY:TAG", "IMAGE ID", "SIZE", "CONTAINERS"],
                    images.Select(i => (IReadOnlyList<string>)[i.RepoTags.FirstOrDefault() is { } tag ? DockerShapes.Familiar(tag) : "<none>", i.Id[7..19], Output.Size(i.Size), containers.Count(c => c.ImageId == i.Id).ToString(CultureInfo.InvariantCulture)]));
                Console.WriteLine();
                Console.WriteLine("Local Volumes space usage:");
                Console.WriteLine();
                Output.Table(Console.Out, ["VOLUME NAME", "LINKS", "SIZE"],
                    volumes.Select(v => (IReadOnlyList<string>)[v.Name, engine.Volumes.GetUsers(v.Name).Count.ToString(CultureInfo.InvariantCulture), Output.Size(v.Size ?? 0)]));
            }
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command Prune()
    {
        var all = new Option<bool>("--all", "-a") { Description = "Remove every image no container uses, not only dangling ones" };
        var volumes = new Option<bool>("--volumes") { Description = "Remove anonymous volumes no container uses too" };
        var force = new Option<bool>("--force", "-f") { Description = "Do not ask" };
        var command = new Command("prune", "Remove stopped containers, unused images (dangling ones, or with -a all) and with --volumes unused anonymous volumes") { all, volumes, force };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            bool withVolumes = parse.GetValue(volumes), allImages = parse.GetValue(all);
            if (!parse.GetValue(force) && !Cli.Confirm($"""
                WARNING! This will remove:
                  - all stopped containers
                {(withVolumes ? "  - all anonymous volumes not used by at least one container\n" : "")}  - all {(allImages ? "images without at least one container associated to them" : "dangling images")}
                """)) return 0;
            var removedContainers = new List<string>();
            foreach (var c in engine.Containers.List(all: true).Where(c => c.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)))
            {
                try
                {
                    await engine.Containers.RemoveAsync(c.Id, cancellationToken: cancellationToken);
                    removedContainers.Add(c.Id);
                }
                catch (Exception e) when (e is ContainerConflictException or ContainerNotFoundException) { }
            }
            long reclaimed = 0;
            if (removedContainers.Count > 0)
            {
                Console.WriteLine("Deleted Containers:");
                foreach (string id in removedContainers) Console.WriteLine(id);
                Console.WriteLine();
            }
            if (withVolumes)
            {
                var (removed, bytes) = await engine.Volumes.PruneAsync(cancellationToken: cancellationToken);
                reclaimed += bytes;
                if (removed.Count > 0)
                {
                    Console.WriteLine("Deleted Volumes:");
                    foreach (string name in removed) Console.WriteLine(name);
                    Console.WriteLine();
                }
            }
            var images = await engine.Images.PruneAsync(allImages, cancellationToken);
            reclaimed += images.SpaceReclaimed;
            if (images.Deleted.Count > 0)
            {
                Console.WriteLine("Deleted Images:");
                foreach (var deleted in images.Deleted) Console.WriteLine(deleted.Untagged is { } tag ? $"untagged: {tag}" : $"deleted: {deleted.Deleted}");
                Console.WriteLine();
            }
            Console.WriteLine($"Total reclaimed space: {Output.Size(reclaimed)}");
            return 0;
        }, cancellationToken));
        return command;
    }

    // PORT, ADDRESS:PORT, [IPv6]:PORT
    private static IPEndPoint ParseEndPoint(string text)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port)) return new IPEndPoint(IPAddress.Loopback, port);
        if (IPEndPoint.TryParse(text, out var endpoint) && endpoint.Port != 0) return endpoint;
        throw new FormatException($"invalid --tcp {text}: PORT or ADDRESS:PORT");
    }
}
