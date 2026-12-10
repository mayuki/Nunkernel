using System.CommandLine;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Nunkernel.Containers.Images;

namespace Nunkernel.Containers.Cli;

/// <summary>The options of <c>run</c> and <c>create</c>, as Docker names them, and the container spec they make.</summary>
internal sealed class ContainerFlags
{
    public readonly Option<bool> Detach = new("--detach", "-d") { Description = "Run in the background and print the container's ID" };
    public readonly Option<bool> Remove = new("--rm") { Description = "Remove the container when it exits" };
    public readonly Option<string?> Name = new("--name") { Description = "The container's name" };
    public readonly Option<bool> Interactive = new("--interactive", "-i") { Description = "Keep stdin open" };
    public readonly Option<bool> Tty = new("--tty", "-t") { Description = "Allocate a terminal (with -i, this terminal goes to it in raw mode)" };
    public readonly Option<string?> DetachKeys = DetachKeysOption();
    public readonly Option<string[]> Env = new("--env", "-e") { Description = "Set an environment variable (K=V, or K to take the host's)" };
    public readonly Option<string[]> EnvFile = new("--env-file") { Description = "Read environment variables from a file" };
    public readonly Option<string[]> Publish = new("--publish", "-p") { Description = "Publish a port: [IP:][HOSTPORT:]PORT[/tcp|/udp]; no host port picks a free one" };
    public readonly Option<bool> PublishAll = new("--publish-all", "-P") { Description = "Publish every exposed port on a free host port" };
    public readonly Option<string[]> Volume = new("--volume", "-v") { Description = "Mount a volume (NAME:TARGET), a host directory or file (/PATH:TARGET), or a new anonymous volume (TARGET); :ro for read-only" };
    public readonly Option<string[]> Mount = new("--mount") { Description = "type=bind|volume|tmpfs,source=...,target=...[,readonly][,tmpfs-size=...]" };
    public readonly Option<string[]> Tmpfs = new("--tmpfs") { Description = "Mount a tmpfs: PATH[:OPTIONS]" };
    public readonly Option<string[]> Network = new("--network", "--net") { Description = "Connect to a network (bridge, the default; none; or a network's name), more than one for several" };
    public readonly Option<string[]> NetworkAlias = new("--network-alias") { Description = "A name other containers on the (first) network find this one by" };
    public readonly Option<string?> Ip = new("--ip") { Description = "Its address on the (first) network (default: the next free one)" };
    public readonly Option<string?> Hostname = new("--hostname", "-h") { Description = "The container's hostname" };
    public readonly Option<string[]> AddHost = new("--add-host") { Description = "Add HOST:IP to /etc/hosts (host-gateway: the host)" };
    public readonly Option<string?> Entrypoint = new("--entrypoint") { Description = "Override the image's entrypoint" };
    public readonly Option<string?> Workdir = new("--workdir", "-w") { Description = "The working directory" };
    public readonly Option<string?> User = new("--user", "-u") { Description = "USER[:GROUP] or UID[:GID]" };
    public readonly Option<string[]> Label = new("--label", "-l") { Description = "Set a label (K=V)" };
    public readonly Option<string?> Memory = new("--memory", "-m") { Description = "The container's memory (its machine's), e.g. 512m or 2g (default 1g)" };
    public readonly Option<double?> Cpus = new("--cpus") { Description = "The container's CPUs (its machine's; rounded up, at most 16)" };
    public readonly Option<string?> Restart = RestartOption();
    public readonly Option<string?> HealthCmd = new("--health-cmd") { Description = "A command (for /bin/sh -c) that checks the container's health" };
    public readonly Option<string?> HealthInterval = new("--health-interval") { Description = "The time between two checks (ms|s|m|h; default 30s)" };
    public readonly Option<string?> HealthTimeout = new("--health-timeout") { Description = "How long a check may take (default 30s)" };
    public readonly Option<int?> HealthRetries = new("--health-retries") { Description = "Failed checks in a row that make it unhealthy (default 3)" };
    public readonly Option<string?> HealthStartPeriod = new("--health-start-period") { Description = "How long after the start failed checks do not count (default 0s)" };
    public readonly Option<string?> HealthStartInterval = new("--health-start-interval") { Description = "The time between two checks in the start period (default 5s)" };
    public readonly Option<bool> NoHealthcheck = new("--no-healthcheck") { Description = "No health check, not even the image's" };
    public readonly Option<string?> StopSignal = new("--stop-signal") { Description = "The signal that stops the container" };
    public readonly Option<int?> StopTimeout = new("--stop-timeout") { Description = "Seconds between the stop signal and SIGKILL" };
    public readonly Option<string?> Platform = new("--platform") { Description = "Only linux/arm64 runs (the guest is aarch64)" };
    // (once the way to ask for the kernel's CPU engine, which now is the only CPU: taken and ignored)
    public readonly Option<bool> CpuNative = new("--cpu-native") { Description = "Ignored: guest code always runs on the kernel's CPU engine", Hidden = true };
    public readonly Option<string?> Pull = new("--pull") { Description = "missing (default), always, never" };

