using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

internal sealed class WlShm(WaylandClient client, uint id, uint version) : Resource(client, id, version), IBound
{
    public const uint FormatArgb8888 = 0, FormatXrgb8888 = 1;

    public override string Interface => "wl_shm";

    public void OnBound()
    {
        // The only formats the relay ships
        Event(0).UInt(FormatArgb8888).End();
        Event(0).UInt(FormatXrgb8888).End();
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // create_pool(id, fd, size): arrives as FDMSG shm_pool, the fd kept by the relay
            {
                uint newId = args.ReadNewId();
                int size = args.ReadInt();
                if (size <= 0) throw Error(2 /* invalid_stride */, $"pool size {size}");
                Client.Add(new WlShmPool(Client, newId, size));
                break;
            }
            case 1: DestroySelf(); break; // release (v2)
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WlShmPool(WaylandClient client, uint id, int size) : Resource(client, id, 1)
{
    public override string Interface => "wl_shm_pool";

    public int Size { get; private set; } = size;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // create_buffer(id, offset, width, height, stride, format)
            {
                uint newId = args.ReadNewId();
                int offset = args.ReadInt(), width = args.ReadInt(), height = args.ReadInt(), stride = args.ReadInt();
                uint format = args.ReadUInt();
                if (format > WlShm.FormatXrgb8888) throw Error(0 /* invalid_format */, $"format {format}");
                if (width <= 0 || height <= 0 || stride < width * 4 || offset < 0 || (long)offset + (long)stride * height > Size)
                    throw Error(2 /* invalid_stride */, $"buffer {width}x{height} stride {stride} at {offset} in a pool of {Size}");
                Client.Add(new WlBuffer(Client, newId, width, height, stride, format));
                break;
            }
            case 1: DestroySelf(); break;
            case 2: // resize(size)
            {
                int size = args.ReadInt();
                if (size < Size) throw Error(2 /* invalid_stride */, $"pool shrunk to {size}");
                Size = size;
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>
/// A buffer (wl_buffer). Its pixels stay in the guest: the relay names them at each commit (COMMIT and a buffer
/// handle in shared memory, or the GPU resource behind a dmabuf) and releases the buffer to the app itself.
/// </summary>
public sealed class WlBuffer : Resource
{
    internal WlBuffer(WaylandClient client, uint id, int width, int height, int stride, uint format, bool dmabuf = false) : base(client, id, 1)
    {
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
        IsDmabuf = dmabuf;
    }

    public override string Interface => "wl_buffer";
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    /// <summary>The wl_shm format: 0 ARGB8888, 1 XRGB8888; for a dmabuf, others are their DRM fourcc (as wl_shm has them).</summary>
    public uint Format { get; }
    /// <summary>Made from a dmabuf (zwp_linux_buffer_params_v1): a GPU client's buffer.</summary>
    public bool IsDmabuf { get; }
    /// <summary>The format has no alpha.</summary>
    public bool Opaque => Format is WlShm.FormatXrgb8888 or GpuBuffer.Xbgr8888;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        DestroySelf();
    }
}
