using System.Net;
using System.Net.Sockets;

namespace Nunkernel;

/// <summary>
/// Forwards TCP connections from a host port to a port on the guest's 127.0.0.1 (<see cref="LinuxMachine.ForwardPort"/>),
/// through the guest's kwtty server over vsock. Half-closes pass through in both directions.
/// </summary>
public sealed class PortForward : IDisposable
{
    private readonly LinuxMachine _machine;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string>? _log;

    internal PortForward(LinuxMachine machine, IPEndPoint endpoint, int guestPort, Action<string>? log)
    {
        _machine = machine;
        GuestPort = guestPort;
        _log = log;
        _listener = new TcpListener(endpoint);
        _listener.Start();
        LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _ = AcceptLoopAsync();
    }

    /// <summary>Where the host listens.</summary>
    public IPEndPoint LocalEndPoint { get; }

    public int GuestPort { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = ForwardAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            GuestSocket guest;
            try
            {
                guest = await _machine.ConnectGuestAsync(GuestPort, cancellationToken: _cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] forward to guest port {GuestPort}: {ex.Message}");
                return;
            }
            await using (guest.ConfigureAwait(false))
            {
                var socket = client.Client;
                var toGuest = CopyAsync(client.GetStream(), guest, guest.ShutdownSend);
                var toHost = CopyAsync(guest, client.GetStream(), () => socket.Shutdown(SocketShutdown.Send));
                try
                {
                    await Task.WhenAll(toGuest, toHost).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // One side reset: dropping both ends resets the other
                }
            }
        }
    }

    private async Task CopyAsync(Stream from, Stream to, Action shutdown)
    {
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = await from.ReadAsync(buffer, _cts.Token).ConfigureAwait(false)) > 0)
            await to.WriteAsync(buffer.AsMemory(0, n), _cts.Token).ConfigureAwait(false);
        shutdown();
    }

    /// <summary>Stops listening and drops the forwarded connections.</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
