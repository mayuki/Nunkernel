namespace Nunkernel.Devices;

/// <summary>
/// One vsock stream connection between the host and a guest program. <see cref="ReadAsync"/> returns what the guest
/// sends and returns 0 once the guest shut down its sending side; <see cref="ShutdownSend"/> is a half-close (the guest
/// reads EOF and may still send). Data is acknowledged to the guest (credit) only as it is read.
/// </summary>
public sealed class VsockConnection : IAsyncDisposable
{
    internal enum ConnState { Connecting, Established, Closing, Closed }

    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CreditRetry = TimeSpan.FromMilliseconds(500);

    private sealed class TxItem(byte[] data)
    {
        public readonly byte[] Data = data;
        public int At;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly VsockHost _host;
    private readonly TaskCompletionSource<VsockCloseReason> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Receiving
    private readonly Queue<byte[]> _rx = new();
    private int _rxHeadOffset;
    private long _rxBytes;
    private uint _rxCnt, _fwdCnt, _sentFwd;
    private bool _readDone, _readCancelled, _peerShutSend;
    private TaskCompletionSource? _readWaiter;
    // Sending
    private uint _peerBufAlloc, _peerFwdCnt, _txCnt;
    private readonly Queue<TxItem> _tx = new();
    private bool _peerShutRcv, _closeWanted, _creditAsked;
    private uint _shutSent;
    private Timer? _creditTimer, _closeTimer;
    private VsockException? _resetError;

    internal VsockConnection(VsockHost host, uint localPort, uint remotePort, ConnState state)
    {
        _host = host;
        LocalPort = localPort;
        RemotePort = remotePort;
        State = state;
    }

    /// <summary>The host side's port (the listener's, or the one a connect picked).</summary>
    public uint LocalPort { get; }

    /// <summary>The guest side's port.</summary>
    public uint RemotePort { get; }

    /// <summary>Completes once the connection is gone.</summary>
    public Task<VsockCloseReason> Closed => _closed.Task;

    internal ConnState State { get; private set; }

    internal (uint, uint) Key => (LocalPort, RemotePort);

    /// <summary>A connect waits for RESPONSE (null) or RST (the error). Called under the host's lock.</summary>
    internal Action<VsockException?>? OnEstablished { get; set; }

    internal VsockHeader Header(ushort op, uint flags = 0)
    {
        _sentFwd = _fwdCnt;
        return new VsockHeader(VsockHeader.HostCid, _host.GuestCid, LocalPort, RemotePort, 0, VsockHeader.TypeStream, op, flags,
            _host.BufferSize, _fwdCnt);
    }

    private void Send(ushort op, uint flags = 0, ReadOnlySpan<byte> payload = default)
        => _host.SendPacket(Header(op, flags).Encode(payload));

    // ---- Packets from the guest (under the host's lock) ----

    internal void Receive(in VsockHeader h, byte[] packet)
    {
        long before = Credit();
        _peerBufAlloc = h.BufAlloc;
        _peerFwdCnt = h.FwdCnt;
        switch (h.Op)
        {
            case VsockHeader.OpResponse:
                if (State == ConnState.Connecting)
                {
                    State = ConnState.Established;
                    OnEstablished?.Invoke(null);
                    OnEstablished = null;
                }
                else Violation("an unexpected RESPONSE");
                break;
            case VsockHeader.OpRw:
                if (h.Length > 0) Data(packet.AsSpan(VsockHeader.Size, (int)h.Length));
                break;
            case VsockHeader.OpShutdown:
                if ((h.Flags & VsockHeader.ShutdownSend) != 0)
                {
                    _peerShutSend = true;
                    WakeReader();
                }
                if ((h.Flags & VsockHeader.ShutdownReceive) != 0 && !_peerShutRcv)
                {
                    _peerShutRcv = true;
                    FailWrites(new VsockException("EPIPE", "the guest shut down its receiving side"));
                }
                // Both sides of the guest are shut: answer with RST, as Linux does
                if (_peerShutSend && _peerShutRcv)
                {
                    Send(VsockHeader.OpRst);
                    End(reset: false);
                }
                break;
            case VsockHeader.OpRst:
                if (State == ConnState.Connecting)
                {
                    OnEstablished?.Invoke(new VsockException("ECONNREFUSED", $"vsock connect to port {RemotePort}: refused by the guest"));
                    OnEstablished = null;
                    End(reset: true, byPeer: true);
                }
                else
                {
                    bool orderly = _peerShutSend && (_shutSent & VsockHeader.ShutdownSend) != 0 || State == ConnState.Closing;
                    End(reset: !orderly, byPeer: true);
                }
                return;
            case VsockHeader.OpCreditRequest:
                Send(VsockHeader.OpCreditUpdate);
                break;
            case VsockHeader.OpCreditUpdate:
                break;
            default:
                Violation($"op {h.Op}");
                return;
        }
        // Every packet carries the guest's credit. Ask again only once it grew (no CREDIT_REQUEST ping-pong).
        if (Credit() > before) StallDone();
        Flush();
    }

