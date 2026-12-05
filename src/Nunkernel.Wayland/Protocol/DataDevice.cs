using System.Buffers.Binary;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

internal sealed class WlDataDeviceManager(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_data_device_manager";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: Client.Add(new WlDataSource(Client, args.ReadNewId(), Version)); break;
            case 1: // get_data_device(id, seat)
            {
                uint newId = args.ReadNewId();
                args.ReadObject();
                var device = Client.Add(new WlDataDevice(Client, newId, Version));
                Client.DataDevices.Add(device);
                Compositor.DataDevices.OnDeviceCreated(device);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WlDataSource(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_data_source";

    public List<string> MimeTypes { get; } = [];

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0:
            {
                string mime = args.ReadNonNullString();
                if (!MimeTypes.Contains(mime)) MimeTypes.Add(mime);
                break;
            }
            case 1: DestroySelf(); break;
            case 2: args.ReadUInt(); break; // set_actions (v3): drag and drop only
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>send(mime, fd) for a receive the relay parked under <paramref name="token"/>.</summary>
    public void Send(string mime, uint token)
    {
        var wire = Event(1).String(mime).End();
        Span<byte> aux = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(aux, token);
        Compositor.SendFdMessage(Client, FdKind.Pipe, wire, aux);
    }

    public void Cancelled()
    {
        if (!IsDestroyed) Event(2).End();
    }

    internal override void OnDestroyed() => Compositor.DataDevices.OnSourceDestroyed(this);
}

internal sealed class WlDataDevice(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_data_device";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // start_drag(source, origin, icon, serial): drags between apps are not supported
            {
                var source = Client.GetOptional<WlDataSource>(args.ReadObject());
                args.ReadObject(); args.ReadObject(); args.ReadUInt();
                source?.Cancelled();
                break;
            }
            case 1: // set_selection(source, serial)
            {
                var source = Client.GetOptional<WlDataSource>(args.ReadObject());
                args.ReadUInt();
                Compositor.DataDevices.SetSelection(Client, source);
                break;
            }
            case 2: DestroySelf(); break; // release (v2)
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>Introduces an offer of the selection (data_offer, its mime types, selection) or clears it.</summary>
    public void SendSelection(WlDataSource? source)
    {
        if (source is null)
        {
            Event(5).Object(0).End();
            return;
        }
        var offer = Client.Add(new WlDataOffer(Client, Client.AllocateServerId(), Version, source));
        Event(0).UInt(offer.Id).End();
        foreach (var mime in source.MimeTypes) offer.Offer(mime);
        Event(5).Object(offer.Id).End();
    }

    internal override void OnDestroyed() => Client.DataDevices.Remove(this);
}

internal sealed class WlDataOffer(WaylandClient client, uint id, uint version, WlDataSource source) : Resource(client, id, version)
{
    public override string Interface => "wl_data_offer";

    public WlDataSource Source { get; } = source;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: args.ReadUInt(); args.ReadString(); break; // accept: drag and drop only
            case 1: // receive(mime, fd): arrives as FDMSG pipe, the fd parked by the relay under a token
            {
                string mime = args.ReadNonNullString();
                if (Compositor.TakePipeToken() is not { } token) break;
                if (Source is { IsDestroyed: false, Client.IsClosed: false } s && s.MimeTypes.Contains(mime)) s.Send(mime, token);
                else Compositor.ClosePipe(Client, token);
                break;
            }
            case 2: DestroySelf(); break;
            case 3: break; // finish (v3)
            case 4: args.ReadUInt(); args.ReadUInt(); break; // set_actions (v3)
            default: throw BadOpcode(opcode);
        }
    }

    public void Offer(string mime) => Event(0).String(mime).End();

}

/// <summary>The selection (the clipboard) between apps.</summary>
internal sealed class DataDevices(WaylandCompositor compositor)
{
    public WlDataSource? Selection { get; private set; }

    public void SetSelection(WaylandClient client, WlDataSource? source)
    {
        if (source == Selection) return;
        var old = Selection;
        Selection = source;
        old?.Cancelled();
        compositor.Trace($"selection: {(source is null ? "cleared" : $"{client} offers {string.Join(", ", source.MimeTypes)}")}");
        SendToFocus();
    }

    public void OnDeviceCreated(WlDataDevice device)
    {
        if (compositor.Seat.KeyboardFocus?.Client == device.Client) device.SendSelection(Selection);
    }

    public void OnKeyboardFocus(WaylandClient client)
    {
        foreach (var device in client.DataDevices) device.SendSelection(Selection);
    }

    public void OnSourceDestroyed(WlDataSource source)
    {
        if (Selection != source) return;
        Selection = null;
        SendToFocus();
    }

    private void SendToFocus()
    {
        if (compositor.Seat.KeyboardFocus is not { IsDestroyed: false } focus) return;
        foreach (var device in focus.Client.DataDevices) device.SendSelection(Selection);
    }
}
