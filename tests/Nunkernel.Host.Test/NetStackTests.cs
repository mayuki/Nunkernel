using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Nunkernel.Networking;

namespace Nunkernel.Host.Test;

/// <summary>The user-mode NAT, fed with hand-built Ethernet frames and a scripted backend.</summary>
public sealed class NetStackTests : IDisposable
{
    private static readonly byte[] GuestMac = [0x52, 0x54, 0x00, 0x12, 0x34, 0x56];
    private static readonly byte[] GatewayMac = [0x52, 0x55, 0x0A, 0x00, 0x02, 0x02];
    private const uint Guest = 0x0A00020F, Gateway = 0x0A000202, Dns = 0x0A000203;

    private readonly FakeBackend _backend = new();
    private readonly NetStack _stack;
    private readonly BlockingCollection<byte[]> _toGuest = [];

    public NetStackTests()
    {
        _stack = new NetStack(new NetStackOptions { Backend = _backend });
        _stack.Attach(_toGuest.Add);
    }

    public void Dispose() => _stack.Dispose();

    private byte[] Next()
    {
        Assert.True(_toGuest.TryTake(out var f, TimeSpan.FromSeconds(10)), "no frame for the guest");
        return f;
    }

    // ---- Frame building and checking ----

    private static byte[] Ethernet(byte[] dstMac, int type, byte[] payload)
    {
        var f = new byte[14 + payload.Length];
        dstMac.CopyTo(f, 0);
        GuestMac.CopyTo(f, 6);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(12), (ushort)type);
        payload.CopyTo(f, 14);
        return f;
    }

    private static byte[] Ip(uint src, uint dst, int proto, byte[] l4)
    {
        var p = new byte[20 + l4.Length];
        p[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)p.Length);
        p[8] = 64;
        p[9] = (byte)proto;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(12), src);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(16), dst);
        l4.CopyTo(p, 20);
        return Ethernet(GatewayMac, 0x0800, p);
    }

    private static byte[] Udp(uint src, int sport, uint dst, int dport, byte[] payload)
    {
        var u = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(u, (ushort)sport);
        BinaryPrimitives.WriteUInt16BigEndian(u.AsSpan(2), (ushort)dport);
        BinaryPrimitives.WriteUInt16BigEndian(u.AsSpan(4), (ushort)u.Length);
        payload.CopyTo(u, 8);
        return Ip(src, dst, 17, u);
    }

    private static byte[] Tcp(uint dst, int sport, int dport, uint seq, uint ack, int flags, byte[]? payload = null, byte[]? options = null)
    {
        options ??= [];
        payload ??= [];
        var t = new byte[20 + options.Length + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)sport);
        BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan(2), (ushort)dport);
        BinaryPrimitives.WriteUInt32BigEndian(t.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(t.AsSpan(8), ack);
        t[12] = (byte)((20 + options.Length) / 4 << 4);
        t[13] = (byte)flags;
        BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan(14), 64240);
        options.CopyTo(t, 20);
        payload.CopyTo(t, 20 + options.Length);
        return Ip(Guest, dst, 6, t);
    }

    private static ushort Checksum(ReadOnlySpan<byte> b, uint s = 0)
    {
        int i = 0;
        for (; i + 1 < b.Length; i += 2) s += (uint)(b[i] << 8 | b[i + 1]);
        if (i < b.Length) s += (uint)(b[i] << 8);
        while (s > 0xFFFF) s = (s & 0xFFFF) + (s >> 16);
        return (ushort)~s;
    }

    /// <summary>Checks the IPv4 header checksum and the TCP/UDP/ICMP checksum of a frame to the guest; returns the L4 part.</summary>
    private static (uint Src, uint Dst, int Proto, byte[] L4) ParseIp(byte[] f)
    {
        Assert.Equal(0x0800, BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(12)));
        var ip = f.AsSpan(14);
        Assert.Equal(0, Checksum(ip[..20]));
        int total = BinaryPrimitives.ReadUInt16BigEndian(ip[2..]);
        uint src = BinaryPrimitives.ReadUInt32BigEndian(ip[12..]), dst = BinaryPrimitives.ReadUInt32BigEndian(ip[16..]);
        int proto = ip[9];
        var l4 = ip[20..total].ToArray();
        uint pseudo = (src >> 16) + (src & 0xFFFF) + (dst >> 16) + (dst & 0xFFFF) + (uint)proto + (uint)l4.Length;
        Assert.Equal(0, proto == 1 ? Checksum(l4) : Checksum(l4, pseudo));
        return (src, dst, proto, l4);
    }

    // ---- Tests ----

    [Fact]
    public void ArpForTheGatewayIsAnswered()
    {
        var a = new byte[28];
        BinaryPrimitives.WriteUInt16BigEndian(a, 1);
        BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(2), 0x0800);
        a[4] = 6;
        a[5] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(6), 1); // request
        GuestMac.CopyTo(a, 8);
        BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(14), Guest);
        BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(24), Gateway);
        _stack.Send(Ethernet([255, 255, 255, 255, 255, 255], 0x0806, a));
        var r = Next();
        Assert.Equal(0x0806, BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(12)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(20))); // reply
        Assert.Equal(GatewayMac, r[22..28]);
        Assert.Equal(Gateway, BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(28)));
        Assert.Equal(GuestMac, r[0..6]);
    }

    [Fact]
    public void DhcpHandsOutTheGuestAddress()
    {
        var bootp = new byte[244];
        bootp[0] = 1; // BOOTREQUEST
        bootp[1] = 1;
        bootp[2] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(bootp.AsSpan(4), 0x12345678); // xid
        GuestMac.CopyTo(bootp, 28);
        BinaryPrimitives.WriteUInt32BigEndian(bootp.AsSpan(236), 0x63825363);
        bootp[240] = 53;
        bootp[241] = 1;
        bootp[242] = 1; // DISCOVER
        bootp[243] = 255;
        _stack.Send(Udp(0, 68, 0xFFFFFFFF, 67, bootp));

        var (src, dst, proto, l4) = ParseIp(Next());
        Assert.Equal((Gateway, 0xFFFFFFFFu, 17), (src, dst, proto));
        var reply = l4[8..];
        Assert.Equal(2, reply[0]); // BOOTREPLY
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)));
        Assert.Equal(Guest, BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(16))); // yiaddr
        var options = new Dictionary<int, byte[]>();
        for (int i = 240; reply[i] != 255; i += 2 + reply[i + 1]) options[reply[i]] = reply[(i + 2)..(i + 2 + reply[i + 1])];
        Assert.Equal([2], options[53]); // OFFER
        Assert.Equal(Gateway, BinaryPrimitives.ReadUInt32BigEndian(options[3])); // router
        Assert.Equal(Dns, BinaryPrimitives.ReadUInt32BigEndian(options[6]));     // DNS
        Assert.Equal(0xFFFFFF00u, BinaryPrimitives.ReadUInt32BigEndian(options[1]));
    }

    [Fact]
    public void PingsToTheGatewayAreAnswered()
    {
        var echo = new byte[16];
        echo[0] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(echo.AsSpan(4), 0x4242); // id
        BinaryPrimitives.WriteUInt16BigEndian(echo.AsSpan(6), 7);      // seq
        "pingdata"u8.CopyTo(echo.AsSpan(8));
        BinaryPrimitives.WriteUInt16BigEndian(echo.AsSpan(2), Checksum(echo));
        _stack.Send(Ip(Guest, Gateway, 1, echo));
        var (src, dst, proto, l4) = ParseIp(Next());
        Assert.Equal((Gateway, Guest, 1), (src, dst, proto));
        Assert.Equal(0, l4[0]); // echo reply
        Assert.Equal(echo[4..], l4[4..]);
    }

    private static byte[] DnsQuery(ushort id, string name)
    {
        var q = new List<byte>();
        q.AddRange([(byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var label in name.Split('.'))
        {
            q.Add((byte)label.Length);
            q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.AddRange([0, 0, 1, 0, 1]); // A, IN
        return [.. q];
    }

    [Fact]
    public void DnsQueriesAreResolvedByTheBackend()
    {
        _backend.Hosts["example.test"] = [IPAddress.Parse("192.0.2.7"), IPAddress.Parse("192.0.2.8")];
        _stack.Send(Udp(Guest, 40000, Dns, 53, DnsQuery(0xBEEF, "example.test")));
        var (src, _, _, l4) = ParseIp(Next());
        Assert.Equal(Dns, src);
        var r = l4[8..];
        Assert.Equal(0xBEEF, BinaryPrimitives.ReadUInt16BigEndian(r));
        Assert.Equal(0x8180, BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(2))); // response, RD, RA, NOERROR
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(6)));
        Assert.Equal(new byte[] { 192, 0, 2, 7 }, r[^20..^16]);
        Assert.Equal(new byte[] { 192, 0, 2, 8 }, r[^4..]);

        _stack.Send(Udp(Guest, 40001, Dns, 53, DnsQuery(1, "missing.test")));
        var (_, _, _, l4b) = ParseIp(Next());
        Assert.Equal(3, l4b[8 + 3] & 0x0F); // NXDOMAIN
    }

    [Fact]
    public async Task TcpConnectionsAreBridgedToTheBackend()
    {
        const uint remote = 0xC000020A; // 192.0.2.10
        const uint iss = 1000;
        _stack.Send(Tcp(remote, 50000, 80, iss, 0, 0x02, options: [2, 4, 0x05, 0xB4]));
        var conn = await _backend.Connections.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("192.0.2.10", 80), (conn.Host, conn.Port));

        conn.Events.OnConnect();
        var (src, _, _, synAck) = ParseIp(Next());
        Assert.Equal(remote, src);
        Assert.Equal(0x12, synAck[13]); // SYN | ACK
        Assert.Equal(iss + 1, BinaryPrimitives.ReadUInt32BigEndian(synAck.AsSpan(8)));
        uint serverSeq = BinaryPrimitives.ReadUInt32BigEndian(synAck.AsSpan(4));

        _stack.Send(Tcp(remote, 50000, 80, iss + 1, serverSeq + 1, 0x18, "GET /"u8.ToArray()));
        Assert.Equal("GET /", Encoding.ASCII.GetString(conn.Written.ToArray()));
        var (_, _, _, ack) = ParseIp(Next());
        Assert.Equal(iss + 6, BinaryPrimitives.ReadUInt32BigEndian(ack.AsSpan(8)));

        conn.Events.OnData("200 OK"u8);
        var (_, _, _, data) = ParseIp(Next());
        int hl = (data[12] >> 4) * 4;
        Assert.Equal("200 OK", Encoding.ASCII.GetString(data, hl, data.Length - hl));
        Assert.Equal(serverSeq + 1, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)));

        // The guest closes: the backend half-closes; the backend closes: the guest gets FIN
        _stack.Send(Tcp(remote, 50000, 80, iss + 6, serverSeq + 7, 0x11));
        Assert.True(conn.Ended);
        conn.Events.OnClose(null);
        byte[] fin;
        do (_, _, _, fin) = ParseIp(Next()); while ((fin[13] & 0x01) == 0);
        Assert.Equal(serverSeq + 7, BinaryPrimitives.ReadUInt32BigEndian(fin.AsSpan(4)));
    }

    [Fact]
    public void ConnectionsToTheVirtualSubnetAreReset()
    {
        _stack.Send(Tcp(0x0A000263, 50001, 22, 5, 0, 0x02)); // 10.0.2.99
        var (_, _, _, rst) = ParseIp(Next());
        Assert.Equal(0x14, rst[13]); // RST | ACK
        Assert.False(_backend.Connections.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task UdpFlowsGoThroughTheBackend()
    {
        _stack.Send(Udp(Guest, 40100, 0xC000020A, 5353, "question"u8.ToArray()));
        var flow = await _backend.Flows.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("192.0.2.10", 5353), (flow.Host, flow.Port));
        Assert.Equal("question", Encoding.ASCII.GetString(Assert.Single(flow.Sent)));
        flow.Events.OnMessage("answer"u8);
        var (src, dst, proto, l4) = ParseIp(Next());
        Assert.Equal((0xC000020Au, Guest, 17), (src, dst, proto));
        Assert.Equal(5353, BinaryPrimitives.ReadUInt16BigEndian(l4));
        Assert.Equal(40100, BinaryPrimitives.ReadUInt16BigEndian(l4.AsSpan(2)));
        Assert.Equal("answer", Encoding.ASCII.GetString(l4, 8, l4.Length - 8));

        // A closed remote port reaches the guest as ICMP port unreachable
        flow.Events.OnClose(new SocketException((int)SocketError.ConnectionRefused));
        var (_, _, icmpProto, icmp) = ParseIp(Next());
        Assert.Equal((1, 3, 3), (icmpProto, (int)icmp[0], (int)icmp[1]));
    }

    [Fact]
    public async Task InboundUdpReachesTheGuestAndItsAnswersGoBack()
    {
        var events = new RecordingEvents();
        var source = new IPEndPoint(IPAddress.Parse("192.0.2.20"), 7000);
        var flow = _stack.OpenInboundUdp(source, 53, events)!;
        Assert.NotNull(flow);
        Assert.Null(_stack.OpenInboundUdp(source, 53, new RecordingEvents()));

        flow.Send("query"u8);
        var (src, dst, proto, l4) = ParseIp(Next());
        Assert.Equal((0xC0000214u, Guest, 17), (src, dst, proto));
        Assert.Equal((7000, 53), (BinaryPrimitives.ReadUInt16BigEndian(l4), BinaryPrimitives.ReadUInt16BigEndian(l4.AsSpan(2))));
        Assert.Equal("query", Encoding.ASCII.GetString(l4, 8, l4.Length - 8));

        // The guest's answer goes to the opener, not to the backend
        _stack.Send(Udp(Guest, 53, 0xC0000214, 7000, "answer"u8.ToArray()));
        Assert.Equal("answer", Encoding.ASCII.GetString(Assert.Single(events.Messages)));
        Assert.False(_backend.Flows.Reader.TryPeek(out _));

        // Closed by its opener: no event, and the guest's next datagram to that address is a flow of its own
        flow.Close();
        _stack.Send(Udp(Guest, 53, 0xC0000214, 7000, "again"u8.ToArray()));
        var own = await _backend.Flows.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("192.0.2.20", 7000), (own.Host, own.Port));
        Assert.False(events.Closed);
        Assert.Throws<ArgumentException>(() => _stack.OpenInboundUdp(new IPEndPoint(IPAddress.Parse("10.0.2.15"), 1), 53, events));
    }

    [Fact]
    public void InboundUdpFromTheGatewayIsAnsweredWithoutHostLoopback()
    {
        var events = new RecordingEvents();
        var flow = _stack.OpenInboundUdp(new IPEndPoint(NetStack.GatewayAddress, 20001), 5000, events)!;
        flow.Send("in"u8);
        Assert.Equal((Gateway, Guest), ParseIp(Next()) is var (src, dst, _, _) ? (src, dst) : default);
        _stack.Send(Udp(Guest, 5000, Gateway, 20001, "out"u8.ToArray()));
        Assert.Equal("out", Encoding.ASCII.GetString(Assert.Single(events.Messages)));
        Assert.False(_toGuest.TryTake(out _, TimeSpan.FromMilliseconds(100)), "the guest got an ICMP error");
        // Dropped with the stack: OnClose
        _stack.Dispose();
        Assert.True(events.Closed);
    }

    [Fact]
    public async Task UdpPortForwardGivesEachClientAFlowOfItsOwn()
    {
        using var forward = new UdpPortForward(_stack, new IPEndPoint(IPAddress.Loopback, 0), 9999);
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var token = TestContext.Current.CancellationToken;
        var ports = new List<int>();
        foreach (var (client, text) in new[] { (first, "one"), (second, "two") })
        {
            await client.SendAsync(Encoding.ASCII.GetBytes(text), forward.LocalEndPoint, token);
            var (src, dst, _, l4) = ParseIp(Next());
            Assert.Equal((Gateway, Guest), (src, dst));
            int sourcePort = BinaryPrimitives.ReadUInt16BigEndian(l4);
            Assert.Equal(9999, BinaryPrimitives.ReadUInt16BigEndian(l4.AsSpan(2)));
            Assert.Equal(text, Encoding.ASCII.GetString(l4, 8, l4.Length - 8));
            ports.Add(sourcePort);
            _stack.Send(Udp(Guest, 9999, Gateway, sourcePort, Encoding.ASCII.GetBytes(text + "!")));
            var reply = await client.ReceiveAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal(text + "!", Encoding.ASCII.GetString(reply.Buffer));
            Assert.Equal(forward.LocalEndPoint, reply.RemoteEndPoint);
        }
        Assert.NotEqual(ports[0], ports[1]);
        // The same client keeps its flow
        await first.SendAsync("more"u8.ToArray(), forward.LocalEndPoint, token);
        Assert.Equal(ports[0], BinaryPrimitives.ReadUInt16BigEndian(ParseIp(Next()).L4));
    }

    private sealed class RecordingEvents : INetworkDatagramEvents
    {
        public readonly List<byte[]> Messages = [];
        public bool Closed;
        public void OnMessage(ReadOnlySpan<byte> data) => Messages.Add(data.ToArray());
        public void OnClose(Exception? error) => Closed = true;
    }

    private sealed class FakeBackend : INetworkBackend
    {
        public readonly Dictionary<string, IPAddress[]> Hosts = [];
        public readonly System.Threading.Channels.Channel<FakeConnection> Connections = System.Threading.Channels.Channel.CreateUnbounded<FakeConnection>();
        public readonly System.Threading.Channels.Channel<FakeFlow> Flows = System.Threading.Channels.Channel.CreateUnbounded<FakeFlow>();

        public INetworkConnection Connect(string host, int port, INetworkConnectionEvents events)
        {
            var c = new FakeConnection(host, port, events);
            Connections.Writer.TryWrite(c);
            return c;
        }

        public INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events)
        {
            var f = new FakeFlow(host, port, events);
            Flows.Writer.TryWrite(f);
            return f;
        }

        public Task<IPAddress[]> LookupAsync(string name, CancellationToken cancellationToken = default)
            => Hosts.TryGetValue(name, out var a) ? Task.FromResult(a) : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

        public void Dispose() { }
    }

    private sealed class FakeConnection(string host, int port, INetworkConnectionEvents events) : INetworkConnection
    {
        public string Host => host;
        public int Port => port;
        public INetworkConnectionEvents Events => events;
        public readonly List<byte> Written = [];
        public bool Ended;
        public void Write(ReadOnlySpan<byte> data) => Written.AddRange(data);
        public void End() => Ended = true;
        public void Destroy() { }
        public void Pause() { }
        public void Resume() { }
        public long Buffered => 0;
    }

    private sealed class FakeFlow(string host, int port, INetworkDatagramEvents events) : INetworkDatagramSocket
    {
        public string Host => host;
        public int Port => port;
        public INetworkDatagramEvents Events => events;
        public readonly List<byte[]> Sent = [];
        public void Send(ReadOnlySpan<byte> data) => Sent.Add(data.ToArray());
        public void Close() { }
    }
}