    public readonly Argument<string> Image = ImageCommands.ImageArgument();
    public readonly Argument<string[]> Command = new("COMMAND") { Arity = ArgumentArity.ZeroOrMore, Description = "The command and its arguments (everything after IMAGE)" };

    public Command AddTo(Command command, bool detachable)
    {
        if (detachable)
        {
            command.Options.Add(Detach);
            command.Options.Add(Remove);
            command.Options.Add(DetachKeys);
        }
        foreach (Option option in (Option[])[Name, Interactive, Tty, Env, EnvFile, Publish, PublishAll, Volume, Mount, Tmpfs, Network,
            NetworkAlias, Ip, Hostname, AddHost, Entrypoint, Workdir, User, Label, Memory, Cpus, Restart, HealthCmd, HealthInterval,
            HealthTimeout, HealthRetries, HealthStartPeriod, HealthStartInterval, NoHealthcheck, StopSignal, StopTimeout, Platform, Pull, CpuNative])
            command.Options.Add(option);
        command.Arguments.Add(Image);
        command.Arguments.Add(Command);
        return command;
    }

    /// <summary>Pulls the image as <c>--pull</c> says (to stderr, as <c>docker run</c> does).</summary>
    public async Task EnsureImageAsync(ContainerEngine engine, ParseResult parse, CancellationToken cancellationToken)
    {
        ImageCommands.CheckPlatform(parse.GetValue(Platform));
        string image = parse.GetValue(Image)!;
        string policy = parse.GetValue(Pull) ?? "missing";
        bool present = engine.Images.Find(image) is not null;
        switch (policy)
        {
            case "never" when !present:
                throw new ImageNotFoundException(image);
            case "missing" when !present:
            case "always":
                if (!present) Console.Error.WriteLine($"Unable to find image '{ImageReference.Parse(image).FamiliarString}' locally");
                var renderer = new PullRenderer(Console.Error, interactive: !Console.IsErrorRedirected);
                var result = await engine.Images.PullAsync(image, renderer, cancellationToken);
                renderer.Finish();
                Console.Error.WriteLine($"Status: {(result.Updated ? "Downloaded newer image" : "Image is up to date")} for {ImageReference.Parse(image).FamiliarString}");
                break;
            case "missing" or "never":
                break;
            default:
                throw new FormatException($"invalid pull policy {policy}: missing, always or never");
        }
    }

    public ContainerSpec ToSpec(ContainerEngine engine, ParseResult parse)
    {
        // --network NAME (repeated for several), the aliases and address for the first; Docker's
        // --network name=NAME,alias=A,ip=IP too
        var networks = new List<ContainerNetworkAttachment>();
        foreach (string value in parse.GetValue(Network) ?? [])
        {
            if (!value.Contains('=')) { networks.Add(new ContainerNetworkAttachment(value)); continue; }
            string? networkName = null, address = null;
            var aliases = new List<string>();
            foreach (string field in value.Split(','))
            {
                int eq = field.IndexOf('=');
                string key = eq < 0 ? field : field[..eq], fieldValue = eq < 0 ? "" : field[(eq + 1)..];
                switch (key)
                {
                    case "name": networkName = fieldValue; break;
                    case "alias": aliases.Add(fieldValue); break;
                    case "ip": address = fieldValue; break;
                    default: throw new FormatException($"invalid --network field {key} (name, alias, ip)");
                }
            }
            networks.Add(new ContainerNetworkAttachment(networkName ?? throw new FormatException($"--network {value}: no name"), aliases, address));
        }
        if (parse.GetValue(NetworkAlias) is { Length: > 0 } || parse.GetValue(Ip) is not null)
        {
            if (networks.Count == 0) networks.Add(new ContainerNetworkAttachment(NetworkService.BridgeName));
            networks[0] = networks[0] with
            {
                Aliases = [.. networks[0].Aliases ?? [], .. parse.GetValue(NetworkAlias) ?? []],
                IPAddress = parse.GetValue(Ip) ?? networks[0].IPAddress,
            };
        }
        string? networkMode = networks.Count > 0 ? networks[0].Network : null;
        if (networkMode is "none" or "host" || networkMode?.StartsWith("container:", StringComparison.Ordinal) == true)
        {
            if (networks.Count > 1) throw new FormatException("container cannot be connected to multiple networks with one of the networks in private (none) mode");
            networks.Clear();
        }
        var restartPolicy = parse.GetValue(Restart) is { Length: > 0 } restart ? ContainerRestartPolicy.Parse(restart) : null;
        if (restartPolicy is { Mode: not ContainerRestartMode.No } && parse.GetValue(Remove))
            throw new FormatException("Conflicting options: --restart and --rm");

        string image = parse.GetValue(Image)!;
        var environment = new Dictionary<string, string>();
        foreach (string file in parse.GetValue(EnvFile) ?? [])
            foreach (string line in File.ReadAllLines(file))
                if (line.Trim() is { Length: > 0 } entry && !entry.StartsWith('#')) AddEnv(environment, line);
        foreach (string entry in parse.GetValue(Env) ?? []) AddEnv(environment, entry);

        var ports = (parse.GetValue(Publish) ?? []).Select(ParsePort).ToList();
        if (parse.GetValue(PublishAll))
        {
            var config = engine.Images.GetConfig(engine.Images.Get(image)).Config;
            foreach (string exposed in config?.ExposedPorts?.Keys ?? [])
            {
                var (port, protocol) = SplitProtocol(exposed);
                if (protocol is "tcp" or "udp" && !ports.Any(p => p.ContainerPort == port && p.Protocol == protocol)) ports.Add(new PortBinding(port, Protocol: protocol));
            }
        }

        var labels = new Dictionary<string, string>();
        foreach (string label in parse.GetValue(Label) ?? [])
        {
            int eq = label.IndexOf('=');
            labels[eq < 0 ? label : label[..eq]] = eq < 0 ? "" : label[(eq + 1)..];
        }

        string[] command = parse.GetValue(Command) ?? [];
        return new ContainerSpec
        {
            Image = image,
            Name = parse.GetValue(Name),
            Entrypoint = parse.GetValue(Entrypoint) is { } entrypoint ? entrypoint.Length == 0 ? [] : [entrypoint] : null,
            Command = command.Length > 0 ? command : null,
            Environment = environment,
            WorkingDirectory = parse.GetValue(Workdir),
            User = parse.GetValue(User),
            Hostname = parse.GetValue(Hostname),
            ExtraHosts = [.. (parse.GetValue(AddHost) ?? []).Select(DockerSpecs.ParseExtraHost)],
            Ports = ports,
            Mounts =
            [
                .. (parse.GetValue(Volume) ?? []).Select(DockerSpecs.ParseBind),
                .. (parse.GetValue(Mount) ?? []).Select(StorageCommands.ParseMount),
                .. (parse.GetValue(Tmpfs) ?? []).Select(StorageCommands.ParseTmpfs),
            ],
            Labels = labels,
            OpenStdin = parse.GetValue(Interactive),
            Tty = parse.GetValue(Tty),
            ConsoleSize = parse.GetValue(Tty) ? ConsoleTerminal.Size : null,
            StopSignal = parse.GetValue(StopSignal),
            StopTimeout = parse.GetValue(StopTimeout) is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            MemoryMiB = parse.GetValue(Memory) is { } memory ? ParseMemory(memory) : null,
            Cpus = parse.GetValue(Cpus) is { } cpus ? (int)Math.Ceiling(cpus) : null,
            AutoRemove = parse.GetValue(Remove),
            RestartPolicy = restartPolicy,
            HealthCheck = HealthCheckOf(parse),
            NetworkMode = networkMode,
            Networks = networks,
        };
    }

