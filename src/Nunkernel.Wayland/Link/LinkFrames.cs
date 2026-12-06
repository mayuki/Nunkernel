using System.Buffers.Binary;

namespace Nunkernel.Wayland.Link;

/// <summary>
/// The frame types of the link between the guest's relay (wlandr) and this compositor: wland's STREAM framing v2
/// (protocol/STREAM.md of https://github.com/pithings/wland). Little-endian, packed unaligned, self-delimiting.
/// </summary>
internal static class FrameType
{
    public const byte Wire = 0x01;
    public const byte Buffer = 0x02;
    public const byte ConnOpen = 0x03;
    public const byte ConnClose = 0x04;
    public const byte FdMsg = 0x05;
    public const byte SrvObj = 0x06;
    public const byte BufferLz = 0x07;
    public const byte HandleOpen = 0x08;
    public const byte HandleClose = 0x09;
    public const byte Commit = 0x0a;
    public const byte Ack = 0x0b;
    public const byte Feature = 0x0c;
    public const byte DmabufCreated = 0x0d;
    public const byte Presented = 0x0e;
    public const byte ConnScale = 0x12;
}

/// <summary>FDMSG kinds: what a file descriptor of the message was, or is to become, on the relay's side.</summary>
internal static class FdKind
{
    /// <summary>wl_shm.create_pool: the relay took the pool's fd.</summary>
    public const uint ShmPool = 1;
    /// <summary>A file of bytes the compositor has (wl_keyboard.keymap): the relay makes a memfd of them.</summary>
    public const uint Memfd = 2;
    /// <summary>A clipboard pipe, named by a token across the link.</summary>
    public const uint Pipe = 3;
    public const uint Dmabuf = 4;
    /// <summary>The compositor reads a selection: the relay makes the pipe and reads it.</summary>
    public const uint PipeRead = 5;
    /// <summary>A receive of the compositor's own selection, served from the relay's copy.</summary>
    public const uint OwnPipe = 6;
}

/// <summary>FEATURE kinds the relay announces first on a link.</summary>
internal static class LinkFeature
{
    public const uint LinuxDmabuf = 1;
    public const uint DmabufKind = 2;
    public const uint SelectionCache = 3;
    public const uint Session = 4;
    public const uint ExternalBuffer = 5;
}

