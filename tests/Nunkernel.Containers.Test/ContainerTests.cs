using System.Net.Sockets;
using System.Text;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers.Test;

/// <summary>
/// Containers in real machines, in this process (skipped without the kernel), of <see cref="TestImage"/>: the tests
/// need no network.
/// </summary>
public sealed class ContainerTests : IAsyncLifetime
{
    private const string Image = TestImage.Reference;
    private readonly string _store = Path.Combine(Path.GetTempPath(), "nunkernel-containers-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
        _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
        });
        await _engine.Images.PullAsync(Image, cancellationToken: TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<Container> CreateAsync(params string[] command) => CreateAsync(new ContainerSpec { Image = Image, Command = command });

    private Task<Container> CreateAsync(ContainerSpec spec) => _engine.Containers.CreateAsync(spec with { MemoryMiB = spec.MemoryMiB ?? 256 }, Token);

    /// <summary>Runs a container to its end: its exit code, standard output and standard error.</summary>
    private async Task<(int ExitCode, string Output, string Error)> RunAsync(ContainerSpec spec)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        await using var container = await CreateAsync(spec);
        await container.StartAsync((stream, data) =>
        {
            lock (stdout) (stream == ContainerStream.StandardError ? stderr : stdout).Append(Encoding.UTF8.GetString(data));
        }, Token);
        var exit = await container.WaitAsync(Token).WaitAsync(TimeSpan.FromMinutes(2), Token);
        lock (stdout) return (exit.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] command)
        => RunAsync(new ContainerSpec { Image = Image, Command = command });

    [Fact]
    public async Task RunsTheCommandWithItsOutputAndExitCode()
    {
        await using var container = await CreateAsync("sh", "-c", "echo out; echo err >&2; exit 3");
        var output = new List<(ContainerStream, string)>();
        await container.StartAsync((stream, data) => { lock (output) output.Add((stream, Encoding.UTF8.GetString(data))); }, Token);
        var exit = await container.WaitAsync(Token);

        Assert.Equal(3, exit.ExitCode);
        Assert.Equal(ContainerStatus.Exited, container.Info.Status);
        Assert.Equal(3, container.Info.ExitCode);
        Assert.Contains((ContainerStream.StandardOutput, "out\n"), output);
        Assert.Contains((ContainerStream.StandardError, "err\n"), output);
        var log = new List<ContainerLogEntry>();
        await foreach (var entry in container.GetLogsAsync(cancellationToken: Token)) log.Add(entry);
        Assert.Equal([(ContainerStream.StandardOutput, "out\n"), (ContainerStream.StandardError, "err\n")], log.Select(e => (e.Stream, e.Text)).Order());
    }

    [Fact]
    public async Task RunsThePid1OfItsOwnNamespaces()
    {
        var (code, output, _) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Hostname = "box1",
            ExtraHosts = ["10.1.2.3 other"],
            Command = ["sh", "-c", "echo pid=$$; hostname; grep other /etc/hosts; ls /dev/null /dev/pts/ptmx /proc/self/status > /dev/null && echo dev-ok; ls /data 2>&1 | head -1"],
        });
        Assert.Equal(0, code);
        Assert.Equal(["pid=1", "box1", "10.1.2.3 other", "dev-ok", "ls: /data: No such file or directory"], output.TrimEnd().Split('\n'));
    }

    [Fact]
    public async Task RunsTheMainProcessOnATerminal()
    {
        await using var container = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Tty = true,
            OpenStdin = true,
            ConsoleSize = new TerminalSize(100, 30),
            Command = ["sh", "-c", "stty size; echo TERM=$TERM; tty; echo err >&2; read line; echo got=$line; stty size; trap 'echo INT; exit 5' INT; echo waiting; while true; do sleep 0.1; done"],
        });
        var output = new Transcript();
        await container.StartAsync(output.Handler, Token);
        await output.WaitForAsync("err\r\n");
        await container.ResizeAsync(132, 50, Token);
        var input = Assert.IsAssignableFrom<Stream>(container.StandardInput);
        await input.WriteAsync("hello\r"u8.ToArray(), Token);
        await output.WaitForAsync("waiting\r\n");
        // Closing the input of a terminal does not end it: Ctrl-C still goes in, and is SIGINT for the process
        await input.DisposeAsync();
        await input.WriteAsync(new byte[] { 3 }, Token);
        var exit = await container.WaitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(5, exit.ExitCode);
        string[] lines = output.Lines;
        Assert.Equal(["30 100", "TERM=xterm"], lines[..2]);
        Assert.StartsWith("/dev/pts/", lines[2]);
        Assert.Equal(["err", "hello", "got=hello", "50 132", "waiting", "^CINT"], lines[3..]);
        Assert.All(output.Streams, stream => Assert.Equal(ContainerStream.StandardOutput, stream));
        Assert.True(container.Info.Tty);
        Assert.Equal(new TerminalSize(100, 30), container.Info.ConsoleSize);
    }

    [Fact]
    public async Task RunsAnExecOnATerminal()
    {
        await using var container = await CreateAsync("sleep", "1000");
        await container.StartAsync(cancellationToken: Token);
        await using (var process = await container.StartExecAsync(["sh", "-c", "stty size; echo TERM=$TERM; echo err >&2; read line; echo got=$line; stty size"],
            new ContainerExecOptions { Tty = true, ConsoleSize = new TerminalSize(90, 20) }, Token))
        {
            Assert.True(process.IsTerminal);
            var output = new Transcript();
            var pumps = Task.WhenAll(output.PumpAsync(process.StandardOutput), output.PumpAsync(process.StandardError, ContainerStream.StandardError));
            await output.WaitForAsync("err\r\n");
            await process.ResizeAsync(120, 40, Token);
            await process.StandardInput.WriteAsync("hi\r"u8.ToArray(), Token);
            Assert.Equal(0, (await process.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token)).ExitCode);
            await pumps;
            Assert.Equal(["20 90", "TERM=xterm", "err", "hi", "got=hi", "40 120"], output.Lines);
            Assert.All(output.Streams, stream => Assert.Equal(ContainerStream.StandardOutput, stream));
        }
        await using (var piped = await container.StartExecAsync(["true"], cancellationToken: Token))
        {
            Assert.False(piped.IsTerminal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => piped.ResizeAsync(80, 24, Token));
        }
    }

    [Fact]
    public async Task AppliesTheLayersWithTheirWhiteouts()
    {
        var (code, output, _) = await RunAsync("sh", "-c", "ls /etc/dir; cat /etc/kept; test -e /etc/removed || echo removed-gone");
        Assert.Equal(0, code);
        Assert.Equal(["b", "kept", "removed-gone"], output.TrimEnd().Split('\n'));
    }

    [Fact]
    public async Task MergesTheEnvironmentAndResolvesTheUser()
    {
        var (code, output, error) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Environment = new() { ["FROM_SPEC"] = "a b\nc", ["OVERRIDDEN"] = "spec" },
            User = "app",
            WorkingDirectory = "/work/dir",
            Command = ["sh", "-c", "id -u; id -g; pwd; echo \"$HOME|$FROM_IMAGE|$OVERRIDDEN|$HOSTNAME\"; printf '%s' \"$FROM_SPEC\" | wc -l"],
        });
        Assert.True(code == 0, error);
        string[] lines = output.TrimEnd().Split('\n');
        Assert.Equal(["1000", "1001", "/work/dir"], lines[..3]);
        Assert.Matches("^/home/app\\|image\\|spec\\|[0-9a-f]{12}$", lines[3]);
        Assert.Equal("1", lines[4].Trim());
    }

    [Fact]
    public async Task ReportsAnUnknownUserOrCommandAsDockerDoes()
    {
        var user = await RunAsync(new ContainerSpec { Image = Image, User = "nobody-here", Command = ["true"] });
        Assert.Equal(126, user.ExitCode);
        Assert.Contains("unable to find user nobody-here", user.Error);

        var command = await RunAsync("no-such-command");
        Assert.Equal(127, command.ExitCode);
        Assert.Contains("executable file not found in $PATH", command.Error);
    }

    [Fact]
    public async Task PublishesPortsAndRunsExec()
    {
        await using var container = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["nc", "-lk", "-p", "8080", "-e", "echo", "hello from the container"],
            Ports = [new PortBinding(8080)],
        });
        await container.StartAsync(cancellationToken: Token);
        int port = container.GetHostPort(8080);
        Assert.NotEqual(0, port);
        Assert.Equal(port, Assert.Single(container.Info.Ports).HostPort);

        string reply = "";
        for (int attempt = 0; attempt < 50 && reply.Length == 0; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, Token);
                using var reader = new StreamReader(client.GetStream());
                reply = await reader.ReadLineAsync(Token) ?? "";
            }
            catch (IOException) { }
            catch (SocketException) { }
            if (reply.Length == 0) await Task.Delay(100, Token);
        }
        Assert.Equal("hello from the container", reply);

        var exec = await container.ExecAsync(["sh", "-c", "echo $$ $FROM_IMAGE; id -u"], new ContainerExecOptions { User = "app" }, Token);
        Assert.Equal(0, exec.ExitCode);
        string[] lines = exec.StandardOutput.TrimEnd().Split('\n');
        Assert.NotEqual("1", lines[0].Split(' ')[0]);
        Assert.Equal("image", lines[0].Split(' ')[1]);
        Assert.Equal("1000", lines[1]);

        await container.StopAsync(TimeSpan.FromSeconds(1), Token);
        Assert.Equal(ContainerStatus.Exited, container.Info.Status);
        Assert.Empty(container.Info.Ports);
    }

    /// <summary>Polls until <paramref name="probe"/> gives a value.</summary>
    private static async Task<T> WaitForAsync<T>(Func<T?> probe, TimeSpan? timeout = null) where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            if (probe() is { } value) return value;
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(20, Token);
        }
    }

    private static async Task<string> LogTextAsync(Container container)
    {
        var text = new StringBuilder();
        await foreach (var entry in container.GetLogsAsync(cancellationToken: Token)) text.Append(entry.Text);
        return text.ToString();
    }

    [Fact]
    public async Task ChecksItsHealthAsDockerDoes()
    {
        await using var container = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sleep", "1000"],
            HealthCheck = new ContainerHealthCheck
            {
                Test = ["CMD-SHELL", "echo checked; [ -f /tmp/slow ] && sleep 5; test -f /tmp/ok"],
                Interval = TimeSpan.FromMilliseconds(200),
                Timeout = TimeSpan.FromSeconds(1),
                Retries = 2,
            },
        });
        Assert.Equal("CMD-SHELL", container.Info.HealthCheck!.Test![0]);
        Assert.Null(container.Info.Health);
        await container.StartAsync(cancellationToken: Token);
        Assert.Equal(ContainerHealthStatus.Starting, container.Info.Health!.Status);

        // Two failed checks in a row: unhealthy
        var unhealthy = await WaitForAsync(() => container.Info.Health is { Status: ContainerHealthStatus.Unhealthy } h ? h : null);
        Assert.True(unhealthy.FailingStreak >= 2);
        Assert.All(unhealthy.Log, probe => Assert.Equal((1, "checked\n"), (probe.ExitCode, probe.Output)));

        // One that passes: healthy
        await container.ExecAsync(["sh", "-c", "echo > /tmp/ok"], cancellationToken: Token);
        await container.WaitUntilHealthyAsync(Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal(0, container.Info.Health!.FailingStreak);
        Assert.InRange(container.Info.Health.Log.Count, 1, HealthMonitor.MaxLogEntries);

        // One that takes too long fails
        await container.ExecAsync(["sh", "-c", "echo > /tmp/slow"], cancellationToken: Token);
        var slow = await WaitForAsync(() => container.Info.Health!.Log.LastOrDefault(p => p.ExitCode == -1));
        Assert.Equal("Health check exceeded timeout (1s)", slow.Output);

        // Stopped: unhealthy, as Docker reports it, with its log
        await container.StopAsync(TimeSpan.Zero, Token);
        Assert.Equal(ContainerHealthStatus.Unhealthy, container.Info.Health!.Status);
        Assert.NotEmpty(container.Info.Health.Log);
    }

    [Fact]
    public async Task RestartsByItsRestartPolicy()
    {
        // on-failure:2: two restarts, then it stays exited
        await using var failing = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sh", "-c", "echo run; exit 3"], RestartPolicy = ContainerRestartPolicy.OnFailure(2) });
        await failing.StartAsync(cancellationToken: Token);
        Assert.Equal(3, (await failing.WaitAsync(Token)).ExitCode);
        var done = await WaitForAsync(() => failing.Info is { Status: ContainerStatus.Exited } info ? info : null);
        Assert.Equal((2, 3), (done.RestartCount, done.ExitCode));
        Assert.Equal(3, (await LogTextAsync(failing)).Split("run").Length - 1);

        // always: until it is stopped by hand, here while it waits to restart
        await using var always = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sh", "-c", "echo run"], RestartPolicy = ContainerRestartPolicy.Always });
        await always.StartAsync(cancellationToken: Token);
        await WaitForAsync(() => always.Info is { Status: ContainerStatus.Restarting, RestartCount: >= 2 } info ? info : null);
        Assert.Contains(always.Id, _engine.Containers.List().Select(c => c.Id));
        await Assert.ThrowsAsync<ContainerConflictException>(() => always.RemoveAsync(cancellationToken: Token));
        await always.StopAsync(cancellationToken: Token);
        var stopped = always.Info;
        Assert.Equal(ContainerStatus.Exited, stopped.Status);
        Assert.True(stopped.ManuallyStopped);
        await Task.Delay(1500, Token);
        Assert.Equal((ContainerStatus.Exited, stopped.RestartCount), (always.Info.Status, always.Info.RestartCount));

        // As Docker's daemon does when it starts: always comes back (its count from 0), unless-stopped stopped by hand
        // does not, nor on-failure without retries left
        await using var unlessStopped = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sleep", "1000"], RestartPolicy = ContainerRestartPolicy.UnlessStopped });
        await unlessStopped.StartAsync(cancellationToken: Token);
        await unlessStopped.StopAsync(TimeSpan.Zero, Token);
        var started = await _engine.Containers.StartByRestartPolicyAsync(Token);
        Assert.Equal([always.Id], started.Select(c => c.Id));
        Assert.InRange(always.Info.RestartCount, 0, 1);
        Assert.False(always.Info.ManuallyStopped);
        Assert.Equal(ContainerStatus.Exited, unlessStopped.Info.Status);
        await always.StopAsync(TimeSpan.Zero, Token);

        // A policy set after create (docker update) applies at the next end
        await using var updated = await CreateAsync("sh", "-c", "echo run; exit 1");
        await updated.UpdateRestartPolicyAsync(ContainerRestartPolicy.OnFailure(1), Token);
        Assert.Equal(ContainerRestartPolicy.OnFailure(1), updated.Info.RestartPolicy);
        await updated.StartAsync(cancellationToken: Token);
        Assert.Equal(1, (await WaitForAsync(() => updated.Info is { Status: ContainerStatus.Exited, RestartCount: 1 } info ? info : null)).ExitCode);

        await Assert.ThrowsAsync<FormatException>(() => CreateAsync(new ContainerSpec { Image = Image, Command = ["true"], AutoRemove = true, RestartPolicy = ContainerRestartPolicy.Always }));
    }

    [Fact]
    public async Task StopsWithTheStopSignalThenSigkill()
    {
        await using var trapping = await CreateAsync("sh", "-c", "trap 'echo got TERM; exit 7' TERM; while true; do sleep 0.1; done");
        await trapping.StartAsync(cancellationToken: Token);
        await Task.Delay(500, Token);
        await trapping.StopAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(7, (await trapping.WaitAsync(Token)).ExitCode);

        // PID 1 without a handler ignores SIGTERM: SIGKILL after the timeout
        await using var ignoring = await CreateAsync("sleep", "1000");
        await ignoring.StartAsync(cancellationToken: Token);
        var started = DateTimeOffset.UtcNow;
        await ignoring.StopAsync(TimeSpan.FromSeconds(1), Token);
        Assert.Equal(137, (await ignoring.WaitAsync(Token)).ExitCode);
        Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task MakesItsRootOfTheImagesLayersUnderAnOverlay()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("NUNKERNEL_CONTAINERS_SHARED_LAYERS") is "0" or "false", "the suite runs with unpacked roots");
        // Each layer an erofs image, made as the image was pulled
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_store, "layers"), "*.erofs").Length);
        var (code, output, error) = await RunAsync("sh", "-c",
            "grep ' / ' /proc/mounts | busybox cut -d' ' -f1-3; busybox stat -c '%n %a %u:%g' /tmp /home /home/app /etc/dir; " +
            "echo mine > /etc/dir/b; busybox mv /etc/dir /etc/moved && cat /etc/moved/b; ls /etc/dir 2>&1 | grep -c 'No such'");
        Assert.True(code == 0, error);
        Assert.Equal(["overlay / overlay", "/tmp 1777 0:0", "/home 755 0:0", "/home/app 755 0:0", "/etc/dir 755 0:0", "mine", "1"],
            output.TrimEnd().Split('\n'));
        // What a container writes is its own
        (code, output, _) = await RunAsync("cat", "/etc/dir/b");
        Assert.Equal((0, "b\n"), (code, output));

        // The layers' images go with the image
        foreach (var container in _engine.Containers.List(all: true)) await _engine.Containers.RemoveAsync(container.Id, force: true, Token);
        await _engine.Images.RemoveAsync(Image, cancellationToken: Token);
        Assert.Empty(Directory.GetFiles(Path.Combine(_store, "layers")));
    }

    [Fact]
    public async Task UnpacksItsRootWithoutSharedLayersAndKeepsItSo()
    {
        var spec = new ContainerSpec { Image = Image, Command = ["sh", "-c", "grep ' / ' /proc/mounts | busybox cut -d' ' -f3; ls /etc/dir; test -e /etc/removed || echo removed-gone; echo run >> /state; wc -l < /state"] };
        string id;
        await using (var unpacking = await ContainerEngine.OpenAsync(new ContainerEngineOptions { StoreDirectory = _store, ShareImageLayers = false }, Token))
        {
            await using var container = await unpacking.Containers.CreateAsync(spec with { MemoryMiB = 256 }, Token);
            id = container.Id;
            var output = new StringBuilder();
            await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
            Assert.Equal(0, (await container.WaitAsync(Token)).ExitCode);
            Assert.Equal(["ext4", "b", "removed-gone", "1"], output.ToString().TrimEnd().Split('\n'));
        }
        // A container made so (as before layers were shared) keeps its unpacked root
        await using (var again = _engine.Containers.Get(id))
        {
            var output = new StringBuilder();
            await again.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
            Assert.Equal(0, (await again.WaitAsync(Token)).ExitCode);
            Assert.Equal(["ext4", "b", "removed-gone", "2"], output.ToString().TrimEnd().Split('\n'));
        }
    }

    [Fact]
    public async Task KeepsItsFilesAcrossStarts()
    {
        await using var container = await CreateAsync("sh", "-c", "echo run >> /state; wc -l < /state");
        var output = new StringBuilder();
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        await container.WaitAsync(Token);
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        await container.WaitAsync(Token);
        Assert.Equal(["1", "2"], output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public async Task RemovesItselfWithAutoRemove()
    {
        var container = await CreateAsync(new ContainerSpec { Image = Image, Command = ["true"], AutoRemove = true, Name = "gone-soon" });
        await container.StartAsync(cancellationToken: Token);
        await container.WaitAsync(Token);
        for (int i = 0; i < 50 && _engine.Containers.Find("gone-soon") is not null; i++) await Task.Delay(100, Token);
        Assert.Null(_engine.Containers.Find("gone-soon"));
    }

    [Fact]
    public async Task RefusesTwoContainersOfOneNameAndRemovingARunningOne()
    {
        await using var container = await CreateAsync(new ContainerSpec { Image = Image, Name = "only-one", Command = ["sleep", "1000"] });
        await Assert.ThrowsAsync<ContainerConflictException>(() => CreateAsync(new ContainerSpec { Image = Image, Name = "only-one" }));
        await container.StartAsync(cancellationToken: Token);
        await Assert.ThrowsAsync<ContainerConflictException>(() => container.RemoveAsync(cancellationToken: Token));
        await container.RemoveAsync(force: true, Token);
        Assert.Null(_engine.Containers.Find("only-one"));
    }
}
