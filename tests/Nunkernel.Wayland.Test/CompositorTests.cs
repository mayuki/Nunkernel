using System.Buffers.Binary;
using System.Text;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Wayland.Test;

public class CompositorTests
{
    private const uint Conn = 1;
    private const uint Registry = 2, WlCompositorId = 3, Shm = 4, WmBase = 5, Seat = 6;

    /// <summary>An app with the usual globals bound: wl_compositor, wl_shm, xdg_wm_base, wl_seat.</summary>
    private static FakeRelay Connect(IBufferSource? buffers = null, uint conn = Conn)
    {
        var relay = new FakeRelay(buffers);
        relay.Open(conn);
        relay.Request(conn, relay.Begin(1, 1).UInt(Registry));
        var globals = relay.Globals(conn, Registry);
        Bind(relay, conn, globals, "wl_compositor", 6, WlCompositorId);
        Bind(relay, conn, globals, "wl_shm", 1, Shm);
        Bind(relay, conn, globals, "xdg_wm_base", 6, WmBase);
        Bind(relay, conn, globals, "wl_seat", 9, Seat);
        return relay;
    }

    private static void Bind(FakeRelay relay, uint conn, Dictionary<string, (uint Name, uint Version)> globals, string iface, uint version, uint id)
        => relay.Request(conn, relay.Begin(Registry, 0).UInt(globals[iface].Name).String(iface).UInt(version).UInt(id));

    /// <summary>A toplevel up to its initial configure: surface 10, xdg_surface 11, toplevel 12. Returns the configure serial.</summary>
    private static uint CreateToplevel(FakeRelay relay, string title = "test", uint conn = Conn)
    {
        relay.Request(conn, relay.Begin(WlCompositorId, 0).UInt(10)); // create_surface
        relay.Request(conn, relay.Begin(WmBase, 2).UInt(11).UInt(10)); // get_xdg_surface
        relay.Request(conn, relay.Begin(11, 1).UInt(12)); // get_toplevel
        relay.Request(conn, relay.Begin(12, 2).String(title)); // set_title
        relay.Request(conn, relay.Begin(10, 6)); // commit
        var configure = relay.To(conn, 11, 0).Last();
        return configure.Args.ReadUInt();
    }

    /// <summary>A pool (20) and a buffer (21) of width × height ARGB8888, attached to surface 10 and committed.</summary>
    private static void AttachAndCommit(FakeRelay relay, int width, int height, uint conn = Conn)
    {
        relay.FdRequest(conn, FdKind.ShmPool, relay.Begin(Shm, 0).UInt(20).Int(width * height * 4)); // create_pool
        relay.Request(conn, relay.Begin(20, 0).UInt(21).Int(0).Int(width).Int(height).Int(width * 4).UInt(0)); // create_buffer
        relay.Request(conn, relay.Begin(10, 1).UInt(21).Int(0).Int(0)); // attach
        relay.Request(conn, relay.Begin(10, 6)); // commit
    }

    [Fact]
    public void TheRegistryAnnouncesTheGlobals()
    {
        var relay = Connect();
        var globals = relay.Globals(Conn, Registry);
        Assert.Contains("wl_compositor", globals.Keys);
        Assert.Contains("xdg_wm_base", globals.Keys);
        Assert.Contains("zxdg_decoration_manager_v1", globals.Keys);
        Assert.Contains("wp_fractional_scale_manager_v1", globals.Keys);
        // wl_shm advertises the two formats the relay ships
        Assert.Equal([0u, 1u], relay.To(Conn, Shm, 0).Select(e => e.Args.ReadUInt()));
    }

    [Fact]
    public void SyncIsAnsweredAndTheCallbackFreed()
    {
        var relay = Connect();
        relay.Request(Conn, relay.Begin(1, 0).UInt(30));
        relay.Single(Conn, 30, 0);
        Assert.Contains(relay.To(Conn, 1, 1), e => e.Args.ReadUInt() == 30); // delete_id
    }

