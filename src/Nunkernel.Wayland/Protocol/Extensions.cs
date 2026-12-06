using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

// ---- xdg-decoration (zxdg_decoration_manager_v1) ----

internal sealed class DecorationManager(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "zxdg_decoration_manager_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // get_toplevel_decoration(id, toplevel)
            {
                uint newId = args.ReadNewId();
                var toplevel = Client.Get<XdgToplevel>(args.ReadObject());
                if (toplevel.Decoration is not null) throw new ProtocolErrorException(newId, 1 /* already_constructed */, $"{toplevel} already has a decoration object");
                if (toplevel.Surface.Buffer is not null) throw new ProtocolErrorException(newId, 0 /* unconfigured_buffer */, $"{toplevel} has a buffer attached");
                var decoration = Client.Add(new ToplevelDecoration(Client, newId, Version, toplevel));
                toplevel.Decoration = decoration;
                decoration.OnModeChanged();
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>A toplevel's decoration object: who draws the window's frame.</summary>
internal sealed class ToplevelDecoration(WaylandClient client, uint id, uint version, XdgToplevel toplevel) : Resource(client, id, version)
{
    public const uint ClientSide = 1, ServerSide = 2;

    private uint _requested;

    public override string Interface => "zxdg_toplevel_decoration_v1";
    public XdgToplevel? Toplevel { get; private set; } = toplevel;

    /// <summary>The mode configured: the app's wish, or server-side (the host window's frame) when it has none.</summary>
    public uint Mode => _requested == ClientSide && Compositor.HonorClientSideDecorations ? ClientSide : ServerSide;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0:
                if (Toplevel is { } t)
                {
                    t.Decoration = null;
                    OnModeChanged();
                }
                DestroySelf();
                break;
            case 1:
            {
                uint mode = args.ReadUInt();
                if (mode is not (ClientSide or ServerSide)) throw Error(3 /* invalid_mode */, $"decoration mode {mode}");
                _requested = mode;
                OnModeChanged();
                break;
            }
            case 2:
                _requested = 0;
                OnModeChanged();
                break;
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>Every request is answered with a configure (the toplevel's, which carries the mode).</summary>
    public void OnModeChanged()
    {
        if (Toplevel is not { IsDestroyed: false } t) return;
        if (t.XdgSurface.Configured) Compositor.QueueConfigure(t.XdgSurface, force: true);
        Compositor.QueueProperties(t);
    }

    public void SendMode()
    {
        if (!IsDestroyed) Event(0).UInt(Mode).End();
    }

    public void OnToplevelDestroyed() => Toplevel = null;
}

// ---- wp_viewporter ----

internal sealed class Viewporter(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wp_viewporter";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // get_viewport(id, surface)
            {
                uint newId = args.ReadNewId();
                var surface = Client.Get<WlSurface>(args.ReadObject());
                if (surface.Viewport is not null) throw Error(0 /* viewport_exists */, $"{surface} already has a viewport");
                surface.Viewport = Client.Add(new WpViewport(Client, newId, surface));
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WpViewport(WaylandClient client, uint id, WlSurface surface) : Resource(client, id, 1)
{
    public override string Interface => "wp_viewport";
    private WlSurface? _surface = surface;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0:
                if (_surface is { IsDestroyed: false } surface)
                {
                    surface.SetPendingViewport(null, null);
                    surface.Viewport = null;
                }
                DestroySelf();
                break;
            case 1: // set_source(x, y, w, h)
            {
                double x = args.ReadFixed(), y = args.ReadFixed(), w = args.ReadFixed(), h = args.ReadFixed();
                var s = _surface is { IsDestroyed: false } live ? live : throw Error(3 /* no_surface */, "the surface is gone");
                var (_, dst) = s.PendingViewport;
                if (x == -1 && y == -1 && w == -1 && h == -1) s.SetPendingViewport(null, dst);
                else if (x < 0 || y < 0 || w <= 0 || h <= 0) throw Error(0 /* bad_value */, $"source {x},{y} {w}x{h}");
                else s.SetPendingViewport((x, y, w, h), dst);
                break;
            }
            case 2: // set_destination(w, h)
            {
                int w = args.ReadInt(), h = args.ReadInt();
                var s = _surface is { IsDestroyed: false } live ? live : throw Error(3, "the surface is gone");
                var (src, _) = s.PendingViewport;
                if (w == -1 && h == -1) s.SetPendingViewport(src, null);
                else if (w <= 0 || h <= 0) throw Error(0, $"destination {w}x{h}");
                else s.SetPendingViewport(src, (w, h));
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }

    internal void OnSurfaceDestroyed() => _surface = null;
}

// ---- wp_fractional_scale_v1 ----

internal sealed class FractionalScaleManager(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wp_fractional_scale_manager_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // get_fractional_scale(id, surface)
            {
                uint newId = args.ReadNewId();
                var surface = Client.Get<WlSurface>(args.ReadObject());
                if (surface.FractionalScale is not null) throw Error(0 /* fractional_scale_exists */, $"{surface} already has a fractional scale object");
                var fs = Client.Add(new WpFractionalScale(Client, newId, surface));
                surface.FractionalScale = fs;
                fs.SendPreferred(surface.PreferredScale);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WpFractionalScale(WaylandClient client, uint id, WlSurface surface) : Resource(client, id, 1)
{
    private uint _sent;

    public override string Interface => "wp_fractional_scale_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        if (surface.FractionalScale == this) surface.FractionalScale = null;
        DestroySelf();
    }

    /// <summary>preferred_scale: the scale in 120ths.</summary>
    public void SendPreferred(double scale)
    {
        uint v = (uint)Math.Max(1, Math.Round(scale * 120));
        if (v == _sent || IsDestroyed) return;
        _sent = v;
        Event(0).UInt(v).End();
    }
}

// ---- wp_cursor_shape_v1 ----

internal sealed class CursorShapeManager(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wp_cursor_shape_manager_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // get_pointer(id, pointer)
            {
                uint newId = args.ReadNewId();
                Client.Get<WlPointer>(args.ReadObject());
                Client.Add(new CursorShapeDevice(Client, newId, Version));
                break;
            }
            case 2: // get_tablet_tool_v2: no tablets
                Client.Add(new CursorShapeDevice(Client, args.ReadNewId(), Version));
                args.ReadObject();
                break;
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class CursorShapeDevice(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wp_cursor_shape_device_v1";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // set_shape(serial, shape)
            {
                args.ReadUInt();
                uint shape = args.ReadUInt();
                uint max = Version >= 2 ? 36u : 34u;
                if (shape < 1 || shape > max) throw Error(0 /* invalid_shape */, $"cursor shape {shape}");
                Compositor.Seat.SetCursorShape(Client, shape);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>The cursor shapes of cursor_shape_v1 (their CSS names).</summary>
public static class CursorShapes
{
    public const uint Default = 1, ContextMenu = 2, Help = 3, Pointer = 4, Progress = 5, Wait = 6, Cell = 7, Crosshair = 8,
        Text = 9, VerticalText = 10, Alias = 11, Copy = 12, Move = 13, NoDrop = 14, NotAllowed = 15, Grab = 16,
        Grabbing = 17, EResize = 18, NResize = 19, NeResize = 20, NwResize = 21, SResize = 22, SeResize = 23,
        SwResize = 24, WResize = 25, EwResize = 26, NsResize = 27, NeswResize = 28, NwseResize = 29, ColResize = 30,
        RowResize = 31, AllScroll = 32, ZoomIn = 33, ZoomOut = 34, DndAsk = 35, AllResize = 36;
}
