namespace Nunkernel.Networking;

/// <summary>
/// One guest TCP connection terminated by <see cref="NetStack"/> and bridged to a backend connection
/// (upstream js/core/net.ts TcpConn). All state is guarded by the stack's lock.
/// </summary>
internal sealed class TcpConnection : INetworkConnectionEvents
{
    private enum ConnState { Connecting, SynReceived, Established, Closed }

    private const int RtoMs = 1000, RtoMaxMs = 8000, MaxRetries = 8;
    private const int Fin = NetStack.Fin, Syn = NetStack.Syn, Rst = NetStack.Rst, Psh = NetStack.Psh, Ack = NetStack.Ack;

    private readonly NetStack _stack;
    private readonly (int, uint, int) _key;
    private readonly int _gport;  // guest port
    private readonly uint _ip;    // remote, as the guest sees it
    private readonly int _port;
    private uint _rcvNxt;
    private readonly uint _iss;
    private uint _sndUna, _sndNxt, _sndWl;
    private readonly int _mss, _sndWscale, _rcvWscale;
    private readonly ByteQueue _sendq = new(); // from sndUna: in flight, then unsent
    private ConnState _state = ConnState.Connecting;
    private bool _remoteEof, _finSent, _guestFin, _paused;
    private int _rto = RtoMs, _retries;
    private Timer? _timer;
    private int _lastWnd;
    private INetworkConnection? _handle;

    public TcpConnection(NetStack stack, (int, uint, int) key, int gport, uint ip, int port, TcpSegment syn)
    {
        _stack = stack;
        _key = key;
        _gport = gport;
        _ip = ip;
        _port = port;
        Irs = syn.Seq;
        _rcvNxt = syn.Seq + 1;
        _iss = NetStack.RandomIss();
        _sndUna = _sndNxt = _iss; // SYN not sent yet
        _mss = syn.Mss ?? 536;
        _sndWscale = syn.WindowScale ?? 0;
        _rcvWscale = syn.WindowScale is not null ? 4 : 0;
        _sndWl = _iss + 1 + (uint)syn.Window; // right edge of the guest's window
    }

    /// <summary>The guest's initial sequence number (a retransmitted SYN has it).</summary>
    public uint Irs { get; }

    private static bool SeqLt(uint a, uint b) => (int)(a - b) < 0;
    private static bool SeqLe(uint a, uint b) => (int)(a - b) <= 0;
    private static int SeqDiff(uint a, uint b) => (int)(a - b);

    private int RcvWnd()
    {
        long free = Math.Max(0, NetStack.RcvBuf - (_handle?.Buffered ?? 0));
        return (int)Math.Min(free >> _rcvWscale, 0xFFFF);
    }

    private void Send(int flags, uint seq, int payloadLength = 0, ReadOnlySpan<byte> options = default)
    {
        int wnd = RcvWnd();
        _lastWnd = wnd << _rcvWscale;
        Span<byte> payload = payloadLength <= 4096 ? stackalloc byte[payloadLength] : new byte[payloadLength];
        if (payloadLength > 0) _sendq.CopyTo(payload, SeqDiff(seq, _sndUna));
        _stack.SendTcp(_ip, _port, _gport, _rcvNxt, flags, seq, payload, options, wnd);
    }

    private void SendAck() => Send(Ack, _sndNxt);

    private void SynAck()
    {
        // MSS 1460 (TSO frames from the guest may be larger), window scale if the guest offered it
        ReadOnlySpan<byte> mss = [2, 4, 0x05, 0xB4];
        if (_sndWscale != 0 || _rcvWscale != 0) Send(Syn | Ack, _iss, 0, [.. mss, 1, 3, 3, (byte)_rcvWscale]);
        else Send(Syn | Ack, _iss, 0, mss);
        _sndNxt = _iss + 1;
        ArmTimer();
    }

