using System.Buffers.Binary;
using System.Text;

namespace Nunkernel.Devices;

/// <summary>
/// rlcdev's wire protocol (the guest's include/uapi/linux/virtio_rlcdev.h; docs/managed-devices.md, Wire protocol):
/// the device's ID, queues and configuration, and the layouts of requests, answers and events. Little endian.
/// </summary>
internal static class Rlcdev
{
    /// <summary>VIRTIO_ID_RLCDEV: "RL" and a number, far above the IDs the virtio specification assigns.</summary>
    public const int DeviceId = 0x524c0001;

    public const int RequestQueue = 0, EventQueue = 1, CancelQueue = 2;
    public const int RequestQueueSize = 256, EventQueueSize = 64, CancelQueueSize = 16;

    /// <summary>struct rlcdev_config: max_nodes, max_io, max_ioctl, event_size.</summary>
    public const int ConfigSize = 16;
    /// <summary>struct rlcdev_req.</summary>
    public const int RequestSize = 48;
    /// <summary>struct rlcdev_open.</summary>
    public const int OpenSize = 32;
    /// <summary>struct rlcdev_resp.</summary>
    public const int ResponseSize = 40;
    /// <summary>struct rlcdev_event.</summary>
    public const int EventSize = 136;
    /// <summary>A cancelq chain: the request's id.</summary>
    public const int CancelSize = 8;
    /// <summary>The bytes of a node's name in NODE_ADD, its NUL included.</summary>
    public const int NameSize = 64;

    public const uint OpOpen = 1, OpRelease = 2, OpRead = 3, OpWrite = 4, OpIoctl = 5, OpFlush = 6, OpFsync = 7, OpNodeStatus = 8, OpCallerData = 9;
    public const uint EventNodeAdd = 1, EventNodeRemove = 2, EventNodeSize = 3, EventReady = 4, EventCallerCopy = 5;
    /// <summary>NODE_ADD flags.</summary>
    public const uint NodeSeekable = 0x1;
    /// <summary>OPEN's answer: send FLUSH on every close of a descriptor.</summary>
    public const uint OpenFlush = 0x1;

    public static string OpName(uint op) => op switch
    {
        OpOpen => "open",
        OpRelease => "release",
        OpRead => "read",
        OpWrite => "write",
        OpIoctl => "ioctl",
        OpFlush => "flush",
        OpFsync => "fsync",
        OpNodeStatus => "node status",
        OpCallerData => "caller data",
        _ => $"op {op}",
    };

