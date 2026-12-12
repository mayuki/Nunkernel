using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Rulidot.Containers.DockerApi;

namespace Rulidot.Containers.Test;

/// <summary>
/// An engine (containers in helper processes, images from <see cref="FakeRegistry"/>) served by the Docker Engine API
/// on a socket of its own, shared by a class's tests.
/// </summary>
public sealed class DockerApiFixture : IAsyncLifetime
{
    private readonly string _store = Path.Combine(Path.GetTempPath(), "rulidot-docker-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly FakeRegistry _registry = new();
    private string? _socketPath, _pipeName;

    public ContainerEngine Engine { get; private set; } = null!;
    public DockerApiServer Server { get; private set; } = null!;

    /// <summary>Why the tests cannot run here (no kernel, rulic not built), or null.</summary>
    public string? SkipReason { get; private set; }

    /// <summary>Docker.DotNet expects a host and /pipe/name, where the CLI accepts npipe:////./pipe/name.</summary>
    public string Endpoint => _pipeName is null ? Server.Endpoints[0] : $"npipe://localhost/pipe/{_pipeName}";

    public async ValueTask InitializeAsync()
    {
        if (LinuxMachine.FindKernel() is null) SkipReason = "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)";
        else if (!File.Exists(TestImage.Helper.FileName)) SkipReason = $"{TestImage.Helper.FileName} was not built";
        if (SkipReason is not null) return;
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
        Engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
            SandboxHelper = TestImage.Helper,
            // As rulic daemon: the containers in helpers kept ready, one after another
            WarmSandboxHelpers = 1,
        });
        if (OperatingSystem.IsWindows()) _pipeName = "rulidot-test-" + Guid.NewGuid().ToString("N");
        else _socketPath = Path.Combine(_store, "docker.sock");
        Server = await DockerApiServer.StartAsync(Engine, new DockerApiOptions { UnixSocketPath = _socketPath ?? "", NamedPipeName = _pipeName ?? "" });
    }

    public async ValueTask DisposeAsync()
    {
        if (Server is not null) await Server.DisposeAsync();
        if (Engine is not null)
        {
            // No helper outlives the tests
            foreach (var container in Engine.Containers.List())
            {
                try
                {
                    var running = Engine.Containers.Get(container.Id);
                    if (container.Status == ContainerStatus.Restarting) await running.StopAsync(TimeSpan.Zero, CancellationToken.None);
                    else await running.KillAsync(cancellationToken: CancellationToken.None);
                }
                catch (Exception) { }
            }
            await Engine.DisposeAsync();
        }
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    /// <summary>A connection to the server, as a Docker client opens one.</summary>
    public async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        if (_pipeName is not null)
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cancellationToken);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath!), cancellationToken);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>An HTTP client of the API (its version).</summary>
    public HttpClient CreateClient() => new(new SocketsHttpHandler { ConnectCallback = async (_, ct) => await ConnectAsync(ct) })
    {
        BaseAddress = new Uri($"http://docker/v{DockerApiServer.ApiVersion}/"),
        Timeout = TimeSpan.FromMinutes(2),
    };
}

/// <summary>The Docker Engine API as Docker's clients use it (skipped without the kernel).</summary>
public sealed class DockerApiTests(DockerApiFixture fixture) : IClassFixture<DockerApiFixture>, IAsyncLifetime
{
    private const string Image = TestImage.Reference;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        _client = fixture.CreateClient();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _client?.Dispose();
        return ValueTask.CompletedTask;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<(int Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _client.SendAsync(request, Token);
        string text = await response.Content.ReadAsStringAsync(Token);
        return ((int)response.StatusCode, text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(text) : text);
    }

    private async Task<string> CreateAsync(JsonObject body)
    {
        var (status, created) = await SendAsync(HttpMethod.Post, "containers/create", body);
        Assert.True(status == 201, created?.ToJsonString());
        return created!["Id"]!.GetValue<string>();
    }

