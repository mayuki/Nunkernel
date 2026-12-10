using System.CommandLine;
using System.Reflection;
using System.Runtime.InteropServices;
using Nunkernel.Containers;
using Nunkernel.Containers.Cli;

// nunc: Nunkernel's containers from the command line, with Docker's command names and flags. The commands are laid
// out here; what each does is built milestone by milestone (docs/containers.md, Milestones), and a command that is
// not built yet says so and exits with 1.
// A container's helper process (ContainerSandboxHelper), which the engine starts with these first arguments
if (args is ["__sandbox", .. var helperArgs])
    Environment.Exit(await ContainerSandboxHelper.RunAsync(helperArgs));

var root = new RootCommand("Run OCI (Docker) images on Nunkernel: linux/arm64 containers, each in a Linux machine of its own")
{
    Commands.Pull(), Commands.Images(), Commands.Rmi(), Commands.Tag(), Commands.Image(), Commands.Container(),
    Commands.Run(), Commands.Create(), Commands.Start(), Commands.Stop(), Commands.Kill(), Commands.Restart(),
    Commands.Rm(), Commands.Ps(), Commands.Logs(), Commands.Exec(), Commands.Attach(), Commands.Inspect(), Commands.Port(),
    Commands.Cp(), Commands.Top(), Commands.Wait(),
    Commands.Network(), Commands.Volume(), Commands.System(),
    Commands.Daemon(), Commands.Context(), Commands.Version(),
};
// Ctrl+C and SIGTERM cancel the command (a second Ctrl+C ends the process), except while a container runs in the
// foreground: then they go to the container, as docker run's signal proxy sends them
using var interrupted = new CancellationTokenSource();
int interrupts = 0;
Action<PosixSignalContext> onSignal = context =>
{
    if (Interrupts.Handler is { } handler)
    {
        context.Cancel = true;
        handler(context.Signal);
    }
    else if (Interlocked.Increment(ref interrupts) == 1)
    {
        context.Cancel = true;
        interrupted.Cancel();
    }
};
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, onSignal);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, onSignal);
return await root.Parse(DockerArgs.SeparateContainerCommand(root, args))
    .InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null }, interrupted.Token);

namespace Nunkernel.Containers.Cli
{
    internal static class Commands
    {
        // Milestones of docs/containers.md
        private const string Storage = "3", Daemon_ = "4", Networks = "5", Processes = "6";

        public static Command Pull() => ImageCommands.Pull();
        public static Command Images() => ImageCommands.List();
        public static Command Rmi() => ImageCommands.Remove();
        public static Command Tag() => ImageCommands.Tag();

        public static Command Image() => new Command("image", "Manage images")
        {
            ImageCommands.Pull(), ImageCommands.List("ls"), ImageCommands.Remove("rm"), ImageCommands.Tag(),
            ImageCommands.Inspect(), ImageCommands.Prune(),
        };

        public static Command Container() => new Command("container", "Manage containers")
        {
            ContainerCommands.Run(), ContainerCommands.Create(), ContainerCommands.Start(), ContainerCommands.Stop(),
            ContainerCommands.Kill(), ContainerCommands.Restart(), ContainerCommands.Rm(), ContainerCommands.Ps("ls"),
            ContainerCommands.Logs(), ContainerCommands.Exec(), ContainerCommands.Attach(),
            ImageCommands.InspectCommand("inspect", "container"), ContainerCommands.Port(), ContainerCommands.Wait(),
            ContainerCommands.Prune(),
        };

        public static Command Run() => ContainerCommands.Run();
        public static Command Create() => ContainerCommands.Create();
        public static Command Start() => ContainerCommands.Start();
        public static Command Stop() => ContainerCommands.Stop();
        public static Command Kill() => ContainerCommands.Kill();

        public static Command Restart() => ContainerCommands.Restart();
        public static Command Attach() => ContainerCommands.Attach();

        public static Command Rm() => ContainerCommands.Rm();
        public static Command Ps() => ContainerCommands.Ps();
        public static Command Logs() => ContainerCommands.Logs();
        public static Command Exec() => ContainerCommands.Exec();

        public static Command Inspect() => ImageCommands.Inspect(anyType: true);

        public static Command Port() => ContainerCommands.Port();

        public static Command Cp() => new Command("cp", "Copy files between a container and the host (CONTAINER:PATH)")
        {
            new Argument<string>("SOURCE"),
            new Argument<string>("DESTINATION"),
        }.NotYet(Storage);

        public static Command Top() => new Command("top", "Show a container's processes") { new Argument<string>("CONTAINER") }.NotYet(Processes);

        public static Command Wait() => ContainerCommands.Wait();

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
                Console.WriteLine(" engine: in process (the daemon: docs/containers.md, milestone 4)");
                return 0;
            });
            return command;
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
            // nunc container run ...: the same, one level down
            if (args.Length > 1 && args[0] == "container" && s_commandTaking.Contains(args[1]))
                return [args[0], .. SeparateContainerCommand(root.Subcommands.First(c => c.Name == "container"), args[1..])];
            return SeparateContainerCommand((Command)root, args);
        }

        private static string[] SeparateContainerCommand(Command parent, string[] args)
        {
            if (args.Length == 0 || !s_commandTaking.Contains(args[0])) return args;
            var command = parent.Subcommands.First(c => c.Name == args[0]);
            var valueTaking = command.Options.Where(o => o.Arity.MaximumNumberOfValues > 0 && o.ValueType != typeof(bool))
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
            /// <summary>Marks a command as not built yet: it says so, naming its milestone, and exits with 1.</summary>
            public Command NotYet(string milestone)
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
