using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

/// <summary>
/// A global the registry advertises; one with <paramref name="Offered"/> only while that holds (what the link's
/// relay can do, known before its first app connects).
/// </summary>
internal sealed record Global(uint Name, string Interface, uint Version, Func<WaylandClient, uint, uint, Resource> Bind, Func<bool>? Offered = null);

internal sealed class WlDisplay(WaylandClient client) : Resource(client, 1, 1)
{
    public override string Interface => "wl_display";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // sync(callback)
            {
                var cb = Client.Add(new WlCallback(Client, args.ReadNewId()));
                cb.Done(Compositor.NextSerial());
                break;
            }
            case 1: // get_registry(registry)
            {
                var registry = Client.Add(new WlRegistry(Client, args.ReadNewId()));
                registry.Announce();
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }

    public void Error(uint objectId, uint code, string message)
    {
        Event(0).Object(objectId).UInt(code).String(message).End();
    }

    public void DeleteId(uint id) => Event(1).UInt(id).End();
}

internal sealed class WlRegistry(WaylandClient client, uint id) : Resource(client, id, 1)
{
    public override string Interface => "wl_registry";

    public void Announce()
    {
        foreach (var g in Compositor.Globals) Event(0).UInt(g.Name).String(g.Interface).UInt(g.Version).End();
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        uint name = args.ReadUInt();
        string iface = args.ReadNonNullString();
        uint version = args.ReadUInt();
        uint newId = args.ReadNewId();
        var global = Compositor.Globals.FirstOrDefault(g => g.Name == name)
            ?? throw new ProtocolErrorException(Id, 0, $"bind of unknown global {name}");
        if (global.Interface != iface)
            throw new ProtocolErrorException(Id, 0, $"bind of global {name} ({global.Interface}) as {iface}");
        if (version == 0 || version > global.Version)
            throw new ProtocolErrorException(Id, 0, $"bind of {iface} version {version} (the compositor has {global.Version})");
        var resource = global.Bind(Client, newId, version);
        Client.Add(resource);
        if (resource is IBound bound) bound.OnBound();
    }
}

/// <summary>An object that sends events as soon as it is bound (after it is in the client's object map).</summary>
internal interface IBound
{
    void OnBound();
}

internal sealed class WlCallback(WaylandClient client, uint id) : Resource(client, id, 1)
{
    public override string Interface => "wl_callback";

    internal override void Dispatch(ushort opcode, ref WireReader args) => throw BadOpcode(opcode);

    /// <summary>Sends done and destroys the callback.</summary>
    public void Done(uint data)
    {
        if (IsDestroyed) return;
        Event(0).UInt(data).End();
        DestroySelf();
    }
}

internal sealed class WlCompositor(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_compositor";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // create_surface(id)
            {
                var surface = Client.Add(new WlSurface(Client, args.ReadNewId(), Version));
                surface.OnCreated();
                break;
            }
            case 1: // create_region(id)
                Client.Add(new WlRegion(Client, args.ReadNewId()));
                break;
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WlRegion(WaylandClient client, uint id) : Resource(client, id, 1)
{
    public override string Interface => "wl_region";

    public Region Region { get; } = new();

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: Region.Add(new RectI(args.ReadInt(), args.ReadInt(), args.ReadInt(), args.ReadInt())); break;
            case 2: Region.Subtract(new RectI(args.ReadInt(), args.ReadInt(), args.ReadInt(), args.ReadInt())); break;
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WlSubcompositor(WaylandClient client, uint id) : Resource(client, id, 1)
{
    public override string Interface => "wl_subcompositor";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // get_subsurface(id, surface, parent)
            {
                uint newId = args.ReadNewId();
                var surface = Client.Get<WlSurface>(args.ReadObject());
                var parent = Client.Get<WlSurface>(args.ReadObject());
                if (surface.Role is not null) throw Error(0 /* bad_surface */, $"{surface} already has a role");
                if (surface == parent || parent.IsDescendantOf(surface)) throw Error(1 /* bad_parent */, $"{parent} cannot be the parent of {surface}");
                var sub = Client.Add(new WlSubsurface(Client, newId, surface, parent));
                surface.Role = sub;
                parent.AddChild(sub);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>A sub-surface: a surface placed relative to its parent, drawn with it.</summary>
public sealed class WlSubsurface : Resource, ISurfaceRole
{
    private (int X, int Y)? _pendingPosition;

    internal WlSubsurface(WaylandClient client, uint id, WlSurface surface, WlSurface parent) : base(client, id, 1)
    {
        Surface = surface;
        Parent = parent;
    }

    public override string Interface => "wl_subsurface";

    public WlSurface Surface { get; }
    public WlSurface? Parent { get; private set; }

    /// <summary>The position relative to the parent's origin (surface-local coordinates).</summary>
    public int X { get; private set; }
    public int Y { get; private set; }

    /// <summary>Synchronized mode: the surface's commits apply with its parent's.</summary>
    public bool Sync { get; private set; } = true;

    /// <summary>Whether its commits wait for the parent's: it or an ancestor sub-surface is synchronized.</summary>
    public bool EffectivelySync => Sync || Parent?.Role is WlSubsurface { EffectivelySync: true };

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: _pendingPosition = (args.ReadInt(), args.ReadInt()); break;
            case 2: // place_above(sibling)
            case 3: // place_below(sibling)
            {
                var sibling = Client.Get<WlSurface>(args.ReadObject());
                if (Parent is null) break;
                if (sibling != Parent && (sibling.Role as WlSubsurface)?.Parent != Parent)
                    throw Error(0 /* bad_surface */, $"{sibling} is not a sibling of {Surface}");
                Parent.PlaceChild(this, sibling, above: opcode == 2);
                break;
            }
            case 4: Sync = true; break;
            case 5:
                Sync = false;
                if (!EffectivelySync) Surface.ApplyCached();
                break;
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>The parent's commit applies the pending position.</summary>
    internal void ApplyPosition()
    {
        if (_pendingPosition is { } p)
        {
            (X, Y) = p;
            _pendingPosition = null;
        }
    }

    internal void Detach()
    {
        Parent?.RemoveChild(this);
        Parent = null;
    }

    internal override void OnDestroyed()
    {
        Detach();
        if (Surface.Role == this) Surface.Role = null;
        Surface.NotifyTreeChanged();
    }

    void ISurfaceRole.OnCommit(WlSurface surface) { }
}
