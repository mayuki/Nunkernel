using System.Buffers.Binary;

namespace Nunkernel.Devices;

/// <summary>
/// A virtio-vsock packet header (44 bytes, little-endian): src_cid u64, dst_cid u64, src_port u32, dst_port u32,
/// len u32, type u16, op u16, flags u32, buf_alloc u32, fwd_cnt u32.
/// </summary>
internal readonly record struct VsockHeader(
    ulong SrcCid, ulong DstCid, uint SrcPort, uint DstPort, uint Length,
    ushort Type, ushort Op, uint Flags, uint BufAlloc, uint FwdCnt)
{
    public const int Size = 44;

    public const ulong HostCid = 2;
    public const ulong GuestCid = 3;

    public const ushort TypeStream = 1;
    public const ushort OpRequest = 1;
    public const ushort OpResponse = 2;
    public const ushort OpRst = 3;
    public const ushort OpShutdown = 4;
    public const ushort OpRw = 5;
    public const ushort OpCreditUpdate = 6;
    public const ushort OpCreditRequest = 7;
    /// <summary>SHUTDOWN flags: the sender will receive no more, send no more.</summary>
    public const uint ShutdownReceive = 1, ShutdownSend = 2;

    public static VsockHeader Read(ReadOnlySpan<byte> p) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(p),
        BinaryPrimitives.ReadUInt64LittleEndian(p[8..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[16..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[20..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[24..]),
        BinaryPrimitives.ReadUInt16LittleEndian(p[28..]),
        BinaryPrimitives.ReadUInt16LittleEndian(p[30..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[32..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[36..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[40..]));

    /// <summary>A packet with this header (its length set to the payload's) and the payload.</summary>
    public byte[] Encode(ReadOnlySpan<byte> payload = default)
    {
        var pkt = new byte[Size + payload.Length];
        var p = pkt.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(p, SrcCid);
        BinaryPrimitives.WriteUInt64LittleEndian(p[8..], DstCid);
        BinaryPrimitives.WriteUInt32LittleEndian(p[16..], SrcPort);
        BinaryPrimitives.WriteUInt32LittleEndian(p[20..], DstPort);
        BinaryPrimitives.WriteUInt32LittleEndian(p[24..], (uint)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(p[28..], Type);
        BinaryPrimitives.WriteUInt16LittleEndian(p[30..], Op);
        BinaryPrimitives.WriteUInt32LittleEndian(p[32..], Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(p[36..], BufAlloc);
        BinaryPrimitives.WriteUInt32LittleEndian(p[40..], FwdCnt);
        payload.CopyTo(p[Size..]);
        return pkt;
    }
}

/// <summary>Why a vsock operation failed: <see cref="Code"/> is the errno name (ECONNREFUSED, ECONNRESET, ...).</summary>
public sealed class VsockException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}

/// <summary>How a vsock connection ended.</summary>
public enum VsockCloseReason
{
    /// <summary>Both sides shut down.</summary>
    Closed,
    /// <summary>Reset by either side, or the kernel exited.</summary>
    Reset,
}