    /// <summary>Sends whatever the guest's window allows, then FIN if due.</summary>
    private void Flush()
    {
        if (_state != ConnState.Established) return;
        bool sent = false;
        while (true)
        {
            int off = SeqDiff(_sndNxt, _sndUna);
            long unsent = _sendq.Length - off;
            int room = SeqDiff(_sndWl, _sndNxt);
            if (unsent <= 0 || room <= 0) break;
            int n = (int)Math.Min(Math.Min(unsent, room), _mss);
            Send(Ack | Psh, _sndNxt, n);
            _sndNxt += (uint)n;
            sent = true;
        }
        if (_remoteEof && !_finSent && SeqDiff(_sndNxt, _sndUna) == _sendq.Length)
        {
            Send(Fin | Ack, _sndNxt);
            _sndNxt++;
            _finSent = true;
            sent = true;
        }
        if (sent || (_sendq.Length > 0 && SeqDiff(_sndWl, _sndNxt) <= 0)) ArmTimer();
        if (_paused && _sendq.Length < NetStack.SndBufHigh / 2)
        {
            _paused = false;
            _handle?.Resume();
        }
    }

    private void ArmTimer()
    {
        _timer ??= new Timer(_ => OnTimer(), null, _rto, Timeout.Infinite);
    }

    private void ClearTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void OnTimer()
    {
        lock (_stack.Gate)
        {
            _timer?.Dispose();
            _timer = null;
            if (_state == ConnState.Closed) return;
            if (++_retries > MaxRetries)
            {
                _stack.Log?.Invoke($"[net] tcp {NetStack.IpString(_ip)}:{_port}: guest unresponsive, resetting");
                Send(Rst | Ack, _sndNxt);
                Close();
                return;
            }
            _rto = Math.Min(_rto * 2, RtoMaxMs);
            if (_state == ConnState.SynReceived)
            {
                _sndNxt = _iss;
                SynAck();
            }
            else if (SeqDiff(_sndNxt, _sndUna) > 0)
            {
                // Go back N (the link is lossless; only when the guest dropped frames)
                _sndNxt = _sndUna;
                _finSent = false;
                Flush();
            }
            else if (_sendq.Length > 0)
            {
                // Zero window probe: an out-of-window segment makes the guest ACK
                Send(Ack, _sndUna - 1);
                ArmTimer();
            }
        }
    }

    public void Connect()
    {
        string? host = _stack.BackendHost(_ip);
        if (host is null)
        {
            Refuse(null);
            return;
        }
        _handle = _stack.Backend.Connect(host, _port, this);
    }

    private void Refuse(Exception? error)
    {
        if (error is not null) _stack.Log?.Invoke($"[net] tcp connect {NetStack.IpString(_ip)}:{_port}: {error.Message}");
        _stack.SendTcp(_ip, _port, _gport, _rcvNxt, Rst | Ack, 0, [], [], 0);
        Close();
    }

    public void Close()
    {
        if (_state == ConnState.Closed) return;
        _state = ConnState.Closed;
        ClearTimer();
        if (_stack.Tcp.TryGetValue(_key, out var c) && c == this) _stack.Tcp.Remove(_key);
        _handle?.Destroy();
    }

    private void MaybeDone()
    {
        if (_guestFin && _finSent && _sndUna == _sndNxt) Close();
    }

    // ---- Backend events ----

    public void OnConnect()
    {
        lock (_stack.Gate)
        {
            if (_state != ConnState.Connecting) return;
            _state = ConnState.SynReceived;
            SynAck();
        }
    }

    public void OnData(ReadOnlySpan<byte> data)
    {
        lock (_stack.Gate)
        {
            if (_state == ConnState.Closed) return;
            _sendq.Push(data.ToArray());
            if (!_paused && _sendq.Length >= NetStack.SndBufHigh)
            {
                _paused = true;
                _handle?.Pause();
            }
            Flush();
        }
    }

    public void OnEnd()
    {
        lock (_stack.Gate)
        {
            if (_state == ConnState.Closed) return;
            _remoteEof = true;
            Flush();
        }
    }

    public void OnDrain()
    {
        lock (_stack.Gate)
        {
            if (_state == ConnState.Established && _lastWnd < NetStack.RcvBuf / 2) SendAck();
        }
    }

