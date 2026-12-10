using System.Diagnostics;
using System.Text;

namespace Nunkernel.Containers.Test;

/// <summary>
/// Containers whose machines run in helper processes (nunc, built next to the tests), reached by other engines on
/// the store as other processes reach them (skipped without the kernel).
/// </summary>
public sealed class HelperContainerTests : IAsyncLifetime
{
    private const string Image = TestImage.Reference;
    private readonly string _store = Path.Combine(Path.GetTempPath(), "nunkernel-containers-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        Assert.SkipWhen(!File.Exists(TestImage.Helper.FileName), $"{TestImage.Helper.FileName} was not built");
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
        _engine = await OpenAsync(helper: true);
        await _engine.Images.PullAsync(Image, cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null)
        {
            // No helper outlives the test
            foreach (var container in _engine.Containers.List())
            {
                try
                {
                    var running = _engine.Containers.Get(container.Id);
                    if (container.Status == ContainerStatus.Restarting) await running.StopAsync(TimeSpan.Zero, CancellationToken.None);
                    else await running.KillAsync(cancellationToken: CancellationToken.None);
                }
                catch (Exception) { }
            }
            await _engine.DisposeAsync();
        }
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>An engine on the test's store: with the helper, or as another process that only reaches helpers.</summary>
    private Task<ContainerEngine> OpenAsync(bool helper) => ContainerEngine.OpenAsync(new ContainerEngineOptions
    {
        StoreDirectory = _store,
        HttpClient = _registry.CreateClient(),
        Credentials = new NoCredentials(),
        SandboxHelper = helper ? TestImage.Helper : null,
    }, Token);

    private Task<Container> CreateAsync(ContainerSpec spec) => _engine.Containers.CreateAsync(spec with { MemoryMiB = spec.MemoryMiB ?? 256 }, Token);

    private Task<Container> CreateAsync(params string[] command) => CreateAsync(new ContainerSpec { Image = Image, Command = command });

    [Fact]
    public async Task RunsInAHelperWithItsOutputFromTheStart()
    {
        var container = await CreateAsync("sh", "-c", "echo first; echo second >&2; exit 4");
        var output = new StringBuilder();
        await container.StartAsync((stream, data) => { lock (output) output.Append(stream == ContainerStream.StandardError ? "E:" : "O:").Append(Encoding.UTF8.GetString(data)); }, Token);
        var exit = await container.WaitAsync(Token);

        Assert.Equal(4, exit.ExitCode);
        Assert.Contains("O:first\n", output.ToString());
        Assert.Contains("E:second\n", output.ToString());
        var info = container.Info;
        Assert.Equal(ContainerStatus.Exited, info.Status);
        Assert.Equal(4, info.ExitCode);
        Assert.NotEqual(Environment.ProcessId, info.OwnerPid ?? 0);
    }

    [Fact]
    public async Task RestartsAndChecksHealthInItsHelper()
    {
        var container = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", "echo run; sleep 1; exit 2"],
            RestartPolicy = ContainerRestartPolicy.Always,
            HealthCheck = new ContainerHealthCheck { Test = ["CMD", "true"], Interval = TimeSpan.FromMilliseconds(200) },
        });
        await container.StartAsync(cancellationToken: Token);
        int helperPid = container.Info.OwnerPid!.Value;
        Assert.Equal(2, (await container.WaitAsync(Token)).ExitCode);

        // Another process sees it restarted by the same helper, and healthy
        await using var other = await OpenAsync(helper: false);
        var seen = other.Containers.Get(container.Id);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (seen.Info is not { Status: ContainerStatus.Running, RestartCount: >= 1, Health.Status: ContainerHealthStatus.Healthy })
        {
            Assert.True(DateTime.UtcNow < deadline, "not restarted and healthy");
            await Task.Delay(50, Token);
        }
        Assert.Equal(helperPid, seen.Info.OwnerPid);
        // A wait from another process ends at the end of the run going on
        Assert.Equal(2, (await seen.WaitAsync(Token).WaitAsync(TimeSpan.FromSeconds(60), Token)).ExitCode);