    [Fact]
    public void AToplevelIsConfiguredMappedAndShowsItsPixels()
    {
        var buffers = new ArrayBufferSource();
        var relay = Connect(buffers);
        XdgToplevel? created = null, mapped = null;
        int updates = 0;
        relay.Compositor.ToplevelCreated += t =>
        {
            created = t;
            t.Mapped += m => mapped = m;
            t.Updated += _ => updates++;
        };

        uint serial = CreateToplevel(relay, "hello");
        Assert.NotNull(created);
        Assert.Equal("hello", created.Title);
        // The initial configure: xdg_toplevel.configure(0, 0, states) before xdg_surface.configure
        var configure = relay.To(Conn, 12, 0).Last().Args;
        Assert.Equal(0, configure.ReadInt());
        Assert.Equal(0, configure.ReadInt());
        Assert.Null(mapped);

        relay.Request(Conn, relay.Begin(11, 4).UInt(serial)); // ack_configure
        var pixels = new byte[4 * 3 * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)i;
        buffers.Memory[7] = pixels;
        relay.HandleOpen(Conn, 1, 1, ArrayBufferSource.Bytes(7, (ulong)pixels.Length));
        AttachAndCommit(relay, 4, 3);
        uint commit = relay.CommitPixels(Conn, 10, 1, 4, 3);

        Assert.Same(created, mapped);
        Assert.True(updates > 0);
        Assert.Contains((Conn, commit), relay.Acks);
        var content = created.Surface.Content;
        Assert.NotNull(content);
        Assert.Equal(pixels, content.Pixels);
        Assert.Equal(new RectI(0, 0, 4, 3), created.XdgSurface.WindowGeometry);
    }

    [Fact]
    public void TheConfigureThatAnswersAStateRequestCarriesTheHostsAnswer()
    {
        var relay = Connect();
        relay.Compositor.ToplevelCreated += t => t.MaximizeRequested += (_, on) =>
        {
            t.SetStates(new ToplevelStates(Maximized: on, Fullscreen: false, Resizing: false, Activated: true, Suspended: false, Tiled: false));
            t.Configure(1000, 700);
        };
        CreateToplevel(relay);
        int before = relay.To(Conn, 12, 0).Count();

        relay.Request(Conn, relay.Begin(12, 9)); // set_maximized

        // One configure, with the size and the state the host gave, not one with the old state and then another
        var configures = relay.To(Conn, 12, 0).Skip(before).ToList();
        var args = Assert.Single(configures).Args;
        Assert.Equal(1000, args.ReadInt());
        Assert.Equal(700, args.ReadInt());
        byte[] states = args.ReadArray().ToArray();
        Assert.Contains(1u /* maximized */, Enumerable.Range(0, states.Length / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(states.AsSpan(i * 4))));
    }

    [Fact]
    public void AStateRequestTheHostIgnoresIsStillAnswered()
    {
        var relay = Connect();
        CreateToplevel(relay);
        int before = relay.To(Conn, 12, 0).Count();
        relay.Request(Conn, relay.Begin(12, 9)); // set_maximized, nobody listening
        Assert.Single(relay.To(Conn, 12, 0).Skip(before));
    }

    [Fact]
    public void OnlyTheDamageIsCopied()
    {
        var buffers = new ArrayBufferSource();
        var relay = Connect(buffers);
        uint serial = CreateToplevel(relay);
        relay.Request(Conn, relay.Begin(11, 4).UInt(serial));
        var memory = new byte[8 * 8 * 4];
        buffers.Memory[1] = memory;
        relay.HandleOpen(Conn, 1, 1, ArrayBufferSource.Bytes(1, (ulong)memory.Length));
        AttachAndCommit(relay, 8, 8);
        relay.CommitPixels(Conn, 10, 1, 8, 8);
        var surface = relay.Compositor.Toplevels.Single().Surface;
        surface.Content!.TakeDamage();

        Array.Fill(memory, (byte)0xEE);
        relay.Request(Conn, relay.Begin(10, 6));
        relay.CommitPixels(Conn, 10, 1, 8, 8, (2, 3, 2, 1));
        var content = surface.Content!;
        Assert.Equal(new RectI(2, 3, 2, 1), content.TakeDamage());
        Assert.Equal(0xEE, content.Pixels[(3 * 8 + 2) * 4]);
        Assert.Equal(0xEE, content.Pixels[(3 * 8 + 3) * 4 + 3]);
        Assert.Equal(0, content.Pixels[(3 * 8 + 4) * 4]);
        Assert.Equal(0, content.Pixels[(4 * 8 + 2) * 4]);
    }

