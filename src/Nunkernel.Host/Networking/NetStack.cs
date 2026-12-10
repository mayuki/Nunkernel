using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Nunkernel.Networking;

/// <summary>Options of <see cref="NetStack"/>.</summary>
public sealed record NetStackOptions
{
    /// <summary>The transport (default: <see cref="SocketNetworkBackend"/>, owned by the stack).</summary>
    public INetworkBackend? Backend { get; init; }
    /// <summary>TCP and UDP to the gateway (10.0.2.2) go to the host's 127.0.0.1.</summary>
    public bool HostLoopback { get; init; }
    /// <summary>The MTU handed out by DHCP (option 26), if any.</summary>
    public int? Mtu { get; init; }
    /// <summary>The guest's MAC address (default 52:54:00:12:34:56).</summary>
    public string? MacAddress { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>Network counters.</summary>
public sealed record NetStatistics(long FramesFromGuest, long FramesToGuest, long TcpOpened, long UdpOpened, long DnsQueries);

/// <summary>
/// A user-mode network stack ("slirp-lite", a port of upstream js/core/net.ts without the tunnel): it terminates the
/// guest's Ethernet frames, answers ARP for the virtual subnet, runs a small DHCP and DNS server, answers pings to the
/// gateway and DNS address, terminates TCP connections and forwards UDP flows, bridging each one to an
/// <see cref="INetworkBackend"/>.
/// <code>
///   10.0.2.0/24   virtual subnet
///   10.0.2.2      gateway (TCP and UDP to it go to the host's loopback with HostLoopback)
///   10.0.2.3      DNS server (A queries resolved by the backend)
///   10.0.2.15     the guest (handed out by DHCP)
/// </code>
/// UDP comes in too, on flows opened from the host (<see cref="OpenInboundUdp"/>, <see cref="UdpPortForward"/>).
/// Not implemented: IPv6, IP fragments, ICMP other than echo to the gateway and DNS address, TCP options beyond MSS and
/// window scale, inbound TCP connections (the machine's port forwards reach the guest over vsock).
/// </summary>
public sealed class NetStack : INetworkDevice
{
    private const int EthArp = 0x0806, EthIp = 0x0800;
    private const int ProtoIcmp = 1, ProtoTcp = 6, ProtoUdp = 17;
    internal const int Fin = 1, Syn = 2, Rst = 4, Psh = 8, Ack = 16;
    internal const int RcvBuf = 256 * 1024;      // guest -> backend bytes accepted before the window closes
    internal const int SndBufHigh = 512 * 1024;  // backend -> guest bytes queued before the backend is paused
    internal static readonly TimeSpan UdpIdle = TimeSpan.FromSeconds(60);
    private const int UdpMaxFlows = 256;

    internal readonly Lock Gate = new();
    internal readonly INetworkBackend Backend;
    private readonly bool _ownsBackend;
    internal readonly Action<string>? Log;
    private readonly bool _hostLoopback;
    private readonly int? _mtu;
    private readonly byte[] _mac;
    internal readonly byte[] GatewayMac = [0x52, 0x55, 0x0A, 0x00, 0x02, 0x02];
    private byte[] _guestMac;
    internal const uint Net = 0x0A000200, Mask = 0xFFFFFF00, Gateway = 0x0A000202, DnsServer = 0x0A000203, Guest = 0x0A00020F;
    internal readonly Dictionary<(int GPort, uint Ip, int Port), TcpConnection> Tcp = [];
    // UDP flows in least recently used order
    private readonly LinkedList<UdpFlow> _udpOrder = new();
    private readonly Dictionary<(int GPort, uint Ip, int Port), LinkedListNode<UdpFlow>> _udp = [];
    private Timer? _udpSweep;
    private string? _udpError;
    private ushort _ipId = 1;
    private Action<byte[]> _output = _ => { };
    private bool _closed;
    private long _framesIn, _framesOut, _tcpOpened, _udpOpened, _dns;

    public NetStack(NetStackOptions? options = null)
    {
        options ??= new NetStackOptions();
        Backend = options.Backend ?? new SocketNetworkBackend();
        _ownsBackend = options.Backend is null;
        Log = options.Log;
        _hostLoopback = options.HostLoopback;
        _mtu = options.Mtu;
        _mac = ParseMac(options.MacAddress ?? "52:54:00:12:34:56");
        _guestMac = _mac;
    }

    public ReadOnlySpan<byte> MacAddress => _mac;

    public NetStatistics Statistics
    {
        get { lock (Gate) return new(_framesIn, _framesOut, _tcpOpened, _udpOpened, _dns); }
    }

    public void Attach(Action<byte[]> deliver)
    {
        lock (Gate) _output = deliver;
    }

    public void Send(ReadOnlySpan<byte> frame)
    {
        lock (Gate)
        {
            if (_closed) return;
            _framesIn++;
            try
            {
                Input(frame.ToArray());
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
            {
                Log?.Invoke($"[net] dropped a malformed frame: {ex.Message}");
            }
        }
    }

    /// <summary>Resets every TCP connection and drops every UDP flow.</summary>
    public void Dispose()
    {
        lock (Gate)
        {
            if (_closed) return;
            _closed = true;
            foreach (var c in Tcp.Values.ToArray()) c.Close();
            foreach (var f in _udpOrder.ToArray()) UdpClose(f);
            _udpSweep?.Dispose();
        }
        if (_ownsBackend) Backend.Dispose();
    }

    internal void Emit(byte[] frame)
    {
        _framesOut++;
        _output(frame);
    }

    private static byte[] ParseMac(string s)
    {
        var parts = s.Split(':');
        if (parts.Length != 6) throw new ArgumentException($"bad MAC address {s}");
        return [.. parts.Select(p => Convert.ToByte(p, 16))];
    }

    internal static string IpString(uint ip) => $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";

    /// <summary>The gateway's address (10.0.2.2), as the guest sees it.</summary>
    public static IPAddress GatewayAddress { get; } = new(Bytes4(Gateway));

    /// <summary>
    /// Lets UDP in: datagrams sent on the returned socket reach the guest's <paramref name="guestPort"/> (on 10.0.2.15)
    /// from <paramref name="source"/>, an IPv4 address and port as the guest sees them (the gateway, or an address
    /// outside the guest's subnet), and the guest's datagrams to that source go to <paramref name="events"/> rather
    /// than to the backend. The flow ends when the socket is closed (no events follow), or, as the guest's own flows
    /// do, after a minute without datagrams or when the stack drops it for a newer one (<see
    /// INetworkDatagramEvents.OnClose"/> with null). <paramref name="events"/> is called with the stack's lock held:
    /// it must not block, nor call back into this stack.
    /// </summary>
    /// <returns>The flow, or null when the guest has a flow between that port and that source already (or the stack is closed).</returns>
    public INetworkDatagramSocket? OpenInboundUdp(IPEndPoint source, int guestPort, INetworkDatagramEvents events)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("an IPv4 address is needed", nameof(source));
        if (guestPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(guestPort));
        uint ip = BinaryPrimitives.ReadUInt32BigEndian(source.Address.GetAddressBytes());
        if (ip == Guest || ip == DnsServer || ip == 0xFFFFFFFF || ip >> 28 == 14 || ip >> 24 is 0 or 127)
            throw new ArgumentException($"{source.Address} cannot be the source of datagrams to the guest", nameof(source));
        lock (Gate)
        {
            if (_closed || _udp.ContainsKey((guestPort, ip, source.Port))) return null;
            if (_udp.Count >= UdpMaxFlows) UdpClose(_udpOrder.First!.Value);
            var relay = new InboundRelay(events);
            var flow = new UdpFlow(this, guestPort, ip, source.Port) { Socket = relay };
            _udpOpened++;
            _udp[flow.Key] = _udpOrder.AddLast(flow);
            _udpSweep ??= new Timer(_ => UdpExpire(), null, UdpIdle / 4, UdpIdle / 4);
            return new InboundFlow(this, flow, relay);
        }
    }

    // The guest's datagrams on an inbound flow: to whoever opened it
    private sealed class InboundRelay(INetworkDatagramEvents events) : INetworkDatagramSocket
    {
        public bool Silent;
        public void Send(ReadOnlySpan<byte> data) => events.OnMessage(data);
        public void Close()
        {
            if (!Silent) events.OnClose(null);
        }
    }

    // The opener's side of an inbound flow: datagrams to the guest
    private sealed class InboundFlow(NetStack stack, UdpFlow flow, InboundRelay relay) : INetworkDatagramSocket
    {
        public void Send(ReadOnlySpan<byte> data) => flow.OnMessage(data);

        public void Close()
        {
            lock (stack.Gate)
            {
                relay.Silent = true;
                stack.UdpClose(flow);
            }
        }
    }

    /// <summary>Where the backend should connect for a guest destination, or null for addresses that are never remote.</summary>
    internal string? BackendHost(uint ip)
    {
        if (ip == Gateway) return _hostLoopback ? "127.0.0.1" : null;
        if ((ip & Mask) == Net) return null;
        if (ip == 0xFFFFFFFF || ip >> 28 == 14 || ip >> 24 == 0 || ip >> 24 == 127) return null;
        return IpString(ip);
    }

    // ---- Checksums ----

    private static uint Sum16(ReadOnlySpan<byte> b, uint s = 0)
    {
        int i = 0;
        for (; i + 1 < b.Length; i += 2) s += (uint)(b[i] << 8 | b[i + 1]);
        if (i < b.Length) s += (uint)(b[i] << 8);
        return s;
    }

    private static ushort Fold(uint s)
    {
        while (s > 0xFFFF) s = (s & 0xFFFF) + (s >> 16);
        return (ushort)~s;
    }

    private static ushort L4Checksum(ReadOnlySpan<byte> l4, uint src, uint dst, int proto)
    {
        uint s = (src >> 16) + (src & 0xFFFF) + (dst >> 16) + (dst & 0xFFFF) + (uint)proto + (uint)l4.Length;
        return Fold(Sum16(l4, s));
    }

    // ---- Input ----

    private void Input(byte[] f)
    {
        if (f.Length < 14) return;
        int type = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(12));
        if (type == EthArp) Arp(f);
        else if (type == EthIp) Ipv4(f);
    }

    private void Arp(byte[] f)
    {
        if (f.Length < 42 || BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(20)) != 1) return; // requests only
        uint tip = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(38));
        uint sip = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(28));
        if (tip == sip || tip == Guest || (tip & Mask) != Net) return;
        _guestMac = f.AsSpan(22, 6).ToArray();
        var r = new byte[42];
        _guestMac.CopyTo(r, 0);
        GatewayMac.CopyTo(r, 6);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(12), EthArp);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(14), 1);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(16), EthIp);
        r[18] = 6;
        r[19] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(20), 2);
        GatewayMac.CopyTo(r, 22);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(28), tip);
        f.AsSpan(22, 6).CopyTo(r.AsSpan(32));
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(38), sip);
        Emit(r);
    }

    private void Ipv4(byte[] f)
    {
        if (f.Length < 34 || f[14] >> 4 != 4) return;
        int ihl = (f[14] & 15) * 4;
        int total = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(16));
        int proto = f[23];
        uint src = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(26)), dst = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(30));
        int l4 = 14 + ihl;
        int end = Math.Min(f.Length, total != 0 ? 14 + total : f.Length);
        if (end < l4) return;
        if ((BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(20)) & 0x3FFF) != 0) return; // fragments: unsupported
        _guestMac = f.AsSpan(6, 6).ToArray();
        switch (proto)
        {
            case ProtoTcp: TcpInput(f, dst, l4, end); break;
            case ProtoUdp: UdpInput(f, src, dst, l4, end); break;
            case ProtoIcmp: IcmpInput(f, src, dst, l4, end); break;
        }
    }

    // ---- Frame builders ----

    /// <summary>Ethernet + IPv4 header for a frame to the guest.</summary>
    private byte[] IpFrame(uint src, uint dst, int proto, int l4Length, byte[]? dstMac = null)
    {
        var f = new byte[34 + l4Length];
        (dstMac ?? _guestMac).CopyTo(f, 0);
        GatewayMac.CopyTo(f, 6);
        f[12] = 0x08;
        f[13] = 0x00;
        f[14] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(16), (ushort)(20 + l4Length));
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(18), ++_ipId);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(20), 0x4000); // DF
        f[22] = 64;
        f[23] = (byte)proto;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(26), src);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(30), dst);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(24), Fold(Sum16(f.AsSpan(14, 20))));
        return f;
    }

    private void SendUdp(uint src, int sport, uint dst, int dport, ReadOnlySpan<byte> payload, byte[]? dstMac = null)
    {
        var f = IpFrame(src, dst, ProtoUdp, 8 + payload.Length, dstMac);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(34), (ushort)sport);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(36), (ushort)dport);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(38), (ushort)(8 + payload.Length));
        payload.CopyTo(f.AsSpan(42));
        ushort sum = L4Checksum(f.AsSpan(34), src, dst, ProtoUdp);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(40), sum == 0 ? (ushort)0xFFFF : sum);
        Emit(f);
    }

    /// <summary>A TCP segment from <paramref name="ip"/>:<paramref name="port"/> to the guest's <paramref name="gport"/>.</summary>
    internal void SendTcp(uint ip, int port, int gport, uint rcvNxt, int flags, uint seq, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options, int window)
    {
        int hl = 20 + options.Length;
        var f = IpFrame(ip, Guest, ProtoTcp, hl + payload.Length);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(34), (ushort)port);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(36), (ushort)gport);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(38), seq);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(42), (flags & Ack) != 0 ? rcvNxt : 0);
        f[46] = (byte)(hl / 4 << 4);
        f[47] = (byte)flags;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(48), (ushort)window);
        options.CopyTo(f.AsSpan(54));
        payload.CopyTo(f.AsSpan(34 + hl));
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(50), L4Checksum(f.AsSpan(34), ip, Guest, ProtoTcp));
        Emit(f);
    }

    // ---- ICMP ----

    private void IcmpInput(byte[] f, uint src, uint dst, int l4, int end)
    {
        if (f[l4] != 8 || end - l4 < 8) return; // echo requests only
        if (dst == Gateway || dst == DnsServer)
        {
            EchoReply(f.AsSpan(l4, end - l4), dst, src);
            return;
        }
        if (BackendHost(dst) is null) return;
        // No ping through the backend: administratively prohibited
        IcmpUnreachable(f.AsSpan(14, l4 + 8 - 14), src, Gateway, 13);
    }

    private void EchoReply(ReadOnlySpan<byte> message, uint src, uint dst)
    {
        var r = IpFrame(src, dst, ProtoIcmp, message.Length);
        message.CopyTo(r.AsSpan(34));
        r[34] = 0;
        r[36] = r[37] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(36), Fold(Sum16(r.AsSpan(34, message.Length))));
        Emit(r);
    }

    /// <summary>Destination unreachable for a packet from <paramref name="src"/> to <paramref name="dst"/>; <paramref name="quote"/> is its IP header and first 8 bytes.</summary>
    private void IcmpUnreachable(ReadOnlySpan<byte> quote, uint src, uint dst, int code)
    {
        var r = IpFrame(dst, src, ProtoIcmp, 8 + quote.Length);
        r[34] = 3;
        r[35] = (byte)code;
        quote.CopyTo(r.AsSpan(42));
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(36), Fold(Sum16(r.AsSpan(34, 8 + quote.Length))));
        Emit(r);
    }

    // ---- UDP: DHCP, DNS and flows to the backend ----

    private void UdpInput(byte[] f, uint src, uint dst, int l4, int end)
    {
        if (end - l4 < 8) return;
        int sport = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4)), dport = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4 + 2));
        int udpLength = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4 + 4));
        var payload = f.AsSpan(l4 + 8, Math.Max(0, Math.Min(end, l4 + udpLength) - l4 - 8));
        if (dport == 67)
        {
            Dhcp(payload);
            return;
        }
        if (dport == 53 && (dst == DnsServer || dst == Gateway))
        {
            _ = DnsQueryAsync(payload.ToArray(), src, sport, dst);
            return;
        }
        if (dst == 0xFFFFFFFF || dst >> 28 == 14) return;
        var quote = f.AsSpan(14, l4 + 8 - 14).ToArray();
        var key = (sport, dst, dport);
        UdpFlow? flow;
        if (_udp.TryGetValue(key, out var node))
        {
            // The guest's flow, or one opened from the host (to the gateway too)
            flow = node.Value;
        }
        else
        {
            string? host = BackendHost(dst);
            if (host is null)
            {
                IcmpUnreachable(quote, src, dst, 3);
                return;
            }
            flow = UdpOpen(sport, dst, dport, host, quote);
        }
        if (flow is null) return;
        flow.Quote = quote;
        UdpTouch(flow);
        flow.Socket?.Send(payload);
    }

    private UdpFlow? UdpOpen(int gport, uint ip, int port, string host, byte[] quote)
    {
        if (_udp.Count >= UdpMaxFlows) UdpClose(_udpOrder.First!.Value);
        var flow = new UdpFlow(this, gport, ip, port) { Quote = quote };
        _udpOpened++;
        flow.Socket = Backend.OpenUdp(host, port, gport, flow);
        if (flow.Closed) return null;
        if (flow.Socket is null)
        {
            IcmpUnreachable(quote, Guest, ip, 3);
            return null;
        }
        _udp[flow.Key] = _udpOrder.AddLast(flow);
        _udpSweep ??= new Timer(_ => UdpExpire(), null, UdpIdle / 4, UdpIdle / 4);
        return flow;
    }

    private void UdpTouch(UdpFlow flow)
    {
        if (_udp.TryGetValue(flow.Key, out var node))
        {
            _udpOrder.Remove(node);
            _udpOrder.AddLast(node);
        }
        flow.LastActive = Environment.TickCount64;
    }

    private void UdpExpire()
    {
        lock (Gate)
        {
            long old = Environment.TickCount64 - (long)UdpIdle.TotalMilliseconds;
            while (_udpOrder.First is { } first && first.Value.LastActive < old) UdpClose(first.Value);
        }
    }

    private void UdpClose(UdpFlow flow)
    {
        if (flow.Closed) return;
        flow.Closed = true;
        if (_udp.Remove(flow.Key, out var node)) _udpOrder.Remove(node);
        flow.Socket?.Close();
        if (_udp.Count == 0)
        {
            _udpSweep?.Dispose();
            _udpSweep = null;
        }
    }

    private sealed class UdpFlow(NetStack stack, int gport, uint ip, int port) : INetworkDatagramEvents
    {
        public (int, uint, int) Key => (gport, ip, port);
        public INetworkDatagramSocket? Socket;
        /// <summary>The IP header and first 8 bytes of the last datagram (ICMP errors quote it).</summary>
        public byte[] Quote = [];
        public long LastActive = Environment.TickCount64;
        public bool Closed;

        public void OnMessage(ReadOnlySpan<byte> data)
        {
            lock (stack.Gate)
            {
                if (Closed || stack._closed) return;
                stack._udpError = null;
                stack.UdpTouch(this);
                stack.SendUdp(ip, port, Guest, gport, data);
            }
        }

        public void OnClose(Exception? error)
        {
            lock (stack.Gate)
            {
                if (Closed) return;
                stack.UdpClose(this);
                if (stack._closed) return;
                if (error is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                    stack.IcmpUnreachable(Quote, Guest, ip, 3);
                else if (error is not null && error.Message != stack._udpError)
                {
                    stack._udpError = error.Message;
                    stack.Log?.Invoke($"[net] udp {IpString(ip)}:{port}: {error.Message}");
                }
            }
        }
    }

    private void Dhcp(ReadOnlySpan<byte> p)
    {
        if (p.Length < 240 || p[0] != 1) return;
        if (BinaryPrimitives.ReadUInt32BigEndian(p[236..]) != 0x63825363) return;
        int type = 0;
        for (int i = 240; i < p.Length && p[i] != 255;)
        {
            if (p[i] == 0) { i++; continue; }
            if (i + 2 >= p.Length) break;
            if (p[i] == 53) type = p[i + 2];
            i += 2 + p[i + 1];
        }
        int reply = type switch { 1 => 2, 3 => 5, 8 => 5, _ => 0 }; // DISCOVER -> OFFER, REQUEST -> ACK, INFORM -> ACK
        if (reply == 0) return;
        var opts = new List<byte> { 53, 1, (byte)reply, 54, 4 };
        opts.AddRange(Bytes4(Gateway));
        if (type != 8) { opts.AddRange([51, 4]); opts.AddRange(Bytes4(86400)); }
        opts.AddRange([1, 4]); opts.AddRange(Bytes4(Mask));
        opts.AddRange([3, 4]); opts.AddRange(Bytes4(Gateway));
        opts.AddRange([6, 4]); opts.AddRange(Bytes4(DnsServer));
        opts.AddRange([28, 4]); opts.AddRange(Bytes4(Net | ~Mask));
        if (_mtu is { } mtu) opts.AddRange([26, 2, (byte)(mtu >> 8), (byte)mtu]);
        opts.Add(255);
        var r = new byte[240 + opts.Count];
        r[0] = 2;
        r[1] = 1;
        r[2] = 6;
        p[4..8].CopyTo(r.AsSpan(4));     // xid
        p[10..12].CopyTo(r.AsSpan(10));  // flags
        p[12..16].CopyTo(r.AsSpan(12));  // ciaddr
        if (type != 8) BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(16), Guest); // yiaddr
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(20), Gateway);             // siaddr
        p[28..44].CopyTo(r.AsSpan(28));  // chaddr
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(236), 0x63825363);
        opts.CopyTo(r, 240);
        var chaddr = p[28..34].ToArray();
        SendUdp(Gateway, 67, 0xFFFFFFFF, 68, r, [255, 255, 255, 255, 255, 255]);
        if (reply == 5) _guestMac = chaddr;
    }

    private static byte[] Bytes4(uint n) => [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];

    private async Task DnsQueryAsync(byte[] q, uint src, int sport, uint dst)
    {
        if (q.Length < 12) return;
        if ((q[2] & 0x80) != 0 || BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(4)) != 1) return; // one question, queries only
        var labels = new List<string>();
        int i = 12;
        while (i < q.Length && q[i] != 0)
        {
            if ((q[i] & 0xC0) != 0 || i + 1 + q[i] > q.Length) return;
            labels.Add(Encoding.ASCII.GetString(q, i + 1, q[i]));
            i += 1 + q[i];
        }
        if (i + 5 > q.Length) return;
        int qtype = BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(i + 1)), qclass = BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(i + 3));
        int qend = i + 5;
        string name = string.Join('.', labels);
        lock (Gate) _dns++;
        int rcode = 0;
        IPAddress[] addresses = [];
        if (qtype == 1 && qclass == 1)
        {
            try
            {
                addresses = [.. (await Backend.LookupAsync(name).ConfigureAwait(false)).Where(a => a.AddressFamily == AddressFamily.InterNetwork)];
                if (addresses.Length == 0) rcode = 3;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
            {
                rcode = 3;
            }
            catch (Exception ex)
            {
                rcode = 2;
                Log?.Invoke($"[net] dns {name}: {ex.Message}");
            }
        }
        // Other types (AAAA, ...): NOERROR without answers
        var r = new byte[qend + addresses.Length * 16];
        q.AsSpan(0, qend).CopyTo(r);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2), (ushort)(0x8000 | (q[2] & 1) << 8 | 0x80 | rcode)); // QR, RD copied, RA
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), (ushort)addresses.Length);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(10), 0);
        int o = qend;
        foreach (var a in addresses)
        {
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(o), 0xC00C);
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(o + 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(o + 4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(o + 6), 60);
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(o + 10), 4);
            a.GetAddressBytes().CopyTo(r, o + 12);
            o += 16;
        }
        lock (Gate)
        {
            if (!_closed) SendUdp(dst, 53, src, sport, r);
        }
    }

    // ---- TCP ----

    private void TcpInput(byte[] f, uint dst, int l4, int end)
    {
        if (end - l4 < 20) return;
        int hl = (f[l4 + 12] >> 4) * 4;
        if (l4 + hl > end) return;
        var seg = new TcpSegment
        {
            SourcePort = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4)),
            DestinationPort = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4 + 2)),
            Seq = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(l4 + 4)),
            AckNumber = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(l4 + 8)),
            Flags = f[l4 + 13],
            Window = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4 + 14)),
        };
        var payload = f.AsMemory(l4 + hl, end - l4 - hl);
        var key = (seg.SourcePort, dst, seg.DestinationPort);
        Tcp.TryGetValue(key, out var c);
        if ((seg.Flags & (Syn | Ack)) == Syn)
        {
            if (c is not null && c.Irs == seg.Seq)
            {
                c.Input(seg, payload.Span);
                return;
            }
            c?.Close();
            for (int i = l4 + 20; i < l4 + hl;)
            {
                int kind = f[i];
                if (kind == 0) break;
                if (kind == 1) { i++; continue; }
                if (i + 1 >= l4 + hl) break;
                if (kind == 2 && i + 3 < l4 + hl) seg.Mss = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(i + 2));
                if (kind == 3 && i + 2 < l4 + hl) seg.WindowScale = Math.Min((int)f[i + 2], 14);
                i += Math.Max(2, (int)f[i + 1]);
            }
            c = new TcpConnection(this, key, seg.SourcePort, dst, seg.DestinationPort, seg);
            Tcp[key] = c;
            _tcpOpened++;
            c.Connect();
            return;
        }
        if (c is not null)
        {
            c.Input(seg, payload.Span);
            return;
        }
        if ((seg.Flags & Rst) != 0) return;
        // No such connection: reset
        if ((seg.Flags & Ack) != 0)
            SendTcp(dst, seg.DestinationPort, seg.SourcePort, 0, Rst, seg.AckNumber, [], [], 0);
        else
            SendTcp(dst, seg.DestinationPort, seg.SourcePort, seg.Seq + (uint)payload.Length + ((seg.Flags & Fin) != 0 ? 1u : 0u), Rst | Ack, 0, [], [], 0);
    }

    internal static uint RandomIss() => BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
}

internal struct TcpSegment
{
    public int SourcePort, DestinationPort, Flags, Window;
    public uint Seq, AckNumber;
    public int? Mss, WindowScale;
}
