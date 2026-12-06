using System.Buffers.Binary;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Wayland.Test;

/// <summary>linux-dmabuf: GPU clients' buffers, named by the relay as GPU resources and read from the embedder's renderer.</summary>
public class DmabufTests
{
    private const uint Conn = 1;
    private const uint Registry = 2, WlCompositorId = 3, WmBase = 5, Dmabuf = 7;
    /// <summary>makedev(226, 128): /dev/dri/renderD128.</summary>
    private const ulong Device = 0xE280;
    private const ulong Implicit = GpuBuffer.ImplicitModifier;

    private static readonly (uint Format, ulong Modifier)[] Formats =
        [(GpuBuffer.Argb8888, Implicit), (GpuBuffer.Xrgb8888, Implicit), (GpuBuffer.Argb8888, 0), (GpuBuffer.Xrgb8888, 0)];

    /// <summary>A GPU source over pictures by resource id.</summary>
    private sealed class Pictures : IGpuSource
    {
        public Dictionary<uint, byte[]> ByResource { get; } = [];
        public List<GpuBuffer> Reads { get; } = [];

        public bool Read(in GpuBuffer buffer, Span<byte> destination)
        {
            Reads.Add(buffer);
            if (!ByResource.TryGetValue(buffer.Resource, out var picture) || picture.Length != destination.Length) return false;
            picture.CopyTo(destination);
            return true;
        }
    }

    /// <summary>A link of a relay that names GPU buffers by resource (or of one that takes no dmabufs), with an app and its registry.</summary>
    private static FakeRelay Link(IGpuSource? gpu, bool features = true)
    {
        var relay = new FakeRelay(null, gpu);
        if (features) relay.GpuFeatures(Device, Formats);
        return Open(relay);
    }

    private static FakeRelay Open(FakeRelay relay)
    {
        relay.Open(Conn);
        relay.Request(Conn, relay.Begin(1, 1).UInt(Registry));
        return relay;
    }

    private static void Bind(FakeRelay relay, string iface, uint version, uint id)
        => relay.Request(Conn, relay.Begin(Registry, 0).UInt(relay.Globals(Conn, Registry)[iface].Name).String(iface).UInt(version).UInt(id));

    /// <summary>zwp_linux_buffer_params_v1.add, as the relay forwards it: its fd kept there.</summary>
    private static void Add(FakeRelay relay, uint parameters, uint plane, uint stride, ulong modifier = Implicit)
        => relay.FdRequest(Conn, FdKind.Dmabuf, relay.Begin(parameters, 1).UInt(plane).UInt(0).UInt(stride).UInt((uint)(modifier >> 32)).UInt((uint)modifier));

    [Fact]
    public void LinuxDmabufIsOfferedOnlyWhereItsBuffersCanBeShown()
    {
        // A relay that takes no dmabufs
        var plain = Link(new Pictures(), features: false);
        Assert.DoesNotContain("zwp_linux_dmabuf_v1", plain.Globals(Conn, Registry).Keys);
        Assert.False(plain.Compositor.OffersDmabuf);

        // One that names GPU resources, in front of nothing that reads them: GPU apps are to render in software
        var blind = Link(null);
        Assert.DoesNotContain("zwp_linux_dmabuf_v1", blind.Globals(Conn, Registry).Keys);
        Assert.Contains(blind.Log, l => l.Contains("no GPU source"));

        var relay = Link(new Pictures());
        Assert.Equal(4u, relay.Globals(Conn, Registry)["zwp_linux_dmabuf_v1"].Version);
        Assert.True(relay.Compositor.OffersDmabuf);

        // A relay that ships dmabufs as pixels (no dmabuf_kind) needs no GPU source
        var copying = new FakeRelay();
        copying.Feature(LinkFeature.LinuxDmabuf, FakeRelay.FormatTable(Device, Formats[2..]));
        Assert.Contains("zwp_linux_dmabuf_v1", Open(copying).Globals(Conn, Registry).Keys);

        // A kind the compositor does not know, said after the table
        var odd = new FakeRelay(null, new Pictures());
        odd.Feature(LinkFeature.LinuxDmabuf, FakeRelay.FormatTable(Device, Formats));
        odd.Feature(LinkFeature.DmabufKind, [9, 0, 0, 0]);
        Assert.DoesNotContain("zwp_linux_dmabuf_v1", Open(odd).Globals(Conn, Registry).Keys);

        // A table that is none
        var broken = new FakeRelay(null, new Pictures());
        broken.Feature(LinkFeature.LinuxDmabuf, new byte[20]);
        Assert.DoesNotContain("zwp_linux_dmabuf_v1", Open(broken).Globals(Conn, Registry).Keys);
    }