    [Fact]
    public void ABufferBeforeTheConfigureIsAProtocolError()
    {
        var relay = Connect();
        relay.Request(Conn, relay.Begin(WlCompositorId, 0).UInt(10));
        relay.Request(Conn, relay.Begin(WmBase, 2).UInt(11).UInt(10));
        relay.Request(Conn, relay.Begin(11, 1).UInt(12));
        AttachAndCommit(relay, 2, 2);

        var error = relay.Single(Conn, 1, 0).Args; // wl_display.error
        Assert.Equal(11u, error.ReadObject());
        Assert.Equal(3u, error.ReadUInt()); // xdg_surface.unconfigured_buffer
        Assert.Equal([Conn], relay.Closed);
        Assert.Empty(relay.Compositor.Clients);
    }

    [Fact]
    public void KeyboardsGetTheKeymapAsAFileAndKeysAtFocus()
    {
        var relay = Connect();
        uint serial = CreateToplevel(relay);
        relay.Request(Conn, relay.Begin(Seat, 1).UInt(40)); // get_keyboard
        var keymap = relay.Single(Conn, 40, 0);
        Assert.Equal(FdKind.Memfd, keymap.FdKind);
        string text = Encoding.UTF8.GetString(keymap.Aux!);
        Assert.StartsWith("xkb_keymap {", text);
        var args = keymap.Args;
        Assert.Equal(1u, args.ReadUInt()); // xkb_v1
        Assert.Equal((uint)keymap.Aux!.Length + 1, args.ReadUInt()); // the relay adds the NUL

        var surface = relay.Compositor.Toplevels.Single().Surface;
        relay.Compositor.SetKeyboardFocus(surface);
        relay.Single(Conn, 40, 1); // enter
        relay.Compositor.Key(30, true); // A
        relay.Compositor.Key(42, true); // left Shift
        var key = relay.To(Conn, 40, 3).First().Args;
        key.ReadUInt(); key.ReadUInt();
        Assert.Equal(30u, key.ReadUInt());
        Assert.Equal(1u, key.ReadUInt());
        var mods = relay.To(Conn, 40, 4).Last().Args;
        mods.ReadUInt();
        Assert.Equal(1u, mods.ReadUInt()); // Shift depressed
        relay.Compositor.SetKeyboardFocus(null);
        relay.Single(Conn, 40, 2); // leave
        _ = serial;
    }

    [Fact]
    public void FrameCallbacksFireAtTheTick()
    {
        var relay = Connect();
        CreateToplevel(relay);
        relay.Request(Conn, relay.Begin(10, 3).UInt(50)); // frame
        relay.Request(Conn, relay.Begin(10, 6));
        Assert.True(relay.Compositor.NeedsTick);
        Assert.Empty(relay.To(Conn, 50, 0));
        relay.Compositor.Tick();
        relay.Single(Conn, 50, 0);
        Assert.False(relay.Compositor.NeedsTick);
    }

