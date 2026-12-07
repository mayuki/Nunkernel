using Nunkernel.Wayland.Protocol;
using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland;

/// <summary>One Wayland app connected through the relay (a connection of the link).</summary>
public sealed class WaylandClient
{
    /// <summary>The first id of objects the compositor allocates (wl_data_offer, a dmabuf's wl_buffer made by create).</summary>
    public const uint ServerIdBase = 0xff000000;

    private readonly Dictionary<uint, Resource> _objects = [];
    private uint _nextServerId = ServerIdBase;

    internal WaylandClient(WaylandCompositor compositor, uint connectionId)
    {
        Compositor = compositor;
        ConnectionId = connectionId;
        Display = new WlDisplay(this);
        _objects[1] = Display;
    }

    public WaylandCompositor Compositor { get; }

    /// <summary>The relay's connection id (never 0).</summary>
    public uint ConnectionId { get; }

    /// <summary>Events written for this client since the last flush.</summary>
    internal WireWriter Events { get; } = new();

    internal WlDisplay Display { get; }

    /// <summary>The output scale this client is shown at regardless of the window's (CONN_SCALE), or 0.</summary>
    public int ScaleOverride { get; internal set; }

    public bool IsClosed { get; internal set; }

    // The client's objects the compositor talks to without being asked
    internal List<WlPointer> Pointers { get; } = [];
    internal List<WlKeyboard> Keyboards { get; } = [];
    internal List<WlOutput> Outputs { get; } = [];
    internal List<WlDataDevice> DataDevices { get; } = [];

    /// <summary>The process behind the client, as far as the compositor can tell (the app id of its first toplevel).</summary>
    public string? AppId { get; internal set; }

    public int ObjectCount => _objects.Count;

    internal T Add<T>(T resource) where T : Resource
    {
        uint id = resource.Id;
        if (id == 0 || (id >= ServerIdBase && resource is not (WlDataOffer or WlBuffer { IsDmabuf: true })))
            throw new ProtocolErrorException(1, 0, $"invalid new id {id}");
        if (!_objects.TryAdd(id, resource))
            throw new ProtocolErrorException(1, 0, $"new id {id} is already in use");
        return resource;
    }

    internal uint AllocateServerId() => _nextServerId++;

    internal Resource? Find(uint id) => _objects.GetValueOrDefault(id);

    /// <summary>The object <paramref name="id"/> of type <typeparamref name="T"/>; a protocol error otherwise.</summary>
    internal T Get<T>(uint id) where T : Resource
    {
        if (_objects.TryGetValue(id, out var r) && r is T t) return t;
        throw new ProtocolErrorException(1, 0, id == 0 ? $"null object where a {typeof(T).Name} is required" : $"object {id} is not a {typeof(T).Name}");
    }

    /// <summary>Like <see cref="Get{T}"/>, but 0 is null.</summary>
    internal T? GetOptional<T>(uint id) where T : Resource => id == 0 ? null : Get<T>(id);

    /// <summary>Removes an object as its destructor does and frees a client-allocated id with wl_display.delete_id.</summary>
    internal void Destroy(Resource resource)
    {
        if (resource.IsDestroyed) return;
        resource.IsDestroyed = true;
        if (_objects.TryGetValue(resource.Id, out var r) && r == resource) _objects.Remove(resource.Id);
        resource.OnDestroyed();
        if (resource.Id < ServerIdBase && !IsClosed) Display.DeleteId(resource.Id);
    }

    /// <summary>Dispatches the requests of a WIRE frame (whole messages).</summary>
    internal void Dispatch(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty && !IsClosed)
        {
            var header = WireHeader.Read(bytes);
            if (header.Size > bytes.Length) throw new WireException("truncated message");
            var body = bytes.Slice(WireHeader.Length, header.Size - WireHeader.Length);
            bytes = bytes[header.Size..];
            if (!_objects.TryGetValue(header.ObjectId, out var target))
            {
                // A request racing the destruction of a server-destroyed object (a callback, an offer): ignored
                Compositor.Trace($"conn {ConnectionId}: request {header.Opcode} to unknown object {header.ObjectId}");
                continue;
            }
            var reader = new WireReader(body);
            try
            {
                target.Dispatch(header.Opcode, ref reader);
            }
            catch (WireException ex)
            {
                throw new ProtocolErrorException(target.Id, 1, $"{target}: {ex.Message}");
            }
        }
    }

    /// <summary>The client disconnected: every object goes, without delete_id.</summary>
    internal void Disconnect()
    {
        IsClosed = true;
        foreach (var r in _objects.Values.ToArray())
        {
            if (r.IsDestroyed) continue;
            r.IsDestroyed = true;
            try { r.OnDestroyed(); } catch (Exception ex) { Compositor.Log($"conn {ConnectionId}: destroying {r}: {ex.Message}"); }
        }
        _objects.Clear();
        Events.Clear();
    }

    public override string ToString() => $"client {ConnectionId}" + (AppId is null ? "" : $" ({AppId})");
}