    /// <summary>struct rlcdev_req.</summary>
    public readonly record struct Request(ulong Id, uint Op, uint Node, ulong File, uint Pid, uint Flags, ulong Arg0, ulong Arg1)
    {
        public static Request Read(ReadOnlySpan<byte> b) => new(
            BinaryPrimitives.ReadUInt64LittleEndian(b),
            BinaryPrimitives.ReadUInt32LittleEndian(b[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[12..]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[28..]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[32..]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[40..]));

        public void Write(Span<byte> b)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b, Id);
            BinaryPrimitives.WriteUInt32LittleEndian(b[8..], Op);
            BinaryPrimitives.WriteUInt32LittleEndian(b[12..], Node);
            BinaryPrimitives.WriteUInt64LittleEndian(b[16..], File);
            BinaryPrimitives.WriteUInt32LittleEndian(b[24..], Pid);
            BinaryPrimitives.WriteUInt32LittleEndian(b[28..], Flags);
            BinaryPrimitives.WriteUInt64LittleEndian(b[32..], Arg0);
            BinaryPrimitives.WriteUInt64LittleEndian(b[40..], Arg1);
        }
    }

    /// <summary>struct rlcdev_open: tid, uid, gid, reserved, comm[16].</summary>
    public readonly record struct Open(uint Tid, uint Uid, uint Gid, string Comm)
    {
        public static Open Read(ReadOnlySpan<byte> b)
        {
            var comm = b.Slice(16, 16);
            int end = comm.IndexOf((byte)0);
            return new(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[8..]), Encoding.UTF8.GetString(end < 0 ? comm : comm[..end]));
        }

        public void Write(Span<byte> b)
        {
            b[..OpenSize].Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(b, Tid);
            BinaryPrimitives.WriteUInt32LittleEndian(b[4..], Uid);
            BinaryPrimitives.WriteUInt32LittleEndian(b[8..], Gid);
            Encoding.ASCII.GetBytes(Comm.AsSpan(0, Math.Min(Comm.Length, 15)), b.Slice(16, 15));
        }
    }

    /// <summary>struct rlcdev_resp.</summary>
    public readonly record struct Response(ulong Id, int Error, uint Length, ulong Value, uint Events, uint EventsSeq, uint OpenFlags)
    {
        public static Response Read(ReadOnlySpan<byte> b) => new(
            BinaryPrimitives.ReadUInt64LittleEndian(b),
            BinaryPrimitives.ReadInt32LittleEndian(b[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[12..]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[32..]));

        public void Write(Span<byte> b)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b, Id);
            BinaryPrimitives.WriteInt32LittleEndian(b[8..], Error);
            BinaryPrimitives.WriteUInt32LittleEndian(b[12..], Length);
            BinaryPrimitives.WriteUInt64LittleEndian(b[16..], Value);
            BinaryPrimitives.WriteUInt32LittleEndian(b[24..], Events);
            BinaryPrimitives.WriteUInt32LittleEndian(b[28..], EventsSeq);
            BinaryPrimitives.WriteUInt32LittleEndian(b[32..], OpenFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(b[36..], 0);
        }
    }

    /// <summary>struct rlcdev_event.</summary>
    public readonly record struct Event(uint Type, uint Node, ulong File = 0, uint Events = 0, uint EventsSeq = 0, uint Mode = 0, uint Uid = 0,
        uint Gid = 0, uint Flags = 0, ulong Size = 0, string Name = "")
    {
        public static Event Read(ReadOnlySpan<byte> b)
        {
            var name = b.Slice(72, NameSize);
            int end = name.IndexOf((byte)0);
            return new(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
                BinaryPrimitives.ReadUInt64LittleEndian(b[8..]), BinaryPrimitives.ReadUInt32LittleEndian(b[16..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[20..]), BinaryPrimitives.ReadUInt32LittleEndian(b[24..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[28..]), BinaryPrimitives.ReadUInt32LittleEndian(b[32..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[36..]), BinaryPrimitives.ReadUInt64LittleEndian(b[40..]),
                Encoding.ASCII.GetString(end < 0 ? name : name[..end]));
        }

        public void Write(Span<byte> b)
        {
            b[..EventSize].Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(b, Type);
            BinaryPrimitives.WriteUInt32LittleEndian(b[4..], Node);
            BinaryPrimitives.WriteUInt64LittleEndian(b[8..], File);
            BinaryPrimitives.WriteUInt32LittleEndian(b[16..], Events);
            BinaryPrimitives.WriteUInt32LittleEndian(b[20..], EventsSeq);
            BinaryPrimitives.WriteUInt32LittleEndian(b[24..], Mode);
            BinaryPrimitives.WriteUInt32LittleEndian(b[28..], Uid);
            BinaryPrimitives.WriteUInt32LittleEndian(b[32..], Gid);
            BinaryPrimitives.WriteUInt32LittleEndian(b[36..], Flags);
            BinaryPrimitives.WriteUInt64LittleEndian(b[40..], Size);
            // request (48), address (56), length and direction (64, 68): CALLER_COPY's
            Encoding.ASCII.GetBytes(Name.AsSpan(0, Math.Min(Name.Length, NameSize - 1)), b.Slice(72, NameSize - 1));
        }
    }

    /// <summary>
    /// NODE_STATUS's arg1: the result (0 or -errno) in the low 32 bits, the device number (new_encode_dev) in the
    /// high 32 bits. Its arg0 is the event it answers (NODE_ADD or NODE_REMOVE).
    /// </summary>
    public static ulong NodeStatus(int error, int major, int minor) => (ulong)EncodeDevice(major, minor) << 32 | (uint)error;

    /// <summary>new_encode_dev.</summary>
    public static uint EncodeDevice(int major, int minor) => (uint)(minor & 0xFF) | (uint)major << 8 | (uint)(minor & ~0xFF) << 12;

    /// <summary>new_decode_dev.</summary>
    public static (int Major, int Minor) DecodeDevice(uint device) => ((int)((device & 0xFFF00) >> 8), (int)((device & 0xFF) | ((device >> 12) & 0xFFF00)));
}
