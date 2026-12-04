using System.Net;
using System.Net.Sockets;

namespace Nunkernel.Networking;

/// <summary>
/// A <see cref="INetworkBackend"/> on this machine's TCP and UDP sockets and its resolver (upstream node/net.ts
/// directBackend): the guest reaches whatever this process can reach.
/// </summary>
public sealed class SocketNetworkBackend : INetworkBackend
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    /// <summary>Datagrams queued for a UDP flow while it is not ready (more are dropped).</summary>
    internal const int UdpQueue = 64;

    private readonly Lock _lock = new();
    private readonly HashSet<IDisposable> _open = [];
    private bool _disposed;

    public INetworkConnection Connect(string host, int port, INetworkConnectionEvents events)
    {
        var c = new TcpFlow(this, events);
        Track(c);
        _ = c.RunAsync(host, port);
        return c;
    }

    public INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events)
    {
        var f = new UdpFlow(this, events);
        Track(f);
        f.Start(host, port);
        return f;
    }

    public async Task<IPAddress[]> LookupAsync(string name, CancellationToken cancellationToken = default)
        => await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);

    private void Track(IDisposable item)
    {
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SocketNetworkBackend));
            _open.Add(item);
        }
    }

    private void Untrack(IDisposable item)
    {
        lock (_lock) _open.Remove(item);
    }

    /// <summary>Closes every open socket.</summary>
    public void Dispose()
    {
        IDisposable[] open;
        lock (_lock)
        {
            _disposed = true;
            open = [.. _open];
            _open.Clear();
        }
        foreach (var o in open) o.Dispose();
    }

    /// <summary>One TCP connection: a receive loop (paused while the guest is slow) and a send loop.</summary>
    private sealed class TcpFlow(SocketNetworkBackend owner, INetworkConnectionEvents events) : INetworkConnection, IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        private readonly Lock _lock = new();
        private readonly Queue<byte[]> _sendQueue = new();
        private readonly SemaphoreSlim _sendSignal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private TaskCompletionSource? _resume;
        private long _buffered;
        private bool _endRequested, _remoteEnded, _localEnded;
        private int _closed;

        public long Buffered => Interlocked.Read(ref _buffered);

        public async Task RunAsync(string host, int port)
        {
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    timeout.CancelAfter(ConnectTimeout);
                    try
                    {
                        await _socket.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                    {
                        throw new SocketException((int)SocketError.TimedOut);
                    }
                }
                if (Volatile.Read(ref _closed) != 0) return;
                events.OnConnect();
                await Task.WhenAll(ReceiveLoopAsync(), SendLoopAsync()).ConfigureAwait(false);
                Finish(null);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException or IOException)
            {
                Finish(ex is SocketException ? ex : null);
            }
        }

        private async Task ReceiveLoopAsync()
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
                int n = await _socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _closed) != 0) return;
                if (n == 0)
                {
                    lock (_lock) _remoteEnded = true;
                    events.OnEnd();
                    _sendSignal.Release(); // the send loop may be done now
                    return;
                }
                events.OnData(buffer.AsSpan(0, n));
            }
        }

        private async Task SendLoopAsync()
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
                        int sent = 0;
                        while (sent < chunk.Length)
                            sent += await _socket.SendAsync(chunk.AsMemory(sent), SocketFlags.None, _cts.Token).ConfigureAwait(false);
                        if (Interlocked.Add(ref _buffered, -chunk.Length) == 0 && Volatile.Read(ref _closed) == 0) events.OnDrain();
                        continue;
                    }
                    if (end)
                    {
                        _socket.Shutdown(SocketShutdown.Send);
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
            owner.Untrack(this);
            _cts.Cancel();
            _socket.Dispose();
            events.OnClose(error);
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
            TaskCompletionSource? r;
            lock (_lock)
            {
                r = _resume;
                _resume = null;
            }
            r?.TrySetResult();
        }

        public void Destroy() => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            owner.Untrack(this);
            _cts.Cancel();
            _socket.Dispose();
        }
    }

    /// <summary>
    /// One UDP flow on a connected socket: the OS picks the source port and drops datagrams from anyone but the flow's
    /// remote, and an ICMP port unreachable from it surfaces as ConnectionRefused (ConnectionReset on Windows).
    /// </summary>
    private sealed class UdpFlow(SocketNetworkBackend owner, INetworkDatagramEvents events) : INetworkDatagramSocket, IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource _cts = new();
        private int _closed;

        public void Start(string host, int port)
        {
            try
            {
                _socket.Connect(IPAddress.Parse(host), port);
            }
            catch (SocketException ex)
            {
                Fail(ex);
                return;
            }
            _ = ReceiveLoopAsync();
        }

        private async Task ReceiveLoopAsync()
        {
            var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    int n = await _socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                    if (Volatile.Read(ref _closed) != 0) return;
                    events.OnMessage(buffer.AsSpan(0, n));
                }
            }
            catch (SocketException ex)
            {
                Fail(ex.SocketErrorCode == SocketError.ConnectionReset ? new SocketException((int)SocketError.ConnectionRefused) : ex);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        public void Send(ReadOnlySpan<byte> data)
        {
            if (Volatile.Read(ref _closed) != 0) return;
            try
            {
                _socket.Send(data);
            }
            catch (SocketException ex)
            {
                Fail(ex.SocketErrorCode == SocketError.ConnectionReset ? new SocketException((int)SocketError.ConnectionRefused) : ex);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Fail(Exception error)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            owner.Untrack(this);
            _cts.Cancel();
            _socket.Dispose();
            events.OnClose(error);
        }

        public void Close() => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            owner.Untrack(this);
            _cts.Cancel();
            _socket.Dispose();
        }
    }
}
