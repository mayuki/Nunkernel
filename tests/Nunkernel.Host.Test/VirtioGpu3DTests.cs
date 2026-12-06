using System.Buffers.Binary;
using System.Diagnostics;
using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>
/// The virtio-gpu device with 3D: the commands the kernel's driver sends for Mesa's virgl driver, run by the native
/// virglrenderer on this machine's OpenGL. Skipped where the library is not found (eng/fetch-virglrenderer) or the
/// host has no OpenGL for it.
/// </summary>
public sealed class VirtioGpu3DTests : IDisposable
{
    private const int Header = VirtioGpu.Header;
    private const uint FormatBgra = 1, FormatRgbx = 134;
    private const uint Texture2D = 2;
    // VIRGL_BIND_RENDER_TARGET | VIRGL_BIND_SAMPLER_VIEW
    private const uint BindPicture = (1 << 1) | (1 << 3);
    private const uint Context = 1, Picture = 5;
    private const int Width = 64, Height = 48;
    // The picture's backing: two ranges that are not next to each other
    private const ulong Pages1 = 0x50000, Pages2 = 0x60000;
    private const int Part1 = 8192;

    private readonly LinearMemory _memory = LinearMemory.Allocate(8);
    private readonly List<string> _log = [];
    private VirtioHost? _host;
    private VirtioGpu? _gpu;
    private VirtioDriver? _driver;

    private string Log
    {
        get { lock (_log) return string.Join("\n", _log); }
    }

    private void AddLog(string line)
    {
        lock (_log) _log.Add(line);
    }

    /// <summary>The device with 3D behind the transport, its driver started; skips the test where there is no 3D.</summary>
    private VirtioGpu Start()
    {
        Assert.SkipWhen(VirtioGpu.FindRenderer() is null, "virglrenderer was not found (run eng/fetch-virglrenderer.ps1)");
        VirtioDriver? driver = null;
        _host = new VirtioHost(() => _memory, irq => driver!.RaiseIrq(irq), AddLog);
        _gpu = new VirtioGpu(new VirtioGpuOptions { Width = 320, Height = 200, Virgl = VirglMode.Preferred }, () => _memory, AddLog);
        Assert.SkipUnless(_gpu.Is3D, $"no 3D on this host: {Log}");
        _host.Add(_gpu);
        _driver = driver = new VirtioDriver(_memory, _host);
        _driver.Start(queues: 2, features: (1L << 32) | (long)(VirtioGpu.FeatureEdid | VirtioGpu.FeatureVirgl));
        return _gpu;
    }

    public void Dispose()
    {
        _gpu?.Dispose();
        _memory.Dispose();
    }