        // A stop from there ends the restarts, and the helper with them
        await seen.StopAsync(TimeSpan.Zero, Token);
        Assert.Equal(ContainerStatus.Exited, seen.Info.Status);
        using var helper = TryGetProcess(helperPid);
        if (helper is not null) await helper.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    private static Process? TryGetProcess(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
    }

    [Fact]
    public async Task OutlivesTheEngineThatStartedIt()
    {
        string id;
        int helperPid;
        await using (var starter = await OpenAsync(helper: true))
        {
            var container = await starter.Containers.CreateAsync(new ContainerSpec
            {
                Image = Image,
                MemoryMiB = 256,
                Command = ["nc", "-lk", "-p", "8080", "-e", "echo", "still here"],
                Ports = [new PortBinding(8080)],
            }, Token);
            await container.StartAsync(cancellationToken: Token);
            id = container.Id;
            helperPid = container.Info.OwnerPid!.Value;
        }

        // Another engine (another process, as far as the container knows) sees it, reaches it and stops it
        await using var other = await OpenAsync(helper: false);
        var found = other.Containers.Get(id);
        Assert.Equal(ContainerStatus.Running, found.Info.Status);
        var exec = await found.ExecAsync(["sh", "-c", "echo $FROM_IMAGE; id -u"], new ContainerExecOptions { User = "app" }, Token);
        Assert.Equal(0, exec.ExitCode);
        Assert.Equal("image\n1000\n", exec.StandardOutput);

        using (var client = new System.Net.Sockets.TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", found.GetHostPort(8080), Token);
            using var reader = new StreamReader(client.GetStream());
            Assert.Equal("still here", await reader.ReadLineAsync(Token));
        }

        await found.StopAsync(TimeSpan.FromSeconds(1), Token);
        Assert.Equal(ContainerStatus.Exited, found.Info.Status);
        Assert.Equal(143, found.Info.ExitCode);     // BusyBox nc handles SIGTERM
        Assert.True(await ExitsAsync(helperPid), "the helper process ended with its container");
    }