    private long Credit() => (long)_peerBufAlloc - (uint)(_txCnt - _peerFwdCnt);

    private void StallDone()
    {
        _creditAsked = false;
        _creditTimer?.Dispose();
        _creditTimer = null;
    }

    private void Violation(string what)
    {
        _host.Violations++;
        _host.Log($"[vsock] port {LocalPort}<-{RemotePort}: {what}; resetting");
        ResetLocked();
    }

    private void Data(ReadOnlySpan<byte> bytes)
    {
        if (State is not (ConnState.Established or ConnState.Closing)) return;
        if (_rxBytes + bytes.Length > _host.BufferSize)
        {
            Violation($"{bytes.Length} bytes beyond the credit given");
            return;
        }
        _rxCnt += (uint)bytes.Length;
        _host.BytesIn += bytes.Length;
        if (_readCancelled || _readDone)
        {
            Consume(bytes.Length);
            return;
        }
        _rx.Enqueue(bytes.ToArray());
        _rxBytes += bytes.Length;
        WakeReader();
    }

    private void WakeReader()
    {
        var w = _readWaiter;
        _readWaiter = null;
        w?.TrySetResult();
    }

    /// <summary>The reader took <paramref name="n"/> bytes: more credit for the guest, told when its view runs low.</summary>
    private void Consume(long n)
    {
        _fwdCnt += (uint)n;
        if (State != ConnState.Established) return;
        // The guest's window is the smaller of our buffer and its own (Linux caps what it sends to its local buf_alloc)
        uint buf = Math.Min(_host.BufferSize, _peerBufAlloc == 0 ? _host.BufferSize : _peerBufAlloc);
        long peerFree = buf - (long)(uint)(_rxCnt - _sentFwd);
        if (peerFree < buf / 2 && _fwdCnt != _sentFwd) Send(VsockHeader.OpCreditUpdate);
    }

    // ---- Reading ----

