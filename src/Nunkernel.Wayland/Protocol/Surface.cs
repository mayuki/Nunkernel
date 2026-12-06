using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

/// <summary>What a surface is for: a window (xdg_surface), a sub-surface, a cursor.</summary>
public interface ISurfaceRole
{
    /// <summary>The surface's state was applied (after its children's).</summary>
    void OnCommit(WlSurface surface);
}

/// <summary>A surface's pixels as the host keeps them: BGRA rows (stride = width × 4), premultiplied alpha.</summary>
public sealed class SurfaceContent(int width, int height, bool opaque)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride => Width * 4;
    /// <summary>XRGB8888: the alpha bytes are undefined and the surface is opaque.</summary>
    public bool Opaque { get; internal set; } = opaque;
    public byte[] Pixels { get; } = new byte[width * height * 4];
    /// <summary>Counts updates of the pixels.</summary>
    public int Version { get; internal set; }

    private RectI _damage = new(0, 0, width, height);

    internal void AddDamage(RectI r)
    {
        if (r.IsEmpty) return;
        if (_damage.IsEmpty)
        {
            _damage = r;
            return;
        }
        int x = Math.Min(_damage.X, r.X), y = Math.Min(_damage.Y, r.Y);
        _damage = new RectI(x, y, Math.Max(_damage.Right, r.Right) - x, Math.Max(_damage.Bottom, r.Bottom) - y);
    }

    /// <summary>The bounding box of the pixels updated since the last call (the whole content at first).</summary>
    public RectI TakeDamage()
    {
        var d = _damage;
        _damage = default;
        return d;
    }
}

/// <summary>A surface (wl_surface): a rectangle of pixels with double-buffered state.</summary>
public sealed class WlSurface : Resource
{
    private sealed class State
    {
        public bool Attached;
        public WlBuffer? Buffer;
        public int Dx, Dy;
        public int? Scale;
        public int? Transform;
        public bool OpaqueSet, InputSet;
        public Region? Opaque, Input;
        public readonly List<WlCallback> Frames = [];
        public bool ViewportSet;
        public (double X, double Y, double W, double H)? Source;
        public (int W, int H)? Destination;

        /// <summary>Folds a later state into this one (a synchronized sub-surface's commits pile up until its parent's).</summary>
        public void Absorb(State later)
        {
            if (later.Attached)
            {
                Attached = true;
                Buffer = later.Buffer;
                Dx += later.Dx;
                Dy += later.Dy;
            }
            Scale = later.Scale ?? Scale;
            Transform = later.Transform ?? Transform;
            if (later.OpaqueSet) (OpaqueSet, Opaque) = (true, later.Opaque);
            if (later.InputSet) (InputSet, Input) = (true, later.Input);
            Frames.AddRange(later.Frames);
            if (later.ViewportSet) (ViewportSet, Source, Destination) = (true, later.Source, later.Destination);
        }
    }

    private State _pending = new();
    private State? _cached;
    // The z-order of this surface (null) and its sub-surfaces, bottom first
    private readonly List<WlSubsurface?> _stack = [null];
    private readonly HashSet<WlOutput> _entered = [];
    private int _preferredBufferScale;
    private double _preferredScale;

    internal WlSurface(WaylandClient client, uint id, uint version) : base(client, id, version) { }

    public override string Interface => "wl_surface";

    /// <summary>The attached buffer of the current state, null when there is none (the surface is unmapped).</summary>
    public WlBuffer? Buffer { get; private set; }
    public int BufferScale { get; private set; } = 1;
    public int BufferTransform { get; private set; }
    /// <summary>Where input goes; null: the whole surface.</summary>
    public Region? InputRegion { get; private set; }
    public Region? OpaqueRegion { get; private set; }
    /// <summary>The viewport's source rectangle in surface coordinates before scaling (wp_viewporter), or null.</summary>
    public (double X, double Y, double W, double H)? ViewportSource { get; private set; }
    /// <summary>The viewport's destination size (the surface's size), or null.</summary>
    public (int W, int H)? ViewportDestination { get; private set; }
    /// <summary>The size in surface-local (logical) coordinates; 0 × 0 without a buffer.</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>The offset of the last attach (or wl_surface.offset) the role has not taken yet.</summary>
    public (int X, int Y) PendingOffset { get; internal set; }
    /// <summary>The pixels, once the relay sent some.</summary>
    public SurfaceContent? Content { get; internal set; }
    public ISurfaceRole? Role { get; internal set; }
    internal WpViewport? Viewport { get; set; }
    internal WpFractionalScale? FractionalScale { get; set; }
    internal List<WlCallback> FrameCallbacks { get; } = [];
    /// <summary>When the surface started waiting for the frame clock (a Stopwatch timestamp).</summary>
    internal long FrameRequestedAt { get; set; }
    public bool HasCommitted { get; private set; }