    public void OnClose(Exception? error)
    {
        lock (_stack.Gate)
        {
            if (_state == ConnState.Closed) return;
            if (_state == ConnState.Connecting)
            {
                Refuse(error ?? new IOException("connection closed"));
                return;
            }
            if (error is not null)
            {
                _stack.Log?.Invoke($"[net] tcp {NetStack.IpString(_ip)}:{_port}: {error.Message}");
                Send(Rst | Ack, _sndNxt);
                Close();
            }
            else
            {
                _remoteEof = true;
                Flush();
            }
        }
    }

    // ---- Guest segments ----

    /// <summary>A segment from the guest for this connection (under the stack's lock).</summary>
    public void Input(TcpSegment seg, ReadOnlySpan<byte> payload)
    {
        if ((seg.Flags & Rst) != 0)
        {
            Close();
            return;
        }
        if ((seg.Flags & Syn) != 0)
        {
            // A retransmitted SYN: answer again once there is something to say
            if (_state == ConnState.SynReceived)
            {
                _sndNxt = _iss;
                ClearTimer();
                SynAck();
            }
            return;
        }
        if ((seg.Flags & Ack) == 0 || _state == ConnState.Connecting) return;

        uint ack = seg.AckNumber;
        if (SeqLt(_sndUna, ack) && SeqLe(ack, _sndNxt))
        {
            int n = SeqDiff(ack, _sndUna);
            if (_state == ConnState.SynReceived)
            {
                _state = ConnState.Established;
                n--;
            }
            if (_finSent && ack == _sndNxt) n--;
            if (n > 0) _sendq.Drop(n);
            _sndUna = ack;
            _retries = 0;
            _rto = RtoMs;
            ClearTimer();
            if (_sndUna != _sndNxt) ArmTimer();
        }
        if (_state == ConnState.SynReceived) return;
        if (SeqLe(_sndUna, ack)) _sndWl = ack + ((uint)seg.Window << _sndWscale);
        if (_sndUna == _sndNxt) _retries = 0; // answered a window probe

        // Data and FIN, in order only (anything else gets a duplicate ACK)
        int length = payload.Length;
        bool needAck = false;
        bool fin = (seg.Flags & Fin) != 0;
        if (length > 0 || fin)
        {
            var data = payload;
            int skip = SeqDiff(_rcvNxt, seg.Seq);
            if (skip > 0)
            {
                if (skip >= length + (fin ? 1 : 0))
                {
                    SendAck();
                    return;
                }
                data = data[Math.Min(skip, length)..];
            }
            else if (skip < 0)
            {
                SendAck();
                return;
            }
            if (data.Length > 0 && !_guestFin)
            {
                _handle!.Write(data);
                _rcvNxt += (uint)data.Length;
            }
            if (fin && !_guestFin)
            {
                _guestFin = true;
                _rcvNxt++;
                _handle!.End();
            }
            needAck = true;
        }
        uint before = _sndNxt;
        Flush();
        if (needAck && _sndNxt == before) SendAck();
        MaybeDone();
    }
}

/// <summary>A FIFO of bytes with random-access reads from the front.</summary>
internal sealed class ByteQueue
{
    private readonly LinkedList<byte[]> _chunks = new();
    private int _head;

    public long Length { get; private set; }

    public void Push(byte[] chunk)
    {
        if (chunk.Length == 0) return;
        _chunks.AddLast(chunk);
        Length += chunk.Length;
    }

    public void Drop(long n)
    {
        Length -= n;
        while (n > 0)
        {
            var c = _chunks.First!.Value;
            int available = c.Length - _head;
            if (n < available)
            {
                _head += (int)n;
                return;
            }
            n -= available;
            _chunks.RemoveFirst();
            _head = 0;
        }
    }

    public void CopyTo(Span<byte> destination, long offset)
    {
        var node = _chunks.First;
        long pos = _head + offset;
        while (pos >= node!.Value.Length)
        {
            pos -= node.Value.Length;
            node = node.Next;
        }
        int done = 0;
        while (done < destination.Length)
        {
            var c = node!.Value;
            int take = (int)Math.Min(destination.Length - done, c.Length - pos);
            c.AsSpan((int)pos, take).CopyTo(destination[done..]);
            done += take;
            pos = 0;
            node = node.Next;
        }
    }
}
