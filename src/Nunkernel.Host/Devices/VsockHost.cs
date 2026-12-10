namespace Nunkernel.Devices;

/// <summary>vsock counters.</summary>
public sealed record VsockStatistics(int Open, long Accepted, long Connected, long Refused, long Resets, long BytesIn, long BytesOut, long Violations);

/// <summary>
/// The host's end of AF_VSOCK (CID 2; upstream js/core/vsock.ts VsockHost): stream connections, virtio-vsock credit
/// flow control, shutdown and reset. The guest is CID 3.
/// </summary>
/// <remarks>
/// Flow control is virtio-vsock's credit: each side advertises its receive buffer (buf_alloc) and how much of it its
/// reader consumed (fwd_cnt), and a sender never has more than buf_alloc - (tx_cnt - fwd_cnt) bytes in flight. Linux
/// drops data beyond that, so the host keeps to the guest's credit exactly; the guest keeps to the host's, which grows
/// only as the host's reader takes data. All state is guarded by one lock; packets from the guest arrive on a kernel
/// thread and must not block it, so continuations never run inline.
/// </remarks>
public sealed class VsockHost
{
    private const uint FirstHostPort = 49152;

    internal readonly Lock Gate = new();
    private readonly Action<byte[]> _send;
    private readonly Dictionary<(uint Local, uint Remote), VsockConnection> _connections = [];
    private readonly Dictionary<uint, VsockListener> _listeners = [];
    private uint _nextPort = FirstHostPort;
    private string? _down;
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal long Accepted, Connected, Refused, Resets, BytesIn, BytesOut, Violations;

    internal VsockHost(Action<byte[]> send, Action<string> log, uint bufferSize = 256 * 1024)
    {
        _send = send;
        Log = log;
        BufferSize = Math.Clamp(bufferSize, 4096u, 0x7FFFFFFFu);
    }

    /// <summary>The guest's CID (from the kernel's init; 3 until then).</summary>
    public ulong GuestCid { get; private set; } = VsockHeader.GuestCid;

    /// <summary>The receive buffer per connection: the credit the guest gets.</summary>
    public uint BufferSize { get; }

    /// <summary>Completes when the guest's driver has started.</summary>
    public Task Ready => _ready.Task;

    internal int MaxPayload { get; private set; } = 16384;

    internal Action<string> Log { get; }

    public VsockStatistics Statistics
    {
        get
        {
            lock (Gate) return new(_connections.Count, Accepted, Connected, Refused, Resets, BytesIn, BytesOut, Violations);
        }
    }

    /// <summary>The kernel's driver started.</summary>
    internal void DeviceReady(uint guestCid, uint rxMax)
    {
        lock (Gate)
        {
            GuestCid = guestCid;
            if (rxMax > VsockHeader.Size) MaxPayload = (int)Math.Min(rxMax - VsockHeader.Size, 65536);
        }
        _ready.TrySetResult();
    }

    internal void SendPacket(byte[] packet)
    {
        if (_down is null) _send(packet);
    }

    internal void Forget(VsockConnection connection)
    {
        if (_connections.TryGetValue(connection.Key, out var c) && c == connection) _connections.Remove(connection.Key);
    }

    internal void Unlisten(VsockListener listener)
    {
        if (_listeners.TryGetValue(listener.Port, out var l) && l == listener) _listeners.Remove(listener.Port);
    }

    /// <summary>
    /// Accepts guest connections to host port <paramref name="port"/>. Connections go to <paramref name="onConnection"/>
    /// if given (on the thread pool), else they wait for <see cref="VsockListener.AcceptAsync"/>.
    /// </summary>
    /// <exception cref="VsockException">EADDRINUSE: the port is taken.</exception>
    public VsockListener Listen(uint port, Action<VsockConnection>? onConnection = null)
    {
        lock (Gate)
        {
            if (_down is not null) throw new VsockException("ECONNABORTED", _down);
            if (_listeners.ContainsKey(port)) throw new VsockException("EADDRINUSE", $"vsock port {port} is already listening");
            var l = new VsockListener(this, port, onConnection);
            _listeners[port] = l;
            return l;
        }
    }

    /// <summary>
    /// Connects to a guest program listening on <paramref name="port"/>.
    /// </summary>
    /// <exception cref="VsockException">ECONNREFUSED (nothing listens), ETIMEDOUT (no answer in time) or ECONNABORTED (the kernel exited).</exception>
    public async Task<VsockConnection> ConnectAsync(uint port, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        VsockConnection connection;
        var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (_down is not null) throw new VsockException("ECONNABORTED", _down);
            uint local = _nextPort;
            while (_listeners.ContainsKey(local) || _connections.ContainsKey((local, port)))
                local = local >= 0xFFFFFFFE ? FirstHostPort : local + 1;
            _nextPort = local >= 0xFFFFFFFE ? FirstHostPort : local + 1;
            connection = new VsockConnection(this, local, port, VsockConnection.ConnState.Connecting);
            _connections[connection.Key] = connection;
            connection.OnEstablished = error =>
            {
                if (error is null) established.TrySetResult();
                else established.TrySetException(error);
            };
            SendPacket(connection.Header(VsockHeader.OpRequest).Encode());
        }

        try
        {
            await established.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (VsockException ex)
        {
            if (ex.Code == "ECONNREFUSED") Interlocked.Increment(ref Refused);
            throw;
        }
        catch (TimeoutException)
        {
            connection.Reset();
            throw new VsockException("ETIMEDOUT", $"vsock connect to port {port}: no answer from the guest");
        }
        catch (OperationCanceledException)
        {
            connection.Reset();
            throw;
        }
        Interlocked.Increment(ref Connected);
        return connection;
    }