    /// <summary>
    /// Reads what the guest sent; returns 0 once the guest shut down its sending side (or the connection closed).
    /// </summary>
    /// <exception cref="VsockException">ECONNRESET or ECONNABORTED: the connection was reset.</exception>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (_host.Gate)
            {
                if (_rx.Count > 0)
                {
                    int n = 0;
                    var span = buffer.Span;
                    while (n < span.Length && _rx.TryPeek(out var chunk))
                    {
                        int take = Math.Min(chunk.Length - _rxHeadOffset, span.Length - n);
                        chunk.AsSpan(_rxHeadOffset, take).CopyTo(span[n..]);
                        n += take;
                        _rxHeadOffset += take;
                        if (_rxHeadOffset == chunk.Length)
                        {
                            _rx.Dequeue();
                            _rxHeadOffset = 0;
                        }
                    }
                    _rxBytes -= n;
                    Consume(n);
                    return n;
                }
                if (_readDone || _peerShutSend || State == ConnState.Closed)
                {
                    bool first = !_readDone;
                    _readDone = true;
                    if (first) MaybeFinish();
                    if (_resetError is not null && !_peerShutSend) throw _resetError;
                    return 0;
                }
                if (buffer.Length == 0) return 0;
                _readWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _readWaiter.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- Writing ----

    /// <summary>Sends <paramref name="data"/>; completes once its bytes are sent (the guest gave credit for them).</summary>
    /// <exception cref="VsockException">EPIPE (closed or shut down) or ECONNRESET.</exception>
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        TxItem item;
        lock (_host.Gate)
        {
            if (_resetError is not null) return Task.FromException(_resetError);
            if (_peerShutRcv) return Task.FromException(new VsockException("EPIPE", "the guest shut down its receiving side"));
            if (State == ConnState.Closed || (_shutSent & VsockHeader.ShutdownSend) != 0 || _closeWanted)
                return Task.FromException(new VsockException("EPIPE", "the connection is closed"));
            if (data.IsEmpty) return Task.CompletedTask;
            item = new TxItem(data.ToArray());
            _tx.Enqueue(item);
            Flush();
        }
        return item.Done.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Sends what the guest's credit allows (under the host's lock).</summary>
    private void Flush()
    {
        if (State != ConnState.Established) return;
        while (_tx.TryPeek(out var item))
        {
            long credit = Credit();
            if (credit <= 0)
            {
                // Linux sends an update by itself as its reader frees space; ask once, and again while stalled
                if (!_creditAsked)
                {
                    _creditAsked = true;
                    Send(VsockHeader.OpCreditRequest);
                    _creditTimer = new Timer(_ =>
                    {
                        lock (_host.Gate)
                        {
                            _creditAsked = false;
                            _creditTimer = null;
                            Flush();
                        }
                    }, null, CreditRetry, Timeout.InfiniteTimeSpan);
                }
                return;
            }
            int n = (int)Math.Min(Math.Min(credit, _host.MaxPayload), item.Data.Length - item.At);
            Send(VsockHeader.OpRw, 0, item.Data.AsSpan(item.At, n));
            _txCnt += (uint)n;
            _host.BytesOut += n;
            item.At += n;
            if (item.At == item.Data.Length)
            {
                _tx.Dequeue();
                item.Done.TrySetResult();
            }
        }
        if (_closeWanted) ShutdownLocked(VsockHeader.ShutdownReceive | VsockHeader.ShutdownSend);
    }

    private void FailWrites(VsockException error)
    {
        while (_tx.TryDequeue(out var t)) t.Done.TrySetException(error);
    }

    // ---- Shutdown, close and reset ----

    /// <summary>Half-close: the guest reads EOF once what was written is sent; the guest may still send.</summary>
    public void ShutdownSend()
    {
        lock (_host.Gate) ShutdownLocked(VsockHeader.ShutdownSend);
    }

    private void ShutdownLocked(uint flags)
    {
        if (State == ConnState.Closed) return;
        if (State == ConnState.Connecting)
        {
            ResetLocked();
            return;
        }
        if ((flags & VsockHeader.ShutdownSend) != 0 && _tx.Count > 0)
        {
            _closeWanted = true; // Flush() comes back here
            return;
        }
        uint add = flags & ~_shutSent;
        if (add == 0) return;
        _shutSent |= add;
        Send(VsockHeader.OpShutdown, _shutSent);
        MaybeFinish();
    }

