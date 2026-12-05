using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland;

/// <summary>A protocol error a client caused: the compositor sends wl_display.error and drops the client.</summary>
public sealed class ProtocolErrorException(uint objectId, uint code, string message) : Exception(message)
{
    public uint ObjectId { get; } = objectId;
    public uint Code { get; } = code;
}

/// <summary>An object of a client (the server side of a Wayland object).</summary>
public abstract class Resource
{
    private protected Resource(WaylandClient client, uint id, uint version)
    {
        Client = client;
        Id = id;
        Version = version;
    }

    public WaylandClient Client { get; }
    public uint Id { get; }
    public uint Version { get; }
    public abstract string Interface { get; }
    public bool IsDestroyed { get; internal set; }

    internal WaylandCompositor Compositor => Client.Compositor;

    /// <summary>Handles a request.</summary>
    internal abstract void Dispatch(ushort opcode, ref WireReader args);

    /// <summary>The object went away (a destructor request, or its client disconnected): drop references to it.</summary>
    internal virtual void OnDestroyed() { }

    /// <summary>Starts an event to this object; end it with <see cref="WireWriter.End"/>.</summary>
    private protected WireWriter Event(int opcode) => Client.Events.Begin(Id, opcode);

    /// <summary>Destroys this object as a destructor request does (and frees its id with wl_display.delete_id).</summary>
    private protected void DestroySelf() => Client.Destroy(this);

    private protected ProtocolErrorException Error(uint code, string message) => new(Id, code, message);

    private protected ProtocolErrorException BadOpcode(ushort opcode) => new(Id, 1 /* wl_display.invalid_method */, $"{Interface}: unknown request {opcode}");

    public override string ToString() => $"{Interface}@{Id}";
}
