using System.Buffers.Binary;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

/// <summary>
/// What the link's relay takes from GPU clients (FEATURE linux_dmabuf): the device they allocate their buffers on and
/// the formats, as the table the compositor ships to them (zwp_linux_dmabuf_feedback_v1.format_table).
/// </summary>
internal sealed class DmabufFormats
{
    private const int EntrySize = 16, MaxEntries = 256;

    private DmabufFormats(ulong mainDevice, byte[] table)
    {
        MainDevice = mainDevice;
        Table = table;
    }

    /// <summary>The dev_t of the DRM device (the guest's encoding).</summary>
    public ulong MainDevice { get; }

    /// <summary>The format table: 16 bytes an entry (u32 format, u32 0, u64 modifier).</summary>
    public byte[] Table { get; }

    public int Count => Table.Length / EntrySize;

    public (uint Format, ulong Modifier) this[int index] => (
        BinaryPrimitives.ReadUInt32LittleEndian(Table.AsSpan(index * EntrySize)),
        BinaryPrimitives.ReadUInt64LittleEndian(Table.AsSpan(index * EntrySize + 8)));

    public bool Contains(uint format, ulong modifier)
    {
        for (int i = 0; i < Count; i++)
            if (this[i] == (format, modifier)) return true;
        return false;
    }

    /// <summary>The feature's bytes: u64 main_device, then 1 to 256 entries. Null when they are not that.</summary>
    public static DmabufFormats? Parse(ReadOnlySpan<byte> bytes)
    {
        int table = bytes.Length - 8;
        if (table < EntrySize || table % EntrySize != 0 || table / EntrySize > MaxEntries) return null;
        return new DmabufFormats(BinaryPrimitives.ReadUInt64LittleEndian(bytes), bytes[8..].ToArray());
    }
}

/// <summary>
/// linux-dmabuf (zwp_linux_dmabuf_v1): GPU clients' buffers. Advertised only on a link whose relay takes them and
/// whose commits the compositor can show; the buffers themselves stay in the guest, with the relay.
/// </summary>
internal sealed class LinuxDmabuf(WaylandClient client, uint id, uint version) : Resource(client, id, version), IBound
{
    public override string Interface => "zwp_linux_dmabuf_v1";

    public void OnBound()
    {
        // Version 4 has the feedback objects; before it the formats are events of the global
        if (Version >= 4 || Compositor.Dmabuf is not { } formats) return;
        var seen = new HashSet<uint>();
        for (int i = 0; i < formats.Count; i++)
        {
            var (format, modifier) = formats[i];
            if (Version == 3) Event(1).UInt(format).UInt((uint)(modifier >> 32)).UInt((uint)modifier).End();
            // A format event promises the implicit modifier
            else if (modifier == GpuBuffer.ImplicitModifier && seen.Add(format)) Event(0).UInt(format).End();
        }
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // create_params(params_id)
                Client.Add(new LinuxBufferParams(Client, args.ReadNewId(), Version));
                break;
            case 2 when Version >= 4: // get_default_feedback(id)
                Feedback(args.ReadNewId());
                break;
            case 3 when Version >= 4: // get_surface_feedback(id, surface)
            {
                uint newId = args.ReadNewId();
                Client.Get<WlSurface>(args.ReadObject());
                Feedback(newId);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }

    private void Feedback(uint newId)
    {
        var feedback = Client.Add(new LinuxDmabufFeedback(Client, newId, Version));
        if (Compositor.Dmabuf is { } formats) feedback.Send(formats);
    }
}

/// <summary>Which device and formats to allocate with: the same for every surface, and it never changes on a link.</summary>
internal sealed class LinuxDmabufFeedback(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "zwp_linux_dmabuf_feedback_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        DestroySelf();
    }

    /// <summary>The format table, the main device and one tranche on it with every format.</summary>
    public void Send(DmabufFormats formats)
    {
        // format_table(fd, size): the relay makes the fd (a memfd of the table)
        var table = Event(1).UInt((uint)formats.Table.Length);
        Compositor.SendFdMessage(Client, FdKind.Memfd, table.End(), formats.Table);
        Span<byte> device = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(device, formats.MainDevice);
        Event(2).Array(device).End(); // main_device
        Event(4).Array(device).End(); // tranche_target_device
        Event(6).UInt(0).End(); // tranche_flags
        Span<byte> indices = stackalloc byte[formats.Count * 2];
        for (int i = 0; i < formats.Count; i++) BinaryPrimitives.WriteUInt16LittleEndian(indices[(i * 2)..], (ushort)i);
        Event(5).Array(indices).End(); // tranche_formats
        Event(3).End(); // tranche_done
        Event(0).End(); // done
    }
}