    [Fact]
    public void TheSelectionGoesToTheFocusedAppAndReceivesAreRouted()
    {
        var relay = new FakeRelay();
        foreach (uint conn in new uint[] { 1, 2 })
        {
            relay.Open(conn);
            relay.Request(conn, relay.Begin(1, 1).UInt(Registry));
            var g = relay.Globals(conn, Registry);
            Bind(relay, conn, g, "wl_compositor", 6, WlCompositorId);
            Bind(relay, conn, g, "xdg_wm_base", 6, WmBase);
            Bind(relay, conn, g, "wl_seat", 9, Seat);
            Bind(relay, conn, g, "wl_data_device_manager", 3, 7);
            relay.Request(conn, relay.Begin(7, 1).UInt(8).UInt(Seat)); // get_data_device
            CreateToplevel(relay, $"app {conn}", conn);
        }
        // App 1 offers text
        relay.Request(1, relay.Begin(7, 0).UInt(60)); // create_data_source
        relay.Request(1, relay.Begin(60, 0).String("text/plain;charset=utf-8"));
        relay.Request(1, relay.Begin(8, 1).UInt(60).UInt(0)); // set_selection

        // App 2 gets the keyboard: data_offer, offer, selection
        var app2 = relay.Compositor.Toplevels.Single(t => t.Title == "app 2").Surface;
        relay.Compositor.SetKeyboardFocus(app2);
        uint offer = relay.Single(2, 8, 0).Args.ReadUInt();
        Assert.True(offer >= WaylandClient.ServerIdBase);
        Assert.Equal("text/plain;charset=utf-8", relay.Single(2, offer, 0).Args.ReadNonNullString());
        Assert.Equal(offer, relay.Single(2, 8, 5).Args.ReadObject());

        // App 2 receives: the relay parked its pipe under token 99; app 1 is asked to send into it
        var token = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(token, 99);
        relay.FdRequest(2, FdKind.Pipe, relay.Begin(offer, 1).String("text/plain;charset=utf-8"), token);
        var send = relay.Single(1, 60, 1);
        Assert.Equal(FdKind.Pipe, send.FdKind);
        Assert.Equal(token, send.Aux);
        Assert.Equal("text/plain;charset=utf-8", send.Args.ReadNonNullString());

        // A receive of a type nobody offers is answered with EOF (an empty pipe answer)
        BinaryPrimitives.WriteUInt32LittleEndian(token, 100);
        relay.FdRequest(2, FdKind.Pipe, relay.Begin(offer, 1).String("image/png"), token);
        Assert.Contains(relay.Events, e => e.Conn == 2 && e.FdKind == FdKind.Pipe && e.ObjectId == 0 && e.Aux!.SequenceEqual(token));
    }

    [Fact]
    public void ClosingTheConnectionDestroysTheWindow()
    {
        var relay = Connect();
        bool destroyed = false;
        relay.Compositor.ToplevelCreated += t => t.Destroyed += _ => destroyed = true;
        CreateToplevel(relay);
        relay.CloseConn(Conn);
        Assert.True(destroyed);
        Assert.Empty(relay.Compositor.Toplevels);
    }
}

public class PositionerTests
{
    private static PositionerRules Menu(uint adjust) => new()
    {
        Width = 100, Height = 50, AnchorRect = new RectI(10, 10, 20, 20), Anchor = 8 /* bottom_right */,
        Gravity = 8 /* bottom_right */, ConstraintAdjustment = adjust,
    };

    [Fact]
    public void ThePopupGoesFromTheAnchorTowardsTheGravity() => Assert.Equal(new RectI(30, 30, 100, 50), Menu(0).Place(null));

    [Fact]
    public void AnOverflowingPopupFlips()
    {
        // Bounds ending at x = 120: 30 + 100 overflows to the right; flipped it goes left of the anchor rect
        var r = Menu(4 /* flip_x */).Place(new RectI(-200, -200, 320, 1000));
        Assert.Equal(new RectI(-90, 30, 100, 50), r);
    }

    [Fact]
    public void AnOverflowingPopupSlides()
    {
        var r = Menu(1 /* slide_x */).Place(new RectI(0, 0, 120, 1000));
        Assert.Equal(new RectI(20, 30, 100, 50), r);
    }

    [Fact]
    public void AnOverflowingPopupShrinks()
    {
        var r = Menu(32 /* resize_y */).Place(new RectI(0, 0, 1000, 60));
        Assert.Equal(new RectI(30, 30, 100, 30), r);
    }
}