    /// <summary>Both directions done: shut both down and wait (a while) for the guest's RST.</summary>
    private void MaybeFinish()
    {
        if (State != ConnState.Established) return;
        bool sending = (_shutSent & VsockHeader.ShutdownSend) == 0 && !_peerShutRcv;
        if (sending || !_readDone) return;
        const uint both = VsockHeader.ShutdownReceive | VsockHeader.ShutdownSend;
        if (_shutSent != both)
        {
            _shutSent = both;
            Send(VsockHeader.OpShutdown, _shutSent);
        }
        State = ConnState.Closing;
        _closeTimer = new Timer(_ =>
        {
            lock (_host.Gate)
            {
                if (State == ConnState.Closing) ResetLocked();
            }
        }, null, CloseTimeout, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Closes both directions: what was written is still sent, then the guest is told that the host neither sends nor
    /// receives. Data not read yet is dropped.
    /// </summary>
    public void Close()
    {
        lock (_host.Gate)
        {
            if (State == ConnState.Closed) return;
            if (!_readDone)
            {
                _readDone = true;
                _readCancelled = true;
                Consume(_rxBytes);
                _rx.Clear();
                _rxHeadOffset = 0;
                _rxBytes = 0;
                WakeReader();
            }
            _closeWanted = true;
            Flush();
            if (_tx.Count == 0) ShutdownLocked(VsockHeader.ShutdownReceive | VsockHeader.ShutdownSend);
        }
    }

    /// <summary>Resets now (RST): pending data is dropped, the guest's writes fail with EPIPE and its reads end.</summary>
    public void Reset()
    {
        lock (_host.Gate) ResetLocked();
    }

    private void ResetLocked()
    {
        if (State == ConnState.Closed) return;
        Send(VsockHeader.OpRst);
        if (State == ConnState.Connecting)
        {
            OnEstablished?.Invoke(new VsockException("ECONNABORTED", "connect aborted"));
            OnEstablished = null;
        }
        End(reset: true);
    }

    /// <summary>The kernel exited (under the host's lock).</summary>
    internal void Abort()
    {
        if (State == ConnState.Closed) return;
        var error = new VsockException("ECONNABORTED", "the kernel exited");
        if (State == ConnState.Connecting)
        {
            OnEstablished?.Invoke(error);
            OnEstablished = null;
        }
        End(reset: true, byPeer: true, error);
    }

    /// <summary>The connection is gone: as a reset (data not read yet is still delivered first when the peer reset), or after an orderly close.</summary>
    private void End(bool reset, bool byPeer = false, VsockException? error = null)
    {
        if (State == ConnState.Closed) return;
        bool wasEstablished = State != ConnState.Connecting;
        State = ConnState.Closed;
        _closeTimer?.Dispose();
        _closeTimer = null;
        StallDone();
        _host.Forget(this);
        if (reset && wasEstablished) _host.Resets++;
        if (reset) _resetError = error ?? new VsockException("ECONNRESET", byPeer ? "the guest reset the connection" : "the connection was reset");
        FailWrites(_resetError ?? new VsockException("EPIPE", "the connection is closed"));
        if (!_peerShutSend && !reset) _peerShutSend = true; // an orderly end: EOF after the data
        if (reset && !byPeer)
        {
            _rx.Clear();
            _rxHeadOffset = 0;
            _rxBytes = 0;
        }
        WakeReader();
        _closed.TrySetResult(reset ? VsockCloseReason.Reset : VsockCloseReason.Closed);
    }

    // ---- Snapshots ----

    /// <summary>
    /// Why a snapshot cannot keep this connection now, or null: it must be established with nothing on the way, which
    /// the guest's memory and the saved counters would not agree on, and its reader must have handled every byte the
    /// guest sent (<paramref name="handled"/>, counted as the connection counts them, wrapping).
    /// </summary>
    internal string? SnapshotBlocker(uint handled)
    {
        lock (_host.Gate)
        {
            if (State != ConnState.Established) return $"the connection is {State.ToString().ToLowerInvariant()}";
            if (_shutSent != 0 || _peerShutSend || _peerShutRcv || _closeWanted || _readDone) return "a shutdown on the way";
            if (_rx.Count > 0 || _tx.Count > 0 || _rxCnt != handled) return "a request in flight";
            return null;
        }
    }

    /// <summary>The ports and credit counters a snapshot keeps (<see cref="SnapshotBlocker"/> was null).</summary>
    internal VsockConnectionSnapshot SaveState()
    {
        lock (_host.Gate) return new(LocalPort, RemotePort, _rxCnt, _fwdCnt, _sentFwd, _peerBufAlloc, _peerFwdCnt, _txCnt);
    }

    /// <summary>A restore: the saved counters (the connection is established, nothing on the way).</summary>
    internal void LoadLocked(VsockConnectionSnapshot s)
        => (_rxCnt, _fwdCnt, _sentFwd, _peerBufAlloc, _peerFwdCnt, _txCnt) = (s.RxCnt, s.FwdCnt, s.SentFwd, s.PeerBufAlloc, s.PeerFwdCnt, s.TxCnt);

    /// <summary>A <see cref="Stream"/> over this connection; disposing it closes the connection.</summary>
    public Stream AsStream() => new VsockStream(this);

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    private sealed class VsockStream(VsockConnection connection) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => connection.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => connection.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => connection.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => new(connection.WriteAsync(buffer, cancellationToken));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => connection.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
            => connection.WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) connection.Close();
            base.Dispose(disposing);
        }
    }
}

/// <summary>A vsock connection a snapshot keeps: its ports and virtio-vsock credit counters (upstream VsockConnSnapshot).</summary>
internal sealed record VsockConnectionSnapshot(uint LocalPort, uint RemotePort, uint RxCnt, uint FwdCnt, uint SentFwd, uint PeerBufAlloc, uint PeerFwdCnt, uint TxCnt);
