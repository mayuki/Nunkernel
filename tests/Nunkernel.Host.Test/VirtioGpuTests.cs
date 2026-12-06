using System.Buffers.Binary;
using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>The virtio-gpu device model behind the transport, with the commands the kernel's driver sends.</summary>
public sealed class VirtioGpuTests : IDisposable
{
    private const int Header = VirtioGpu.Header;
    private const uint FormatBgrx = 2, FormatRgba = 67;
    // Where the tests keep a resource's pixels: two ranges that are not next to each other, as a driver's pages are
    private const ulong Pages1 = 0x50000, Pages2 = 0x60000;

    private readonly LinearMemory _memory = LinearMemory.Allocate(8);
    private readonly List<string> _log = [];
    private readonly VirtioHost _host;
    private readonly VirtioGpu _gpu;
    private readonly VirtioDriver _driver;

    public VirtioGpuTests()
    {
        VirtioDriver? driver = null;
        _host = new VirtioHost(() => _memory, irq => driver!.RaiseIrq(irq), _log.Add);
        _gpu = new VirtioGpu(new VirtioGpuOptions { Width = 800, Height = 600, Dpi = 96 }, () => _memory, _log.Add);
        _host.Add(_gpu);
        _driver = driver = new VirtioDriver(_memory, _host);
        _driver.Start(queues: 2, features: (1L << 32) | (long)VirtioGpu.FeatureEdid);
    }

    /// <summary>A command: the header with <paramref name="type"/>, then 32-bit fields.</summary>
    private static byte[] Command(uint type, params uint[] fields)
    {
        var command = new byte[Header + 4 * fields.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(command, type);
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(Header + 4 * i), fields[i]);
        return command;
    }

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private uint Send(uint type, params uint[] fields) => U32(_driver.Send(Command(type, fields)), 0);

    /// <summary>RESOURCE_ATTACH_BACKING: the entries are (address u64, length u32, padding u32).</summary>
    private uint Attach(uint resource, params (ulong Address, int Length)[] entries)
    {
        var fields = new List<uint> { resource, (uint)entries.Length };
        foreach (var (address, length) in entries) fields.AddRange([(uint)address, (uint)(address >> 32), (uint)length, 0]);
        return Send(VirtioGpu.CmdResourceAttachBacking, [.. fields]);
    }

    /// <summary>TRANSFER_TO_HOST_2D: the rectangle, the offset (u64), the resource, padding.</summary>
    private uint Transfer(uint resource, int x, int y, int width, int height, int stride)
        => Send(VirtioGpu.CmdTransferToHost2D, (uint)x, (uint)y, (uint)width, (uint)height, (uint)(y * stride + x * 4), 0, resource, 0);

    private byte[] Scanout()
    {
        var (width, height) = _gpu.ScanoutSize!.Value;
        var pixels = new byte[width * height * 4];
        Assert.True(_gpu.CopyScanout(pixels));
        return pixels;
    }

