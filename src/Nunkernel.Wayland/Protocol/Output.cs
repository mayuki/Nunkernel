using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

/// <summary>What wl_output tells apps about the display.</summary>
public sealed record OutputInfo
{
    /// <summary>The mode: the desktop's size in device pixels.</summary>
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    /// <summary>The refresh rate in mHz.</summary>
    public int RefreshMilliHz { get; init; } = 60000;
    /// <summary>The integer output scale.</summary>
    public int Scale { get; init; } = 1;
    public int PhysicalWidthMm { get; init; }
    public int PhysicalHeightMm { get; init; }
    public string Name { get; init; } = "HOST-1";
    public string Description { get; init; } = "Host display";
    public string Make { get; init; } = "Nunkernel";
    public string Model { get; init; } = "Desktop";
}

internal sealed class WlOutput(WaylandClient client, uint id, uint version) : Resource(client, id, version), IBound
{
    public override string Interface => "wl_output";

    public void OnBound()
    {
        Client.Outputs.Add(this);
        SendAll();
    }

    public void SendAll()
    {
        var info = Compositor.Output;
        int scale = Client.ScaleOverride > 0 ? Client.ScaleOverride : info.Scale;
        Event(0).Int(0).Int(0).Int(info.PhysicalWidthMm).Int(info.PhysicalHeightMm).Int(0 /* subpixel unknown */)
            .String(info.Make).String(info.Model).Int(0 /* normal */).End();
        Event(1).UInt(3 /* current | preferred */).Int(info.Width).Int(info.Height).Int(info.RefreshMilliHz).End();
        if (Version >= 2) Event(3).Int(scale).End();
        if (Version >= 4)
        {
            Event(4).String(info.Name).End();
            Event(5).String(info.Description).End();
        }
        if (Version >= 2) Event(2).End();
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        DestroySelf(); // release (v3)
    }

    internal override void OnDestroyed() => Client.Outputs.Remove(this);
}