/// <summary>A COMMIT frame: the pixels of a surface's commit named in shared memory (a buffer handle).</summary>
internal readonly ref struct CommitFrame
{
    public uint Conn { get; init; }
    public uint Surface { get; init; }
    public uint Serial { get; init; }
    /// <summary>1 = shm (a handle), 2 = virtgpu, 3 = external.</summary>
    public uint Kind { get; init; }
    public ReadOnlySpan<byte> Ref { get; init; }
    /// <summary>The damage: n × (x, y, w, h), buffer pixels.</summary>
    public ReadOnlySpan<byte> Rects { get; init; }

    public int RectCount => Rects.Length / 16;

    public RectI Rect(int i) => LinkFrameParser.ReadRect(Rects[(i * 16)..]);

    /// <summary>Kind shm: the handle, the offset of pixel (0, 0) in it, size, stride and wl_shm format.</summary>
    public bool TryGetShm(out uint handle, out uint offset, out int width, out int height, out int stride, out uint format)
    {
        handle = offset = format = 0;
        width = height = stride = 0;
        if (Kind != 1 || Ref.Length != 24) return false;
        handle = BinaryPrimitives.ReadUInt32LittleEndian(Ref);
        offset = BinaryPrimitives.ReadUInt32LittleEndian(Ref[4..]);
        uint w = BinaryPrimitives.ReadUInt32LittleEndian(Ref[8..]);
        uint h = BinaryPrimitives.ReadUInt32LittleEndian(Ref[12..]);
        uint s = BinaryPrimitives.ReadUInt32LittleEndian(Ref[16..]);
        format = BinaryPrimitives.ReadUInt32LittleEndian(Ref[20..]);
        if (w == 0 || h == 0 || w > 16384 || h > 16384 || s < w * 4 || s > 65536 * 4) return false;
        if (format > 1) return false;
        width = (int)w;
        height = (int)h;
        stride = (int)s;
        return true;
    }

    /// <summary>
    /// Kind virtgpu: the virtio-gpu resource behind a dmabuf and what its client said of the buffer (the first 36
    /// bytes of the ref; fields are only ever appended). The damage is checked too: at least one rect, none empty,
    /// all inside the buffer.
    /// </summary>
    public bool TryGetGpu(out GpuBuffer buffer)
    {
        buffer = default;
        if (Kind != 2 || Ref.Length < 36) return false;
        uint resource = BinaryPrimitives.ReadUInt32LittleEndian(Ref);
        uint w = BinaryPrimitives.ReadUInt32LittleEndian(Ref[4..]);
        uint h = BinaryPrimitives.ReadUInt32LittleEndian(Ref[8..]);
        if (resource == 0 || w == 0 || h == 0 || w > 16384 || h > 16384 || RectCount == 0) return false;
        var bounds = new RectI(0, 0, (int)w, (int)h);
        for (int i = 0; i < RectCount; i++)
        {
            var r = Rect(i);
            if (r.IsEmpty || r.Intersect(bounds) != r) return false;
        }
        buffer = new GpuBuffer(resource, (int)w, (int)h, BinaryPrimitives.ReadUInt32LittleEndian(Ref[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(Ref[16..]), BinaryPrimitives.ReadUInt64LittleEndian(Ref[28..]));
        return true;
    }
}

/// <summary>Receives the frames of one link message, in order.</summary>
internal interface ILinkFrameHandler
{
    void OnWire(uint conn, ReadOnlySpan<byte> bytes);
    void OnConnOpen(uint conn);
    void OnConnClose(uint conn);
    void OnConnScale(uint conn, uint scale);
    void OnFdMsg(uint conn, uint kind, ReadOnlySpan<byte> wire, ReadOnlySpan<byte> aux);
    void OnHandleOpen(uint conn, uint handle, uint kind, ReadOnlySpan<byte> bytes);
    void OnHandleClose(uint conn, uint handle);
    void OnCommit(in CommitFrame commit);
    /// <summary>Copy-mode pixels (BUFFER, or BUFFER_LZ decompressed): RGBA rows of each rect, in rect order.</summary>
    void OnBuffer(uint conn, uint surface, int width, int height, ReadOnlySpan<byte> rects, ReadOnlySpan<byte> rgba);
    void OnFeature(uint feature, ReadOnlySpan<byte> bytes);
    void OnUnknownFrame(byte type);
}

/// <summary>Splits a link message into frames.</summary>
internal static class LinkFrameParser
{
    public static void Parse(ReadOnlySpan<byte> message, ILinkFrameHandler handler)
    {
        var m = message;
        while (!m.IsEmpty)
        {
            byte type = m[0];
            int consumed;
            switch (type)
            {
                case FrameType.Wire:
                {
                    uint conn = U32(m, 1);
                    int len = Len(m, 5);
                    consumed = Need(m, 9 + len);
                    handler.OnWire(conn, m.Slice(9, len));
                    break;
                }
                case FrameType.ConnOpen:
                    consumed = Need(m, 5);
                    handler.OnConnOpen(U32(m, 1));
                    break;
                case FrameType.ConnClose:
                    consumed = Need(m, 5);
                    handler.OnConnClose(U32(m, 1));
                    break;
                case FrameType.ConnScale:
                    consumed = Need(m, 9);
                    handler.OnConnScale(U32(m, 1), U32(m, 5));
                    break;
                case FrameType.FdMsg:
                {
                    uint conn = U32(m, 1);
                    uint kind = U32(m, 5);
                    int wireLen = Len(m, 9);
                    int auxAt = 13 + wireLen;
                    int auxLen = Len(m, auxAt);
                    consumed = Need(m, auxAt + 4 + auxLen);
                    handler.OnFdMsg(conn, kind, m.Slice(13, wireLen), m.Slice(auxAt + 4, auxLen));
                    break;
                }
                case FrameType.HandleOpen:
                {
                    uint conn = U32(m, 1);
                    uint handle = U32(m, 5);
                    uint kind = U32(m, 9);
                    int len = Len(m, 13);
                    consumed = Need(m, 17 + len);
                    handler.OnHandleOpen(conn, handle, kind, m.Slice(17, len));
                    break;
                }
                case FrameType.HandleClose:
                    consumed = Need(m, 9);
                    handler.OnHandleClose(U32(m, 1), U32(m, 5));
                    break;
                case FrameType.Commit:
                {
                    uint conn = U32(m, 1);
                    uint surface = U32(m, 5);
                    uint serial = U32(m, 9);
                    int rects = Len(m, 13);
                    uint kind = U32(m, 17);
                    int refLen = Len(m, 21);
                    if (rects > 1 << 20) throw new InvalidDataException("COMMIT with too many rects");
                    consumed = Need(m, 25 + refLen + 16 * rects);
                    handler.OnCommit(new CommitFrame
                    {
                        Conn = conn, Surface = surface, Serial = serial, Kind = kind,
                        Ref = m.Slice(25, refLen), Rects = m.Slice(25 + refLen, 16 * rects),
                    });
                    break;
                }
                case FrameType.Buffer:
                case FrameType.BufferLz:
                {
                    uint conn = U32(m, 1);
                    uint surface = U32(m, 5);
                    int width = Len(m, 9);
                    int height = Len(m, 13);
                    int n = Len(m, 17);
                    if (n > 1 << 16) throw new InvalidDataException("BUFFER with too many rects");
                    int rectsAt = 21;
                    var rects = m.Slice(rectsAt, Need(m, rectsAt + 16 * n) - rectsAt);
                    long pixels = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var r = ReadRect(rects[(i * 16)..]);
                        if (r.Width <= 0 || r.Height <= 0) throw new InvalidDataException("BUFFER with an empty rect");
                        pixels += (long)r.Width * r.Height * 4;
                    }
                    if (pixels > int.MaxValue) throw new InvalidDataException("BUFFER too large");
                    int at = rectsAt + 16 * n;
                    if (type == FrameType.Buffer)
                    {
                        consumed = Need(m, at + (int)pixels);
                        handler.OnBuffer(conn, surface, width, height, rects, m.Slice(at, (int)pixels));
                    }
                    else
                    {
                        int raw = Len(m, at);
                        int comp = Len(m, at + 4);
                        consumed = Need(m, at + 8 + comp);
                        if (raw != pixels) throw new InvalidDataException("BUFFER_LZ with a wrong raw length");
                        var rgba = new byte[raw];
                        Lz4.DecodeBlock(m.Slice(at + 8, comp), rgba);
                        handler.OnBuffer(conn, surface, width, height, rects, rgba);
                    }
                    break;
                }
                case FrameType.Feature:
                {
                    uint feature = U32(m, 1);
                    int len = Len(m, 5);
                    consumed = Need(m, 9 + len);
                    handler.OnFeature(feature, m.Slice(9, len));
                    break;
                }
                default:
                    // Lengths are per type: the rest of the message cannot be framed
                    handler.OnUnknownFrame(type);
                    return;
            }
            m = m[consumed..];
        }
    }

    internal static RectI ReadRect(ReadOnlySpan<byte> b) => new(
        BinaryPrimitives.ReadInt32LittleEndian(b), BinaryPrimitives.ReadInt32LittleEndian(b[4..]),
        BinaryPrimitives.ReadInt32LittleEndian(b[8..]), BinaryPrimitives.ReadInt32LittleEndian(b[12..]));

    private static uint U32(ReadOnlySpan<byte> m, int at)
    {
        if (at + 4 > m.Length) throw new InvalidDataException("truncated frame");
        return BinaryPrimitives.ReadUInt32LittleEndian(m[at..]);
    }

    private static int Len(ReadOnlySpan<byte> m, int at)
    {
        uint v = U32(m, at);
        if (v > int.MaxValue / 2) throw new InvalidDataException("frame length out of range");
        return (int)v;
    }

    private static int Need(ReadOnlySpan<byte> m, int length)
    {
        if (length > m.Length) throw new InvalidDataException("truncated frame");
        return length;
    }
}

/// <summary>Builds one link message of frames for the relay.</summary>
internal sealed class LinkMessageBuilder
{
    private byte[] _buffer = new byte[4096];
    private int _length;
    // The last frame, if a WIRE frame: its connection and where its length is, to append to it
    private uint _wireConn;
    private int _wireLengthAt = -1;

    public bool IsEmpty => _length == 0;

    /// <summary>Wayland messages for an app (whole messages only). Consecutive ones for one app share a frame.</summary>
    public void Wire(uint conn, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        if (_wireLengthAt >= 0 && _wireConn == conn)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_wireLengthAt));
            Put(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_wireLengthAt), len + (uint)bytes.Length);
            return;
        }
        Byte(FrameType.Wire);
        U32(conn);
        int at = _length;
        U32((uint)bytes.Length);
        Put(bytes);
        _wireConn = conn;
        _wireLengthAt = at;
    }

    public void ConnClose(uint conn)
    {
        Byte(FrameType.ConnClose);
        U32(conn);
    }

    /// <summary>A message that carries a file descriptor: the relay makes or attaches the fd from <paramref name="aux"/>.</summary>
    public void FdMsg(uint conn, uint kind, ReadOnlySpan<byte> wire, ReadOnlySpan<byte> aux)
    {
        Byte(FrameType.FdMsg);
        U32(conn);
        U32(kind);
        U32((uint)wire.Length);
        Put(wire);
        U32((uint)aux.Length);
        Put(aux);
    }

    public void SrvObj(uint conn, uint objectId, uint kind)
    {
        Byte(FrameType.SrvObj);
        U32(conn);
        U32(objectId);
        U32(kind);
    }

    public void Ack(uint conn, uint serial)
    {
        Byte(FrameType.Ack);
        U32(conn);
        U32(serial);
    }

    /// <summary>
    /// The wl_buffer the compositor made for zwp_linux_buffer_params_v1.create: the relay ties the params' plane to
    /// it. Goes just before the WIRE frame that holds the buffer's <c>created</c> event.
    /// </summary>
    public void DmabufCreated(uint conn, uint paramsId, uint bufferId)
    {
        Byte(FrameType.DmabufCreated);
        U32(conn);
        U32(paramsId);
        U32(bufferId);
    }

    /// <summary>Takes the message built so far (null when empty) and starts a new one.</summary>
    public byte[]? Take()
    {
        if (_length == 0) return null;
        var message = _buffer.AsSpan(0, _length).ToArray();
        _length = 0;
        _wireLengthAt = -1;
        return message;
    }

    private void Byte(byte b)
    {
        _wireLengthAt = -1;
        Reserve(1);
        _buffer[_length++] = b;
    }

    private void U32(uint v)
    {
        Reserve(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), v);
        _length += 4;
    }

    private void Put(ReadOnlySpan<byte> bytes)
    {
        Reserve(bytes.Length);
        bytes.CopyTo(_buffer.AsSpan(_length));
        _length += bytes.Length;
    }

    private void Reserve(int n)
    {
        if (_length + n <= _buffer.Length) return;
        Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + n));
    }
}