    [Fact]
    public void TheDeviceIsAGpuWithOneScanoutAndNoCapsets()
    {
        Assert.Equal(VirtioGpu.VirtioIdGpu, _host.Init(0));
        Assert.Equal((1L << 32) | (long)VirtioGpu.FeatureEdid, _host.Features(0)); // no VIRGL
        Assert.Equal(256, _host.QueueMax(0, 0));
        Assert.Equal(16, _host.QueueMax(0, 1));
        const ulong config = 0x800;
        _host.Config(0, 0, (long)config, 16, 0);
        Assert.Equal(0u, _memory.ReadU32(config));      // events_read
        Assert.Equal(1u, _memory.ReadU32(config + 8));  // num_scanouts
        Assert.Equal(0u, _memory.ReadU32(config + 12)); // num_capsets
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Send(VirtioGpu.CmdGetCapsetInfo, 0, 0));
    }

    [Fact]
    public void TheDisplayInfoAndTheEdidAgreeOnTheMode()
    {
        byte[] info = _driver.Send(Command(VirtioGpu.CmdGetDisplayInfo));
        Assert.Equal(Header + 16 * 24, info.Length);
        Assert.Equal(VirtioGpu.RespOkDisplayInfo, U32(info, 0));
        Assert.Equal((800u, 600u, 1u), (U32(info, Header + 8), U32(info, Header + 12), U32(info, Header + 16)));
        Assert.Equal(0u, U32(info, Header + 24 + 16)); // the second scanout is not enabled

        byte[] response = _driver.Send(Command(VirtioGpu.CmdGetEdid, 0, 0));
        Assert.Equal(VirtioGpu.RespOkEdid, U32(response, 0));
        Assert.Equal(128u, U32(response, Header));
        var edid = response.AsSpan(Header + 8, 128);
        Assert.Equal([0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00], edid[..8].ToArray());
        int sum = 0;
        foreach (byte b in edid) sum += b;
        Assert.Equal(0, sum & 0xFF);
        // The detailed timing: active pixels and lines, and a clock that gives 60 Hz with its blanking
        var timing = edid[54..];
        int width = timing[2] | (timing[4] >> 4 << 8), hBlank = timing[3] | ((timing[4] & 0xF) << 8);
        int height = timing[5] | (timing[7] >> 4 << 8), vBlank = timing[6] | ((timing[7] & 0xF) << 8);
        Assert.Equal((800, 600), (width, height));
        double hz = (timing[0] | (timing[1] << 8)) * 10000.0 / ((width + hBlank) * (height + vBlank));
        Assert.InRange(hz, 59.9, 60.1);
        // 800 pixels at 96 dots per inch are 212 mm
        Assert.Equal(212, timing[12] | (timing[14] >> 4 << 8));

        Assert.Equal(VirtioGpu.RespErrInvalidScanoutId, Send(VirtioGpu.CmdGetEdid, 1, 0));
    }

    [Fact]
    public void ASizeFitsTheEdid()
    {
        Assert.Equal((1366, 768, 96), VirtioGpu.FitSize(1366, 768, 96)); // odd widths stay
        Assert.Equal((640, 480, 0), VirtioGpu.FitSize(0, 0));
        Assert.Equal((64, 64, 0), VirtioGpu.FitSize(10, 20));
        var (width, height, _) = VirtioGpu.FitSize(8000, 2000);
        Assert.Equal((4095, 1024), (width, height)); // 12 bits a side, the aspect kept
        (width, height, _) = VirtioGpu.FitSize(4000, 4000);
        Assert.True(width == height && width < 4000);  // shrunk until the pixel clock fits 16 bits
        byte[] edid = VirtioGpu.MakeEdid((width, height, 0));
        Assert.True((edid[54] | (edid[55] << 8)) is > 60000 and <= 0xFFFF);
    }

    [Fact]
    public void AScannedOutResourceShowsWhatWasTransferred()
    {
        const int width = 64, height = 48, stride = width * 4;
        var changes = new List<(int Width, int Height)?>();
        var flushes = new List<GpuRectangle>();
        _gpu.ScanoutChanged += () => changes.Add(_gpu.ScanoutSize);
        _gpu.Flushed += flushes.Add;

        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceCreate2D, 5, FormatBgrx, width, height));
        // The pixels are in two ranges of guest memory, the split in the middle of a row
        var pixels = new byte[stride * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 7 + (i >> 8));
        const int first = stride * 20 + 100;
        _memory.Write(Pages1, pixels.AsSpan(0, first));
        _memory.Write(Pages2, pixels.AsSpan(first));
        Assert.Equal(VirtioGpu.RespOkNoData, Attach(5, (Pages1, first), (Pages2, pixels.Length - first)));
        Assert.Null(_gpu.ScanoutSize);
        Assert.False(_gpu.CopyScanout(new byte[pixels.Length]));

        // SET_SCANOUT: the rectangle, the scanout, the resource. The host's copy starts as the backing is
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdSetScanout, 0, 0, width, height, 0, 5));
        Assert.Equal((width, height), _gpu.ScanoutSize);
        Assert.Equal(pixels, Scanout());
        Assert.Equal([(width, height)], changes);
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdSetScanout, 0, 0, width, height, 0, 5)); // the same again
        Assert.Single(changes);

        // The guest draws: only the rectangle it transfers arrives
        _memory.GetSpan(Pages1, first).Fill(0x11);
        _memory.GetSpan(Pages2, pixels.Length - first).Fill(0x11);
        Assert.Equal(pixels, Scanout());
        Assert.Equal(VirtioGpu.RespOkNoData, Transfer(5, x: 8, y: 18, width: 40, height: 6, stride));
        byte[] shown = Scanout();
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool inside = x is >= 8 and < 48 && y is >= 18 and < 24;
                Assert.Equal(inside ? (byte)0x11 : pixels[y * stride + x * 4 + 1], shown[y * stride + x * 4 + 1]);
            }

        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceFlush, 8, 18, 40, 6, 5, 0));
        Assert.Equal([new GpuRectangle(8, 18, 40, 6)], flushes);
        var statistics = _gpu.Statistics;
        Assert.Equal((1, 40 * 6 * 4 + pixels.Length, 1), (statistics.Transfers, statistics.TransferBytes, statistics.Flushes));

        // A part of the resource on the scanout
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdSetScanout, 8, 18, 16, 4, 0, 5));
        Assert.Equal((16, 4), _gpu.ScanoutSize);
        Assert.All(Scanout(), b => Assert.Equal(0x11, b));

        // Without its resource the scanout shows nothing
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceUnref, 5, 0));
        Assert.Null(_gpu.ScanoutSize);
        Assert.Equal(0, _gpu.ResourceCount);
        Assert.Equal([(width, height), (16, 4), null], changes);
    }

    [Fact]
    public void OtherChannelOrdersAreConvertedToXrgb()
    {
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceCreate2D, 1, FormatRgba, 2, 1));
        _memory.Write(Pages1, [0x10, 0x20, 0x30, 0x40, 0xA0, 0xB0, 0xC0, 0xD0]); // red, green, blue, alpha
        Assert.Equal(VirtioGpu.RespOkNoData, Attach(1, (Pages1, 8)));
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdSetScanout, 0, 0, 2, 1, 0, 1));
        Assert.Equal([0x30, 0x20, 0x10, 0xFF, 0xC0, 0xB0, 0xA0, 0xFF], Scanout());                // blue, green, red
    }

    [Fact]
    public void WhatTheDeviceDoesNotKnowIsAnError()
    {
        Assert.Equal(VirtioGpu.RespErrInvalidResourceId, Send(VirtioGpu.CmdResourceCreate2D, 0, FormatBgrx, 4, 4));
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Send(VirtioGpu.CmdResourceCreate2D, 1, 999, 4, 4));
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Send(VirtioGpu.CmdResourceCreate2D, 1, FormatBgrx, 4, 20000));
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceCreate2D, 1, FormatBgrx, 4, 4));
        Assert.Equal(VirtioGpu.RespErrInvalidResourceId, Send(VirtioGpu.CmdResourceCreate2D, 1, FormatBgrx, 4, 4)); // twice

        Assert.Equal(VirtioGpu.RespErrInvalidResourceId, Send(VirtioGpu.CmdResourceUnref, 9, 0));
        Assert.Equal(VirtioGpu.RespErrInvalidResourceId, Attach(9, (Pages1, 64)));
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Attach(1, (_memory.Size - 16, 64)));          // pages outside the memory
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Send(VirtioGpu.CmdResourceAttachBacking, 1, 3)); // entries the command does not carry
        Assert.Equal(VirtioGpu.RespErrInvalidScanoutId, Send(VirtioGpu.CmdSetScanout, 0, 0, 4, 4, 1, 1));
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Send(VirtioGpu.CmdSetScanout, 2, 0, 4, 4, 0, 1)); // past the resource
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Transfer(1, x: 0, y: 2, width: 4, height: 4, stride: 16));
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, U32(_driver.Send(Command(VirtioGpu.CmdSetScanout, 0, 0)), 0)); // a short command
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, U32(_driver.Send(new byte[8]), 0));

        // 3D: contexts and the rest need a renderer
        Assert.Equal(VirtioGpu.RespErrUnspec, Send(0x0200, 1, 0)); // CTX_CREATE
        Assert.Equal(VirtioGpu.RespErrUnspec, Send(0x0207, 0, 0)); // SUBMIT_3D
        Assert.Equal(15, _gpu.Statistics.Errors);
        Assert.Empty(_log);
    }

    [Fact]
    public void AFencedCommandsAnswerNamesItsFence()
    {
        byte[] command = Command(VirtioGpu.CmdResourceCreate2D, 3, FormatBgrx, 4, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(4), 1 | 2);                    // FENCE, INFO_RING_IDX
        BinaryPrimitives.WriteUInt64LittleEndian(command.AsSpan(8), 0x1122334455667788);       // fence_id
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(16), 7);                       // ctx_id
        command[20] = 2;                                                                       // ring_idx
        byte[] response = _driver.Send(command);
        Assert.Equal(VirtioGpu.RespOkNoData, U32(response, 0));
        Assert.Equal(3u, U32(response, 4));
        Assert.Equal(0x1122334455667788UL, BinaryPrimitives.ReadUInt64LittleEndian(response.AsSpan(8)));
        Assert.Equal(7u, U32(response, 16));
        Assert.Equal(2, response[20]);

        Assert.Equal(0u, U32(_driver.Send(Command(VirtioGpu.CmdResourceUnref, 3, 0)), 4)); // and an unfenced one's none
    }

    [Fact]
    public void CursorCommandsComeBackUnanswered()
    {
        ushort head = _driver.Add(1, new byte[56], responseSize: 0); // UPDATE_CURSOR
        _driver.Notify(1);
        var used = _driver.Reap(1);
        Assert.Equal((head, 0), (used!.Value.Head, used.Value.Response.Length));
        Assert.Equal(1, _gpu.Statistics.CursorCommands);
    }

    [Fact]
    public void ANewDisplaySizeIsADisplayEvent()
    {
        const ulong config = 0x800;
        Assert.False(_gpu.SetDisplaySize(1024, 768, 96)); // the driver has read no size yet: it reads this one
        byte[] info = _driver.Send(Command(VirtioGpu.CmdGetDisplayInfo));
        Assert.Equal((1024u, 768u), (U32(info, Header + 8), U32(info, Header + 12)));
        Assert.False(_gpu.SetDisplaySize(1024, 768, 96)); // the size it has
        int irqs = _driver.IrqCount;

        Assert.True(_gpu.SetDisplaySize(1280, 720, 96));
        Assert.Equal((1280, 720, 96), _gpu.DisplaySize);
        Assert.Equal(irqs + 1, _driver.IrqCount);
        Assert.Equal(2, _host.Interrupt(0) & 2); // a config change
        _host.Config(0, 0, (long)config, 4, 0);
        Assert.Equal(1u, _memory.ReadU32(config)); // VIRTIO_GPU_EVENT_DISPLAY

        // The driver clears the event and asks again
        _memory.WriteU32(config, 1);
        _host.Config(0, 4, (long)config, 4, 1);
        _host.Config(0, 0, (long)config, 4, 0);
        Assert.Equal(0u, _memory.ReadU32(config));
        info = _driver.Send(Command(VirtioGpu.CmdGetDisplayInfo));
        Assert.Equal((1280u, 720u), (U32(info, Header + 8), U32(info, Header + 12)));
    }

    [Fact]
    public void AResetDropsTheResourcesAndTheScanout()
    {
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceCreate2D, 1, FormatBgrx, 4, 4));
        Assert.Equal(VirtioGpu.RespOkNoData, Attach(1, (Pages1, 64)));
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdSetScanout, 0, 0, 4, 4, 0, 1));
        Assert.Equal(1, _gpu.ResourceCount);

        _driver.Start(queues: 2, features: (1L << 32) | (long)VirtioGpu.FeatureEdid);
        Assert.Equal(0, _gpu.ResourceCount);
        Assert.Null(_gpu.ScanoutSize);
        Assert.Equal(VirtioGpu.RespOkNoData, Send(VirtioGpu.CmdResourceCreate2D, 1, FormatBgrx, 4, 4));
    }

    public void Dispose() => _memory.Dispose();
}
