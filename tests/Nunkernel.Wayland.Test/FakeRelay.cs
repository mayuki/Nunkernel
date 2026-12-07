using System.Buffers.Binary;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Test;

/// <summary>An event the compositor sent to an app, decoded far enough for assertions.</summary>
internal sealed record Event(uint Conn, uint ObjectId, ushort Opcode, byte[] Body, uint FdKind = 0, byte[]? Aux = null)
{
    public WireReader Args => new(Body);
}

/// <summary>
/// Plays the guest's relay against a compositor: sends apps' requests as link messages and decodes what comes back.
/// </summary>
internal sealed class FakeRelay : ILinkSender, ILinkFrameHandler
{
    private readonly WireWriter _wire = new();
    private uint _commitSerial;

    public FakeRelay(IBufferSource? buffers = null, IGpuSource? gpu = null)
    {
        Compositor = new WaylandCompositor { Logger = Log.Add };
        Compositor.AttachLink(this, buffers, gpu);
    }

    public WaylandCompositor Compositor { get; }
    public List<string> Log { get; } = [];
    public List<Event> Events { get; } = [];
    public List<(uint Conn, uint Serial)> Acks { get; } = [];
    public List<uint> Closed { get; } = [];
    /// <summary>DMABUF_CREATED frames, each with the number of events that came before it.</summary>
    public List<(uint Conn, uint Params, uint Buffer, int EventsBefore)> DmabufsCreated { get; } = [];

    // ---- ILinkSender: what the compositor sends ----

    /// <summary>The engine→relay frames: WIRE, CONN_CLOSE, FDMSG, SRVOBJ, ACK, DMABUF_CREATED.</summary>
    public void Send(byte[] message)
    {
        ReadOnlySpan<byte> m = message;
        static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32LittleEndian(s[at..]);
        while (!m.IsEmpty)
        {
            switch (m[0])
            {
                case FrameType.Wire:
                {
                    int len = (int)U32(m, 5);
                    ((ILinkFrameHandler)this).OnWire(U32(m, 1), m.Slice(9, len));
                    m = m[(9 + len)..];
                    break;
                }
                case FrameType.ConnClose:
                    Closed.Add(U32(m, 1));
                    m = m[5..];
                    break;
                case FrameType.FdMsg:
                {
                    int wireLen = (int)U32(m, 9);
                    int auxLen = (int)U32(m, 13 + wireLen);
                    ((ILinkFrameHandler)this).OnFdMsg(U32(m, 1), U32(m, 5), m.Slice(13, wireLen), m.Slice(17 + wireLen, auxLen));
                    m = m[(17 + wireLen + auxLen)..];
                    break;
                }
                case FrameType.SrvObj:
                    m = m[13..];
                    break;
                case FrameType.Ack:
                    Acks.Add((U32(m, 1), U32(m, 5)));
                    m = m[9..];
                    break;
                case FrameType.DmabufCreated:
                    DmabufsCreated.Add((U32(m, 1), U32(m, 5), U32(m, 9), Events.Count));
                    m = m[13..];
                    break;
                default:
                    throw new InvalidDataException($"frame 0x{m[0]:x2} from the compositor");
            }
        }
    }