    /// <summary>Docker's <c>--restart</c>.</summary>
    public static Option<string?> RestartOption() => new("--restart") { Description = "Restart policy: no (default), always, on-failure[:N], unless-stopped" };

    // --health-*: over the image's health check; --no-healthcheck: none
    private ContainerHealthCheck? HealthCheckOf(ParseResult parse)
    {
        TimeSpan? Duration(Option<string?> option)
        {
            if (parse.GetValue(option) is not { } text) return null;
            var value = DockerSpecs.ParseDuration(text);
            return value < TimeSpan.Zero ? throw new FormatException($"{option.Name} cannot be negative") : value;
        }
        var check = new ContainerHealthCheck
        {
            Test = parse.GetValue(HealthCmd) is { Length: > 0 } command ? ["CMD-SHELL", command] : null,
            Interval = Duration(HealthInterval),
            Timeout = Duration(HealthTimeout),
            StartPeriod = Duration(HealthStartPeriod),
            StartInterval = Duration(HealthStartInterval),
            Retries = parse.GetValue(HealthRetries) is { } retries ? retries < 0 ? throw new FormatException("--health-retries cannot be negative") : retries : null,
        };
        bool any = check != new ContainerHealthCheck();
        if (parse.GetValue(NoHealthcheck))
            return any ? throw new FormatException("--no-healthcheck conflicts with --health-* options") : ContainerHealthCheck.None;
        return any ? check : null;
    }

    /// <summary>Docker's <c>--detach-keys</c>: the keys that end an attachment to a terminal.</summary>
    public static Option<string?> DetachKeysOption() => new("--detach-keys") { Description = $"The keys that detach from a container's terminal (default {Nunkernel.Containers.DockerApi.DetachKeys.Default})" };

    private static void AddEnv(Dictionary<string, string> environment, string entry)
    {
        int eq = entry.IndexOf('=');
        if (eq == 0) throw new FormatException($"invalid environment variable: {entry}");
        if (eq > 0) environment[entry[..eq]] = entry[(eq + 1)..];
        else if (System.Environment.GetEnvironmentVariable(entry) is { } value) environment[entry] = value;
    }

