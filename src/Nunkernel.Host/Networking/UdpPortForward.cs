using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Nunkernel.Networking;

/// <summary>
/// Forwards UDP from a host port to a port of the guest, through its <see cref="NetStack"/> (as QEMU's user-mode
/// <c>hostfwd=udp:</c> does): each client (address and port) is a flow from the gateway (10.0.2.2) and a port of its
/// own as the guest sees it, and what the guest sends back to it goes to that client. A client's flow ends after a
/// minute without datagrams, as the stack's flows do.
/// </summary>
public sealed class UdpPortForward : IDisposable
{
    private const int FirstSourcePort = 20000, SourcePorts = 40000;

    private readonly NetStack _stack;
    private readonly Socket _socket;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<IPEndPoint, Client> _clients = new();
    private int _nextSourcePort = FirstSourcePort + Random.Shared.Next(SourcePorts);
    private int _disposed;

    /// <summary>Binds <paramref name="endpoint"/> (port 0: a free one) and forwards what comes to the guest's <paramref name="guestPort"/>.</summary>
    /// <exception cref="SocketException">The port cannot be bound (in use).</exception>
    public UdpPortForward(NetStack stack, IPEndPoint endpoint, int guestPort, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (guestPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(guestPort));
        _stack = stack;
        _log = log;
        GuestPort = guestPort;
        _socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6) _socket.DualMode = endpoint.Address.Equals(IPAddress.IPv6Any);
            // On Windows an ICMP port unreachable for an earlier send fails the next receive: not a reason to stop
            if (OperatingSystem.IsWindows()) _socket.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
            _socket.Bind(endpoint);
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
        LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _ = ReceiveLoopAsync();
    }

    /// <summary>Where the host listens.</summary>
    public IPEndPoint LocalEndPoint { get; }

    public int GuestPort { get; }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue;
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            var remote = (IPEndPoint)received.RemoteEndPoint;
            var client = _clients.GetOrAdd(remote, r => new Client(this, r));
            if (client.Flow is null && !client.Open())
            {
                _clients.TryRemove(new KeyValuePair<IPEndPoint, Client>(remote, client));
                continue;
            }
            client.Flow?.Send(buffer.AsSpan(0, received.ReceivedBytes));
        }
    }

    private void Reply(IPEndPoint remote, ReadOnlySpan<byte> data)
    {
        try
        {
            _socket.SendTo(data, SocketFlags.None, remote);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            if (e is SocketException s && Volatile.Read(ref _disposed) == 0) _log?.Invoke($"[net] udp forward to {remote}: {s.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _socket.Dispose();
        foreach (var client in _clients.Values) client.Flow?.Close();
        _clients.Clear();
    }

    // One client: its flow into the guest, from the gateway and a port of its own
    private sealed class Client(UdpPortForward owner, IPEndPoint remote) : INetworkDatagramEvents
    {
        public INetworkDatagramSocket? Flow;

        public bool Open()
        {
            lock (this)
            {
                if (Flow is not null) return true;
                for (int attempt = 0; attempt < 64; attempt++)
                {
                    int port = FirstSourcePort + (int)((uint)Interlocked.Increment(ref owner._nextSourcePort) % SourcePorts);
                    Flow = owner._stack.OpenInboundUdp(new IPEndPoint(NetStack.GatewayAddress, port), owner.GuestPort, this);
                    if (Flow is not null) return true;
                }
                return false;
            }
        }

        public void OnMessage(ReadOnlySpan<byte> data) => owner.Reply(remote, data);

        public void OnClose(Exception? error) => owner._clients.TryRemove(new KeyValuePair<IPEndPoint, Client>(remote, this));
    }
}