    void ILinkFrameHandler.OnWire(uint conn, ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var h = WireHeader.Read(bytes);
            Events.Add(new Event(conn, h.ObjectId, h.Opcode, bytes.Slice(WireHeader.Length, h.Size - WireHeader.Length).ToArray()));
            bytes = bytes[h.Size..];
        }
    }

    void ILinkFrameHandler.OnFdMsg(uint conn, uint kind, ReadOnlySpan<byte> wire, ReadOnlySpan<byte> aux)
    {
        if (wire.IsEmpty)
        {
            Events.Add(new Event(conn, 0, 0, [], kind, aux.ToArray()));
            return;
        }
        var h = WireHeader.Read(wire);
        Events.Add(new Event(conn, h.ObjectId, h.Opcode, wire[WireHeader.Length..].ToArray(), kind, aux.ToArray()));
    }

    void ILinkFrameHandler.OnConnClose(uint conn) => Closed.Add(conn);
    void ILinkFrameHandler.OnConnOpen(uint conn) { }
    void ILinkFrameHandler.OnConnScale(uint conn, uint scale) { }
    void ILinkFrameHandler.OnHandleOpen(uint conn, uint handle, uint kind, ReadOnlySpan<byte> bytes) { }
    void ILinkFrameHandler.OnHandleClose(uint conn, uint handle) { }
    void ILinkFrameHandler.OnCommit(in CommitFrame commit) { }
    void ILinkFrameHandler.OnBuffer(uint conn, uint surface, int width, int height, ReadOnlySpan<byte> rects, ReadOnlySpan<byte> rgba) { }
    void ILinkFrameHandler.OnFeature(uint feature, ReadOnlySpan<byte> bytes) { }
    void ILinkFrameHandler.OnUnknownFrame(byte type) => throw new InvalidDataException($"frame 0x{type:x2} from the compositor");

    // ---- What the relay sends ----

    public void Open(uint conn) => Message(m => { m.Add(FrameType.ConnOpen); m.U32(conn); });

    public void CloseConn(uint conn) => Message(m => { m.Add(FrameType.ConnClose); m.U32(conn); });

    /// <summary>Starts a request; finish it with <see cref="Request"/>.</summary>
    public WireWriter Begin(uint objectId, int opcode)
    {
        _wire.Clear();
        return _wire.Begin(objectId, opcode);
    }

    /// <summary>Sends one request as a WIRE frame.</summary>
    public void Request(uint conn, WireWriter w)
    {
        var bytes = w.End().ToArray();
        Message(m => { m.Add(FrameType.Wire); m.U32(conn); m.U32((uint)bytes.Length); m.AddRange(bytes); });
    }

    /// <summary>Sends a request that carried a file descriptor (FDMSG).</summary>
    public void FdRequest(uint conn, uint kind, WireWriter w, byte[]? aux = null)
    {
        var bytes = w.End().ToArray();
        aux ??= [];
        Message(m =>
        {
            m.Add(FrameType.FdMsg); m.U32(conn); m.U32(kind);
            m.U32((uint)bytes.Length); m.AddRange(bytes);
            m.U32((uint)aux.Length); m.AddRange(aux);
        });
    }

    public void HandleOpen(uint conn, uint handle, uint kind, byte[] bytes)
        => Message(m => { m.Add(FrameType.HandleOpen); m.U32(conn); m.U32(handle); m.U32(kind); m.U32((uint)bytes.Length); m.AddRange(bytes); });

    /// <summary>A COMMIT of shm kind after the request that committed (in the same message, as the relay does).</summary>
    public uint CommitPixels(uint conn, uint surface, uint handle, int width, int height, params (int X, int Y, int W, int H)[] rects)
    {
        uint serial = ++_commitSerial;
        if (rects.Length == 0) rects = [(0, 0, width, height)];
        Message(m =>
        {
            m.Add(FrameType.Commit); m.U32(conn); m.U32(surface); m.U32(serial); m.U32((uint)rects.Length); m.U32(1); m.U32(24);
            m.U32(handle); m.U32(0); m.U32((uint)width); m.U32((uint)height); m.U32((uint)width * 4); m.U32(0);
            foreach (var r in rects) { m.U32((uint)r.X); m.U32((uint)r.Y); m.U32((uint)r.W); m.U32((uint)r.H); }
        });
        return serial;
    }

    /// <summary>A FEATURE frame (the relay sends them first on a link).</summary>
    public void Feature(uint feature, byte[] bytes)
        => Message(m => { m.Add(FrameType.Feature); m.U32(feature); m.U32((uint)bytes.Length); m.AddRange(bytes); });

    /// <summary>The features of a relay that names GPU clients' buffers by virtio-gpu resource: dmabuf_kind, then linux_dmabuf.</summary>
    public void GpuFeatures(ulong device, params (uint Format, ulong Modifier)[] formats)
    {
        var kind = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(kind, 2);
        Feature(LinkFeature.DmabufKind, kind);
        Feature(LinkFeature.LinuxDmabuf, FormatTable(device, formats));
    }

    /// <summary>The bytes of FEATURE linux_dmabuf: the device, then 16 bytes a format.</summary>
    public static byte[] FormatTable(ulong device, params (uint Format, ulong Modifier)[] formats)
    {
        var bytes = new byte[8 + 16 * formats.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, device);
        for (int i = 0; i < formats.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8 + 16 * i), formats[i].Format);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16 + 16 * i), formats[i].Modifier);
        }
        return bytes;
    }

    /// <summary>A COMMIT of virtgpu kind: the resource behind the surface's dmabuf (a ref of 36 bytes and <paramref name="more"/>).</summary>
    public uint CommitGpu(uint conn, uint surface, uint resource, int width, int height, uint format, uint flags = 0, int more = 0, params (int X, int Y, int W, int H)[] rects)
    {
        uint serial = ++_commitSerial;
        if (rects.Length == 0) rects = [(0, 0, width, height)];
        Message(m =>
        {
            m.Add(FrameType.Commit); m.U32(conn); m.U32(surface); m.U32(serial); m.U32((uint)rects.Length); m.U32(2); m.U32((uint)(36 + more));
            m.U32(resource); m.U32((uint)width); m.U32((uint)height); m.U32(format); m.U32(flags); m.U32(0); m.U32((uint)width * 4);
            m.U32(0xffffffff); m.U32(0x00ffffff); // the implicit modifier
            m.AddRange(new byte[more]);
            foreach (var r in rects) { m.U32((uint)r.X); m.U32((uint)r.Y); m.U32((uint)r.W); m.U32((uint)r.H); }
        });
        return serial;
    }

    private void Message(Action<List<byte>> build)
    {
        var m = new List<byte>();
        build(m);
        Compositor.HandleMessage(m.ToArray());
    }

    // ---- Queries ----

    public IEnumerable<Event> To(uint conn, uint objectId, int opcode) => Events.Where(e => e.Conn == conn && e.ObjectId == objectId && e.Opcode == opcode);

    public Event Single(uint conn, uint objectId, int opcode) => Assert.Single(To(conn, objectId, opcode));

    /// <summary>The registry's announcements: interface → (name, version).</summary>
    public Dictionary<string, (uint Name, uint Version)> Globals(uint conn, uint registry)
    {
        var d = new Dictionary<string, (uint, uint)>();
        foreach (var e in To(conn, registry, 0))
        {
            var r = e.Args;
            uint name = r.ReadUInt();
            string iface = r.ReadNonNullString();
            d[iface] = (name, r.ReadUInt());
        }
        return d;
    }
}

internal static class ByteListExtensions
{
    public static void U32(this List<byte> m, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        m.AddRange(b.ToArray());
    }
}

/// <summary>A buffer source over byte arrays (the guest's memory, in tests).</summary>
internal sealed class ArrayBufferSource : IBufferSource
{
    public Dictionary<uint, byte[]> Memory { get; } = [];

    public IBufferHandle Open(uint kind, ReadOnlySpan<byte> bytes)
    {
        if (kind != 1) throw new NotSupportedException();
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return new Handle(Memory[id]);
    }

    public static byte[] Bytes(uint id, ulong size)
    {
        var b = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(b, id);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(4), size);
        return b;
    }

    private sealed class Handle(byte[] memory) : IBufferHandle
    {
        public ulong Size => (ulong)memory.Length;
        public void Read(ulong offset, Span<byte> destination) => memory.AsSpan((int)offset, destination.Length).CopyTo(destination);
        public void Dispose() { }
    }
}
