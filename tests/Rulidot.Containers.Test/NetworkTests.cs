using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Rulidot.Containers.Test;

/// <summary>The store's networks: names, subnets, addresses (no machine needed).</summary>
public sealed class NetworkServiceTests : IAsyncLifetime
{
    private readonly string _store = Path.Combine(Path.GetTempPath(), "rulidot-networks-test-" + Guid.NewGuid().ToString("N"));
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync() => _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions { StoreDirectory = _store }, Token);

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private NetworkService Networks => _engine.Networks;

    private static readonly string A = new('a', 64), B = new('b', 64), C = new('c', 64);

    [Fact]
    public async Task GivesNetworksTheNextFreeSubnetAfterTheDefaultBridge()
    {
        var bridge = Assert.Single(Networks.List());
        Assert.Equal(("bridge", "172.17.0.0/16", "172.17.0.1", 16), (bridge.Name, bridge.Subnet, bridge.Gateway, bridge.PrefixLength));

        var first = await Networks.CreateAsync("first", cancellationToken: Token);
        var second = await Networks.CreateAsync("second", new NetworkCreateOptions { Labels = new Dictionary<string, string> { ["k"] = "v" }, Internal = true }, Token);
        Assert.Equal(("172.18.0.0/16", "172.18.0.1"), (first.Subnet, first.Gateway));
        Assert.Equal(("172.19.0.0/16", "172.19.0.1"), (second.Subnet, second.Gateway));
        Assert.True(second.Internal);
        Assert.Equal("v", second.Labels["k"]);

        var custom = await Networks.CreateAsync("custom", new NetworkCreateOptions { Subnet = "192.168.50.0/24", Gateway = "192.168.50.254" }, Token);
        Assert.Equal(("192.168.50.0/24", "192.168.50.254", 24), (custom.Subnet, custom.Gateway, custom.PrefixLength));

        // By name, ID and a unique beginning of it; in another engine on the store too
        Assert.Equal(first.Id, Networks.Get("first").Id);
        Assert.Equal("first", Networks.Get(first.Id).Name);
        Assert.Equal("first", Networks.Get(first.Id[..10]).Name);
        await using var other = await ContainerEngine.OpenAsync(new ContainerEngineOptions { StoreDirectory = _store }, Token);
        Assert.Equal(["bridge", "first", "second", "custom"], other.Networks.List().Select(n => n.Name));
        Assert.Equal(bridge.Id, other.Networks.Bridge.Id);
    }

    [Fact]
    public async Task RefusesTakenAndReservedNamesAndOverlappingSubnets()
    {
        await Networks.CreateAsync("taken", cancellationToken: Token);
        await Assert.ThrowsAsync<NetworkConflictException>(() => Networks.CreateAsync("taken", cancellationToken: Token));
        foreach (string reserved in (string[])["bridge", "host", "none"])
            await Assert.ThrowsAsync<NetworkConflictException>(() => Networks.CreateAsync(reserved, cancellationToken: Token));
        await Assert.ThrowsAsync<FormatException>(() => Networks.CreateAsync("bad name", cancellationToken: Token));
        await Assert.ThrowsAsync<NetworkConflictException>(() => Networks.CreateAsync("overlap", new NetworkCreateOptions { Subnet = "172.18.5.0/24" }, Token));
        // The machines' own NAT
        await Assert.ThrowsAsync<FormatException>(() => Networks.CreateAsync("nat", new NetworkCreateOptions { Subnet = "10.0.0.0/8" }, Token));
        await Assert.ThrowsAsync<FormatException>(() => Networks.CreateAsync("gw", new NetworkCreateOptions { Subnet = "192.168.7.0/24", Gateway = "192.168.8.1" }, Token));
        await Assert.ThrowsAsync<NetworkForbiddenException>(() => Networks.RemoveAsync("bridge", Token));
        await Assert.ThrowsAsync<NetworkNotFoundException>(() => Networks.RemoveAsync("nosuch", Token));
    }

    [Fact]
    public async Task GivesContainersTheFreeAddressesAndTakesThemBack()
    {
        await Networks.CreateAsync("net", cancellationToken: Token);
        Assert.Equal("172.18.0.2", (await Networks.ConnectAsync("net", A, ["a1", "a2"], cancellationToken: Token)).IPAddress);
        Assert.Equal("172.18.0.9", (await Networks.ConnectAsync("net", B, address: "172.18.0.9", cancellationToken: Token)).IPAddress);
        Assert.Equal("172.18.0.3", (await Networks.ConnectAsync("net", C, cancellationToken: Token)).IPAddress);
        await Assert.ThrowsAsync<NetworkConflictException>(() => Networks.ConnectAsync("net", A, cancellationToken: Token));
        await Assert.ThrowsAsync<NetworkConflictException>(() => Networks.ConnectAsync("net", new string('d', 64), address: "172.18.0.9", cancellationToken: Token));
        await Assert.ThrowsAsync<FormatException>(() => Networks.ConnectAsync("net", new string('d', 64), address: "172.19.0.9", cancellationToken: Token));
        // No aliases on the default bridge (it has no DNS)
        await Assert.ThrowsAsync<NetworkForbiddenException>(() => Networks.ConnectAsync("bridge", A, ["x"], cancellationToken: Token));

        var endpoint = Networks.Get("net").Endpoints.Single(e => e.ContainerId == A);
        Assert.Equal(["a1", "a2"], endpoint.Aliases);
        Assert.Equal(["net"], Networks.ListFor(A).Select(n => n.Name));

        await Networks.DisconnectAsync("net", A, Token);
        await Assert.ThrowsAsync<NetworkConflictException>(() => Networks.DisconnectAsync("net", A, Token));
        Assert.Equal("172.18.0.2", (await Networks.ConnectAsync("net", A, cancellationToken: Token)).IPAddress);

        // Networks no container is on go with prune, the default bridge never
        await Networks.CreateAsync("empty", cancellationToken: Token);
        Assert.Equal(["empty"], await Networks.PruneAsync(cancellationToken: Token));
        Assert.Equal(["bridge", "net"], Networks.List().Select(n => n.Name));
    }
}