/// <summary>The LZ4 block format (no frame), which the relay uses for large copy-mode pixel frames.</summary>
internal static class Lz4
{
    public static void DecodeBlock(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int s = 0, d = 0;
        while (s < src.Length)
        {
            int token = src[s++];
            int literals = token >> 4;
            if (literals == 15)
            {
                int b;
                do
                {
                    if (s >= src.Length) throw new InvalidDataException("lz4: truncated literal length");
                    b = src[s++];
                    literals += b;
                } while (b == 255);
            }
            if (s + literals > src.Length || d + literals > dst.Length) throw new InvalidDataException("lz4: literals out of range");
            src.Slice(s, literals).CopyTo(dst[d..]);
            s += literals;
            d += literals;
            if (s >= src.Length) break; // the last sequence has no match
            if (s + 2 > src.Length) throw new InvalidDataException("lz4: truncated offset");
            int offset = src[s] | (src[s + 1] << 8);
            s += 2;
            if (offset == 0 || offset > d) throw new InvalidDataException("lz4: bad offset");
            int match = (token & 15) + 4;
            if ((token & 15) == 15)
            {
                int b;
                do
                {
                    if (s >= src.Length) throw new InvalidDataException("lz4: truncated match length");
                    b = src[s++];
                    match += b;
                } while (b == 255);
            }
            if (d + match > dst.Length) throw new InvalidDataException("lz4: match out of range");
            int from = d - offset;
            if (offset >= match) dst.Slice(from, match).CopyTo(dst[d..]);
            else for (int i = 0; i < match; i++) dst[d + i] = dst[from + i];
            d += match;
        }
        if (d != dst.Length) throw new InvalidDataException($"lz4: decoded {d} bytes, expected {dst.Length}");
    }
}