    // [IP:][HOSTPORT:]PORT[/PROTOCOL], IPv6 addresses in brackets
    internal static PortBinding ParsePort(string text)
    {
        var (rest, protocol) = SplitProtocolText(text);
        if (protocol is not ("tcp" or "udp")) throw new NotSupportedException($"-p {text}: only TCP and UDP ports are published");
        string? ip = null;
        if (rest.StartsWith('['))
        {
            int close = rest.IndexOf(']');
            if (close < 0 || close + 1 >= rest.Length || rest[close + 1] != ':') throw new FormatException($"invalid port specification: {text}");
            ip = rest[1..close];
            rest = rest[(close + 2)..];
        }
        string[] parts = rest.Split(':');
        string? host;
        string container;
        switch (parts)
        {
            case [var c] when ip is null:
                (host, container) = (null, c);
                break;
            case [var h, var c]:
                (host, container) = (h, c);
                break;
            case [var i, var h, var c] when ip is null:
                (ip, host, container) = (i, h, c);
                break;
            default:
                throw new FormatException($"invalid port specification: {text}");
        }
        if (container.Contains('-') || host?.Contains('-') == true) throw new NotSupportedException($"-p {text}: port ranges are not supported");
        if (!int.TryParse(container, out int containerPort) || containerPort is < 1 or > 65535) throw new FormatException($"invalid container port in {text}");
        int hostPort = 0;
        if (host is { Length: > 0 } && (!int.TryParse(host, out hostPort) || hostPort is < 0 or > 65535)) throw new FormatException($"invalid host port in {text}");
        return new PortBinding(containerPort, hostPort, ip is { Length: > 0 } ? ip : null, protocol);
    }

    private static (string Address, string Protocol) SplitProtocolText(string text)
    {
        int slash = text.LastIndexOf('/');
        return slash < 0 ? (text, "tcp") : (text[..slash], text[(slash + 1)..].ToLowerInvariant());
    }

    internal static (int Port, string Protocol) SplitProtocol(string exposed)
    {
        var (rest, protocol) = SplitProtocolText(exposed);
        return (int.Parse(rest, CultureInfo.InvariantCulture), protocol);
    }

    // 512m, 2g, 1073741824 (bytes): MiB
    internal static int ParseMemory(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (text.EndsWith('b')) text = text[..^1];
        double factor = text.Length > 0 ? text[^1] switch { 'k' => 1.0 / 1024, 'm' => 1, 'g' => 1024, 't' => 1024 * 1024, _ => 1.0 / (1024 * 1024) } : 0;
        string number = text.Length > 0 && char.IsLetter(text[^1]) ? text[..^1] : text;
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value <= 0)
            throw new FormatException($"invalid memory size: {text}");
        return (int)Math.Ceiling(value * factor);
    }
}