    /// <summary>Whether the surface shows something: it has a buffer and pixels.</summary>
    public bool HasContent => Buffer is not null && Content is not null;

    /// <summary>The surface at the top of its sub-surface tree.</summary>
    public WlSurface Root
    {
        get
        {
            var s = this;
            while (s.Role is WlSubsurface { Parent: { } p }) s = p;
            return s;
        }
    }

    /// <summary>This surface and its sub-surfaces, bottom first (null stands for this surface).</summary>
    public IReadOnlyList<WlSubsurface?> Stack => _stack;

    internal bool IsDescendantOf(WlSurface ancestor)
    {
        for (var s = this; s.Role is WlSubsurface { Parent: { } p }; s = p)
            if (p == ancestor) return true;
        return false;
    }

    internal void OnCreated()
    {
        if (Version >= 6 && Compositor.DefaultScale is var scale)
            SendPreferredScale(scale, force: true);
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // attach(buffer, x, y)
            {
                var buffer = Client.GetOptional<WlBuffer>(args.ReadObject());
                int x = args.ReadInt(), y = args.ReadInt();
                if (Version >= 5 && (x != 0 || y != 0)) throw Error(3 /* invalid_offset */, "attach with an offset: use wl_surface.offset");
                _pending.Attached = true;
                _pending.Buffer = buffer;
                _pending.Dx += x;
                _pending.Dy += y;
                break;
            }
            case 2: // damage
            case 9: // damage_buffer
                args.ReadInt(); args.ReadInt(); args.ReadInt(); args.ReadInt();
                break; // the relay sends the damage with the pixels
            case 3: // frame(callback)
                _pending.Frames.Add(Client.Add(new WlCallback(Client, args.ReadNewId())));
                break;
            case 4: // set_opaque_region(region)
                _pending.OpaqueSet = true;
                _pending.Opaque = Client.GetOptional<WlRegion>(args.ReadObject())?.Region.Clone();
                break;
            case 5: // set_input_region(region)
                _pending.InputSet = true;
                _pending.Input = Client.GetOptional<WlRegion>(args.ReadObject())?.Region.Clone();
                break;
            case 6: Commit(); break;
            case 7: // set_buffer_transform
            {
                int t = args.ReadInt();
                if (t is < 0 or > 7) throw Error(1 /* invalid_transform */, $"buffer transform {t}");
                _pending.Transform = t;
                break;
            }
            case 8: // set_buffer_scale
            {
                int s = args.ReadInt();
                if (s < 1) throw Error(0 /* invalid_scale */, $"buffer scale {s}");
                _pending.Scale = s;
                break;
            }
            case 10: // offset(x, y)
                _pending.Dx += args.ReadInt();
                _pending.Dy += args.ReadInt();
                break;
            default: throw BadOpcode(opcode);
        }
    }

    private void Commit()
    {
        var state = _pending;
        _pending = new State();
        if (Role is WlSubsurface { EffectivelySync: true })
        {
            if (_cached is null) _cached = state;
            else _cached.Absorb(state);
            return;
        }
        if (_cached is not null)
        {
            _cached.Absorb(state);
            state = _cached;
            _cached = null;
        }
        Apply(state);
    }

    /// <summary>A synchronized sub-surface's parent committed (or it became desynchronized): apply its cached state.</summary>
    internal void ApplyCached()
    {
        if (_cached is null)
        {
            ApplyChildren();
            return;
        }
        var state = _cached;
        _cached = null;
        Apply(state);
    }

    private void Apply(State s)
    {
        HasCommitted = true;
        if (s.Attached)
        {
            Buffer = s.Buffer;
            PendingOffset = (PendingOffset.X + s.Dx, PendingOffset.Y + s.Dy);
            if (Buffer is null) Content = null;
        }
        if (s.Scale is { } scale) BufferScale = scale;
        if (s.Transform is { } transform) BufferTransform = transform;
        if (s.OpaqueSet) OpaqueRegion = s.Opaque;
        if (s.InputSet) InputRegion = s.Input;
        if (s.ViewportSet) (ViewportSource, ViewportDestination) = (s.Source, s.Destination);
        if (s.Frames.Count > 0)
        {
            FrameCallbacks.AddRange(s.Frames);
            Compositor.ScheduleFrame(this);
        }
        UpdateSize();
        ApplyChildren();
        Role?.OnCommit(this);
        Compositor.OnSurfaceCommitted(this);
    }

    private void ApplyChildren()
    {
        foreach (var child in _stack)
        {
            if (child is null) continue;
            child.ApplyPosition();
            child.Surface.ApplyCached();
        }
    }

    private void UpdateSize()
    {
        if (Buffer is null)
        {
            Width = Height = 0;
            return;
        }
        int bw = Buffer.Width, bh = Buffer.Height;
        if ((BufferTransform & 1) == 1) (bw, bh) = (bh, bw);
        if (ViewportDestination is { } d) (Width, Height) = d;
        else if (ViewportSource is { } src) (Width, Height) = ((int)Math.Ceiling(src.W), (int)Math.Ceiling(src.H));
        else (Width, Height) = (bw / BufferScale, bh / BufferScale);
    }

    // ---- Viewport state (wp_viewport writes the pending state) ----

    internal void SetPendingViewport((double X, double Y, double W, double H)? source, (int W, int H)? destination)
    {
        _pending.ViewportSet = true;
        _pending.Source = source;
        _pending.Destination = destination;
    }

    internal ((double X, double Y, double W, double H)? Source, (int W, int H)? Destination) PendingViewport
        => _pending.ViewportSet ? (_pending.Source, _pending.Destination) : (ViewportSource, ViewportDestination);

    // ---- Sub-surfaces ----

    internal void AddChild(WlSubsurface child)
    {
        _stack.Add(child); // new sub-surfaces start at the top
        NotifyTreeChanged();
    }

    internal void RemoveChild(WlSubsurface child)
    {
        if (_stack.Remove(child)) NotifyTreeChanged();
    }

    internal void PlaceChild(WlSubsurface child, WlSurface sibling, bool above)
    {
        _stack.Remove(child);
        int at = sibling == this ? _stack.IndexOf(null) : _stack.IndexOf(sibling.Role as WlSubsurface);
        if (at < 0) at = _stack.Count - 1;
        _stack.Insert(above ? at + 1 : at, child);
        NotifyTreeChanged();
    }

    internal void NotifyTreeChanged() => Compositor.OnSurfaceTreeChanged(this);

    // ---- Outputs and scale ----

    /// <summary>Sends wl_surface.enter for the client's outputs the surface has not entered yet.</summary>
    internal void EnterOutputs()
    {
        foreach (var output in Client.Outputs)
            if (_entered.Add(output)) Event(0).Object(output.Id).End();
    }

    internal void ForgetOutput(WlOutput output) => _entered.Remove(output);

    /// <summary>The scale the surface is shown at (a window's DPI scale): its preferred buffer scale and fractional scale.</summary>
    public void SetPreferredScale(double scale) => SendPreferredScale(scale, force: false);

    private void SendPreferredScale(double scale, bool force)
    {
        if (IsDestroyed || Client.IsClosed) return;
        if (Client.ScaleOverride > 0) scale = Client.ScaleOverride;
        if (!force && scale == _preferredScale) return;
        _preferredScale = scale;
        int integer = Math.Max(1, (int)Math.Ceiling(scale - 0.01));
        if (Version >= 6 && integer != _preferredBufferScale)
        {
            _preferredBufferScale = integer;
            Event(2).Int(integer).End();
        }
        FractionalScale?.SendPreferred(scale);
    }

    internal double PreferredScale => _preferredScale > 0 ? _preferredScale : Compositor.DefaultScale;

    internal override void OnDestroyed()
    {
        foreach (var cb in FrameCallbacks) if (!cb.IsDestroyed) Client.Destroy(cb);
        FrameCallbacks.Clear();
        foreach (var cb in _pending.Frames) if (!cb.IsDestroyed) Client.Destroy(cb);
        if (_cached is not null) foreach (var cb in _cached.Frames) if (!cb.IsDestroyed) Client.Destroy(cb);
        foreach (var child in _stack.ToArray()) child?.Detach();
        if (Role is WlSubsurface sub) sub.Detach();
        if (Role is IRoleOwner owner) owner.OnSurfaceDestroyed();
        Compositor.OnSurfaceDestroyed(this);
    }
}

/// <summary>A role whose object outlives a destroyed surface (and must be told).</summary>
internal interface IRoleOwner
{
    void OnSurfaceDestroyed();
}
