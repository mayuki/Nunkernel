using System.Net;

namespace Nunkernel.Networking;

/// <summary>Events a backend reports for one TCP connection (called on any thread, one at a time per connection).</summary>
public interface INetworkConnectionEvents
{
    void OnConnect();
    void OnData(ReadOnlySpan<byte> data);
    /// <summary>The remote side half-closed (no more data).</summary>
    void OnEnd();
    /// <summary>Data written earlier has been sent (<see cref="INetworkConnection.Buffered"/> went down).</summary>
    void OnDrain();
    /// <summary>Called once, last; null for a clean close.</summary>
    void OnClose(Exception? error);
}

/// <summary>The host side of one TCP connection. Methods must not block.</summary>
public interface INetworkConnection
{
    void Write(ReadOnlySpan<byte> data);
    /// <summary>Half-close (the guest sent FIN).</summary>
    void End();
    /// <summary>Abort; no events follow.</summary>
    void Destroy();
    /// <summary>Stop delivering data until <see cref="Resume"/>.</summary>
    void Pause();
    void Resume();
    /// <summary>Bytes written but not yet sent.</summary>
    long Buffered { get; }
}

/// <summary>Events a backend reports for one UDP flow.</summary>
public interface INetworkDatagramEvents
{
    /// <summary>One datagram from the flow's remote address and port.</summary>
    void OnMessage(ReadOnlySpan<byte> data);
    /// <summary>
    /// Called once, last; the flow is gone. A <see cref="System.Net.Sockets.SocketException"/> with
    /// <see cref="System.Net.Sockets.SocketError.ConnectionRefused"/> reaches the guest as ICMP port unreachable.
    /// </summary>
    void OnClose(Exception? error);
}

/// <summary>The host side of one UDP flow: datagrams to and from one remote address and port.</summary>
public interface INetworkDatagramSocket
{
    void Send(ReadOnlySpan<byte> data);
    /// <summary>Drop the flow; no events follow.</summary>
    void Close();
}

/// <summary>
/// The transport for the guest's TCP connections, UDP flows and DNS lookups (upstream NetBackend).
/// <see cref="SocketNetworkBackend"/> uses this machine's sockets and resolver.
/// </summary>
public interface INetworkBackend : IDisposable
{
    INetworkConnection Connect(string host, int port, INetworkConnectionEvents events);

    /// <summary>A UDP flow, or null when the backend does not carry UDP (the guest gets ICMP port unreachable).</summary>
    INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events);

    /// <summary>
    /// A UDP flow from the guest's <paramref name="guestPort"/> (what <see cref="NetStack"/> calls), for a backend that
    /// passes the guest's port on (as the source port of a flow into another guest); by default
    /// <see cref="OpenUdp(string, int, INetworkDatagramEvents)"/>.
    /// </summary>
    INetworkDatagramSocket? OpenUdp(string host, int port, int guestPort, INetworkDatagramEvents events) => OpenUdp(host, port, events);

    /// <summary>
    /// IPv4 addresses of <paramref name="name"/>. Throw a <see cref="System.Net.Sockets.SocketException"/> with
    /// <see cref="System.Net.Sockets.SocketError.HostNotFound"/> for NXDOMAIN; anything else becomes SERVFAIL.
    /// </summary>
    Task<IPAddress[]> LookupAsync(string name, CancellationToken cancellationToken = default);
}