    [Fact]
    public void APlaneOnALinkWithoutLinuxDmabufIsAProtocolError()
    {
        var relay = Link(null);
        Add(relay, 20, 0, 256);
        Assert.Equal([Conn], relay.Closed);
        Assert.Empty(relay.Compositor.Clients);
    }

    [Fact]
    public void TheFeedbackIsTheRelaysTableOnItsDevice()
    {
        var relay = Link(new Pictures());
        Bind(relay, "zwp_linux_dmabuf_v1", 4, Dmabuf);
        // Version 4 says its formats in the feedback only
        Assert.DoesNotContain(relay.Events, e => e.ObjectId == Dmabuf);

        relay.Request(Conn, relay.Begin(Dmabuf, 2).UInt(30)); // get_default_feedback
        // format_table(fd, size): the table's bytes, for the relay to make the fd of
        var table = relay.Single(Conn, 30, 1);
        Assert.Equal(FdKind.Memfd, table.FdKind);
        Assert.Equal(FakeRelay.FormatTable(Device, Formats)[8..], table.Aux);
        Assert.Equal(64u, table.Args.ReadUInt());
        Assert.Equal(Device, BinaryPrimitives.ReadUInt64LittleEndian(relay.Single(Conn, 30, 2).Args.ReadArray())); // main_device
        Assert.Equal(Device, BinaryPrimitives.ReadUInt64LittleEndian(relay.Single(Conn, 30, 4).Args.ReadArray())); // tranche_target_device
        Assert.Equal(0u, relay.Single(Conn, 30, 6).Args.ReadUInt()); // tranche_flags
        Assert.Equal(new byte[] { 0, 0, 1, 0, 2, 0, 3, 0 }, relay.Single(Conn, 30, 5).Args.ReadArray().ToArray()); // tranche_formats
        // One tranche, then done
        Assert.Equal([1, 2, 4, 6, 5, 3, 0], relay.Events.Where(e => e.ObjectId == 30).Select(e => (int)e.Opcode));

        // A surface's feedback is the same
        relay.Request(Conn, relay.Begin(Registry, 0).UInt(relay.Globals(Conn, Registry)["wl_compositor"].Name).String("wl_compositor").UInt(6).UInt(WlCompositorId));
        relay.Request(Conn, relay.Begin(WlCompositorId, 0).UInt(10)); // create_surface
        relay.Request(Conn, relay.Begin(Dmabuf, 3).UInt(31).UInt(10)); // get_surface_feedback
        Assert.Equal(table.Aux, relay.Single(Conn, 31, 1).Aux);
        relay.Single(Conn, 31, 0);
        relay.Request(Conn, relay.Begin(31, 0)); // destroy
        Assert.Empty(relay.Closed);
    }

    [Fact]
    public void OlderVersionsGetTheirFormatsAsEvents()
    {
        var relay = Link(new Pictures());
        Bind(relay, "zwp_linux_dmabuf_v1", 3, Dmabuf);
        // modifier(format, modifier_hi, modifier_lo) for every entry
        var modifiers = relay.To(Conn, Dmabuf, 1).Select(e =>
        {
            var r = e.Args;
            return (r.ReadUInt(), ((ulong)r.ReadUInt() << 32) | r.ReadUInt());
        });
        Assert.Equal(Formats, modifiers);
        Assert.Empty(relay.To(Conn, Dmabuf, 0));

        // format(format): the formats that go with the implicit modifier
        Bind(relay, "zwp_linux_dmabuf_v1", 2, 8);
        Assert.Equal([GpuBuffer.Argb8888, GpuBuffer.Xrgb8888], relay.To(Conn, 8, 0).Select(e => e.Args.ReadUInt()));
        // The feedback is version 4's
        relay.Request(Conn, relay.Begin(8, 2).UInt(30));
        Assert.Equal([Conn], relay.Closed);
    }