    [Fact]
    public async Task AnswersPingAndVersionAsDocker()
    {
        using var ping = await _client.GetAsync("/_ping", Token);
        Assert.Equal("OK", await ping.Content.ReadAsStringAsync(Token));
        Assert.Equal(DockerApiServer.ApiVersion, ping.Headers.GetValues("Api-Version").Single());

        var (_, version) = await SendAsync(HttpMethod.Get, "version");
        Assert.Equal(DockerApiServer.ApiVersion, version!["ApiVersion"]!.GetValue<string>());
        Assert.Equal(DockerApiServer.DefaultVersion, version["Version"]!.GetValue<string>());
        Assert.Equal(fixture.Engine.KernelRelease, version["KernelVersion"]!.GetValue<string>());
        Assert.Equal("arm64", version["Arch"]!.GetValue<string>());

        // An older API version in the path is served too
        var (status, info) = await SendAsync(HttpMethod.Get, "/v1.24/info");
        Assert.Equal(200, status);
        Assert.Equal("linux", info!["OSType"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReportsErrorsWithDockersStatusAndMessage()
    {
        var (status, body) = await SendAsync(HttpMethod.Get, "containers/nosuch/json");
        Assert.Equal(404, status);
        Assert.Equal("No such container: nosuch", body!["message"]!.GetValue<string>());

        (status, body) = await SendAsync(HttpMethod.Get, "images/registry.test/test/nosuch:1/json");
        Assert.Equal(404, status);
        Assert.Equal("No such image: registry.test/test/nosuch:1", body!["message"]!.GetValue<string>());

        (status, body) = await SendAsync(HttpMethod.Get, "volumes/nosuch");
        Assert.Equal(404, status);
        Assert.Equal("get nosuch: no such volume", body!["message"]!.GetValue<string>());

        (status, _) = await SendAsync(HttpMethod.Get, "no/such/endpoint");
        Assert.Equal(404, status);

        await PullAsync();
        (status, body) = await SendAsync(HttpMethod.Post, "containers/create", new JsonObject { ["Image"] = Image, ["Cmd"] = new JsonArray("true"), ["HostConfig"] = new JsonObject { ["Binds"] = new JsonArray("volume:relative") } });
        Assert.True(status == 400, body?.ToJsonString());
    }

    [Fact]
    public async Task RunsAContainerAsDockerRunDoes()
    {
        await PullAsync();
        // docker run --rm: create, attach, wait for the removal, start; the output comes from the first byte
        string id = await CreateAsync(new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sh", "-c", "echo out; echo err >&2; exit 3"),
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Labels"] = new JsonObject { ["test"] = "run" },
            ["HostConfig"] = new JsonObject { ["AutoRemove"] = true },
        });
        await using var attach = await HijackAsync($"containers/{id}/attach?stream=1&stdout=1&stderr=1", null);
        using var wait = new HttpRequestMessage(HttpMethod.Post, $"containers/{id}/wait?condition=removed");
        using var waited = await _client.SendAsync(wait, HttpCompletionOption.ResponseHeadersRead, Token);
        waited.EnsureSuccessStatusCode();
        var (status, _) = await SendAsync(HttpMethod.Post, $"containers/{id}/start");
        Assert.Equal(204, status);

        var frames = await ReadFramesAsync(attach);
        Assert.Equal("out\n", frames.Stdout);
        Assert.Equal("err\n", frames.Stderr);
        var result = JsonNode.Parse(await waited.Content.ReadAsStringAsync(Token))!;
        Assert.Equal(3, result["StatusCode"]!.GetValue<int>());
        Assert.Null(fixture.Engine.Containers.Find(id));
    }

    [Fact]
    public async Task ExecsOnTheConnectionItTakesOverAfterARequestWithABody()
    {
        await PullAsync();
        string id = await CreateAsync(new JsonObject { ["Image"] = Image, ["Cmd"] = new JsonArray("sleep", "60") });
        try
        {
            Assert.Equal(204, (await SendAsync(HttpMethod.Post, $"containers/{id}/start")).Status);
            var (status, exec) = await SendAsync(HttpMethod.Post, $"containers/{id}/exec", new JsonObject
            {
                // Named pipes cannot half-close. Read one line there, and exercise EOF on sockets.
                ["Cmd"] = new JsonArray("sh", "-c", OperatingSystem.IsWindows()
                    ? "head -n 1; echo err >&2; exit 5"
                    : "cat; echo err >&2; exit 5"),
                ["AttachStdin"] = true,
                ["AttachStdout"] = true,
                ["AttachStderr"] = true,
            });
            Assert.Equal(201, status);
            string execId = exec!["Id"]!.GetValue<string>();

            // POST /exec/{id}/start has a JSON body and asks for the upgrade: the server answers 101 all the same
            await using (var stream = await HijackAsync($"exec/{execId}/start", new JsonObject { ["Detach"] = false, ["Tty"] = false }))
            {
                await stream.WriteAsync("piped\n"u8.ToArray(), Token);
                if (stream.Inner is NetworkStream network) network.Socket.Shutdown(SocketShutdown.Send);
                var frames = await ReadFramesAsync(stream);
                Assert.Equal("piped\n", frames.Stdout);
                Assert.Equal("err\n", frames.Stderr);
            }
            var (_, inspect) = await SendAsync(HttpMethod.Get, $"exec/{execId}/json");
            Assert.Equal(5, inspect!["ExitCode"]!.GetValue<int>());
            Assert.False(inspect["Running"]!.GetValue<bool>());
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"containers/{id}?force=1");
        }
    }

    [Fact]
    public async Task RunsTerminalsAsDockerRunAndExecWithTtyDo()
    {
        await PullAsync();
        // docker run -it: create with a terminal and its size, attach with stdin, start, resize
        string id = await CreateAsync(new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sh", "-c", "stty size; tty; read line; echo got=$line; stty size; while true; do sleep 0.1; done"),
            ["Tty"] = true,
            ["OpenStdin"] = true,
            ["StdinOnce"] = true,
            ["AttachStdin"] = true,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["HostConfig"] = new JsonObject { ["ConsoleSize"] = new JsonArray(30, 100) },
        });
        try
        {
            var text = new StringBuilder();
            await using (var attach = await HijackAsync($"containers/{id}/attach?stream=1&stdin=1&stdout=1&stderr=1", null))
            {
                Assert.Equal(204, (await SendAsync(HttpMethod.Post, $"containers/{id}/start")).Status);
                await ReadUntilAsync(attach, text, "30 100\r\n");
                Assert.Equal(200, (await SendAsync(HttpMethod.Post, $"containers/{id}/resize?h=40&w=120")).Status);
                await attach.WriteAsync("hi\r"u8.ToArray(), Token);
                await ReadUntilAsync(attach, text, "40 120\r\n");
                // The detach keys end the attachment, not the container
                await attach.WriteAsync(new byte[] { 0x10, 0x11 }, Token);
                byte[] rest = new byte[256];
                while (await attach.ReadAsync(rest, Token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token) > 0) { }
            }
            string[] lines = text.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("30 100", lines[0]);
            Assert.StartsWith("/dev/pts/", lines[1]);
            Assert.Equal(["hi", "got=hi", "40 120"], lines[2..]);
            var (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{id}/json");
            Assert.True(inspect!["State"]!["Running"]!.GetValue<bool>());
            Assert.True(inspect["Config"]!["Tty"]!.GetValue<bool>());
            Assert.Equal("[30,100]", inspect["HostConfig"]!["ConsoleSize"]!.ToJsonString());

            // docker exec -it: a terminal of its own, its size at the start, resized as it runs; raw output
            var (status, exec) = await SendAsync(HttpMethod.Post, $"containers/{id}/exec", new JsonObject
            {
                ["Cmd"] = new JsonArray("sh", "-c", "stty size; echo err >&2; read l; stty size"),
                ["Tty"] = true,
                ["AttachStdin"] = true,
                ["AttachStdout"] = true,
                ["AttachStderr"] = true,
                ["ConsoleSize"] = new JsonArray(10, 70),
            });
            Assert.Equal(201, status);
            string execId = exec!["Id"]!.GetValue<string>();
            var execText = new StringBuilder();
            await using (var stream = await HijackAsync($"exec/{execId}/start", new JsonObject { ["Detach"] = false, ["Tty"] = true, ["ConsoleSize"] = new JsonArray(10, 70) }))
            {
                await ReadUntilAsync(stream, execText, "err\r\n");
                Assert.Equal(200, (await SendAsync(HttpMethod.Post, $"exec/{execId}/resize?h=11&w=71")).Status);
                await stream.WriteAsync("x\r"u8.ToArray(), Token);
                byte[] buffer = new byte[256];
                int n;
                while ((n = await stream.ReadAsync(buffer, Token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token)) > 0) execText.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
            Assert.Equal(["10 70", "err", "x", "11 71"], execText.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
            var (_, execInspect) = await SendAsync(HttpMethod.Get, $"exec/{execId}/json");
            Assert.Equal(0, execInspect!["ExitCode"]!.GetValue<int>());
            Assert.True(execInspect["ProcessConfig"]!["tty"]!.GetValue<bool>());
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"containers/{id}?force=1");
        }
    }

    /// <summary>Reads a raw stream (a terminal's) into <paramref name="text"/> until it has <paramref name="expected"/>.</summary>
    [Fact]
    public async Task ReportsHealthAndRestartsAsDockerDoes()
    {
        await PullAsync();
        var (status, error) = await SendAsync(HttpMethod.Post, "containers/create", new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("true"),
            ["HostConfig"] = new JsonObject { ["AutoRemove"] = true, ["RestartPolicy"] = new JsonObject { ["Name"] = "always" } },
        });
        Assert.Equal(400, status);
        Assert.Contains("restart policy", error!["message"]!.GetValue<string>());

        long since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1;
        string id = await CreateAsync(new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sh", "-c", "while [ ! -f /tmp/stop ]; do sleep 0.1; done; exit 2"),
            ["Healthcheck"] = new JsonObject { ["Test"] = new JsonArray("CMD-SHELL", "test -f /tmp/ok"), ["Interval"] = 200_000_000L, ["Retries"] = 1 },
            ["HostConfig"] = new JsonObject { ["RestartPolicy"] = new JsonObject { ["Name"] = "on-failure", ["MaximumRetryCount"] = 1 } },
        });
        var (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{id}/json");
        Assert.Equal("on-failure", inspect!["HostConfig"]!["RestartPolicy"]!["Name"]!.GetValue<string>());
        Assert.Equal(1, inspect["HostConfig"]!["RestartPolicy"]!["MaximumRetryCount"]!.GetValue<int>());
        Assert.Equal(200_000_000L, inspect["Config"]!["Healthcheck"]!["Interval"]!.GetValue<long>());
        Assert.Equal("CMD-SHELL", inspect["Config"]!["Healthcheck"]!["Test"]![0]!.GetValue<string>());

        (status, _) = await SendAsync(HttpMethod.Post, $"containers/{id}/start");
        Assert.Equal(204, status);
        inspect = await WaitForInspectAsync(id, i => i["State"]!["Health"]?["Status"]?.GetValue<string>() == "unhealthy");
        Assert.Equal(1, inspect["State"]!["Health"]!["Log"]![0]!["ExitCode"]!.GetValue<int>());
        var container = fixture.Engine.Containers.Get(id);
        await container.ExecAsync(["sh", "-c", "echo > /tmp/ok"], cancellationToken: Token);
        await WaitForInspectAsync(id, i => i["State"]!["Health"]?["Status"]?.GetValue<string>() == "healthy");
        var (_, healthy) = await SendAsync(HttpMethod.Get, "containers/json?filters=" + Uri.EscapeDataString("{\"health\":[\"healthy\"]}"));
        var row = Assert.Single(healthy!.AsArray(), c => c!["Id"]!.GetValue<string>() == id)!;
        Assert.EndsWith("(healthy)", row["Status"]!.GetValue<string>());

        // It ends with 2: restarted once (on-failure:1), it ends again, and stays exited
        await container.ExecAsync(["sh", "-c", "echo > /tmp/stop"], cancellationToken: Token);
        inspect = await WaitForInspectAsync(id, i => i["State"]!["Status"]!.GetValue<string>() == "exited");
        Assert.Equal(1, inspect["RestartCount"]!.GetValue<int>());
        Assert.Equal(2, inspect["State"]!["ExitCode"]!.GetValue<int>());
        Assert.Equal("unhealthy", inspect["State"]!["Health"]!["Status"]!.GetValue<string>());

        long until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1;
        using var events = await _client.GetAsync($"events?since={since}&until={until}&filters={Uri.EscapeDataString($"{{\"container\":[\"{id}\"]}}")}", Token);
        var actions = (await events.Content.ReadAsStringAsync(Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!["Action"]!.GetValue<string>()).ToList();
        string[] expected = ["create", "start", "health_status: unhealthy", "health_status: healthy", "die", "start", "die"];
        int at = 0;
        foreach (string action in actions) if (at < expected.Length && action == expected[at]) at++;
        Assert.True(at == expected.Length, string.Join(", ", actions));

        // docker update --restart: the zeros the CLI sends for the resources are not changes
        var (updateStatus, updated) = await SendAsync(HttpMethod.Post, $"containers/{id}/update", new JsonObject
        {
            ["RestartPolicy"] = new JsonObject { ["Name"] = "unless-stopped", ["MaximumRetryCount"] = 0 },
            ["CpuShares"] = 0,
            ["Memory"] = 0,
            ["Devices"] = null,
        });
        Assert.Equal(200, updateStatus);
        Assert.Empty(updated!["Warnings"]!.AsArray());
        (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{id}/json");
        Assert.Equal("unless-stopped", inspect!["HostConfig"]!["RestartPolicy"]!["Name"]!.GetValue<string>());
        (updateStatus, _) = await SendAsync(HttpMethod.Post, $"containers/{id}/update", new JsonObject { ["Memory"] = 1L << 30 });
        Assert.Equal(501, updateStatus);
        await SendAsync(HttpMethod.Delete, $"containers/{id}");
    }

    [Fact]
    public async Task PublishesUdpPortsAsDockerRunWithUdpDoes()
    {
        await PullAsync();
        // docker run -d -p 127.0.0.1::9000/udp
        string id = await CreateAsync(new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sh", "-c", "while true; do nc -u -l -p 9000 -e echo pong; done"),
            ["ExposedPorts"] = new JsonObject { ["9000/udp"] = new JsonObject() },
            ["HostConfig"] = new JsonObject
            {
                ["PortBindings"] = new JsonObject { ["9000/udp"] = new JsonArray(new JsonObject { ["HostIp"] = "127.0.0.1", ["HostPort"] = "" }) },
            },
        });
        var (status, _) = await SendAsync(HttpMethod.Post, $"containers/{id}/start");
        Assert.Equal(204, status);
        var (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{id}/json");
        var binding = inspect!["NetworkSettings"]!["Ports"]!["9000/udp"]![0]!;
        Assert.Equal("127.0.0.1", binding["HostIp"]!.GetValue<string>());
        int port = int.Parse(binding["HostPort"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        var (_, list) = await SendAsync(HttpMethod.Get, $"containers/json?filters={Uri.EscapeDataString($$"""{"id":["{{id}}"]}""")}");
        var summary = list!.AsArray().Single()!["Ports"]!.AsArray().Single()!;
        Assert.Equal(("udp", 9000, port), (summary["Type"]!.GetValue<string>(), summary["PrivatePort"]!.GetValue<int>(), summary["PublicPort"]!.GetValue<int>()));

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string reply = "";
        for (int attempt = 0; attempt < 60 && reply.Length == 0; attempt++)
        {
            await udp.SendAsync("ping"u8.ToArray(), new IPEndPoint(IPAddress.Loopback, port), Token);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Token);
            wait.CancelAfter(TimeSpan.FromMilliseconds(500));
            try { reply = Encoding.UTF8.GetString((await udp.ReceiveAsync(wait.Token)).Buffer); }
            catch (OperationCanceledException) when (!Token.IsCancellationRequested) { }
            catch (SocketException) { }
        }
        Assert.Equal("pong\n", reply);
        await SendAsync(HttpMethod.Delete, $"containers/{id}?force=1");
    }

    private async Task<JsonNode> WaitForInspectAsync(string id, Func<JsonNode, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{id}/json");
            if (condition(inspect!)) return inspect!;
            Assert.True(DateTime.UtcNow < deadline, inspect!.ToJsonString());
            await Task.Delay(100, Token);
        }
    }

    private static async Task ReadUntilAsync(Stream stream, StringBuilder text, string expected)
    {
        byte[] buffer = new byte[4096];
        while (!text.ToString().Contains(expected, StringComparison.Ordinal))
        {
            int n;
            try { n = await stream.ReadAsync(buffer, Token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token); }
            catch (TimeoutException) { throw new TimeoutException($"no \"{expected}\" in 30 s: \"{text}\""); }
            if (n == 0) throw new EndOfStreamException($"the stream ended before \"{expected}\": \"{text}\"");
            text.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
    }

    [Fact]
    public async Task CopiesArchivesWithAbsoluteNamesAndStatsPaths()
    {
        await PullAsync();
        string id = await CreateAsync(new JsonObject { ["Image"] = Image, ["Cmd"] = new JsonArray("true") });
        try
        {
            // As Testcontainers copies: to /, the entries' names absolute, their directories not in the archive
            var tar = new MemoryStream();
            await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "/data/new/hello.txt") { DataStream = new MemoryStream("hello\n"u8.ToArray()), Mode = (UnixFileMode)0b110_100_100 };
                await writer.WriteEntryAsync(entry, Token);
            }
            using (var put = new HttpRequestMessage(HttpMethod.Put, $"containers/{id}/archive?path=/") { Content = new ByteArrayContent(tar.ToArray()) })
            using (var response = await _client.SendAsync(put, Token))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using (var head = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"containers/{id}/archive?path=/data/new/hello.txt"), Token))
            {
                Assert.Equal(HttpStatusCode.OK, head.StatusCode);
                var stat = JsonNode.Parse(Convert.FromBase64String(head.Headers.GetValues("X-Docker-Container-Path-Stat").Single()))!;
                Assert.Equal("hello.txt", stat["name"]!.GetValue<string>());
                Assert.Equal(6, stat["size"]!.GetValue<long>());
                Assert.Equal(0b110_100_100u, stat["mode"]!.GetValue<uint>());
            }
            using (var dir = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"containers/{id}/archive?path=/data"), Token))
            {
                var stat = JsonNode.Parse(Convert.FromBase64String(dir.Headers.GetValues("X-Docker-Container-Path-Stat").Single()))!;
                Assert.NotEqual(0u, stat["mode"]!.GetValue<uint>() & (1u << 31)); // Go's ModeDir
            }

            using var get = await _client.GetAsync($"containers/{id}/archive?path=/data/new/hello.txt", Token);
            Assert.Equal("application/x-tar", get.Content.Headers.ContentType?.MediaType);
            await using var reader = new TarReader(await get.Content.ReadAsStreamAsync(Token));
            var copied = await reader.GetNextEntryAsync(cancellationToken: Token);
            Assert.Equal("hello.txt", copied!.Name);
            Assert.Equal("hello\n", await new StreamReader(copied.DataStream!).ReadToEndAsync(Token));

            var (status, missing) = await SendAsync(HttpMethod.Get, $"containers/{id}/archive?path=/no/such/file");
            Assert.Equal(404, status);
            Assert.Contains("/no/such/file", missing!["message"]!.GetValue<string>());
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"containers/{id}?force=1");
        }
    }

    [Fact]
    public async Task ReapsWhatTheReaperWasToldOfOnceItsClientHasGone()
    {
        await PullAsync();
        // Testcontainers' Ryuk: served by the server itself, with no image
        string reaper = await CreateAsync(new JsonObject
        {
            ["Image"] = "testcontainers/ryuk:0.14.0",
            ["Env"] = new JsonArray("RYUK_RECONNECTION_TIMEOUT=1s"),
            ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
            ["HostConfig"] = new JsonObject
            {
                ["AutoRemove"] = true,
                ["Privileged"] = true,
                ["PortBindings"] = new JsonObject { ["8080/tcp"] = new JsonArray(new JsonObject { ["HostPort"] = "" }) },
            },
        });
        Assert.Equal(204, (await SendAsync(HttpMethod.Post, $"containers/{reaper}/start")).Status);
        var (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{reaper}/json");
        int port = int.Parse(inspect!["NetworkSettings"]!["Ports"]!["8080/tcp"]![0]!["HostPort"]!.GetValue<string>());
        using (var logs = await _client.GetAsync($"containers/{reaper}/logs?stdout=1&stderr=1", Token))
            Assert.Contains("Started", Encoding.UTF8.GetString(await logs.Content.ReadAsByteArrayAsync(Token)));

        string labelled = await CreateAsync(new JsonObject { ["Image"] = Image, ["Cmd"] = new JsonArray("true"), ["Labels"] = new JsonObject { ["rulidot.test"] = "reap" } });
        string kept = await CreateAsync(new JsonObject { ["Image"] = Image, ["Cmd"] = new JsonArray("true"), ["Labels"] = new JsonObject { ["rulidot.test"] = "keep" } });
        await fixture.Engine.Volumes.CreateAsync("reaped", new Dictionary<string, string> { ["rulidot.test"] = "reap" }, Token);
        await fixture.Engine.Networks.CreateAsync("reaped-net", new NetworkCreateOptions { Labels = new Dictionary<string, string> { ["rulidot.test"] = "reap" } }, Token);
        try
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port, Token);
                var stream = client.GetStream();
                await stream.WriteAsync("label=rulidot.test=reap\n"u8.ToArray(), Token);
                byte[] ack = new byte[4];
                await stream.ReadExactlyAsync(ack, Token);
                Assert.Equal("ACK\n", Encoding.ASCII.GetString(ack));
            }
            for (int i = 0; i < 100 && (fixture.Engine.Containers.Find(labelled) is not null || fixture.Engine.Volumes.Find("reaped") is not null); i++)
                await Task.Delay(100, Token);
            Assert.Null(fixture.Engine.Containers.Find(labelled));
            Assert.Null(fixture.Engine.Volumes.Find("reaped"));
            Assert.Null(fixture.Engine.Networks.Find("reaped-net"));
            Assert.NotNull(fixture.Engine.Containers.Find(kept));
            // It ended, and went (AutoRemove)
            Assert.Equal(404, (await SendAsync(HttpMethod.Get, $"containers/{reaper}/json")).Status);
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"containers/{kept}?force=1");
            await SendAsync(HttpMethod.Delete, $"containers/{reaper}?force=1");
        }
    }

    [Fact]
    public async Task ConnectsTheContainersOfANetworkAsDockersEndpointsConfigSays()
    {
        await PullAsync();
        var (status, created) = await SendAsync(HttpMethod.Post, "networks/create", new JsonObject
        {
            ["Name"] = "apinet",
            ["Driver"] = "bridge",
            ["Labels"] = new JsonObject { ["test"] = "network" },
            ["IPAM"] = new JsonObject { ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = "192.168.77.0/24" }) },
        });
        Assert.True(status == 201, created?.ToJsonString());
        string networkId = created!["Id"]!.GetValue<string>();
        Assert.Equal(409, (await SendAsync(HttpMethod.Post, "networks/create", new JsonObject { ["Name"] = "apinet" })).Status);

        // As Testcontainers creates them: no NetworkMode, the network and aliases in NetworkingConfig
        string server = await CreateAsync(new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sh", "-c", "exec nc -lk -p 7000 -e echo pong"),
            ["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = new JsonObject { ["apinet"] = new JsonObject { ["Aliases"] = new JsonArray("svc") } } },
        });
        string client = await CreateAsync(new JsonObject { ["Image"] = Image, ["Cmd"] = new JsonArray("sleep", "60"), ["HostConfig"] = new JsonObject { ["NetworkMode"] = "apinet" } });
        try
        {
            Assert.Equal(204, (await SendAsync(HttpMethod.Post, $"containers/{server}/start")).Status);
            Assert.Equal(204, (await SendAsync(HttpMethod.Post, $"containers/{client}/start")).Status);
            var (_, inspect) = await SendAsync(HttpMethod.Get, $"containers/{server}/json");
            Assert.Equal("apinet", inspect!["HostConfig"]!["NetworkMode"]!.GetValue<string>());
            var endpoint = inspect["NetworkSettings"]!["Networks"]!["apinet"]!;
            Assert.Equal("192.168.77.2", endpoint["IPAddress"]!.GetValue<string>());
            Assert.Equal("192.168.77.1", endpoint["Gateway"]!.GetValue<string>());
            Assert.Equal(networkId, endpoint["NetworkID"]!.GetValue<string>());
            Assert.Equal("02:42:c0:a8:4d:02", endpoint["MacAddress"]!.GetValue<string>());
            Assert.Contains("svc", endpoint["Aliases"]!.AsArray().Select(a => a!.GetValue<string>()));
            // The default bridge's fields are empty off it
            Assert.Equal("", inspect["NetworkSettings"]!["IPAddress"]!.GetValue<string>());

            var (_, network) = await SendAsync(HttpMethod.Get, "networks/apinet");
            Assert.Equal("192.168.77.0/24", network!["IPAM"]!["Config"]![0]!["Subnet"]!.GetValue<string>());
            Assert.Equal("192.168.77.2/24", network["Containers"]![server]!["IPv4Address"]!.GetValue<string>());
            var (_, listed) = await SendAsync(HttpMethod.Get, $"networks?filters={Uri.EscapeDataString("{\"label\":[\"test=network\"]}")}");
            Assert.Equal(["apinet"], listed!.AsArray().Select(n => n!["Name"]!.GetValue<string>()));

            var (_, exec) = await SendAsync(HttpMethod.Post, $"containers/{client}/exec", new JsonObject
            {
                ["Cmd"] = new JsonArray("sh", "-c", "sleep 1 | nc svc 7000"),
                ["AttachStdout"] = true,
                ["AttachStderr"] = true,
            });
            await using (var stream = await HijackAsync($"exec/{exec!["Id"]!.GetValue<string>()}/start", new JsonObject { ["Detach"] = false }))
                Assert.Equal("pong\n", (await ReadFramesAsync(stream)).Stdout);

            // In use while they run
            Assert.Equal(403, (await SendAsync(HttpMethod.Delete, "networks/apinet")).Status);
            Assert.Equal(403, (await SendAsync(HttpMethod.Delete, "networks/bridge")).Status);
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"containers/{server}?force=1");
            await SendAsync(HttpMethod.Delete, $"containers/{client}?force=1");
        }
        Assert.Equal(204, (await SendAsync(HttpMethod.Delete, $"networks/{networkId[..12]}")).Status);
        Assert.Equal(404, (await SendAsync(HttpMethod.Get, "networks/apinet")).Status);
    }

    private async Task PullAsync()
    {
        using var response = await _client.PostAsync($"images/create?fromImage={Uri.EscapeDataString(Image)}", null, Token);
        string text = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.IsSuccessStatusCode && !text.Contains("\"error\""), text);
    }

    /// <summary>Sends a request that takes the connection over (as Docker's clients send them: <c>Upgrade: tcp</c>), and expects 101.</summary>
    private async Task<HijackedConnection> HijackAsync(string path, JsonNode? body)
    {
        var stream = await fixture.ConnectAsync(Token);
        byte[] content = body is null ? [] : Encoding.UTF8.GetBytes(body.ToJsonString());
        string head = $"POST /v{DockerApiServer.ApiVersion}/{path} HTTP/1.1\r\nHost: docker\r\nUpgrade: tcp\r\nConnection: Upgrade\r\n"
            + (body is null ? "" : $"Content-Type: application/json\r\nContent-Length: {content.Length}\r\n") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), Token);
        await stream.WriteAsync(content, Token);
        var response = new StringBuilder();
        while (!response.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int b = stream.ReadByte();
            if (b < 0) throw new EndOfStreamException(response.ToString());
            response.Append((char)b);
        }
        Assert.StartsWith("HTTP/1.1 101", response.ToString());
        Assert.Contains("Upgrade: tcp", response.ToString());
        return new HijackedConnection(stream);
    }

    /// <summary>Reads Docker's multiplexed stream to its end.</summary>
    private static async Task<(string Stdout, string Stderr)> ReadFramesAsync(HijackedConnection connection)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        byte[] header = new byte[8];
        while (true)
        {
            try { await connection.ReadExactlyAsync(header, Token); }
            catch (EndOfStreamException) { break; }
            byte[] payload = new byte[BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4))];
            await connection.ReadExactlyAsync(payload, Token);
            (header[0] == 2 ? stderr : stdout).Append(Encoding.UTF8.GetString(payload));
        }
        return (stdout.ToString(), stderr.ToString());
    }

    private sealed class HijackedConnection(Stream inner) : Stream
    {
        public Stream Inner => inner;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override async ValueTask DisposeAsync() => await inner.DisposeAsync();
    }
}

/// <summary>Testcontainers for .NET on the Docker Engine API, its Ryuk included (skipped without the kernel).</summary>
public sealed class TestcontainersTests(DockerApiFixture fixture) : IClassFixture<DockerApiFixture>, IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ContainerBuilder Builder() => new ContainerBuilder(TestImage.Reference).WithDockerEndpoint(fixture.Endpoint);

    [Fact]
    public async Task RunsAGenericContainer()
    {
        await using var container = Builder()
            .WithCommand("sh", "-c", "echo ready; exec nc -lk -p 8080 -e echo hello from the container")
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("ready"))
            .Build();
        await container.StartAsync(Token);
        Assert.Equal(TestcontainersStates.Running, container.State);

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(container.Hostname, container.GetMappedPublicPort(8080), Token);
            using var reader = new StreamReader(client.GetStream());
            Assert.Equal("hello from the container", await reader.ReadLineAsync(Token));
        }

        var exec = await container.ExecAsync(["sh", "-c", "echo out; echo err >&2; exit 3"], Token);
        Assert.Equal(3, exec.ExitCode);
        Assert.Equal("out\n", exec.Stdout);
        Assert.Equal("err\n", exec.Stderr);

        await container.CopyAsync("copied\n"u8.ToArray(), "/tmp/dir/copied.txt", ct: Token);
        Assert.Equal("copied\n", Encoding.UTF8.GetString(await container.ReadFileAsync("/tmp/dir/copied.txt", Token)));

        var (stdout, _) = await container.GetLogsAsync(ct: Token);
        Assert.Contains("ready", stdout);

        // Its label tells Ryuk (the server's) what to reap
        var info = fixture.Engine.Containers.Get(container.Id).Info;
        Assert.Contains(info.Labels, l => l.Key == "org.testcontainers.resource-reaper-session");

        string id = container.Id;
        await container.StopAsync(Token);
        await container.DisposeAsync();
        Assert.Null(fixture.Engine.Containers.Find(id));
    }

    [Fact]
    public async Task WaitsUntilTheContainerIsHealthy()
    {
        await using var container = Builder()
            .WithCommand("sh", "-c", "echo > /tmp/ready; exec sleep 60")
            .WithCreateParameterModifier(parameters => parameters.Healthcheck = new Docker.DotNet.Models.HealthcheckConfig
            {
                Test = ["CMD-SHELL", "test -f /tmp/ready"],
                Interval = TimeSpan.FromMilliseconds(200),
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
            .Build();
        await container.StartAsync(Token);
        Assert.Equal(ContainerHealthStatus.Healthy, fixture.Engine.Containers.Get(container.Id).Info.Health!.Status);
    }

    [Fact]
    public async Task ConnectsContainersOnANetworkByTheirAliases()
    {
        await using var network = new NetworkBuilder().WithDockerEndpoint(fixture.Endpoint).Build();
        await network.CreateAsync(Token);
        await using var server = Builder()
            .WithNetwork(network)
            .WithNetworkAliases("server")
            .WithCommand("sh", "-c", "echo ready; exec nc -lk -p 7000 -e echo pong")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("ready"))
            .Build();
        await using var client = Builder().WithNetwork(network).WithCommand("sleep", "60").Build();
        await Task.WhenAll(server.StartAsync(Token), client.StartAsync(Token));

        Assert.StartsWith("172.", server.IpAddress);
        var result = await client.ExecAsync(["sh", "-c", $"sleep 1 | nc server 7000; sleep 1 | nc {server.IpAddress} 7000"], Token);
        Assert.Equal("pong\npong\n", result.Stdout);

        // The network goes with them (with their reaper's label, too)
        string name = network.Name;
        Assert.Contains(fixture.Engine.Networks.Get(name).Labels, l => l.Key == "org.testcontainers.resource-reaper-session");
        await client.DisposeAsync();
        await server.DisposeAsync();
        await network.DisposeAsync();
        Assert.Null(fixture.Engine.Networks.Find(name));
    }

    [Fact]
    public async Task ReportsTheExitCodeOfAContainerThatEnds()
    {
        await using var container = Builder()
            .WithCommand("sh", "-c", "echo bye; exit 4")
            // A container meant to end (Running, the default, fails once it has, whatever it logged)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("bye", o => o.WithMode(WaitStrategyMode.OneShot)))
            .Build();
        await container.StartAsync(Token);
        Assert.Equal(4, await container.GetExitCodeAsync(Token));
    }
}