/// <summary>The container commands: <c>run</c>, <c>create</c>, <c>start</c>, <c>ps</c>, <c>logs</c>, <c>exec</c>, ...</summary>
internal static class ContainerCommands
{
    public static Command Run()
    {
        var flags = new ContainerFlags();
        var command = flags.AddTo(new Command("run", "Create and start a container from an image (in the foreground unless -d)"), detachable: true);
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            bool detach = parse.GetValue(flags.Detach);
            if (!detach && parse.GetValue(flags.Interactive) && parse.GetValue(flags.Tty) && !ConsoleTerminal.InputIsTerminal)
                throw new ContainerException("the input device is not a TTY");
            byte[] detachKeys = DetachKeys.Parse(parse.GetValue(flags.DetachKeys));
            await flags.EnsureImageAsync(engine, parse, cancellationToken);
            var spec = flags.ToSpec(engine, parse);
            var container = await engine.Containers.CreateAsync(spec, cancellationToken);
            if (!detach) return await RunAttachedAsync(container, spec.OpenStdin, detachKeys, cancellationToken);
            await StartAsync(container, cancellationToken);
            Console.WriteLine(container.Id);
            return 0;
        }, cancellationToken));
        return command;
    }

    public static Command Create()
    {
        var flags = new ContainerFlags();
        var command = flags.AddTo(new Command("create", "Create a container (its machine boots when it is started)"), detachable: false);
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            await flags.EnsureImageAsync(engine, parse, cancellationToken);
            var container = await engine.Containers.CreateAsync(flags.ToSpec(engine, parse), cancellationToken);
            Console.WriteLine(container.Id);
            return 0;
        }, cancellationToken));
        return command;
    }

    public static Command Start()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var attach = new Option<bool>("--attach", "-a") { Description = "Run in the foreground with its output and signals" };
        var interactive = new Option<bool>("--interactive", "-i") { Description = "Attach stdin" };
        var detachKeys = ContainerFlags.DetachKeysOption();
        var command = new Command("start", "Start containers") { containers, attach, interactive, detachKeys };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            string[] names = parse.GetValue(containers)!;
            if (!parse.GetValue(attach))
                return await ForEachAsync(engine, names, async container =>
                {
                    if (container.Info.Status is not (ContainerStatus.Running or ContainerStatus.Restarting)) await StartAsync(container, cancellationToken);
                });
            if (names.Length != 1) throw new NotSupportedException("start -a: one container at a time");
            var target = engine.Containers.Get(names[0]);
            bool stdin = parse.GetValue(interactive) && target.Info.OpenStdin;
            if (stdin && target.Info.Tty && !ConsoleTerminal.InputIsTerminal) throw new ContainerException("the input device is not a TTY");
            return await RunAttachedAsync(target, stdin, DetachKeys.Parse(parse.GetValue(detachKeys)), cancellationToken);
        }, cancellationToken));
        return command;
    }

    public static Command Restart()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var timeout = new Option<int?>("--timeout", "-t") { Description = "Seconds to wait before SIGKILL (default: the container's, 10)" };
        var command = new Command("restart", "Restart containers (in the background)") { containers, timeout };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine => ForEachAsync(engine, parse.GetValue(containers)!, async container =>
        {
            await container.StopAsync(parse.GetValue(timeout) is { } t ? TimeSpan.FromSeconds(t) : null, cancellationToken);
            await StartAsync(container, cancellationToken);
        }), cancellationToken));
        return command;
    }

    /// <summary>Starts a container in the background: in its helper process (in this one it would end with the command).</summary>
    private static async Task StartAsync(Container container, CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("NUNKERNEL_CONTAINERS_IN_PROCESS") is "1" or "true")
            throw new NotSupportedException("containers in the background need the sandbox helper process (NUNKERNEL_CONTAINERS_IN_PROCESS is set)");
        await container.StartAsync(cancellationToken: cancellationToken);
    }

    public static Command Attach()
    {
        var container = new Argument<string>("CONTAINER");
        var noStdin = new Option<bool>("--no-stdin") { Description = "Do not attach stdin" };
        var sigProxy = new Option<bool>("--sig-proxy") { Description = "Send Ctrl+C to the container (default true)", DefaultValueFactory = _ => true };
        var detachKeys = ContainerFlags.DetachKeysOption();
        var command = new Command("attach", "Attach to a running container's output (and stdin, if it keeps it open)") { container, noStdin, sigProxy, detachKeys };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var target = engine.Containers.Get(parse.GetValue(container)!);
            byte[] keys = DetachKeys.Parse(parse.GetValue(detachKeys));
            bool tty = target.Info.Tty;
            bool stdin = !parse.GetValue(noStdin) && target.Info.OpenStdin;
            if (stdin && tty && !ConsoleTerminal.InputIsTerminal) throw new ContainerException("the input device is not a TTY");
            await using var attachment = await target.AttachAsync(ConsoleOutput(), standardInput: stdin, cancellationToken);
            using var detached = new CancellationTokenSource();
            Interrupts.Handler = parse.GetValue(sigProxy) ? SignalProxy(target) : _ => detached.Cancel();
            using var terminal = tty ? TerminalAttachment.Start(attachment.StandardInput, size => target.ResizeAsync(size.Columns, size.Rows), keys) : null;
            try
            {
                if (terminal is null && attachment.StandardInput is { } input) PumpStdin(input);
                var exit = await (terminal is null ? attachment.ExitedOrDetached : Detach(attachment.ExitedOrDetached, terminal.Detached)).WaitAsync(detached.Token);
                return exit?.ExitCode ?? 0;
            }
            catch (OperationCanceledException) when (detached.IsCancellationRequested)
            {
                return 0;
            }
            finally
            {
                Interrupts.Handler = null;
            }
        }, cancellationToken));
        return command;
    }

    /// <summary>Writes a container's output to this process's stdout and stderr as it comes.</summary>
    private static ContainerOutputHandler ConsoleOutput()
    {
        var stdout = Console.OpenStandardOutput();
        var stderr = Console.OpenStandardError();
        var gate = new Lock();
        return (stream, data) =>
        {
            lock (gate)
            {
                var target = stream == ContainerStream.StandardError ? stderr : stdout;
                target.Write(data);
                target.Flush();
            }
        };
    }

    /// <summary>Ctrl+C: SIGINT to the container; a second one: SIGKILL. SIGTERM: its stop signal, then SIGKILL.</summary>
    private static Action<PosixSignal> SignalProxy(Container container)
    {
        int interrupts = 0;
        return signal => _ = Task.Run(async () =>
        {
            try
            {
                if (signal == PosixSignal.SIGTERM) await container.StopAsync();
                else await container.KillAsync(Interlocked.Increment(ref interrupts) == 1 ? "SIGINT" : "SIGKILL");
            }
            catch (Exception) { }
        });
    }

    /// <summary>Copies this process's stdin to a container's, closing it at the end.</summary>
    private static void PumpStdin(Stream input) => _ = Task.Run(async () =>
    {
        try
        {
            await using var console = Console.OpenStandardInput();
            await console.CopyToAsync(input);
        }
        catch (Exception) { }
        finally
        {
            try { await input.DisposeAsync(); } catch (Exception) { }
        }
    });

    /// <summary>The process's end, or null when the terminal is detached first.</summary>
    private static async Task<ContainerExitStatus?> Detach(Task<ContainerExitStatus?> exited, Task detached)
        => await Task.WhenAny(exited, detached) == exited ? await exited : null;

    /// <summary>
    /// Starts a container with its output on the console, and waits for it (Ctrl+C: SIGINT, twice: SIGKILL). With a
    /// terminal and stdin, this terminal is the container's, in raw mode (Ctrl+C goes in as a key) until the detach keys.
    /// </summary>
    private static async Task<int> RunAttachedAsync(Container container, bool stdin, byte[] detachKeys, CancellationToken cancellationToken)
    {
        try
        {
            await container.StartAsync(ConsoleOutput(), cancellationToken);
        }
        catch (Exception) when (container.Info.AutoRemove)
        {
            // --rm: a container that did not start goes too
            try { await container.RemoveAsync(force: true, CancellationToken.None); }
            catch (Exception) { }
            throw;
        }
        Interrupts.Handler = SignalProxy(container);
        using var terminal = container.Info.Tty
            ? TerminalAttachment.Start(stdin ? container.StandardInput : null, size => container.ResizeAsync(size.Columns, size.Rows), detachKeys)
            : null;
        try
        {
            if (terminal is null && stdin && container.StandardInput is { } input) PumpStdin(input);
            var exited = container.WaitAsync(CancellationToken.None);
            if (terminal is not null && await Task.WhenAny(exited, terminal.Detached) != exited) return 0;    // it goes on
            return (await exited).ExitCode;
        }
        finally
        {
            Interrupts.Handler = null;
        }
    }

    public static Command Stop()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var timeout = new Option<int?>("--timeout", "-t") { Description = "Seconds to wait before SIGKILL (default: the container's, 10)" };
        var command = new Command("stop", "Stop containers: the stop signal, then SIGKILL after the timeout") { containers, timeout };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine => ForEachAsync(engine, parse.GetValue(containers)!, async container =>
        {
            await container.StopAsync(parse.GetValue(timeout) is { } t ? TimeSpan.FromSeconds(t) : null, cancellationToken);
        }), cancellationToken));
        return command;
    }

    public static Command Kill()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var signal = new Option<string?>("--signal", "-s") { Description = "The signal (default SIGKILL)" };
        var command = new Command("kill", "Send a signal to containers") { containers, signal };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine => ForEachAsync(engine, parse.GetValue(containers)!, async container =>
        {
            if (container.Info.Status != ContainerStatus.Running) throw new ContainerConflictException($"container {container.Name} is not running");
            await container.KillAsync(parse.GetValue(signal) ?? "SIGKILL", cancellationToken);
        }), cancellationToken));
        return command;
    }

    public static Command Rm()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var force = new Option<bool>("--force", "-f") { Description = "Kill a running container first" };
        var volumes = new Option<bool>("--volumes", "-v") { Description = "Remove its anonymous volumes" };
        var command = new Command("rm", "Remove containers") { containers, force, volumes };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine => ForEachAsync(engine, parse.GetValue(containers)!, async container =>
        {
            await container.RemoveAsync(parse.GetValue(force), cancellationToken, removeVolumes: parse.GetValue(volumes));
        }), cancellationToken));
        return command;
    }

    /// <summary>Does something to each container named, printing its name as Docker does; one that fails is reported and the rest go on.</summary>
    private static async Task<int> ForEachAsync(ContainerEngine engine, string[] names, Func<Container, Task> action)
    {
        int status = 0;
        foreach (string name in names)
        {
            try
            {
                await action(engine.Containers.Get(name));
                Console.WriteLine(name);
            }
            catch (Exception e) when (e is ContainerNotFoundException or ContainerConflictException or ContainerException)
            {
                Cli.Error(e.Message);
                status = 1;
            }
        }
        return status;
    }

    public static Command Ps(string name = "ps")
    {
        var all = new Option<bool>("--all", "-a") { Description = "Show stopped containers too" };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Print only IDs" };
        var filter = new Option<string[]>("--filter", "-f") { Description = "id=, name=, label=K[=V], status=created|running|exited, ancestor=IMAGE" };
        var noTrunc = new Option<bool>("--no-trunc") { Description = "Do not shorten IDs and commands" };
        var last = new Option<int?>("--last", "-n") { Description = "Show the N last created containers (all states)" };
        var latest = new Option<bool>("--latest", "-l") { Description = "Show the last created container (all states)" };
        var format = new Option<string?>("--format") { Description = "A Go template per container ({{.ID}}, {{.Names}}, {{.Status}}, ...), or json" };
        var command = new Command(name, "List containers") { all, quiet, filter, noTrunc, last, latest, format };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "id", "name", "label", "status", "ancestor");
            int? count = parse.GetValue(latest) ? 1 : parse.GetValue(last);
            bool full = parse.GetValue(noTrunc);
            IEnumerable<ContainerInfo> containers = engine.Containers.List(all: parse.GetValue(all) || count is not null || filters.TryGet("status", out _));
            if (filters.TryGet("id", out var ids)) containers = containers.Where(c => ids.Any(i => c.Id.StartsWith(i, StringComparison.Ordinal)));
            if (filters.TryGet("name", out var names)) containers = containers.Where(c => names.Any(n => c.Name.Contains(n.TrimStart('/'), StringComparison.Ordinal)));
            if (filters.TryGet("label", out var labels)) containers = containers.Where(c => labels.All(l => Filters.MatchesLabel(c.Labels, l)));
            if (filters.TryGet("status", out var statuses)) containers = containers.Where(c => statuses.Contains(c.Status.ToString().ToLowerInvariant()));
            if (filters.TryGet("ancestor", out var ancestors))
                containers = containers.Where(c => ancestors.Any(a => engine.Images.Find(a)?.Id == c.ImageId));
            if (count is { } n) containers = containers.Take(n);
            var list = containers.ToList();

            if (parse.GetValue(quiet))
            {
                foreach (var c in list) Console.WriteLine(full ? c.Id : c.ShortId);
                return Task.FromResult(0);
            }
            var rows = list.Select(c => CliRows.ContainerRow(c, engine, full)).ToList();
            if (parse.GetValue(format) is { } template)
            {
                foreach (var row in rows) Console.WriteLine(template == "json" ? row.ToJsonString() : Output.Format(template, row));
                return Task.FromResult(0);
            }
            Output.Table(Console.Out, ["CONTAINER ID", "IMAGE", "COMMAND", "CREATED", "STATUS", "PORTS", "NAMES"], rows.Select(r =>
                (IReadOnlyList<string>)[.. new[] { "ID", "Image", "Command", "RunningFor", "Status", "Ports", "Names" }.Select(k => r[k]!.GetValue<string>())]));
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command Prune()
    {
        var force = new Option<bool>("--force", "-f") { Description = "Do not ask" };
        var filter = new Option<string[]>("--filter") { Description = "label=K[=V], until=TIME" };
        var command = new Command("prune", "Remove stopped containers") { force, filter };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "label", "until");
            if (!parse.GetValue(force) && !Cli.Confirm("WARNING! This will remove all stopped containers.")) return 0;
            IEnumerable<ContainerInfo> stopped = engine.Containers.List(all: true).Where(c => c.Status is not (ContainerStatus.Running or ContainerStatus.Restarting));
            if (filters.TryGet("label", out var labels)) stopped = stopped.Where(c => labels.All(l => Filters.MatchesLabel(c.Labels, l)));
            if (filters.TryGet("until", out var until)) stopped = stopped.Where(c => until.All(u => c.Created < ParseTime(u)));
            var removed = new List<string>();
            foreach (var c in stopped.ToList())
            {
                try
                {
                    await engine.Containers.RemoveAsync(c.Id, cancellationToken: cancellationToken);
                    removed.Add(c.Id);
                }
                catch (Exception e) when (e is ContainerConflictException or ContainerNotFoundException) { }
            }
            if (removed.Count > 0)
            {
                Console.WriteLine("Deleted Containers:");
                foreach (string id in removed) Console.WriteLine(id);
                Console.WriteLine();
            }
            Console.WriteLine("Total reclaimed space: 0B");
            return 0;
        }, cancellationToken));
        return command;
    }

    public static Command Logs()
    {
        var container = new Argument<string>("CONTAINER");
        var follow = new Option<bool>("--follow", "-f") { Description = "Keep printing what it writes" };
        var timestamps = new Option<bool>("--timestamps", "-t") { Description = "Show when each line was written" };
        var since = new Option<string?>("--since") { Description = "Lines since a time (RFC 3339) or for a duration (10m, 1h)" };
        var until = new Option<string?>("--until") { Description = "Lines before a time or duration ago" };
        var tail = new Option<string?>("--tail", "-n") { Description = "The last N lines (or all)" };
        var command = new Command("logs", "Show a container's output") { container, follow, timestamps, since, until, tail };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var target = engine.Containers.Get(parse.GetValue(container)!);
            DateTimeOffset? from = ParseTime(parse.GetValue(since)), to = ParseTime(parse.GetValue(until));
            int? last = parse.GetValue(tail) is { } t && t != "all" ? int.Parse(t, CultureInfo.InvariantCulture) : null;
            bool stamps = parse.GetValue(timestamps);
            var stdout = Console.OpenStandardOutput();
            var stderr = Console.OpenStandardError();

            void Print(ContainerLogEntry entry)
            {
                if (from is { } f && entry.Time < f || to is { } u && entry.Time > u) return;
                string text = stamps ? $"{entry.Time.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffffffZ} {entry.Text}" : entry.Text;
                var stream = entry.Stream == ContainerStream.StandardError ? stderr : stdout;
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                stream.Flush();
            }

            if (last is { } n)
            {
                // The last N lines written so far, then (with -f) the rest as it comes
                var existing = new List<ContainerLogEntry>();
                await foreach (var entry in target.GetLogsAsync(follow: false, cancellationToken)) existing.Add(entry);
                foreach (var entry in existing.TakeLast(n)) Print(entry);
                if (!parse.GetValue(follow)) return 0;
                int skip = existing.Count;
                await foreach (var entry in target.GetLogsAsync(follow: true, cancellationToken))
                    if (skip-- <= 0) Print(entry);
                return 0;
            }
            await foreach (var entry in target.GetLogsAsync(parse.GetValue(follow), cancellationToken)) Print(entry);
            return 0;
        }, cancellationToken));
        return command;
    }

    private static DateTimeOffset? ParseTime(string? text)
    {
        if (text is null) return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return time;
        if (long.TryParse(text, out long unix)) return DateTimeOffset.FromUnixTimeSeconds(unix);
        // Go durations: 10s, 5m, 2h, 1h30m
        var span = TimeSpan.Zero;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"(\d+(?:\.\d+)?)(ms|s|m|h)"))
        {
            double value = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            span += m.Groups[2].Value switch { "ms" => TimeSpan.FromMilliseconds(value), "s" => TimeSpan.FromSeconds(value), "m" => TimeSpan.FromMinutes(value), _ => TimeSpan.FromHours(value) };
        }
        return span > TimeSpan.Zero ? DateTimeOffset.UtcNow - span : throw new FormatException($"invalid time: {text}");
    }

    public static Command Exec()
    {
        var interactive = new Option<bool>("--interactive", "-i") { Description = "Keep stdin open" };
        var tty = new Option<bool>("--tty", "-t") { Description = "Allocate a terminal (with -i, this terminal goes to it in raw mode)" };
        var detachKeys = ContainerFlags.DetachKeysOption();
        var env = new Option<string[]>("--env", "-e") { Description = "Set an environment variable" };
        var workdir = new Option<string?>("--workdir", "-w") { Description = "The working directory" };
        var user = new Option<string?>("--user", "-u") { Description = "USER[:GROUP] or UID[:GID]" };
        var container = new Argument<string>("CONTAINER");
        var commandArgs = new Argument<string[]>("COMMAND") { Arity = ArgumentArity.OneOrMore };
        var command = new Command("exec", "Run a command in a running container") { interactive, tty, detachKeys, env, workdir, user, container, commandArgs };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var target = engine.Containers.Get(parse.GetValue(container)!);
            var environment = new Dictionary<string, string>();
            foreach (string entry in parse.GetValue(env) ?? [])
            {
                int eq = entry.IndexOf('=');
                if (eq > 0) environment[entry[..eq]] = entry[(eq + 1)..];
                else if (Environment.GetEnvironmentVariable(entry) is { } value) environment[entry] = value;
            }
            bool terminal = parse.GetValue(tty);
            if (terminal && parse.GetValue(interactive) && !ConsoleTerminal.InputIsTerminal) throw new ContainerException("the input device is not a TTY");
            byte[] keys = DetachKeys.Parse(parse.GetValue(detachKeys));
            await using var process = await target.StartExecAsync(parse.GetValue(commandArgs)!, new ContainerExecOptions
            {
                Environment = environment,
                WorkingDirectory = parse.GetValue(workdir),
                User = parse.GetValue(user),
                Tty = terminal,
                ConsoleSize = terminal ? ConsoleTerminal.Size : null,
            }, cancellationToken);
            var output = Task.WhenAll(process.StandardOutput.CopyToAsync(Console.OpenStandardOutput(), cancellationToken),
                process.StandardError.CopyToAsync(Console.OpenStandardError(), cancellationToken));
            if (terminal)
            {
                using var session = TerminalAttachment.Start(parse.GetValue(interactive) ? process.StandardInput : null, size => process.ResizeAsync(size.Columns, size.Rows), keys);
                if (await Task.WhenAny(process.Exited, session.Detached) != process.Exited) return 0;
                var ended = await process.Exited.WaitAsync(cancellationToken);
                await output;
                return ended.ExitCode;
            }
            if (parse.GetValue(interactive))
                _ = Task.Run(async () =>
                {
                    try { await Console.OpenStandardInput().CopyToAsync(process.StandardInput, cancellationToken); }
                    catch (Exception) { }
                    finally { try { await process.StandardInput.DisposeAsync(); } catch (Exception) { } }
                }, cancellationToken);
            else
                await process.StandardInput.DisposeAsync();
            var status = await process.Exited.WaitAsync(cancellationToken);
            await output;
            return status.ExitCode;
        }, cancellationToken));
        return command;
    }

    public static Command Port()
    {
        var container = new Argument<string>("CONTAINER");
        var port = new Argument<string?>("PORT") { Arity = ArgumentArity.ZeroOrOne, Description = "PORT[/tcp|/udp]" };
        var command = new Command("port", "List a container's published ports") { container, port };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var info = engine.Containers.Get(parse.GetValue(container)!).Info;
            var ports = info.Ports.AsEnumerable();
            if (parse.GetValue(port) is { } only)
            {
                var (number, protocol) = ContainerFlags.SplitProtocol(only);
                ports = ports.Where(p => p.ContainerPort == number && p.Protocol == protocol);
                if (!ports.Any()) throw new ContainerException($"no public port '{only}' published for {info.Name}");
                foreach (var p in ports) Console.WriteLine($"{p.HostIp}:{p.HostPort}");
                return Task.FromResult(0);
            }
            foreach (var p in ports) Console.WriteLine($"{p.ContainerPort}/{p.Protocol} -> {p.HostIp}:{p.HostPort}");
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command Update()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var restart = ContainerFlags.RestartOption();
        var command = new Command("update", "Change containers' restart policy (a machine's resources stay as they are)") { containers, restart };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            if (parse.GetValue(restart) is not { Length: > 0 } text) throw new FormatException("nothing to update: --restart POLICY");
            var policy = ContainerRestartPolicy.Parse(text);
            return ForEachAsync(engine, parse.GetValue(containers)!, container => container.UpdateRestartPolicyAsync(policy, cancellationToken));
        }, cancellationToken));
        return command;
    }

    public static Command Wait()
    {
        var containers = new Argument<string[]>("CONTAINER") { Arity = ArgumentArity.OneOrMore };
        var command = new Command("wait", "Wait for containers to stop and print their exit codes") { containers };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            foreach (string name in parse.GetValue(containers)!)
                Console.WriteLine((await engine.Containers.Get(name).WaitAsync(cancellationToken)).ExitCode);
            return 0;
        }, cancellationToken));
        return command;
    }
}
