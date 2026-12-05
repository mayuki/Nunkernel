using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

internal sealed class XdgWmBase(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "xdg_wm_base";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: Client.Add(new XdgPositioner(Client, args.ReadNewId(), Version)); break;
            case 2: // get_xdg_surface(id, surface)
            {
                uint newId = args.ReadNewId();
                var surface = Client.Get<WlSurface>(args.ReadObject());
                if (surface.Role is XdgSurface { IsDestroyed: false } || (surface.Role is not null and not XdgSurface))
                    throw Error(0 /* role */, $"{surface} already has a role");
                if (surface.Buffer is not null) throw Error(4 /* invalid_surface_state */, $"{surface} has a buffer");
                var xdg = Client.Add(new XdgSurface(Client, newId, Version, surface));
                surface.Role = xdg;
                break;
            }
            case 3: args.ReadUInt(); break; // pong: the compositor never pings
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>The placement rules of a popup (xdg_positioner).</summary>
public sealed record PositionerRules
{
    public int Width { get; init; }
    public int Height { get; init; }
    public RectI AnchorRect { get; init; }
    /// <summary>0 none, 1 top, 2 bottom, 3 left, 4 right, 5 top_left, 6 bottom_left, 7 top_right, 8 bottom_right.</summary>
    public uint Anchor { get; init; }
    public uint Gravity { get; init; }
    /// <summary>Bits: 1 slide_x, 2 slide_y, 4 flip_x, 8 flip_y, 16 resize_x, 32 resize_y.</summary>
    public uint ConstraintAdjustment { get; init; }
    public int OffsetX { get; init; }
    public int OffsetY { get; init; }
    public bool Reactive { get; init; }

    public bool IsComplete => Width > 0 && Height > 0 && AnchorRect.Width > 0 && AnchorRect.Height > 0;

    /// <summary>
    /// Where the popup goes, relative to its parent's window geometry, kept inside <paramref name="bounds"/>
    /// (the same coordinates) as far as the constraint adjustments allow.
    /// </summary>
    public RectI Place(RectI? bounds)
    {
        var rect = Unconstrained(Anchor, Gravity);
        if (bounds is not { } b || b.IsEmpty) return rect;

        // x: flip, then slide, then resize
        if (OutX(rect, b) && (ConstraintAdjustment & 4) != 0)
        {
            var flipped = Unconstrained(FlipX(Anchor), FlipX(Gravity));
            if (!OutX(flipped, b)) rect = rect with { X = flipped.X };
        }
        if (OutX(rect, b) && (ConstraintAdjustment & 1) != 0)
        {
            int x = rect.X;
            if (x + rect.Width > b.Right) x = b.Right - rect.Width;
            if (x < b.X) x = b.X;
            rect = rect with { X = x };
        }
        if (OutX(rect, b) && (ConstraintAdjustment & 16) != 0)
        {
            int left = Math.Max(rect.X, b.X), right = Math.Min(rect.Right, b.Right);
            if (right > left) rect = rect with { X = left, Width = right - left };
        }

        if (OutY(rect, b) && (ConstraintAdjustment & 8) != 0)
        {
            var flipped = Unconstrained(FlipY(Anchor), FlipY(Gravity));
            if (!OutY(flipped, b)) rect = rect with { Y = flipped.Y };
        }
        if (OutY(rect, b) && (ConstraintAdjustment & 2) != 0)
        {
            int y = rect.Y;
            if (y + rect.Height > b.Bottom) y = b.Bottom - rect.Height;
            if (y < b.Y) y = b.Y;
            rect = rect with { Y = y };
        }
        if (OutY(rect, b) && (ConstraintAdjustment & 32) != 0)
        {
            int top = Math.Max(rect.Y, b.Y), bottom = Math.Min(rect.Bottom, b.Bottom);
            if (bottom > top) rect = rect with { Y = top, Height = bottom - top };
        }
        return rect;
    }

    private static bool OutX(RectI r, RectI b) => r.X < b.X || r.Right > b.Right;
    private static bool OutY(RectI r, RectI b) => r.Y < b.Y || r.Bottom > b.Bottom;

    private RectI Unconstrained(uint anchor, uint gravity)
    {
        var a = AnchorRect;
        int ax = anchor switch
        {
            3 or 5 or 6 => a.X,
            4 or 7 or 8 => a.Right,
            _ => a.X + a.Width / 2,
        };
        int ay = anchor switch
        {
            1 or 5 or 7 => a.Y,
            2 or 6 or 8 => a.Bottom,
            _ => a.Y + a.Height / 2,
        };
        int x = gravity switch
        {
            3 or 5 or 6 => ax - Width,
            4 or 7 or 8 => ax,
            _ => ax - Width / 2,
        };
        int y = gravity switch
        {
            1 or 5 or 7 => ay - Height,
            2 or 6 or 8 => ay,
            _ => ay - Height / 2,
        };
        return new RectI(x + OffsetX, y + OffsetY, Width, Height);
    }

    private static uint FlipX(uint e) => e switch { 3 => 4, 4 => 3, 5 => 7, 7 => 5, 6 => 8, 8 => 6, _ => e };
    private static uint FlipY(uint e) => e switch { 1 => 2, 2 => 1, 5 => 6, 6 => 5, 7 => 8, 8 => 7, _ => e };
}

internal sealed class XdgPositioner(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "xdg_positioner";

    public PositionerRules Rules { get; private set; } = new();

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // set_size
            {
                int w = args.ReadInt(), h = args.ReadInt();
                if (w <= 0 || h <= 0) throw Error(0 /* invalid_input */, $"size {w}x{h}");
                Rules = Rules with { Width = w, Height = h };
                break;
            }
            case 2: // set_anchor_rect
            {
                var r = new RectI(args.ReadInt(), args.ReadInt(), args.ReadInt(), args.ReadInt());
                if (r.Width <= 0 || r.Height <= 0) throw Error(0, $"anchor rect {r}");
                Rules = Rules with { AnchorRect = r };
                break;
            }
            case 3:
            {
                uint a = args.ReadUInt();
                if (a > 8) throw Error(0, $"anchor {a}");
                Rules = Rules with { Anchor = a };
                break;
            }
            case 4:
            {
                uint g = args.ReadUInt();
                if (g > 8) throw Error(0, $"gravity {g}");
                Rules = Rules with { Gravity = g };
                break;
            }
            case 5: Rules = Rules with { ConstraintAdjustment = args.ReadUInt() }; break;
            case 6: Rules = Rules with { OffsetX = args.ReadInt(), OffsetY = args.ReadInt() }; break;
            case 7: Rules = Rules with { Reactive = true }; break; // set_reactive (v3)
            case 8: args.ReadInt(); args.ReadInt(); break; // set_parent_size (v3): hints only
            case 9: args.ReadUInt(); break; // set_parent_configure (v3)
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>The role object of an xdg_surface: a toplevel or a popup.</summary>
internal interface IXdgRole
{
    void SendConfigure(uint serial);
    void OnCommitApplied(bool mappedNow);
    void OnUnmapped();
}

/// <summary>An xdg_surface: a window's surface, with configure/ack and the window geometry.</summary>
public sealed class XdgSurface : Resource, ISurfaceRole, IRoleOwner
{
    private RectI? _pendingGeometry;
    private RectI? _geometry;
    private readonly List<uint> _unacked = [];
    private bool _acked;

    internal XdgSurface(WaylandClient client, uint id, uint version, WlSurface surface) : base(client, id, version)
    {
        Surface = surface;
    }

    public override string Interface => "xdg_surface";
    public WlSurface Surface { get; }
    public XdgToplevel? Toplevel { get; private set; }
    public XdgPopup? Popup { get; private set; }
    internal IXdgRole? RoleObject => Toplevel is { IsDestroyed: false } t ? t : Popup is { IsDestroyed: false } p ? p : null;

    /// <summary>The initial configure was sent (it is again after the surface unmaps).</summary>
    public bool Configured { get; private set; }
    public bool IsMapped { get; private set; }

    /// <summary>The window geometry in surface-local logical coordinates: what the window is, without shadows.</summary>
    public RectI WindowGeometry
    {
        get
        {
            var extents = new RectI(0, 0, Surface.Width, Surface.Height);
            if (_geometry is not { } g) return extents;
            // Clamped to the surface (the spec's intersection with the surface tree's extents, simplified)
            var clipped = g.Intersect(Compositor.TreeExtents(Surface));
            return clipped.IsEmpty ? g : clipped;
        }
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0:
                if (RoleObject is not null) throw Error(6 /* defunct_role_object */, "xdg_surface destroyed before its role object");
                DestroySelf();
                break;
            case 1: // get_toplevel(id)
            {
                uint newId = args.ReadNewId();
                if (Toplevel is not null || Popup is not null) throw Error(2 /* already_constructed */, $"{this} already has a role object");
                Toplevel = Client.Add(new XdgToplevel(Client, newId, Version, this));
                Compositor.OnToplevelCreated(Toplevel);
                break;
            }
            case 2: // get_popup(id, parent, positioner)
            {
                uint newId = args.ReadNewId();
                var parent = Client.GetOptional<XdgSurface>(args.ReadObject());
                var positioner = Client.Get<XdgPositioner>(args.ReadObject());
                if (Toplevel is not null || Popup is not null) throw Error(2, $"{this} already has a role object");
                if (!positioner.Rules.IsComplete) throw new ProtocolErrorException(Id, 5 /* xdg_wm_base.invalid_positioner */, "incomplete positioner");
                if (parent is null) throw new ProtocolErrorException(Id, 3 /* xdg_wm_base.invalid_popup_parent */, "popups without a parent are not supported");
                Popup = Client.Add(new XdgPopup(Client, newId, Version, this, parent, positioner.Rules));
                Compositor.OnPopupCreated(Popup);
                break;
            }
            case 3: // set_window_geometry
            {
                var g = new RectI(args.ReadInt(), args.ReadInt(), args.ReadInt(), args.ReadInt());
                if (g.Width <= 0 || g.Height <= 0) throw Error(5 /* invalid_size */, $"window geometry {g}");
                _pendingGeometry = g;
                break;
            }
            case 4: // ack_configure(serial)
            {
                uint serial = args.ReadUInt();
                int at = _unacked.IndexOf(serial);
                if (at < 0) throw Error(4 /* invalid_serial */, $"ack of configure {serial}, which was not sent or was acked already");
                _unacked.RemoveRange(0, at + 1);
                _acked = true;
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>Sends a configure of the role object followed by xdg_surface.configure.</summary>
    internal void Configure()
    {
        if (RoleObject is not { } role || IsDestroyed) return;
        uint serial = Compositor.NextSerial();
        role.SendConfigure(serial);
        Event(0).UInt(serial).End();
        _unacked.Add(serial);
        if (_unacked.Count > 64) _unacked.RemoveAt(0);
        Configured = true;
    }

    void ISurfaceRole.OnCommit(WlSurface surface)
    {
        if (RoleObject is not { } role)
        {
            if (Toplevel is null && Popup is null) throw Error(1 /* not_constructed */, "commit of an xdg_surface without a role object");
            return; // the role object is gone: the surface shows nothing
        }
        if (_pendingGeometry is { } g)
        {
            _geometry = g;
            _pendingGeometry = null;
        }
        surface.PendingOffset = (0, 0);
        if (!Configured)
        {
            if (surface.Buffer is not null) throw Error(3 /* unconfigured_buffer */, "buffer attached before the initial configure");
            Configure();
            return;
        }
        if (surface.Buffer is null)
        {
            if (IsMapped)
            {
                IsMapped = false;
                Configured = false;
                _acked = false;
                _unacked.Clear();
                role.OnUnmapped();
            }
            role.OnCommitApplied(false);
            return;
        }
        if (!_acked) throw Error(3 /* unconfigured_buffer */, "buffer attached before a configure was acked");
        bool mappedNow = !IsMapped;
        IsMapped = true;
        role.OnCommitApplied(mappedNow);
    }

    void IRoleOwner.OnSurfaceDestroyed()
    {
        if (RoleObject is not null && !Client.IsClosed) throw new ProtocolErrorException(Surface.Id, 0, "wl_surface destroyed before its xdg role object");
    }

    internal override void OnDestroyed()
    {
        if (Surface.Role == this) Surface.Role = null;
    }
}

/// <summary>The states of a toplevel window, as configures carry them.</summary>
public record struct ToplevelStates(bool Maximized, bool Fullscreen, bool Resizing, bool Activated, bool Suspended, bool Tiled);

/// <summary>A window (xdg_toplevel).</summary>
public sealed class XdgToplevel : Resource, IXdgRole
{
    private int _width, _height;
    private ToplevelStates _states;
    private (int W, int H) _bounds;
    private (int W, int H) _pendingMin, _pendingMax;
    private (int Width, int Height, ToplevelStates States, (int, int) Bounds)? _sent;

    internal XdgToplevel(WaylandClient client, uint id, uint version, XdgSurface xdg) : base(client, id, version)
    {
        XdgSurface = xdg;
    }

    public override string Interface => "xdg_toplevel";
    public XdgSurface XdgSurface { get; }
    public WlSurface Surface => XdgSurface.Surface;
    public string Title { get; private set; } = "";
    public string AppId { get; private set; } = "";
    public XdgToplevel? Parent { get; private set; }
    /// <summary>The size limits of the window geometry (0: none).</summary>
    public (int Width, int Height) MinSize { get; private set; }
    public (int Width, int Height) MaxSize { get; private set; }
    public bool IsMapped => XdgSurface.IsMapped;
    /// <summary>The window draws its own frame (client-side decoration): no decoration object asked for server-side.</summary>
    public bool ClientSideDecoration => Decoration is not { Mode: ToplevelDecoration.ServerSide };
    internal ToplevelDecoration? Decoration { get; set; }
    public ToplevelStates States => _states;
    /// <summary>The area popups of this window are kept in, relative to its window geometry (the monitor's work area).</summary>
    public RectI? ConstraintArea { get; set; }
    /// <summary>The embedder's object for the window.</summary>
    public object? Tag { get; set; }

    public event Action<XdgToplevel>? Mapped;
    public event Action<XdgToplevel>? Unmapped;
    /// <summary>A commit was applied or the pixels of a surface of the window changed (raised once per link message).</summary>
    public event Action<XdgToplevel>? Updated;
    public event Action<XdgToplevel>? PropertiesChanged;
    public event Action<XdgToplevel>? MoveRequested;
    /// <summary>An interactive resize: the edges (1 top, 2 bottom, 4 left, 8 right).</summary>
    public event Action<XdgToplevel, uint>? ResizeRequested;
    public event Action<XdgToplevel, bool>? MaximizeRequested;
    public event Action<XdgToplevel, bool>? FullscreenRequested;
    public event Action<XdgToplevel>? MinimizeRequested;
    public event Action<XdgToplevel, int, int>? WindowMenuRequested;
    public event Action<XdgToplevel>? Destroyed;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // set_parent(parent)
            {
                var parent = Client.GetOptional<XdgToplevel>(args.ReadObject());
                for (var p = parent; p is not null; p = p.Parent)
                    if (p == this) throw Error(1 /* invalid_parent */, "a toplevel cannot be its own ancestor");
                Parent = parent;
                Compositor.QueueProperties(this);
                break;
            }
            case 2:
                Title = args.ReadString() ?? "";
                Compositor.QueueProperties(this);
                break;
            case 3:
                AppId = args.ReadString() ?? "";
                Client.AppId ??= AppId.Length > 0 ? AppId : null;
                Compositor.QueueProperties(this);
                break;
            case 4: // show_window_menu(seat, serial, x, y)
            {
                args.ReadObject(); args.ReadUInt();
                int x = args.ReadInt(), y = args.ReadInt();
                Compositor.QueueRequest(() => WindowMenuRequested?.Invoke(this, x, y));
                break;
            }
            case 5: // move(seat, serial)
                args.ReadObject(); args.ReadUInt();
                if (Compositor.Seat.ButtonsDown) Compositor.QueueRequest(() => MoveRequested?.Invoke(this));
                break;
            case 6: // resize(seat, serial, edges)
            {
                args.ReadObject(); args.ReadUInt();
                uint edges = args.ReadUInt();
                if (edges is 3 or 7 or 11 or 12 or 13 or 14 or 15 or > 15) throw Error(0 /* invalid_resize_edge */, $"resize edge {edges}");
                if (edges != 0 && Compositor.Seat.ButtonsDown) Compositor.QueueRequest(() => ResizeRequested?.Invoke(this, edges));
                break;
            }
            case 7: // set_max_size
            {
                int w = args.ReadInt(), h = args.ReadInt();
                if (w < 0 || h < 0) throw Error(2 /* invalid_size */, $"max size {w}x{h}");
                _pendingMax = (w, h);
                break;
            }
            case 8: // set_min_size
            {
                int w = args.ReadInt(), h = args.ReadInt();
                if (w < 0 || h < 0) throw Error(2, $"min size {w}x{h}");
                _pendingMin = (w, h);
                break;
            }
            case 9: RequestState("set_maximized", () => MaximizeRequested?.Invoke(this, true)); break;
            case 10: RequestState("unset_maximized", () => MaximizeRequested?.Invoke(this, false)); break;
            case 11:
                args.ReadObject();
                RequestState("set_fullscreen", () => FullscreenRequested?.Invoke(this, true));
                break;
            case 12: RequestState("unset_fullscreen", () => FullscreenRequested?.Invoke(this, false)); break;
            case 13:
                Compositor.Trace($"{this}: set_minimized");
                Compositor.QueueRequest(() => MinimizeRequested?.Invoke(this));
                break;
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>A state request is answered with a configure, changed or not.</summary>
    private void RequestState(string request, Action raise)
    {
        Compositor.Trace($"{this}: {request}");
        Compositor.QueueRequest(raise);
        Compositor.QueueConfigure(XdgSurface, force: true);
    }

    // ---- The embedder's side ----

    /// <summary>Asks the app for a window geometry size (0 × 0: the app decides).</summary>
    public void Configure(int width, int height)
    {
        _width = Math.Max(0, width);
        _height = Math.Max(0, height);
        RequestConfigure();
    }

    public void SetStates(ToplevelStates states)
    {
        _states = states;
        RequestConfigure();
    }

    /// <summary>The size a window can be at most (the work area): configure_bounds.</summary>
    public void SetBounds(int width, int height)
    {
        _bounds = (width, height);
        RequestConfigure();
    }

    /// <summary>Asks the app to close the window (xdg_toplevel.close).</summary>
    public void Close()
    {
        if (IsDestroyed || Client.IsClosed) return;
        using (Compositor.Batch())
            Event(1).End();
    }

    private void RequestConfigure()
    {
        if (IsDestroyed || Client.IsClosed) return;
        using (Compositor.Batch())
            Compositor.QueueConfigure(XdgSurface);
    }

    /// <summary>Whether a configure would say something new.</summary>
    internal bool ConfigureNeeded => _sent is not { } s || s.Width != _width || s.Height != _height || s.States != _states || s.Bounds != _bounds;

    void IXdgRole.SendConfigure(uint serial)
    {
        if (!XdgSurface.Configured && Version >= 5)
            Event(3).Array([2u /* maximize */, 3u /* fullscreen */, 4u /* minimize */]).End(); // wm_capabilities
        if (Version >= 4 && _bounds.W > 0 && _bounds.H > 0) Event(2).Int(_bounds.W).Int(_bounds.H).End();
        Span<uint> states = stackalloc uint[9];
        int n = 0;
        if (_states.Maximized) states[n++] = 1;
        if (_states.Fullscreen) states[n++] = 2;
        if (_states.Resizing) states[n++] = 3;
        if (_states.Activated) states[n++] = 4;
        bool tiled = _states.Tiled || (ClientSideDecoration && !_states.Maximized && !_states.Fullscreen);
        if (tiled && Version >= 2)
        {
            states[n++] = 5; states[n++] = 6; states[n++] = 7; states[n++] = 8;
        }
        if (_states.Suspended && Version >= 6) states[n++] = 9;
        Event(0).Int(_width).Int(_height).Array(states[..n]).End();
        Decoration?.SendMode();
        _sent = (_width, _height, _states, _bounds);
    }

    void IXdgRole.OnCommitApplied(bool mappedNow)
    {
        if (_pendingMin != MinSize || _pendingMax != MaxSize)
        {
            if (_pendingMax.W > 0 && _pendingMin.W > _pendingMax.W || _pendingMax.H > 0 && _pendingMin.H > _pendingMax.H)
                throw Error(2 /* invalid_size */, "min size larger than max size");
            MinSize = _pendingMin;
            MaxSize = _pendingMax;
            Compositor.QueueProperties(this);
        }
        if (mappedNow) Compositor.QueueNotice(() => Mapped?.Invoke(this));
        if (XdgSurface.IsMapped) Compositor.QueueUpdate(this);
    }

    void IXdgRole.OnUnmapped()
    {
        _sent = null;
        Compositor.QueueNotice(() => Unmapped?.Invoke(this));
    }

    internal void RaiseUpdated() => Updated?.Invoke(this);
    internal void RaisePropertiesChanged() => PropertiesChanged?.Invoke(this);

    internal override void OnDestroyed()
    {
        bool wasMapped = XdgSurface.IsMapped;
        Decoration?.OnToplevelDestroyed();
        Compositor.OnToplevelDestroyed(this);
        if (wasMapped) Unmapped?.Invoke(this);
        Destroyed?.Invoke(this);
    }

    public override string ToString() => $"xdg_toplevel@{Id} ({Client.ConnectionId}{(AppId.Length > 0 ? " " + AppId : "")})";
}

/// <summary>A popup (xdg_popup): a menu or tooltip placed relative to its parent.</summary>
public sealed class XdgPopup : Resource, IXdgRole
{
    private PositionerRules _rules;
    private uint? _repositionToken;

    internal XdgPopup(WaylandClient client, uint id, uint version, XdgSurface xdg, XdgSurface parent, PositionerRules rules) : base(client, id, version)
    {
        XdgSurface = xdg;
        Parent = parent;
        _rules = rules;
        Geometry = rules.Place(null);
    }

    public override string Interface => "xdg_popup";
    public XdgSurface XdgSurface { get; }
    public WlSurface Surface => XdgSurface.Surface;
    /// <summary>The surface the popup is placed relative to (a toplevel's or another popup's).</summary>
    public XdgSurface Parent { get; }
    /// <summary>The configured place: relative to the parent's window geometry, logical px.</summary>
    public RectI Geometry { get; private set; }
    public bool IsMapped => XdgSurface.IsMapped;
    /// <summary>The popup asked for an explicit grab (a menu).</summary>
    public bool Grabbing { get; private set; }
    public object? Tag { get; set; }

    /// <summary>The toplevel at the root of the popup's parent chain, if any.</summary>
    public XdgToplevel? RootToplevel
    {
        get
        {
            var s = Parent;
            while (s.Popup is { } p) s = p.Parent;
            return s.Toplevel;
        }
    }

    /// <summary>The popup's place relative to the root toplevel's window geometry.</summary>
    public (int X, int Y) PositionInRoot
    {
        get
        {
            int x = Geometry.X, y = Geometry.Y;
            for (var s = Parent; s.Popup is { } p; s = p.Parent)
            {
                x += p.Geometry.X;
                y += p.Geometry.Y;
            }
            return (x, y);
        }
    }

    public event Action<XdgPopup>? Mapped;
    public event Action<XdgPopup>? Unmapped;
    public event Action<XdgPopup>? Updated;
    /// <summary>The popup's place changed (a reposition, or a configure).</summary>
    public event Action<XdgPopup>? Moved;
    public event Action<XdgPopup>? Destroyed;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // grab(seat, serial)
                args.ReadObject(); args.ReadUInt();
                if (XdgSurface.IsMapped) throw Error(0 /* invalid_grab */, "grab after the popup was mapped");
                Grabbing = true;
                Compositor.Popups.Grab(this);
                break;
            case 2: // reposition(positioner, token)
            {
                var positioner = Client.Get<XdgPositioner>(args.ReadObject());
                uint token = args.ReadUInt();
                if (!positioner.Rules.IsComplete) throw new ProtocolErrorException(Id, 5, "incomplete positioner");
                _rules = positioner.Rules;
                _repositionToken = token;
                if (XdgSurface.Configured) Compositor.QueueConfigure(XdgSurface);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>Places the popup again (the parent window moved, or the constraint area changed).</summary>
    public void Reposition()
    {
        if (IsDestroyed || Client.IsClosed || !XdgSurface.Configured || !_rules.Reactive) return;
        using (Compositor.Batch())
            Compositor.QueueConfigure(XdgSurface);
    }

    /// <summary>Dismisses the popup (popup_done): the app destroys it.</summary>
    public void Dismiss()
    {
        if (IsDestroyed || Client.IsClosed) return;
        using (Compositor.Batch())
            Event(1).End();
    }

    void IXdgRole.SendConfigure(uint serial)
    {
        var root = RootToplevel;
        RectI? bounds = null;
        if (root?.ConstraintArea is { } area)
        {
            // The constraint area in the parent's window geometry coordinates
            var (px, py) = Parent.Popup?.PositionInRoot ?? (0, 0);
            bounds = area.Offset(-px, -py);
        }
        var g = _rules.Place(bounds);
        bool moved = g != Geometry;
        Geometry = g;
        if (_repositionToken is { } token && Version >= 3) Event(2).UInt(token).End();
        _repositionToken = null;
        Event(0).Int(g.X).Int(g.Y).Int(g.Width).Int(g.Height).End();
        if (moved && XdgSurface.IsMapped) Compositor.QueueNotice(() => Moved?.Invoke(this));
    }

    void IXdgRole.OnCommitApplied(bool mappedNow)
    {
        if (mappedNow) Compositor.QueueNotice(() => Mapped?.Invoke(this));
        if (XdgSurface.IsMapped) Compositor.QueueUpdate(this);
    }

    void IXdgRole.OnUnmapped() => Compositor.QueueNotice(() => Unmapped?.Invoke(this));

    internal void RaiseUpdated() => Updated?.Invoke(this);

    internal override void OnDestroyed()
    {
        bool wasMapped = XdgSurface.IsMapped;
        Compositor.Popups.OnDestroyed(this);
        Compositor.OnPopupDestroyed(this);
        if (wasMapped) Unmapped?.Invoke(this);
        Destroyed?.Invoke(this);
    }
}

/// <summary>The chain of popups that hold an explicit grab (open menus), topmost last.</summary>
internal sealed class PopupGrabs(WaylandCompositor compositor)
{
    private readonly List<XdgPopup> _stack = [];

    public XdgPopup? Top => _stack.Count > 0 ? _stack[^1] : null;
    public IReadOnlyList<XdgPopup> Stack => _stack;

    public void Grab(XdgPopup popup)
    {
        // A grab of another app's popup, or of a popup off the chain, closes the chain first
        if (Top is { } top && (top.Client != popup.Client || popup.Parent.Popup is { } p && !_stack.Contains(p) || popup.Parent.Popup is null))
            DismissAll();
        _stack.Add(popup);
        compositor.Seat.SetKeyboardFocus(popup.Surface);
    }

    /// <summary>A click outside the chain's app: every popup of the chain is dismissed, topmost first.</summary>
    public void DismissAll()
    {
        for (int i = _stack.Count - 1; i >= 0; i--)
            if (i < _stack.Count) _stack[i].Dismiss();
    }

    /// <summary>Whether a click on <paramref name="surface"/> keeps the grab (it is of the grabbing app).</summary>
    public bool Keeps(WlSurface? surface) => Top is { } top && surface is not null && surface.Client == top.Client;

    public void OnDestroyed(XdgPopup popup)
    {
        int at = _stack.IndexOf(popup);
        if (at < 0) return;
        // The popups above it go too (the app must destroy them first; dismiss them if it did not)
        for (int i = _stack.Count - 1; i > at; i--) _stack[i].Dismiss();
        _stack.RemoveRange(at, _stack.Count - at);
        // The keyboard goes back to the next popup down, or the window
        var next = Top?.Surface ?? popup.RootToplevel?.Surface;
        if (compositor.Seat.KeyboardFocus == popup.Surface || compositor.Seat.KeyboardFocus is null) compositor.Seat.SetKeyboardFocus(next);
    }
}
