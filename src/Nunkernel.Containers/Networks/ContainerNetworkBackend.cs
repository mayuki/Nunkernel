using System.Net;
using System.Net.Sockets;
using Nunkernel.Networking;

namespace Nunkernel.Containers;

/// <summary>
/// A container's machine's transport (its <see cref="NetStack"/>'s backend): what the container reaches at an address
/// and what its DNS answers. On a network of the store, a running member's address is that container's guest (its
/// port reached through its machine, wherever that runs), the gateway is the host's loopback, other addresses of the
/// subnet are unreachable, and the members' names and aliases resolve to their addresses (user networks). UDP to a
/// member reaches its guest from this container's address on the network (<see cref="PeerDatagramFlow"/>). Anything
/// else goes out through this machine's sockets, unless the container's networks are all internal (or it has none).
/// </summary>
internal sealed class ContainerNetworkBackend(ContainerService containers, NetworkService networks, string containerId, bool noNetwork) : INetworkBackend
{
    /// <summary>The address the machine's own gateway (10.0.2.2) stands for: the host, as <c>host.docker.internal</c>.</summary>
    internal const string MachineGateway = "10.0.2.2";

    private readonly SocketNetworkBackend _outside = new();
    private readonly Lock _lock = new();
    private readonly HashSet<StreamFlow> _flows = [];
    private readonly HashSet<PeerDatagramFlow> _datagramFlows = [];
    private bool _disposed;

    private enum Route { Host, Peer, Unreachable, Outside }