    [Fact]
    public void ABufferMadeByCreateIsNamedToTheRelayBeforeItsCreatedEvent()
    {
        var relay = Link(new Pictures());
        Bind(relay, "zwp_linux_dmabuf_v1", 4, Dmabuf);
        relay.Request(Conn, relay.Begin(Dmabuf, 1).UInt(20)); // create_params
        Add(relay, 20, 0, 256);
        relay.Request(Conn, relay.Begin(20, 2).Int(64).Int(48).UInt(GpuBuffer.Xrgb8888).UInt(0)); // create

        var created = relay.Single(Conn, 20, 0);
        uint buffer = created.Args.ReadUInt();
        Assert.True(buffer >= WaylandClient.ServerIdBase);
        // The relay learns the id (to tie the plane's fd to it) before the app can name it
        var frame = Assert.Single(relay.DmabufsCreated);
        Assert.Equal((Conn, 20u, buffer), (frame.Conn, frame.Params, frame.Buffer));
        Assert.Equal(relay.Events.IndexOf(created), frame.EventsBefore);

        // The params object is used up; the buffer is the app's to destroy (a server id gets no delete_id)
        relay.Request(Conn, relay.Begin(20, 0)); // destroy
        relay.Request(Conn, relay.Begin(buffer, 0)); // wl_buffer.destroy
        Assert.Empty(relay.Closed);
        Assert.DoesNotContain(relay.To(Conn, 1, 1), e => e.Args.ReadUInt() == buffer);
    }

    [Fact]
    public void AGpuCommitShowsThePictureReadFromTheGpu()
    {
        var gpu = new Pictures();
        var relay = Link(gpu);
        Bind(relay, "wl_compositor", 6, WlCompositorId);
        Bind(relay, "xdg_wm_base", 6, WmBase);
        Bind(relay, "zwp_linux_dmabuf_v1", 4, Dmabuf);
        XdgToplevel? toplevel = null;
        relay.Compositor.ToplevelCreated += t => toplevel = t;
        relay.Request(Conn, relay.Begin(WlCompositorId, 0).UInt(10)); // create_surface
        relay.Request(Conn, relay.Begin(WmBase, 2).UInt(11).UInt(10)); // get_xdg_surface
        relay.Request(Conn, relay.Begin(11, 1).UInt(12)); // get_toplevel
        relay.Request(Conn, relay.Begin(10, 6)); // commit
        relay.Request(Conn, relay.Begin(11, 4).UInt(relay.To(Conn, 11, 0).Last().Args.ReadUInt())); // ack_configure

        relay.Request(Conn, relay.Begin(Dmabuf, 1).UInt(20)); // create_params
        Add(relay, 20, 0, 16);
        relay.Request(Conn, relay.Begin(20, 3).UInt(21).Int(4).Int(3).UInt(GpuBuffer.Xrgb8888).UInt(0)); // create_immed
        Assert.Empty(relay.DmabufsCreated);
        relay.Request(Conn, relay.Begin(10, 1).UInt(21).Int(0).Int(0)); // attach
        relay.Request(Conn, relay.Begin(10, 6)); // commit

        var picture = new byte[4 * 3 * 4];
        for (int i = 0; i < picture.Length; i++) picture[i] = (byte)(i + 1);
        gpu.ByResource[9] = picture;
        // A ref longer than the 36 bytes known today: fields are only ever appended
        uint commit = relay.CommitGpu(Conn, 10, 9, 4, 3, GpuBuffer.Xrgb8888, more: 8);
        Assert.Contains((Conn, commit), relay.Acks);
        Assert.NotNull(toplevel);
        Assert.True(toplevel.IsMapped);
        var content = toplevel.Surface.Content;
        Assert.NotNull(content);
        Assert.Equal(picture, content.Pixels);
        Assert.True(content.Opaque);
        Assert.Equal(new GpuBuffer(9, 4, 3, GpuBuffer.Xrgb8888, 0, Implicit), Assert.Single(gpu.Reads));
        Assert.Equal(new RectI(0, 0, 4, 3), content.TakeDamage());

        // The next buffer of the swapchain: the picture is read whole, the commit's rect is what changed of it
        var next = (byte[])picture.Clone();
        next[(1 * 4 + 2) * 4] = 0xEE;
        gpu.ByResource[10] = next;
        relay.CommitGpu(Conn, 10, 10, 4, 3, GpuBuffer.Argb8888, flags: 1, rects: [(2, 1, 1, 1)]);
        Assert.Same(content, toplevel.Surface.Content);
        Assert.Equal(next, content.Pixels);
        Assert.False(content.Opaque);
        Assert.True(gpu.Reads[^1].YInvert);
        Assert.Equal(new RectI(2, 1, 1, 1), content.TakeDamage());

        // A resource that cannot be read: acked all the same, nothing new shown, and the next commit is whole
        uint lost = relay.CommitGpu(Conn, 10, 77, 4, 3, GpuBuffer.Argb8888, rects: [(0, 0, 1, 1)]);
        Assert.Contains((Conn, lost), relay.Acks);
        Assert.Equal(next, content.Pixels);
        Assert.True(content.TakeDamage().IsEmpty);
        relay.CommitGpu(Conn, 10, 9, 4, 3, GpuBuffer.Argb8888, rects: [(0, 0, 1, 1)]);
        Assert.Equal(picture, content.Pixels);
        Assert.Equal(new RectI(0, 0, 4, 3), content.TakeDamage());

        // Another size: another content
        gpu.ByResource[11] = new byte[8 * 2 * 4];
        relay.CommitGpu(Conn, 10, 11, 8, 2, GpuBuffer.Argb8888);
        Assert.Equal((8, 2), (toplevel.Surface.Content!.Width, toplevel.Surface.Content.Height));
        // A commit that is not valid (a rect outside the buffer) is acked and shows nothing
        int reads = gpu.Reads.Count;
        uint bad = relay.CommitGpu(Conn, 10, 11, 8, 2, GpuBuffer.Argb8888, rects: [(4, 0, 8, 2)]);
        Assert.Contains((Conn, bad), relay.Acks);
        Assert.Equal(reads, gpu.Reads.Count);
        Assert.Empty(relay.Closed);
    }

