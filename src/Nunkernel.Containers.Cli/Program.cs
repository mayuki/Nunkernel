using System.CommandLine;
using System.Reflection;
using System.Runtime.InteropServices;
using Nunkernel.Containers.Cli;

// nunc: Nunkernel's containers from the command line, with Docker's command names and flags. The commands are laid
// out here; what each does is built milestone by milestone (docs/containers.md, Milestones), and a command that is
// not built yet says so and exits with 1.
var root = new RootCommand("Run OCI (Docker) images on Nunkernel: linux/arm64 containers, each in a Linux machine of its own")
{
    Commands.Pull(), Commands.Images(), Commands.Rmi(), Commands.Image(),
    Commands.Run(), Commands.Create(), Commands.Start(), Commands.Stop(), Commands.Kill(), Commands.Restart(),
    Commands.Rm(), Commands.Ps(), Commands.Logs(), Commands.Exec(), Commands.Inspect(), Commands.Port(),
    Commands.Cp(), Commands.Top(), Commands.Wait(),
    Commands.Network(), Commands.Volume(), Commands.System(),
    Commands.Daemon(), Commands.Context(), Commands.Version(),
};
return await root.Parse(DockerArgs.SeparateContainerCommand(root, args)).InvokeAsync();

namespace Nunkernel.Containers.Cli
{
    internal static class Commands
    {
        // Milestones of docs/containers.md
        private const int Images_ = 1, Run_ = 2, Storage = 3, Daemon_ = 4, Networks = 5;

        public static Command Pull() => new Command("pull", "Pull an image (its linux/arm64 variant) from a registry")
        {
            ImageArgument(),
            new Option<bool>("--quiet", "-q") { Description = "Print only the image's digest" },
        }.NotYet(Images_);

        private static Argument<string> ImageArgument()
        {
            var argument = new Argument<string>("IMAGE") { Description = "The image, e.g. redis:7-alpine or ghcr.io/org/app:tag" };
            argument.Validators.Add(result =>
            {
                if (!ImageReference.TryParse(result.GetValueOrDefault<string>(), out _, out var error))
                    result.AddError(error);
            });
            return argument;
        }

        public static Command Images() => new Command("images", "List images")
        {
            new Argument<string?>("REPOSITORY") { Arity = ArgumentArity.ZeroOrOne },
            new Option<bool>("--quiet", "-q") { Description = "Print only image IDs" },
            new Option<bool>("--digests") { Description = "Show digests" },
        }.NotYet(Images_);

        public static Command Rmi() => new Command("rmi", "Remove images")
        {
            new Argument<string[]>("IMAGE") { Arity = ArgumentArity.OneOrMore },
            new Option<bool>("--force", "-f"),
        }.NotYet(Images_);

        public static Command Image() => new Command("image", "Manage images")
        {
            new Command("inspect", "Show an image's details") { new Argument<string[]>("IMAGE") { Arity = ArgumentArity.OneOrMore } }.NotYet(Images_),
            new Command("prune", "Remove unused images") { new Option<bool>("--all", "-a") }.NotYet(Images_),
        };

        public static Command Run() => new Command("run", "Create and start a container from an image (in the foreground unless -d)")
        {
            new Argument<string>("IMAGE"),
            new Argument<string[]>("COMMAND") { Arity = ArgumentArity.ZeroOrMore, Description = "The command and its arguments (everything after IMAGE)" },
        }.With(ContainerOptions.All(detachable: true)).NotYet(Run_);

        public static Command Create() => new Command("create", "Create a container (its machine boots and waits for start)")
        {
            new Argument<string>("IMAGE"),
            new Argument<string[]>("COMMAND") { Arity = ArgumentArity.ZeroOrMore },
        }.With(ContainerOptions.All(detachable: false)).NotYet(Run_);

        public static Command Start() => new Command("start", "Start containers")
        {
            new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore },
            new Option<bool>("--attach", "-a"),
        }.NotYet(Run_);