    [Fact]
    public async Task KeepsHelpersReadyAndGivesThemTheNextContainers()
    {
        var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
            SandboxHelper = TestImage.Helper,
            WarmSandboxHelpers = 1,
        }, Token);
        Container? left = null;
        int[] keptReady;
        try
        {
            // A helper gets ready (it boots a machine first, to load the kernel)
            var pool = engine.Containers.HelperPool!;
            await WaitUntilAsync(() => pool.Ready == 1, TimeSpan.FromMinutes(2));
            int ready = pool.ReadyProcessIds[0];

            // A container takes it, with its output from the start; once it stops, its helper comes back (and the
            // one started to take its place meanwhile, having served none, ends)
            var output = new StringBuilder();
            var first = await engine.Containers.CreateAsync(new ContainerSpec { Image = Image, MemoryMiB = 256, Command = ["sh", "-c", "echo one; exec sleep 1000"] }, Token);
            await first.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
            Assert.Equal(ready, first.Info.OwnerPid);
            await WaitUntilAsync(() => { lock (output) return output.ToString() == "one\n"; }, TimeSpan.FromSeconds(30));
            await Task.Delay(TimeSpan.FromSeconds(3), Token);    // past the moment another is started to take its place
            await first.StopAsync(TimeSpan.Zero, Token);
            await WaitUntilAsync(() => pool.ReadyProcessIds is [var only] && only == ready, TimeSpan.FromMinutes(2));

            // The next container is given the same helper (and its kernel), which serves it as the first
            var second = await engine.Containers.CreateAsync(new ContainerSpec { Image = Image, MemoryMiB = 256, Command = ["sleep", "1000"] }, Token);
            await second.StartAsync(cancellationToken: Token);
            Assert.Equal(ready, second.Info.OwnerPid);
            var exec = await second.ExecAsync(["sh", "-c", "echo two"], cancellationToken: Token);
            Assert.Equal("two\n", exec.StandardOutput);
            await second.KillAsync(cancellationToken: Token);
            Assert.Equal(137, (await second.WaitAsync(Token)).ExitCode);
            await WaitUntilAsync(() => pool.ReadyProcessIds is [var only] && only == ready, TimeSpan.FromSeconds(30));

            // Two at once: one takes the helper kept ready, the other a helper started for it
            var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            {
                var container = await engine.Containers.CreateAsync(new ContainerSpec { Image = Image, MemoryMiB = 256, Command = ["sleep", "1000"] }, Token);
                await container.StartAsync(cancellationToken: Token);
                return container;
            }));
            int[] owners = [.. both.Select(c => c.Info.OwnerPid!.Value)];
            Assert.Contains(ready, owners);
            Assert.NotEqual(owners[0], owners[1]);
            await both[0].KillAsync(cancellationToken: Token);
            left = both[1];
            await WaitUntilAsync(() => pool.Ready == 1, TimeSpan.FromSeconds(30));

            // A helper that ended while it waited (killed) is not given a container: another is
            using (var killed = Process.GetProcessById(pool.ReadyProcessIds[0]))
            {
                killed.Kill();
                await killed.WaitForExitAsync(Token);
            }
            var third = await engine.Containers.CreateAsync(new ContainerSpec { Image = Image, MemoryMiB = 256, Command = ["sh", "-c", "exit 7"] }, Token);
            await third.StartAsync(cancellationToken: Token);
            Assert.Equal(7, (await third.WaitAsync(Token)).ExitCode);
            await WaitUntilAsync(() => pool.Ready == 1, TimeSpan.FromSeconds(30));
            keptReady = [.. pool.ReadyProcessIds];
        }
        finally
        {
            await engine.DisposeAsync();
        }

        // The helpers kept ready end with the engine; a container goes on, and its helper ends once it stops
        foreach (int pid in keptReady) Assert.True(await ExitsAsync(pid), "a helper kept ready ended with the engine");
        var going = _engine.Containers.Get(left!.Id);
        Assert.Equal(ContainerStatus.Running, going.Info.Status);
        int leftPid = going.Info.OwnerPid!.Value;
        await going.StopAsync(TimeSpan.Zero, Token);
        Assert.True(await ExitsAsync(leftPid), "the helper of a container ended with it, its pool gone");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) throw new TimeoutException($"not so after {timeout.TotalSeconds} s");
            await Task.Delay(100, Token);
        }
    }

    [Fact]
    public async Task PassesStandardInputThroughTheHelper()
    {
        var container = await CreateAsync(new ContainerSpec { Image = Image, OpenStdin = true, Command = ["sh", "-c", "wc -c; echo done"] });
        var output = new StringBuilder();
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        var input = Assert.IsAssignableFrom<Stream>(container.StandardInput);
        await input.WriteAsync("twelve bytes"u8.ToArray(), Token);
        await input.DisposeAsync();
        Assert.Equal(0, (await container.WaitAsync(Token)).ExitCode);
        Assert.Equal("12\ndone\n", output.ToString().Replace(" ", ""));
    }

    [Fact]
    public async Task ExecsWithStandardInputAndAttachesFromAnotherEngine()
    {
        var container = await CreateAsync("sh", "-c", "while true; do echo tick; sleep 0.2; done");
        await container.StartAsync(cancellationToken: Token);

        await using var other = await OpenAsync(helper: false);
        var found = other.Containers.Get(container.Id);
        await using (var process = await found.StartExecAsync(["sh", "-c", "cat; echo err >&2; exit 3"], cancellationToken: Token))
        {
            await process.StandardInput.WriteAsync("shout\n"u8.ToArray(), Token);
            await process.StandardInput.DisposeAsync();
            var stdout = new StreamReader(process.StandardOutput).ReadToEndAsync(Token);
            var stderr = new StreamReader(process.StandardError).ReadToEndAsync(Token);
            Assert.Equal(3, (await process.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token)).ExitCode);
            Assert.Equal("shout\n", await stdout);
            Assert.Equal("err\n", await stderr);
        }

        var ticks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var attachment = await found.AttachAsync((_, data) =>
        {
            if (Encoding.UTF8.GetString(data).Contains("tick")) ticks.TrySetResult();
        }, cancellationToken: Token);
        await ticks.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await found.KillAsync("SIGKILL", Token);
        var exit = await attachment.ExitedOrDetached.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(137, exit?.ExitCode);
    }

    [Fact]
    public async Task RunsTerminalsThroughTheHelper()
    {
        var container = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Tty = true,
            OpenStdin = true,
            Command = ["sh", "-c", "stty size; read line; echo got=$line; stty size; echo err >&2; while true; do sleep 0.1; done"],
        });
        var output = new Transcript();
        await container.StartAsync(output.Handler, Token);
        await output.WaitForAsync("24 80\r\n");

        // Another engine resizes the main process's terminal and runs an exec on a terminal of its own
        await using var other = await OpenAsync(helper: false);
        var found = other.Containers.Get(container.Id);
        await found.ResizeAsync(100, 30, Token);
        var input = Assert.IsAssignableFrom<Stream>(container.StandardInput);
        await input.WriteAsync("line\r"u8.ToArray(), Token);
        await output.WaitForAsync("err\r\n");
        Assert.Equal(["24 80", "line", "got=line", "30 100", "err"], output.Lines);
        Assert.All(output.Streams, stream => Assert.Equal(ContainerStream.StandardOutput, stream));

        await using (var process = await found.StartExecAsync(["sh", "-c", "stty size; echo err >&2; read line; stty size; echo got=$line"],
            new ContainerExecOptions { Tty = true, ConsoleSize = new TerminalSize(70, 10) }, Token))
        {
            Assert.True(process.IsTerminal);
            var exec = new Transcript();
            var pumps = Task.WhenAll(exec.PumpAsync(process.StandardOutput), exec.PumpAsync(process.StandardError, ContainerStream.StandardError));
            await exec.WaitForAsync("err\r\n");
            await process.ResizeAsync(71, 11, Token);
            await process.StandardInput.DisposeAsync();    // nothing on a terminal
            await process.StandardInput.WriteAsync("x\r"u8.ToArray(), Token);
            Assert.Equal(0, (await process.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token)).ExitCode);
            await pumps;
            Assert.Equal(["10 70", "err", "x", "11 71", "got=x"], exec.Lines);
            Assert.All(exec.Streams, stream => Assert.Equal(ContainerStream.StandardOutput, stream));
        }
        await found.KillAsync("SIGKILL", Token);
    }

    [Fact]
    public async Task ReportsAFailedStartAndRemovesARunningContainerByForce()
    {
        var first = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sleep", "1000"], Ports = [new PortBinding(8080)] });
        await first.StartAsync(cancellationToken: Token);
        int port = first.GetHostPort(8080);

        var second = await CreateAsync(new ContainerSpec { Image = Image, Command = ["true"], Ports = [new PortBinding(8080, port)] });
        var e = await Assert.ThrowsAsync<ContainerException>(() => second.StartAsync(cancellationToken: Token));
        Assert.Contains("port is already allocated", e.Message);
        Assert.NotEqual(ContainerStatus.Running, second.Info.Status);

        await using var other = await OpenAsync(helper: false);
        await other.Containers.RemoveAsync(first.Id, force: true, Token);
        Assert.Null(_engine.Containers.Find(first.Id));
    }

    private static async Task<bool> ExitsAsync(int pid)
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            await Task.Delay(100);
        }
        return false;
    }
}