    /// <summary>The protocol error a params object (20) of a GPU link's app gets for <paramref name="requests"/>.</summary>
    private static uint ErrorOf(Action<FakeRelay> requests)
    {
        var relay = Link(new Pictures());
        Bind(relay, "zwp_linux_dmabuf_v1", 4, Dmabuf);
        relay.Request(Conn, relay.Begin(Dmabuf, 1).UInt(20)); // create_params
        requests(relay);
        var error = relay.Single(Conn, 1, 0).Args; // wl_display.error
        Assert.Equal(20u, error.ReadObject());
        Assert.Equal([Conn], relay.Closed);
        return error.ReadUInt();
    }

    private static void Create(FakeRelay relay, int width, int height, uint format)
        => relay.Request(Conn, relay.Begin(20, 3).UInt(21).Int(width).Int(height).UInt(format).UInt(0)); // create_immed

    [Fact]
    public void WhatAnAppMayNotSayOfItsPlanesIsAProtocolError()
    {
        // plane_idx, plane_set
        Assert.Equal(1u, ErrorOf(relay => Add(relay, 20, 4, 256)));
        Assert.Equal(2u, ErrorOf(relay =>
        {
            Add(relay, 20, 0, 256);
            Add(relay, 20, 0, 256);
        }));
        // incomplete: no plane, or a plane without the one before it
        Assert.Equal(3u, ErrorOf(relay => Create(relay, 64, 48, GpuBuffer.Xrgb8888)));
        Assert.Equal(3u, ErrorOf(relay =>
        {
            Add(relay, 20, 0, 256);
            Add(relay, 20, 2, 256);
            Create(relay, 64, 48, GpuBuffer.Xrgb8888);
        }));
        // invalid_format: a (format, modifier) pair the relay did not offer
        Assert.Equal(4u, ErrorOf(relay =>
        {
            Add(relay, 20, 0, 256);
            Create(relay, 64, 48, GpuBuffer.Abgr8888);
        }));
        Assert.Equal(4u, ErrorOf(relay =>
        {
            Add(relay, 20, 0, 256, modifier: 0x0100000000000001);
            Create(relay, 64, 48, GpuBuffer.Xrgb8888);
        }));
        // invalid_dimensions
        Assert.Equal(5u, ErrorOf(relay =>
        {
            Add(relay, 20, 0, 256);
            Create(relay, 0, 48, GpuBuffer.Xrgb8888);
        }));
        // already_used
        Assert.Equal(0u, ErrorOf(relay =>
        {
            Add(relay, 20, 0, 256);
            Create(relay, 64, 48, GpuBuffer.Xrgb8888);
            Add(relay, 20, 1, 256);
        }));
    }
}