/// <summary>Containers on networks, their machines in this process (skipped without the kernel).</summary>
public sealed class InProcessNetworkTests() : NetworkTests(helper: false);

/// <summary>Containers on networks, their machines in helper processes (skipped without the kernel or rulic).</summary>
public sealed class HelperNetworkTests() : NetworkTests(helper: true);

/// <summary>Containers of <see cref="TestImage"/> reaching each other on networks.</summary>
public abstract class NetworkTests(bool helper) : IAsyncLifetime
{
    private const string Image = TestImage.Reference;
    private readonly string _store = Path.Combine(Path.GetTempPath(), "rulidot-containers-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        Assert.SkipWhen(helper && !File.Exists(TestImage.Helper.FileName), $"{TestImage.Helper.FileName} was not built");
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
        _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
            SandboxHelper = helper ? TestImage.Helper : null,
        }, Token);
        await _engine.Images.PullAsync(Image, cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null)
        {
            foreach (var container in _engine.Containers.List())
            {
                try { await _engine.Containers.Get(container.Id).KillAsync(cancellationToken: CancellationToken.None); }
                catch (Exception) { }
            }
            await _engine.DisposeAsync();
        }
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<Container> CreateAsync(ContainerSpec spec) => _engine.Containers.CreateAsync(spec with { MemoryMiB = 256 }, Token);

    /// <summary>Runs a container to its end and removes it: its exit code and output.</summary>
    private async Task<(int ExitCode, string Output)> RunAsync(ContainerSpec spec)
    {
        var output = new StringBuilder();
        var container = await CreateAsync(spec);
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        var exit = await container.WaitAsync(Token).WaitAsync(TimeSpan.FromMinutes(2), Token);
        await container.RemoveAsync(cancellationToken: Token);
        lock (output) return (exit.ExitCode, output.ToString());
    }

    [Fact]
    public async Task ReachEachOtherByNameAliasAndAddressOnTheirNetworkOnly()
    {
        await _engine.Networks.CreateAsync("net1", cancellationToken: Token);
        var server = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Name = "server1",
            Command = ["sh", "-c", "exec nc -lk -p 7000 -e echo pong"],
            Networks = [new ContainerNetworkAttachment("net1", ["db"])],
        });
        await server.StartAsync(cancellationToken: Token);
        var info = server.Info;
        Assert.Equal("net1", info.NetworkMode);
        var endpoint = Assert.Single(info.Networks);
        Assert.Equal(("172.18.0.2", "172.18.0.1", 16), (endpoint.IPAddress, endpoint.Gateway, endpoint.PrefixLength));
        Assert.Equal(["server1", "db", info.ShortId], endpoint.DnsNames);

        // By alias, name and address; its own address is its hostname's
        var (exit, output) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", "sleep 1 | nc db 7000; sleep 1 | nc server1 7000; sleep 1 | nc 172.18.0.2 7000; grep -c \"^172.18.0.3\" /etc/hosts"],
            NetworkMode = "net1",
        });
        Assert.Equal((0, "pong\npong\npong\n1\n"), (exit, output));

        // Not from the default bridge: no name, and the address is another network's
        (exit, output) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", "nc server1 7000 </dev/null 2>/dev/null || echo no name; nc 172.18.0.2 7000 </dev/null 2>/dev/null || echo no route"],
        });
        Assert.Equal((0, "no name\nno route\n"), (exit, output));

        // A running container keeps its network; once it is gone, the network can go
        await Assert.ThrowsAsync<NetworkInUseException>(() => _engine.Networks.RemoveAsync("net1", Token));
        await server.RemoveAsync(force: true, Token);
        Assert.Empty(_engine.Networks.Get("net1").Endpoints);
        await _engine.Networks.RemoveAsync("net1", Token);
    }

    [Fact]
    public async Task ExchangeDatagramsOnTheirNetworkAndThroughPublishedUdpPorts()
    {
        await _engine.Networks.CreateAsync("net1", cancellationToken: Token);
        // Answers each datagram's sender (BusyBox nc -u -l takes one sender, then starts over)
        var server = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Name = "userver",
            Command = ["sh", "-c", "while true; do nc -u -l -p 9000 -e echo pong; done"],
            Networks = [new ContainerNetworkAttachment("net1")],
            Ports = [new PortBinding(9000, Protocol: "udp")],
        });
        await server.StartAsync(cancellationToken: Token);
        var published = Assert.Single(server.Info.Ports);
        Assert.Equal((9000, "udp"), (published.ContainerPort, published.Protocol));
        int port = server.GetHostPort(9000, "udp");
        Assert.Throws<ContainerException>(() => server.GetHostPort(9000));

        // From the host, through the published port; two clients, each with its own flow
        foreach (int client in (int[])[0, 1])
        {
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
        }

        // From another container on the network, by name and address: the answer comes back to its port
        var (exit, output) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", """
                for to in userver 172.18.0.2; do
                  for i in 1 2 3 4 5 6 7 8 9 10; do
                    r=$(echo ping | nc -u -w 1 $to 9000)
                    if [ -n "$r" ]; then echo "$to $r"; break; fi
                  done
                done
                """.ReplaceLineEndings("\n")],
            NetworkMode = "net1",
        });
        Assert.Equal((0, "userver pong\n172.18.0.2 pong\n"), (exit, output));

        // Not from the default bridge: the address is another network's
        (exit, output) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", "r=$(echo ping | nc -u -w 2 172.18.0.2 9000 2>/dev/null); echo \"[$r]\""],
        });
        Assert.Equal((0, "[]\n"), (exit, output));
        await server.RemoveAsync(force: true, Token);
    }

    [Fact]
    public async Task ReachTheDefaultBridgesContainersByAddressAndTheHostThroughTheGateway()
    {
        var server = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sh", "-c", "exec nc -lk -p 7000 -e echo pong"] });
        await server.StartAsync(cancellationToken: Token);
        var endpoint = Assert.Single(server.Info.Networks);
        Assert.Equal(("bridge", "bridge", "172.17.0.2"), (server.Info.NetworkMode, endpoint.Name, endpoint.IPAddress));
        Assert.Empty(endpoint.DnsNames);

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using var client = await listener.AcceptTcpClientAsync(Token);
                await client.GetStream().WriteAsync("host\n"u8.ToArray(), Token);
            }
        }, Token);
        var (exit, output) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", $"sleep 1 | nc 172.17.0.2 7000; sleep 1 | nc 172.17.0.1 {port}; sleep 1 | nc host.docker.internal {port}"],
        });
        Assert.Equal((0, "pong\nhost\nhost\n"), (exit, output));
        await accepted.WaitAsync(TimeSpan.FromSeconds(10), Token);

        // Network mode none: no other container
        (exit, output) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            NetworkMode = "none",
            Command = ["sh", "-c", "nc 172.17.0.2 7000 </dev/null 2>/dev/null || echo isolated"],
        });
        Assert.Equal((0, "isolated\n"), (exit, output));
        await server.RemoveAsync(force: true, Token);
    }
}