        public static Command Stop() => new Command("stop", "Stop containers: the stop signal, then SIGKILL after the timeout")
        {
            new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore },
            new Option<int?>("--timeout", "-t") { Description = "Seconds to wait before SIGKILL (default 10)" },
            new Option<string?>("--signal", "-s"),
        }.NotYet(Run_);

        public static Command Kill() => new Command("kill", "Send a signal to containers (default SIGKILL)")
        {
            new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore },
            new Option<string?>("--signal", "-s"),
        }.NotYet(Run_);

        public static Command Restart() => new Command("restart", "Restart containers")
        {
            new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore },
            new Option<int?>("--timeout", "-t"),
        }.NotYet(Run_);

        public static Command Rm() => new Command("rm", "Remove containers")
        {
            new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore },
            new Option<bool>("--force", "-f") { Description = "Kill a running container first" },
            new Option<bool>("--volumes", "-v") { Description = "Remove its anonymous volumes" },
        }.NotYet(Run_);

        public static Command Ps() => new Command("ps", "List containers")
        {
            new Option<bool>("--all", "-a"),
            new Option<bool>("--quiet", "-q"),
            new Option<string[]>("--filter", "-f") { Description = "label=K[=V], name=N, status=S, network=N" },
            new Option<bool>("--no-trunc"),
        }.NotYet(Run_);

        public static Command Logs() => new Command("logs", "Show a container's output")
        {
            new Argument<string>("CONTAINER"),
            new Option<bool>("--follow", "-f"),
            new Option<bool>("--timestamps", "-t"),
            new Option<string?>("--since"),
            new Option<string?>("--until"),
            new Option<string?>("--tail", "-n"),
        }.NotYet(Run_);

        public static Command Exec() => new Command("exec", "Run a command in a running container")
        {
            new Option<bool>("--interactive", "-i"),
            new Option<bool>("--tty", "-t"),
            new Option<bool>("--detach", "-d"),
            new Option<string[]>("--env", "-e"),
            new Option<string?>("--workdir", "-w"),
            new Option<string?>("--user", "-u"),
            new Argument<string>("CONTAINER"),
            new Argument<string[]>("COMMAND") { Arity = ArgumentArity.OneOrMore },
        }.NotYet(Run_);

        public static Command Inspect() => new Command("inspect", "Show containers', images', networks' or volumes' details as JSON")
        {
            new Argument<string[]>("NAME") { Arity = ArgumentArity.OneOrMore },
            new Option<string?>("--type"),
            new Option<string?>("--format", "-f"),
        }.NotYet(Run_);

        public static Command Port() => new Command("port", "List a container's published ports")
        {
            new Argument<string>("CONTAINER"),
            new Argument<string?>("PORT") { Arity = ArgumentArity.ZeroOrOne },
        }.NotYet(Run_);

        public static Command Cp() => new Command("cp", "Copy files between a container and the host (CONTAINER:PATH)")
        {
            new Argument<string>("SOURCE"),
            new Argument<string>("DESTINATION"),
        }.NotYet(Storage);

        public static Command Top() => new Command("top", "Show a container's processes") { new Argument<string>("CONTAINER") }.NotYet(Run_);

        public static Command Wait() => new Command("wait", "Wait for containers to stop and print their exit codes")
        {
            new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore },
        }.NotYet(Run_);

        public static Command Network() => new Command("network", "Manage networks (names and aliases that containers reach each other by)")
        {
            new Command("create") { new Argument<string>("NETWORK"), new Option<string?>("--subnet"), new Option<string[]>("--label") }.NotYet(Networks),
            new Command("ls") { new Option<bool>("--quiet", "-q"), new Option<string[]>("--filter", "-f") }.NotYet(Networks),
            new Command("inspect") { new Argument<string[]>("NETWORK") { Arity = ArgumentArity.OneOrMore } }.NotYet(Networks),
            new Command("connect") { new Argument<string>("NETWORK"), new Argument<string>("CONTAINER"), new Option<string[]>("--alias") }.NotYet(Networks),
            new Command("disconnect") { new Argument<string>("NETWORK"), new Argument<string>("CONTAINER"), new Option<bool>("--force", "-f") }.NotYet(Networks),
            new Command("rm") { new Argument<string[]>("NETWORK") { Arity = ArgumentArity.OneOrMore } }.NotYet(Networks),
            new Command("prune").NotYet(Networks),
        };

        public static Command Volume() => new Command("volume", "Manage volumes (ext4 disks attached to containers)")
        {
            new Command("create") { new Argument<string?>("VOLUME") { Arity = ArgumentArity.ZeroOrOne }, new Option<string[]>("--label") }.NotYet(Storage),
            new Command("ls") { new Option<bool>("--quiet", "-q"), new Option<string[]>("--filter", "-f") }.NotYet(Storage),
            new Command("inspect") { new Argument<string[]>("VOLUME") { Arity = ArgumentArity.OneOrMore } }.NotYet(Storage),
            new Command("rm") { new Argument<string[]>("VOLUME") { Arity = ArgumentArity.OneOrMore }, new Option<bool>("--force", "-f") }.NotYet(Storage),
            new Command("prune") { new Option<bool>("--all", "-a") }.NotYet(Storage),
        };

        public static Command System() => new Command("system", "The engine: information, disk use, clean-up")
        {
            new Command("info").NotYet(Daemon_),
            new Command("df").NotYet(Daemon_),
            new Command("prune") { new Option<bool>("--all", "-a"), new Option<bool>("--volumes") }.NotYet(Daemon_),
        };

        public static Command Daemon() => new Command("daemon", "Serve the Docker Engine API (for the docker CLI, Testcontainers and Aspire) in the foreground")
        {
            new Option<string?>("--socket") { Description = "The Unix socket (default: run/docker.sock in the store) or, on Windows, the pipe name" },
            new Option<int?>("--tcp") { Description = "Also listen on 127.0.0.1:PORT (plain HTTP)" },
        }.NotYet(Daemon_);

        public static Command Context() => new Command("context", "Create the docker context 'nunkernel' for the daemon and print the DOCKER_HOST setting").NotYet(Daemon_);

        public static Command Version()
        {
            var command = new Command("version", "Show the version");
            command.SetAction(_ =>
            {
                var version = typeof(Commands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
                Console.WriteLine($"nunc {version}");
                Console.WriteLine($" .NET {Environment.Version} on {RuntimeInformation.RuntimeIdentifier}");
                Console.WriteLine(" containers: linux/arm64 (each in a Linux machine of its own)");
                Console.WriteLine(" engine: not built yet (docs/containers.md)");
                return 0;
            });
            return command;
        }
    }

    /// <summary>The options of <c>run</c> and <c>create</c>, as Docker names them.</summary>
    internal static class ContainerOptions
    {
        public static IEnumerable<Option> All(bool detachable)
        {
            if (detachable)
            {
                yield return new Option<bool>("--detach", "-d") { Description = "Run in the background (needs the daemon)" };
                yield return new Option<bool>("--rm") { Description = "Remove the container when it exits" };
            }
            yield return new Option<string?>("--name") { Description = "The container's name" };
            yield return new Option<bool>("--interactive", "-i") { Description = "Keep stdin open" };
            yield return new Option<bool>("--tty", "-t") { Description = "Allocate a terminal" };
            yield return new Option<string[]>("--env", "-e") { Description = "Set an environment variable (K=V, or K to take the host's)" };
            yield return new Option<string[]>("--env-file") { Description = "Read environment variables from a file" };
            yield return new Option<string[]>("--publish", "-p") { Description = "Publish a port: [IP:][HOSTPORT:]PORT[/tcp]; no host port picks a free one" };
            yield return new Option<bool>("--publish-all", "-P") { Description = "Publish every exposed port on a free host port" };
            yield return new Option<string[]>("--volume", "-v") { Description = "Mount a volume or a host directory: SOURCE:TARGET[:ro]" };
            yield return new Option<string[]>("--mount") { Description = "type=bind|volume|tmpfs,source=...,target=...[,readonly]" };
            yield return new Option<string[]>("--tmpfs") { Description = "Mount a tmpfs: PATH[:OPTIONS]" };
            yield return new Option<string?>("--network") { Description = "Connect to a network" };
            yield return new Option<string[]>("--network-alias") { Description = "A name other containers on the network reach this one by" };
            yield return new Option<string?>("--hostname", "-h") { Description = "The container's hostname" };
            yield return new Option<string[]>("--add-host") { Description = "Add HOST:IP to /etc/hosts" };
            yield return new Option<string?>("--entrypoint") { Description = "Override the image's entrypoint" };
            yield return new Option<string?>("--workdir", "-w") { Description = "The working directory" };
            yield return new Option<string?>("--user", "-u") { Description = "USER[:GROUP] or UID[:GID]" };
            yield return new Option<string[]>("--label", "-l") { Description = "Set a label (K=V)" };
            yield return new Option<string?>("--memory", "-m") { Description = "The container's memory (its machine's), e.g. 512m or 2g (default 1g)" };
            yield return new Option<double?>("--cpus") { Description = "The container's CPUs (its machine's; whole numbers, at most 16)" };
            yield return new Option<string?>("--restart") { Description = "no, on-failure[:N], always, unless-stopped" };
            yield return new Option<string?>("--stop-signal") { Description = "The signal that stops the container" };
            yield return new Option<int?>("--stop-timeout") { Description = "Seconds between the stop signal and SIGKILL" };
            yield return new Option<string?>("--platform") { Description = "Only linux/arm64 runs (the guest is aarch64)" };
            yield return new Option<string?>("--pull") { Description = "missing (default), always, never" };
            yield return new Option<bool>("--cpu-native") { Description = "Run the guest's code on the host's own engine (x64; see docs/guest-cpu-engine.md)" };
        }
    }

    internal static class DockerArgs
    {
        // Commands whose arguments after the image (or container) belong to the container's command, as in Docker:
        // `nunc run alpine echo -e hi` runs `echo -e hi`, it does not set an environment variable
        private static readonly string[] s_commandTaking = ["run", "create", "exec"];

        /// <summary>
        /// Inserts "--" after the first positional argument of <c>run</c>, <c>create</c> and <c>exec</c>, so that the
        /// parser leaves the container's command to the COMMAND argument.
        /// </summary>
        public static string[] SeparateContainerCommand(RootCommand root, string[] args)
        {
            if (args.Length == 0 || !s_commandTaking.Contains(args[0])) return args;
            var command = root.Subcommands.First(c => c.Name == args[0]);
            var valueTaking = command.Options.Where(o => o.Arity.MaximumNumberOfValues > 0)
                .SelectMany(o => o.Aliases.Prepend(o.Name)).ToHashSet(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--") return args;
                if (a.StartsWith('-') && a.Length > 1)
                {
                    if (!a.Contains('=') && valueTaking.Contains(a)) i++;
                    continue;
                }
                // The image (or container): what follows is the container's command
                return i + 1 < args.Length ? [.. args[..(i + 1)], "--", .. args[(i + 1)..]] : args;
            }
            return args;
        }
    }

    internal static class CommandExtensions
    {
        extension(Command command)
        {
            /// <summary>Adds options to a command.</summary>
            public Command With(IEnumerable<Option> options)
            {
                foreach (var option in options) command.Options.Add(option);
                return command;
            }

            /// <summary>Marks a command as not built yet: it says so, naming its milestone, and exits with 1.</summary>
            public Command NotYet(int milestone)
            {
                command.SetAction(parseResult =>
                {
                    Console.Error.WriteLine($"nunc {GetPath(parseResult.CommandResult.Command)}: not built yet (docs/containers.md, milestone {milestone})");
                    return 1;
                });
                return command;
            }
        }

        private static string GetPath(Command command)
            => command.Parents.OfType<Command>().FirstOrDefault() is { } parent and not RootCommand ? $"{GetPath(parent)} {command.Name}" : command.Name;
    }
}