    /// <summary>
    /// A restore, before the kernel runs: takes over a connection the snapshot kept, with its counters. The restored
    /// kernel keeps it (<see cref="VsockDevice.KeepConnections"/>) and resets every other.
    /// </summary>
    /// <exception cref="VsockException">ECONNABORTED (the kernel exited) or EADDRINUSE (the connection exists).</exception>
    internal VsockConnection Adopt(VsockConnectionSnapshot saved)
    {
        lock (Gate)
        {
            if (_down is not null) throw new VsockException("ECONNABORTED", _down);
            var c = new VsockConnection(this, saved.LocalPort, saved.RemotePort, VsockConnection.ConnState.Established);
            if (!_connections.TryAdd(c.Key, c)) throw new VsockException("EADDRINUSE", $"vsock connection {saved.LocalPort}:{saved.RemotePort} exists");
            c.LoadLocked(saved);
            return c;
        }
    }

    private void Refuse(in VsockHeader h)
    {
        if (h.Op == VsockHeader.OpRst) return;
        SendPacket(new VsockHeader(VsockHeader.HostCid, h.SrcCid, h.DstPort, h.SrcPort, 0, h.Type, VsockHeader.OpRst, 0, 0, 0).Encode());
    }

    /// <summary>A packet from the guest (on a kernel thread).</summary>
    internal void Receive(byte[] packet)
    {
        VsockListener? offerTo = null;
        VsockConnection? offered = null;
        lock (Gate)
        {
            if (_down is not null || packet.Length < VsockHeader.Size) return;
            var h = VsockHeader.Read(packet);
            if (h.DstCid != VsockHeader.HostCid || h.Length != packet.Length - VsockHeader.Size)
            {
                Violations++;
                return;
            }
            if (h.Type != VsockHeader.TypeStream)
            {
                Violations++;
                Refuse(h);
                return;
            }
            if (_connections.TryGetValue((h.DstPort, h.SrcPort), out var connection))
            {
                if (h.Op == VsockHeader.OpRequest) connection.Reset();
                else connection.Receive(h, packet);
                return;
            }
            if (h.Op != VsockHeader.OpRequest)
            {
                Refuse(h);
                return;
            }
            if (!_listeners.TryGetValue(h.DstPort, out var listener) || listener.IsFull)
            {
                Refused++;
                Refuse(h);
                return;
            }
            var c = new VsockConnection(this, h.DstPort, h.SrcPort, VsockConnection.ConnState.Established);
            _connections[c.Key] = c;
            Accepted++;
            c.Receive(h with { Op = VsockHeader.OpCreditUpdate }, packet); // the guest's credit
            SendPacket(c.Header(VsockHeader.OpResponse).Encode());
            offerTo = listener;
            offered = c;
        }
        offerTo?.Offer(offered!);
    }

    /// <summary>The kernel exited: every connection ends (ECONNABORTED), listeners stop.</summary>
    internal void Shutdown(string reason = "the kernel exited")
    {
        VsockListener[] listeners;
        lock (Gate)
        {
            if (_down is not null) return;
            _down = reason;
            foreach (var c in _connections.Values.ToArray()) c.Abort();
            _connections.Clear();
            listeners = [.. _listeners.Values];
        }
        foreach (var l in listeners) l.Close();
        _ready.TrySetException(new VsockException("ECONNABORTED", reason));
    }
}

/// <summary>Accepts guest connections to a host port (see <see cref="VsockHost.Listen"/>).</summary>
public sealed class VsockListener : IDisposable
{
    private const int Backlog = 128;

    private readonly VsockHost _host;
    private readonly Action<VsockConnection>? _handler;
    private readonly Queue<VsockConnection> _queue = new();
    private readonly Queue<TaskCompletionSource<VsockConnection?>> _waiters = new();
    private bool _closed;

    internal VsockListener(VsockHost host, uint port, Action<VsockConnection>? handler)
    {
        _host = host;
        Port = port;
        _handler = handler;
    }

    public uint Port { get; }

    internal bool IsFull => _handler is null && _waiters.Count == 0 && _queue.Count >= Backlog;

    internal void Offer(VsockConnection connection)
    {
        if (_handler is { } handler)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { handler(connection); }
                catch (Exception ex) { _host.Log($"[vsock] listener on port {Port} threw: {ex.Message}"); }
            });
            return;
        }
        TaskCompletionSource<VsockConnection?>? waiter;
        lock (_host.Gate)
        {
            if (!_waiters.TryDequeue(out waiter))
            {
                _queue.Enqueue(connection);
                return;
            }
        }
        waiter.TrySetResult(connection);
    }

    /// <summary>The next connection, or null once the listener is closed (or the kernel exited).</summary>
    public async Task<VsockConnection?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<VsockConnection?> waiter;
        lock (_host.Gate)
        {
            if (_queue.TryDequeue(out var c)) return c;
            if (_closed) return null;
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(waiter);
        }
        return await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops listening: connections not accepted yet are reset, new requests are refused.</summary>
    public void Close()
    {
        VsockConnection[] pending;
        TaskCompletionSource<VsockConnection?>[] waiters;
        lock (_host.Gate)
        {
            if (_closed) return;
            _closed = true;
            _host.Unlisten(this);
            pending = [.. _queue];
            _queue.Clear();
            waiters = [.. _waiters];
            _waiters.Clear();
        }
        foreach (var c in pending) c.Reset();
        foreach (var w in waiters) w.TrySetResult(null);
    }

    public void Dispose() => Close();
}
