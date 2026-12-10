using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Nunkernel.Containers.Registry;
using Nunkernel.Containers.Sandboxes;

namespace Nunkernel.Containers.Test;

/// <summary>
/// Containers in real machines (skipped without the kernel). The image is made here, from the guest's own BusyBox (a
/// static aarch64 binary), and served by <see cref="FakeRegistry"/>: the tests need no network.
/// </summary>
public sealed class ContainerTests : IAsyncLifetime
{
    private const string Image = FakeRegistry.Host + "/test/busybox:1";
    private readonly string _store = Path.Combine(Path.GetTempPath(), "nunkernel-containers-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        BuildImage(await GuestBusybox.Value).Push(_registry, "test/busybox", "1");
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

    // ---- The image ----

    /// <summary>The guest's /bin/busybox, read from a machine booted once for all the tests.</summary>
    private static readonly Lazy<Task<byte[]>> GuestBusybox = new(async () =>
    {
        string disk = Path.Combine(Path.GetTempPath(), "nunkernel-busybox-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            await using var sandbox = await Sandbox.BootAsync(new SandboxOptions { DiskPath = disk, MemoryMiB = 256, DiskSize = 64 << 20 }, CancellationToken.None);
            await using var process = await sandbox.Machine.SpawnAsync("/bin/busybox", ["cat", "/bin/busybox"],
                new GuestProcessOptions { User = "root", WorkingDirectory = "/" });
            await process.StandardInput.DisposeAsync();
            var bytes = new MemoryStream();
            await process.StandardOutput.CopyToAsync(bytes);
            await process.Exited;
            return bytes.ToArray();
        }
        finally
        {
            File.Delete(disk);
        }
    });

    private static readonly string[] Applets = ["sh", "cat", "echo", "env", "grep", "head", "hostname", "id", "ls", "nc", "printf", "pwd", "sleep", "test", "true", "wc"];

    /// <summary>
    /// BusyBox and its applets in /bin, a user (app, 1000:1001), and a second layer that deletes a file and
    /// replaces a directory's contents (whiteouts).
    /// </summary>
    private static FakeImage BuildImage(byte[] busybox)
    {
        var first = new TarBuilder()
            .Directory("bin")
            .File("bin/busybox", busybox, (UnixFileMode)0b111_101_101);
        foreach (string applet in Applets) first.Symlink("bin/" + applet, "busybox");
        first.Directory("etc")
            .File("etc/passwd", "root:x:0:0:root:/root:/bin/sh\napp:x:1000:1001:app:/home/app:/bin/sh\n")
            .File("etc/group", "root:x:0:\napp:x:1001:\n")
            .File("etc/removed", "this goes\n")
            .File("etc/kept", "kept\n")
            .Directory("etc/dir")
            .File("etc/dir/a", "a\n")
            .Directory("home/app")
            .Directory("tmp", (UnixFileMode)0b111_111_111 | UnixFileMode.StickyBit);
        var second = new TarBuilder()
            .Directory("etc")
            .File("etc/.wh.removed", "")
            .Directory("etc/dir")
            .File("etc/dir/.wh..wh..opq", "")
            .File("etc/dir/b", "b\n");
        return FakeImage.FromTars([first.ToArray(), second.ToArray()], new JsonObject
        {
            ["Env"] = new JsonArray("PATH=/bin", "FROM_IMAGE=image", "OVERRIDDEN=image"),
            ["Cmd"] = new JsonArray("sh"),
        });
    }
}