    /// <summary>A command of a context: the header with <paramref name="type"/>, then 32-bit fields.</summary>
    private static byte[] Command(uint type, uint context, params uint[] fields)
    {
        var command = new byte[Header + 4 * fields.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(command, type);
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(16), context);
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(Header + 4 * i), fields[i]);
        return command;
    }

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    /// <summary>
    /// A command and its answer, which comes from the renderer's thread: the transport keeps it and raises the
    /// interrupt, and the handler's call for the interrupt status (here: asked until it is there) writes it.
    /// </summary>
    private byte[] Exchange(byte[] request, int responseSize = 4096)
    {
        ushort head = _driver!.Add(0, request, responseSize);
        _driver.Notify(0);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            _host!.Interrupt(0);
            if (_driver.Reap(0) is { } used)
            {
                Assert.Equal(head, used.Head);
                return used.Response;
            }
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), $"no answer to command 0x{U32(request, 0):x}\n{Log}");
            Thread.Sleep(1);
        }
    }

    private uint Send(uint type, uint context, params uint[] fields) => U32(Exchange(Command(type, context, fields)), 0);

    private void Ok(uint type, uint context, params uint[] fields)
    {
        uint answer = Send(type, context, fields);
        Assert.True(answer == VirtioGpu.RespOkNoData, $"command 0x{type:x}: 0x{answer:x}\n{Log}");
    }

    /// <summary>CTX_CREATE: nlen, context_init, debug_name[64].</summary>
    private void CreateContext(uint context, string name)
    {
        var command = new byte[Header + 8 + 64];
        BinaryPrimitives.WriteUInt32LittleEndian(command, VirtioGpu.CmdCtxCreate);
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(16), context);
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(Header), (uint)name.Length);
        System.Text.Encoding.ASCII.GetBytes(name, command.AsSpan(Header + 8));
        Assert.Equal(VirtioGpu.RespOkNoData, U32(Exchange(command), 0));
    }

    /// <summary>A flat texture of the test's size with its backing, attached to the context.</summary>
    private void CreatePicture(uint id, uint format)
    {
        // RESOURCE_CREATE_3D: resource_id, target, format, bind, width, height, depth, array_size, last_level, nr_samples, flags, padding
        Ok(VirtioGpu.CmdResourceCreate3D, Context, id, Texture2D, format, BindPicture, Width, Height, 1, 1, 0, 0, 0, 0);
        // RESOURCE_ATTACH_BACKING: resource_id, nr_entries, then (address u64, length u32, padding u32) each
        Ok(VirtioGpu.CmdResourceAttachBacking, 0, id, 2, (uint)Pages1, 0, Part1, 0, (uint)Pages2, 0, Width * Height * 4 - Part1, 0);
        Ok(VirtioGpu.CmdCtxAttachResource, Context, id, 0);
    }

    /// <summary>TRANSFER_TO_HOST_3D or FROM_HOST_3D of the whole picture: box, offset u64, resource_id, level, stride, layer_stride.</summary>
    private void Transfer(uint type, uint id) => Ok(type, Context, 0, 0, 0, Width, Height, 1, 0, 0, id, 0, 0, 0);

    /// <summary>The backing's bytes, which are in two ranges.</summary>
    private void WriteBacking(ReadOnlySpan<byte> pixels)
    {
        _memory.Write(Pages1, pixels[..Part1]);
        _memory.Write(Pages2, pixels[Part1..]);
    }

    private byte[] ReadBacking()
    {
        var pixels = new byte[Width * Height * 4];
        _memory.Read(Pages1, pixels.AsSpan(0, Part1));
        _memory.Read(Pages2, pixels.AsSpan(Part1));
        return pixels;
    }

    /// <summary>A picture whose every pixel tells its place: bytes x, y, x ^ y and an alpha that varies.</summary>
    private static byte[] Pattern()
    {
        var pixels = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int at = (y * Width + x) * 4;
                pixels[at] = (byte)(x * 4);
                pixels[at + 1] = (byte)(y * 5);
                pixels[at + 2] = (byte)((x ^ y) * 3);
                pixels[at + 3] = (byte)(255 - x);
            }
        return pixels;
    }

    /// <summary>SUBMIT_3D: size, padding, then the context's commands (32-bit words).</summary>
    private byte[] Submit(uint context, uint[] words, ulong? fence = null)
    {
        uint[] fields = [(uint)(words.Length * 4), 0, .. words];
        byte[] command = Command(VirtioGpu.CmdSubmit3D, context, fields);
        if (fence is { } id)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(4), 1); // VIRTIO_GPU_FLAG_FENCE
            BinaryPrimitives.WriteUInt64LittleEndian(command.AsSpan(8), id);
        }
        return Exchange(command);
    }

    // A virgl command's first word: the command, an object type, the count of words after it
    private static uint Cmd(uint command, uint objectType, uint length) => command | (objectType << 8) | (length << 16);

    /// <summary>The context's commands that clear the picture: a surface of it, the framebuffer, the clear.</summary>
    private static uint[] ClearCommands(uint resource, uint format, float red, float green, float blue, float alpha) =>
    [
        // VIRGL_CCMD_CREATE_OBJECT of a VIRGL_OBJECT_SURFACE: handle, resource, format, level, first and last layer
        Cmd(1, 8, 5), 1, resource, format, 0, 0,
        // VIRGL_CCMD_SET_FRAMEBUFFER_STATE: colour buffers, the depth surface, the colour surfaces
        Cmd(5, 0, 3), 1, 0, 1,
        // VIRGL_CCMD_CLEAR: buffers (PIPE_CLEAR_COLOR0), the colour, the depth (a double), the stencil
        Cmd(7, 0, 8), 1 << 2, BitConverter.SingleToUInt32Bits(red), BitConverter.SingleToUInt32Bits(green), BitConverter.SingleToUInt32Bits(blue),
        BitConverter.SingleToUInt32Bits(alpha), 0, 0, 0,
    ];

    private static void AssertPixels(byte[] pixels, int count, byte blue, byte green, byte red, byte? alpha)
    {
        for (int i = 0; i < count * 4; i += 4)
        {
            bool same = Math.Abs(pixels[i] - blue) <= 1 && Math.Abs(pixels[i + 1] - green) <= 1 && Math.Abs(pixels[i + 2] - red) <= 1
                && (alpha is null || pixels[i + 3] == alpha);
            Assert.True(same, $"pixel {i / 4}: {pixels[i]}, {pixels[i + 1]}, {pixels[i + 2]}, {pixels[i + 3]}");
        }
    }

    [Fact]
    public void TheDeviceOffersVirglAndItsCapsets()
    {
        var gpu = Start();
        Assert.NotNull(gpu.Renderer);
        Assert.Equal(VirtioGpu.FeatureEdid | VirtioGpu.FeatureVirgl, (ulong)_host!.Features(0) & 0xFFFF);

        // struct virtio_gpu_config: num_capsets is the fourth word
        Span<byte> config = stackalloc byte[16];
        ((IVirtioDevice)gpu).ReadConfig(0, config);
        uint capsets = U32(config, 12);
        Assert.InRange(capsets, 1u, 2u);

        // GET_CAPSET_INFO: VIRGL (1) first, then VIRGL2 (2); past the last a capset of no size
        var sizes = new Dictionary<uint, (uint Version, uint Size)>();
        for (uint index = 0; index < capsets; index++)
        {
            byte[] info = Exchange(Command(VirtioGpu.CmdGetCapsetInfo, 0, index, 0));
            Assert.Equal(VirtioGpu.RespOkCapsetInfo, U32(info, 0));
            Assert.Equal(index + 1, U32(info, Header));
            Assert.NotEqual(0u, U32(info, Header + 8));
            sizes[U32(info, Header)] = (U32(info, Header + 4), U32(info, Header + 8));
        }
        byte[] past = Exchange(Command(VirtioGpu.CmdGetCapsetInfo, 0, capsets, 0));
        Assert.Equal(VirtioGpu.RespOkCapsetInfo, U32(past, 0));
        Assert.Equal(0u, U32(past, Header + 8));

        // GET_CAPSET: the capset's bytes, which begin with the version of the caps (union virgl_caps)
        foreach (var (id, (version, size)) in sizes)
        {
            byte[] caps = Exchange(Command(VirtioGpu.CmdGetCapset, 0, id, version));
            Assert.Equal(VirtioGpu.RespOkCapset, U32(caps, 0));
            Assert.Equal(Header + (int)size, caps.Length);
            Assert.InRange(U32(caps, Header), 1u, 2u);
        }
        Assert.Equal(VirtioGpu.RespErrInvalidParameter, Send(VirtioGpu.CmdGetCapset, 0, 9, 0));
        Assert.Equal(1, gpu.Statistics.Errors);
    }

    [Fact]
    public void ATexturesPixelsGoToTheGpuAndComeBack()
    {
        var gpu = Start();
        CreateContext(Context, "test");
        CreatePicture(Picture, FormatBgra);
        Assert.Equal(1, gpu.ContextCount);
        Assert.Equal(1, gpu.ResourceCount);

        byte[] pattern = Pattern();
        WriteBacking(pattern);
        Transfer(VirtioGpu.CmdTransferToHost3D, Picture);

        // The host reads the texture: the rows in the guest's order, blue, green, red, alpha
        byte[]? read = null;
        var picture = gpu.ReadResource(Picture, ref read);
        Assert.Equal(new GpuPicture(Width, Height, HasAlpha: true), picture);
        Assert.Equal(pattern, read.AsSpan(0, pattern.Length).ToArray());

        // And the guest reads it back into its pages
        WriteBacking(new byte[pattern.Length]);
        Transfer(VirtioGpu.CmdTransferFromHost3D, Picture);
        Assert.Equal(pattern, ReadBacking());

        // What is no flat picture, or no 3D resource at all, is not read
        Assert.Null(gpu.ReadResource(99, ref read));
        Ok(VirtioGpu.CmdResourceUnref, 0, Picture, 0);
        Assert.Null(gpu.ReadResource(Picture, ref read));
        Ok(VirtioGpu.CmdCtxDestroy, Context);
        Assert.Equal(0, gpu.ContextCount);
        Assert.Equal(0, gpu.Statistics.Errors);
        Assert.True(gpu.Statistics.Readbacks >= 1);
    }

    [Fact]
    public void AnotherChannelOrderIsReadAsBlueGreenRed()
    {
        var gpu = Start();
        CreateContext(Context, "test");
        CreatePicture(Picture, FormatRgbx);
        byte[] pattern = Pattern();
        WriteBacking(pattern);
        Transfer(VirtioGpu.CmdTransferToHost3D, Picture);

        byte[]? read = null;
        Assert.Equal(new GpuPicture(Width, Height, HasAlpha: false), gpu.ReadResource(Picture, ref read));
        for (int i = 0; i < pattern.Length; i += 4)
        {
            // The guest's bytes are red, green, blue and one that means nothing
            Assert.Equal((pattern[i + 2], pattern[i + 1], pattern[i], (byte)0xFF), (read![i], read[i + 1], read[i + 2], read[i + 3]));
        }
    }

    [Fact]
    public void AContextsCommandsDrawAndAFencedCommandIsAnsweredWhenTheGpuIsDone()
    {
        var gpu = Start();
        CreateContext(Context, "test");
        CreatePicture(Picture, FormatBgra);

        byte[] answer = Submit(Context, ClearCommands(Picture, FormatBgra, red: 1, green: 0.5f, blue: 0.25f, alpha: 1), fence: 0x1_0000_0077);
        Assert.True(U32(answer, 0) == VirtioGpu.RespOkNoData, $"submit: 0x{U32(answer, 0):x}\n{Log}");
        // The answer names the fence, whole
        Assert.Equal(1u, U32(answer, 4) & 1);
        Assert.Equal(0x1_0000_0077ul, BinaryPrimitives.ReadUInt64LittleEndian(answer.AsSpan(8)));
        Assert.Equal(Context, U32(answer, 16));
        var statistics = gpu.Statistics;
        Assert.Equal((1, 1), (statistics.Submits, statistics.Fences));
        Assert.Equal(0, statistics.Errors);

        byte[]? read = null;
        Assert.NotNull(gpu.ReadResource(Picture, ref read));
        AssertPixels(read!, Width * Height, blue: 64, green: 128, red: 255, alpha: 255);

        // A KMS client shows such a picture: the scanout's copy is read back at each flush
        var flushes = new List<GpuRectangle>();
        gpu.Flushed += flushes.Add;
        // SET_SCANOUT: the rectangle, scanout_id, resource_id
        Ok(VirtioGpu.CmdSetScanout, 0, 0, 0, Width, Height, 0, Picture);
        Assert.Equal((Width, Height), gpu.ScanoutSize);
        Submit(Context, ClearCommands(Picture, FormatBgra, red: 0, green: 1, blue: 0, alpha: 1)[6..]);
        // RESOURCE_FLUSH: the rectangle, resource_id, padding
        Ok(VirtioGpu.CmdResourceFlush, 0, 0, 0, Width, Height, Picture, 0);
        Assert.Equal([new GpuRectangle(0, 0, Width, Height)], flushes);
        var shown = new byte[Width * Height * 4];
        Assert.True(gpu.CopyScanout(shown));
        AssertPixels(shown, Width * Height, blue: 0, green: 255, red: 0, alpha: null);

        // Commands that are no commands are the guest's error, and the device goes on
        Assert.Equal(VirtioGpu.RespErrUnspec, U32(Submit(Context, [Cmd(200, 0, 1), 0]), 0));
        Assert.Equal(VirtioGpu.RespErrInvalidContextId, U32(Submit(7, []), 0));
    }

    [Fact]
    public void AResetForgetsTheContextsAndResources()
    {
        var gpu = Start();
        CreateContext(Context, "test");
        CreatePicture(Picture, FormatBgra);
        Ok(VirtioGpu.CmdSetScanout, 0, 0, 0, Width, Height, 0, Picture);

        _driver!.Start(queues: 2, features: (1L << 32) | (long)(VirtioGpu.FeatureEdid | VirtioGpu.FeatureVirgl));
        Assert.Equal(0, gpu.ResourceCount);
        Assert.Equal(0, gpu.ContextCount);
        Assert.Null(gpu.ScanoutSize);

        // The same ids again
        CreateContext(Context, "again");
        CreatePicture(Picture, FormatBgra);
        byte[] pattern = Pattern();
        WriteBacking(pattern);
        Transfer(VirtioGpu.CmdTransferToHost3D, Picture);
        byte[]? read = null;
        Assert.NotNull(gpu.ReadResource(Picture, ref read));
        Assert.Equal(pattern, read.AsSpan(0, pattern.Length).ToArray());
    }

    [Fact]
    public void OneDeviceOfAProcessHasTheRendererAtATime()
    {
        var gpu = Start();
        var log = new List<string>();
        // While the first has it another gets 2D, or with 3D required nothing
        using (var second = new VirtioGpu(new VirtioGpuOptions { Virgl = VirglMode.Preferred }, () => _memory, log.Add))
        {
            Assert.False(second.Is3D);
            Assert.Null(second.Renderer);
            Assert.Equal(VirtioGpu.FeatureEdid, ((IVirtioDevice)second).Features);
        }
        Assert.Null(VirtioGpu.TryCreate(new VirtioGpuOptions { Virgl = VirglMode.Required }, () => _memory, log.Add));
        Assert.Contains(log, line => line.Contains("no 3D"));

        // Disposed, its renderer is the next one's, with nothing left of the first's
        CreateContext(Context, "first");
        gpu.Dispose();
        using var third = VirtioGpu.TryCreate(new VirtioGpuOptions { Virgl = VirglMode.Required }, () => _memory, log.Add);
        Assert.NotNull(third);
        Assert.True(third.Is3D);
        Assert.Equal(0, third.ContextCount);
    }
}