/// <summary>
/// The planes of a buffer to be (zwp_linux_buffer_params_v1). The relay keeps each plane's fd (its <c>add</c> arrives
/// as FDMSG dmabuf); the compositor tracks what the client said, for the protocol's errors.
/// </summary>
internal sealed class LinuxBufferParams(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    private const int MaxPlanes = 4;
    private const uint KnownFlags = 1 | 2 | 4; // y_invert, interlaced, bottom_first

    private readonly (bool Set, uint Offset, uint Stride, ulong Modifier)[] _planes = new (bool, uint, uint, ulong)[MaxPlanes];
    private bool _used;

    public override string Interface => "zwp_linux_buffer_params_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // add(fd, plane_idx, offset, stride, modifier_hi, modifier_lo)
            {
                uint plane = args.ReadUInt(), offset = args.ReadUInt(), stride = args.ReadUInt();
                ulong modifier = ((ulong)args.ReadUInt() << 32) | args.ReadUInt();
                if (_used) throw Error(0 /* already_used */, "add after create");
                if (plane >= MaxPlanes) throw Error(1 /* plane_idx */, $"plane {plane}");
                if (_planes[plane].Set) throw Error(2 /* plane_set */, $"plane {plane} is set already");
                _planes[plane] = (true, offset, stride, modifier);
                break;
            }
            case 2: // create(width, height, format, flags): the compositor names the buffer
            {
                int width = args.ReadInt(), height = args.ReadInt();
                uint format = args.ReadUInt(), flags = args.ReadUInt();
                Check(width, height, format, flags);
                var buffer = Client.Add(Buffer(Client.AllocateServerId(), width, height, format));
                Compositor.AnnounceDmabufBuffer(Client, Id, buffer.Id);
                Event(0).UInt(buffer.Id).End(); // created(buffer)
                break;
            }
            case 3 when Version >= 2: // create_immed(buffer_id, width, height, format, flags)
            {
                uint newId = args.ReadNewId();
                int width = args.ReadInt(), height = args.ReadInt();
                uint format = args.ReadUInt(), flags = args.ReadUInt();
                Check(width, height, format, flags);
                Client.Add(Buffer(newId, width, height, format));
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>
    /// The protocol's errors for a buffer made of these planes. Whether the relay can name such a buffer is its own
    /// business: one it cannot is a buffer whose commits show nothing.
    /// </summary>
    private void Check(int width, int height, uint format, uint flags)
    {
        if (_used) throw Error(0 /* already_used */, "a second create");
        _used = true;
        if (!_planes[0].Set) throw Error(3 /* incomplete */, "no plane 0");
        for (int i = 1; i < MaxPlanes; i++)
        {
            if (!_planes[i].Set) continue;
            if (!_planes[i - 1].Set) throw Error(3 /* incomplete */, $"plane {i} without plane {i - 1}");
            if (_planes[i].Modifier != _planes[0].Modifier) throw Error(4 /* invalid_format */, "planes of different modifiers");
        }
        if (width <= 0 || height <= 0) throw Error(5 /* invalid_dimensions */, $"a buffer of {width}x{height}");
        var (_, offset, stride, modifier) = _planes[0];
        if (Compositor.Dmabuf is not { } formats || !formats.Contains(format, modifier))
            throw Error(4 /* invalid_format */, $"format 0x{format:x8} with modifier 0x{modifier:x} is not offered");
        if ((flags & ~KnownFlags) != 0) throw Error(4 /* invalid_format */, $"flags 0x{flags:x}");
        if ((ulong)offset + (ulong)stride * (ulong)height > uint.MaxValue) throw Error(6 /* out_of_bounds */, $"plane 0 at {offset}, stride {stride}");
    }

    private WlBuffer Buffer(uint id, int width, int height, uint format)
    {
        // wl_shm's numbers for the two formats it has always had; the others are their fourcc there too
        uint shmFormat = format switch
        {
            GpuBuffer.Argb8888 => WlShm.FormatArgb8888,
            GpuBuffer.Xrgb8888 => WlShm.FormatXrgb8888,
            _ => format,
        };
        return new WlBuffer(Client, id, width, height, (int)Math.Min(_planes[0].Stride, int.MaxValue), shmFormat, dmabuf: true);
    }
}