    public INetworkConnection Connect(string host, int port, INetworkConnectionEvents events)
    {
        var (route, peer, _) = RouteOf(host);
        switch (route)
        {
            case Route.Host:
                return _outside.Connect("127.0.0.1", port, events);
            case Route.Outside:
                return _outside.Connect(host, port, events);
            case Route.Peer:
                var flow = new StreamFlow(events, Forget);
                lock (_lock)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(ContainerNetworkBackend));
                    _flows.Add(flow);
                }
                flow.Start(cancellationToken => containers.ConnectPortAsync(peer!, port, cancellationToken));
                return flow;
            default:
                return StreamFlow.Refused(events);
        }
    }

    public INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events)
        => OpenUdp(host, port, 0, events);

    public INetworkDatagramSocket? OpenUdp(string host, int port, int guestPort, INetworkDatagramEvents events)
    {
        var (route, peer, self) = RouteOf(host);
        switch (route)
        {
            case Route.Host:
                return _outside.OpenUdp("127.0.0.1", port, events);
            case Route.Outside:
                return _outside.OpenUdp(host, port, events);
            case Route.Peer when guestPort is > 0 and <= 65535:
                var flow = new PeerDatagramFlow(events, Forget);
                lock (_lock)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(ContainerNetworkBackend));
                    _datagramFlows.Add(flow);
                }
                // As the other guest sees it: from this container's address on the network, and the guest's own port
                var source = new IPEndPoint(IPAddress.Parse(self!), guestPort);
                flow.Start((far, cancellationToken) => containers.OpenPeerUdpAsync(peer!, source, port, far, cancellationToken));
                return flow;
            default:
                return null;    // ICMP port unreachable
        }
    }

    public async Task<IPAddress[]> LookupAsync(string name, CancellationToken cancellationToken = default)
    {
        string wanted = name.TrimEnd('.');
        var mine = MyNetworks();
        var found = new List<IPAddress>();
        foreach (var network in mine.Where(n => n.Name != NetworkService.BridgeName))
            foreach (var endpoint in network.Endpoints)
                if (containers.Peer(endpoint.ContainerId) is { Running: true } peer
                    && (peer.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                        || endpoint.Aliases.Any(a => a.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                        || wanted.Length >= 12 && endpoint.ContainerId.StartsWith(wanted.ToLowerInvariant(), StringComparison.Ordinal)))
                    found.Add(IPAddress.Parse(endpoint.IPAddress));
        if (found.Count > 0) return [.. found.Distinct()];
        if (wanted.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase) || wanted.Equals("gateway.docker.internal", StringComparison.OrdinalIgnoreCase))
            return [IPAddress.Parse(MachineGateway)];
        if (IsIsolated(mine)) throw new SocketException((int)SocketError.HostNotFound);
        return await _outside.LookupAsync(wanted, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<NetworkInfo> MyNetworks() => networks.ListFor(containerId);

    // Outside addresses are reached unless every network is internal (or the container has none)
    private bool IsIsolated(IReadOnlyList<NetworkInfo> mine) => noNetwork || mine.Count > 0 && mine.All(n => n.Internal);

    /// <returns>How <paramref name="host"/> is reached; for a member of a network, its container and this one's address there.</returns>
    private (Route Route, string? Peer, string? Self) RouteOf(string host)
    {
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return (noNetwork ? Route.Unreachable : Route.Outside, null, null);
        // The machine's gateway reaches the backend as the host's loopback
        if (IPAddress.IsLoopback(address)) return (Route.Host, null, null);
        uint ip = NetworkService.ToUInt(address);
        var all = networks.List();
        foreach (var network in all)
        {
            var (net, mask) = NetworkService.ParseSubnet(network.Subnet);
            if ((ip & mask) != net) continue;
            // Another network's subnet: not routed from here
            if (network.Endpoints.FirstOrDefault(e => e.ContainerId == containerId) is not { } self) return (Route.Unreachable, null, null);
            if (host == network.Gateway) return (Route.Host, null, null);
            return network.Endpoints.FirstOrDefault(e => e.IPAddress == host) is { } endpoint && containers.Peer(endpoint.ContainerId) is { Running: true }
                ? (Route.Peer, endpoint.ContainerId, self.IPAddress)
                : (Route.Unreachable, null, null);
        }
        return IsIsolated([.. all.Where(n => n.Endpoints.Any(e => e.ContainerId == containerId))]) ? (Route.Unreachable, null, null) : (Route.Outside, null, null);
    }

    private void Forget(StreamFlow flow)
    {
        lock (_lock) _flows.Remove(flow);
    }

    private void Forget(PeerDatagramFlow flow)
    {
        lock (_lock) _datagramFlows.Remove(flow);
    }

    public void Dispose()
    {
        StreamFlow[] flows;
        PeerDatagramFlow[] datagramFlows;
        lock (_lock)
        {
            _disposed = true;
            flows = [.. _flows];
            _flows.Clear();
            datagramFlows = [.. _datagramFlows];
            _datagramFlows.Clear();
        }
        foreach (var flow in flows) flow.Destroy();
        foreach (var flow in datagramFlows) flow.Close();
        _outside.Dispose();
    }
}

/// <summary>A connection to a port of a container's guest: a stream, and its half-close.</summary>
internal sealed class PeerConnection(Stream stream, Action shutdownSend) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;
    public void ShutdownSend() => shutdownSend();
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

/// <summary>
/// One TCP connection of a guest carried over a stream (another container's port): a receive loop, paused while the
/// guest is slow, and a send loop, as <see cref="SocketNetworkBackend"/>'s are.
/// </summary>
internal sealed class StreamFlow(INetworkConnectionEvents events, Action<StreamFlow>? forget = null) : INetworkConnection
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    private readonly Lock _lock = new();
    private readonly Queue<byte[]> _sendQueue = new();
    private readonly SemaphoreSlim _sendSignal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private PeerConnection? _connection;
    private TaskCompletionSource? _resume;
    private long _buffered;
    private bool _endRequested, _remoteEnded, _localEnded;
    private int _closed;

    public long Buffered => Interlocked.Read(ref _buffered);

    /// <summary>A connection refused at once (asynchronously, as the stack expects its events).</summary>
    public static INetworkConnection Refused(INetworkConnectionEvents events)
    {
        var flow = new StreamFlow(events);
        _ = Task.Run(() => flow.Finish(new SocketException((int)SocketError.ConnectionRefused)));
        return flow;
    }

    public void Start(Func<CancellationToken, Task<PeerConnection>> open) => _ = RunAsync(open);

    private async Task RunAsync(Func<CancellationToken, Task<PeerConnection>> open)
    {
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                timeout.CancelAfter(ConnectTimeout);
                try
                {
                    _connection = await open(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                {
                    throw new SocketException((int)SocketError.TimedOut);
                }
                catch (GuestProcessException e)
                {
                    throw new SocketException((int)(e.Code == "ECONNREFUSED" ? SocketError.ConnectionRefused : SocketError.HostUnreachable));
                }
                catch (Exception e) when (e is ContainerConflictException or ContainerNotFoundException or ContainerException or InvalidOperationException)
                {
                    throw new SocketException((int)SocketError.HostUnreachable);
                }
            }
            if (Volatile.Read(ref _closed) != 0)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                return;
            }
            events.OnConnect();
            await Task.WhenAll(ReceiveLoopAsync(_connection.Stream), SendLoopAsync(_connection)).ConfigureAwait(false);
            Finish(null);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            Finish(e is SocketException ? e : null);
        }
    }

    private async Task ReceiveLoopAsync(Stream stream)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            Task? wait = null;
            lock (_lock)
            {
                if (_resume is not null) wait = _resume.Task;
            }
            if (wait is not null) await wait.WaitAsync(_cts.Token).ConfigureAwait(false);
            int n = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _closed) != 0) return;
            if (n == 0)
            {
                lock (_lock) _remoteEnded = true;
                events.OnEnd();
                _sendSignal.Release();
                return;
            }
            events.OnData(buffer.AsSpan(0, n));
        }
    }

    private async Task SendLoopAsync(PeerConnection connection)
    {
        while (true)
        {
            await _sendSignal.WaitAsync(_cts.Token).ConfigureAwait(false);
            while (true)
            {
                byte[]? chunk;
                bool end;
                lock (_lock)
                {
                    _sendQueue.TryDequeue(out chunk);
                    end = chunk is null && _endRequested && !_localEnded;
                    if (end) _localEnded = true;
                    if (chunk is null && !end && _localEnded && _remoteEnded) return;
                }
                if (chunk is not null)
                {
                    await connection.Stream.WriteAsync(chunk, _cts.Token).ConfigureAwait(false);
                    await connection.Stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                    if (Interlocked.Add(ref _buffered, -chunk.Length) == 0 && Volatile.Read(ref _closed) == 0) events.OnDrain();
                    continue;
                }
                if (end)
                {
                    connection.ShutdownSend();
                    lock (_lock)
                    {
                        if (_remoteEnded) return;
                    }
                }
                break;
            }
        }
    }

    private void Finish(Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Close();
        events.OnClose(error);
    }

    private void Close()
    {
        forget?.Invoke(this);
        _cts.Cancel();
        if (_connection is { } connection) _ = connection.DisposeAsync().AsTask();
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || Volatile.Read(ref _closed) != 0) return;
        lock (_lock) _sendQueue.Enqueue(data.ToArray());
        Interlocked.Add(ref _buffered, data.Length);
        _sendSignal.Release();
    }

    public void End()
    {
        lock (_lock) _endRequested = true;
        _sendSignal.Release();
    }

    public void Pause()
    {
        lock (_lock) _resume ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        TaskCompletionSource? resume;
        lock (_lock)
        {
            resume = _resume;
            _resume = null;
        }
        resume?.TrySetResult();
    }

    public void Destroy()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Close();
    }
}
