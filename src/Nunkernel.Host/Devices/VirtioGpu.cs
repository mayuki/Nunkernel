using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Devices;

/// <summary>Whether a <see cref="VirtioGpu"/> offers 3D (<see cref="VirtioGpuOptions.Virgl"/>).</summary>
public enum VirglMode
{
    /// <summary>2D only: Mesa in the guest renders in software.</summary>
    Off,
    /// <summary>3D when the host can (the native virglrenderer is found and the host has OpenGL), else 2D only.</summary>
    Preferred,
    /// <summary>3D, or no device at all when the host cannot.</summary>
    Required,
}

/// <summary>The virtio-gpu device a kernel is offered (<see cref="VirtioGpu"/>).</summary>
public sealed record VirtioGpuOptions
{
    /// <summary>The display's width in pixels: the connector's preferred mode (64 to 4095; <see cref="VirtioGpu.FitSize"/>).</summary>
    public int Width { get; init; } = 1280;
    /// <summary>The display's height in pixels.</summary>
    public int Height { get; init; } = 800;
    /// <summary>Dots per inch, from which the EDID's physical size comes; 0 when unknown.</summary>
    public int Dpi { get; init; } = 96;
    /// <summary>
    /// 3D for the guest (VIRTIO_GPU_F_VIRGL): Mesa's virtio_gpu driver renders through virglrenderer on the host's
    /// OpenGL. Windows (x64 and arm64) only, and one machine of a process at a time.
    /// </summary>
    public VirglMode Virgl { get; init; }
    /// <summary>The directory of the native virglrenderer; null: where <see cref="VirtioGpu.FindRenderer"/> looks.</summary>
    public string? VirglDirectory { get; init; }
}

/// <summary>A rectangle of a resource or of the scanout, in pixels.</summary>
public readonly record struct GpuRectangle(int X, int Y, int Width, int Height);

/// <summary>Counters of a <see cref="VirtioGpu"/>.</summary>
/// <param name="Commands">Commands taken from the control queue.</param>
/// <param name="Errors">Commands answered with an error.</param>
/// <param name="Transfers">TRANSFER_TO_HOST_2D commands.</param>
/// <param name="TransferBytes">Bytes those copied into the host's copies.</param>
/// <param name="Flushes">RESOURCE_FLUSH commands of the resource on the scanout: frames.</param>
/// <param name="CursorCommands">Commands on the cursor queue (taken and ignored).</param>
/// <param name="Submits">SUBMIT_3D commands: buffers of a guest context's GL commands.</param>
/// <param name="SubmitBytes">Bytes of those buffers.</param>
/// <param name="Fences">Fenced commands whose answer waited for the host's GPU.</param>
/// <param name="Readbacks">Pictures read back from the host's GPU (a 3D scanout's frames, <see cref="VirtioGpu.ReadResource"/>).</param>
public readonly record struct VirtioGpuStatistics(long Commands, long Errors, long Transfers, long TransferBytes, long Flushes, long CursorCommands,
    long Submits = 0, long SubmitBytes = 0, long Fences = 0, long Readbacks = 0);

/// <summary>A picture read from a resource (<see cref="VirtioGpu.ReadResource"/>).</summary>
/// <param name="Width">Pixels a row.</param>
/// <param name="Height">Rows.</param>
/// <param name="HasAlpha">The resource's format has alpha (else a pixel's fourth byte is 0xFF).</param>
public readonly record struct GpuPicture(int Width, int Height, bool HasAlpha);

/// <summary>
/// A virtio-gpu device model (virtio spec 5.7; upstream js/core/virtio-gpu.ts) for the guest's stock
/// drivers/gpu/drm/virtio driver over kwvirtio (<see cref="VirtioHost"/>): /dev/dri/card0 and renderD128 in the guest
/// (driver name "virtio_gpu"), with KMS on one scanout.
/// </summary>
/// <remarks>
/// 2D: GET_DISPLAY_INFO, GET_EDID (VIRTIO_GPU_F_EDID: the display's size, one mode at 60 Hz), RESOURCE_CREATE_2D,
/// RESOURCE_UNREF, RESOURCE_ATTACH_BACKING and DETACH_BACKING, SET_SCANOUT, TRANSFER_TO_HOST_2D, RESOURCE_FLUSH, and
/// the cursor queue (taken and ignored). Without a renderer that is all: no capsets (no VIRTIO_GPU_F_VIRGL), so Mesa
/// in the guest renders in software on dumb buffers, and every other command is answered with an error.
/// <para>
/// A 2D resource's pixels live in its backing, guest pages the driver attached (scattered; read in place). The host
/// keeps a copy (XRGB8888) only of resources that have been scanned out: SET_SCANOUT fills it from the backing and
/// TRANSFER_TO_HOST_2D copies the transferred rectangle into it, converting the format if need be.
/// <see cref="CopyScanout"/> reads that copy, so a picture never shows half a transfer.
/// </para>
/// <para>
/// 3D (<see cref="VirtioGpuOptions.Virgl"/>, when <see cref="VirglRenderer"/> starts): VIRTIO_GPU_F_VIRGL and the
/// renderer's capsets, and the commands mapped to virglrenderer as QEMU's hw/display/virtio-gpu-virgl.c maps them:
/// GET_CAPSET_INFO and GET_CAPSET, CTX_CREATE and DESTROY, CTX_ATTACH_RESOURCE and DETACH, RESOURCE_CREATE_3D,
/// TRANSFER_TO_HOST_3D and FROM_HOST_3D, SUBMIT_3D. A 3D resource's backing is given to the renderer in place (an
/// iovec of the guest's pages), so transfers copy between the guest's memory and the GPU. No VIRTIO_GPU_F_CONTEXT_INIT
/// (with it the driver attaches a PRIME import made before a file's first 3D use to no context), no blobs. 2D (dumb)
/// resources stay with the 2D model, also when a context is told to attach one. A 3D resource on the scanout is read
/// back from the GPU at each RESOURCE_FLUSH into the host's copy.
/// </para>
/// <para>
/// Without a renderer commands are taken in order and answered inside the notify import, on a kernel thread. With
/// one they are taken there and run in order on the renderer's thread, which also holds every other state of the
/// device; the answers go back at the kernel's next interrupt. The answer of a fenced command that succeeded without
/// data is its fence's signal, as in QEMU: it waits until the GPU is done with everything before it.
/// </para>
/// </remarks>
public sealed class VirtioGpu : IVirtioDevice, IDisposable
{
    internal const int VirtioIdGpu = 16;
    internal const ulong FeatureVirgl = 1 << 0, FeatureEdid = 1 << 1;

    // Commands and responses (virtio_gpu.h)
    internal const uint CmdGetDisplayInfo = 0x0100, CmdResourceCreate2D = 0x0101, CmdResourceUnref = 0x0102, CmdSetScanout = 0x0103,
        CmdResourceFlush = 0x0104, CmdTransferToHost2D = 0x0105, CmdResourceAttachBacking = 0x0106, CmdResourceDetachBacking = 0x0107,
        CmdGetCapsetInfo = 0x0108, CmdGetCapset = 0x0109, CmdGetEdid = 0x010a;
    internal const uint CmdCtxCreate = 0x0200, CmdCtxDestroy = 0x0201, CmdCtxAttachResource = 0x0202, CmdCtxDetachResource = 0x0203,
        CmdResourceCreate3D = 0x0204, CmdTransferToHost3D = 0x0205, CmdTransferFromHost3D = 0x0206, CmdSubmit3D = 0x0207;
    internal const uint RespOkNoData = 0x1100, RespOkDisplayInfo = 0x1101, RespOkCapsetInfo = 0x1102, RespOkCapset = 0x1103, RespOkEdid = 0x1104;
    internal const uint RespErrUnspec = 0x1200, RespErrInvalidScanoutId = 0x1202, RespErrInvalidResourceId = 0x1203, RespErrInvalidContextId = 0x1204,
        RespErrInvalidParameter = 0x1205;

    private const uint FlagFence = 1, FlagInfoRingIndex = 2;
    private const uint EventDisplay = 1;
    /// <summary>struct virtio_gpu_ctrl_hdr: type u32, flags u32, fence_id u64, ctx_id u32, ring_idx u8, padding.</summary>
    internal const int Header = 24;
    private const int MaxScanouts = 16;
    private const int MaxSide = 16384;

    private sealed class Resource(uint id, uint format, int width, int height)
    {
        public readonly uint Id = id;
        public readonly uint Format = format;
        public readonly int Width = width, Height = height;
        // The guest pages behind it (ATTACH_BACKING), and each entry's offset in the resource
        public VirtqBuffer[]? Backing;
        public long[] Starts = [];
        // XRGB8888, Width * 4 bytes a row; made when the resource is first scanned out. Locked while it is copied
        public byte[]? Host;
        // The renderer's (RESOURCE_CREATE_3D): its pixels are on the GPU
        public bool Virgl;
        // A flat 2D texture, which is what a picture can be read from
        public bool Flat;
        // The iovec the renderer has of its backing (native memory), or 0
        public nint Iovec;
    }

    private sealed record ScanoutState(Resource Resource, GpuRectangle Rectangle);

    private sealed class GpuException(uint code, string message) : Exception(message)
    {
        public uint Code { get; } = code;
    }

    private readonly Func<LinearMemory> _memory;
    private readonly Action<string> _log;
    private readonly Dictionary<uint, Resource> _resources = [];
    private readonly Lock _displayLock = new();
    private (int Width, int Height, int Dpi) _display;
    // The size last answered to GET_DISPLAY_INFO, or null before the first
    private (int Width, int Height, int Dpi)? _told;
    private uint _eventsRead;
    private volatile ScanoutState? _scanout;
    private Action? _configChanged;
    private long _commands, _errors, _transfers, _transferBytes, _flushes, _cursorCommands, _submits, _submitBytes, _fences, _readbacks;

    // 3D: the renderer, and what only its thread touches
    private volatile VirglRenderer? _renderer;
    private readonly HashSet<uint> _contexts = [];
    // Fenced commands whose answers wait for the GPU
    private readonly List<(Virtqueue Queue, VirtqChain Chain, byte[] Response, uint Fence)> _held = [];
    private bool _released;

    internal VirtioGpu(VirtioGpuOptions options, Func<LinearMemory> memory, Action<string> log)
    {
        _memory = memory;
        _log = log;
        _display = FitSize(options.Width, options.Height, options.Dpi);
        if (options.Virgl == VirglMode.Off) return;
        _renderer = VirglRenderer.TryAcquire(options.VirglDirectory, log, FenceRetired, out string reason);
        log(_renderer is { } renderer
            ? $"[host] virtio-gpu: 3D through virglrenderer on {renderer.Description}"
            : $"[host] virtio-gpu: no 3D: {reason}");
    }

    /// <summary>The device for the options, or null when they want 3D or nothing (<see cref="VirglMode.Required"/>) and the host cannot.</summary>
    internal static VirtioGpu? TryCreate(VirtioGpuOptions options, Func<LinearMemory> memory, Action<string> log)
    {
        var gpu = new VirtioGpu(options, memory, log);
        if (options.Virgl != VirglMode.Required || gpu.Is3D) return gpu;
        log("[host] virtio-gpu: the guest gets no graphics card");
        return null;
    }

    /// <summary>
    /// The native virglrenderer this process would load for 3D, or null when it is not found (or not on Windows x64
    /// or arm64): in <paramref name="directory"/> when one is given, else in the directory the
    /// NUNKERNEL_VIRGLRENDERER environment variable names, in runtimes/RID/native of the application directory, in
    /// the application directory, or in artifacts/virglrenderer/RID of the current or the application directory or
    /// any of their parents.
    /// </summary>
    public static string? FindRenderer(string? directory = null) => VirglRenderer.FindLibrary(directory);

    /// <summary>The device offers 3D: the guest's Mesa renders on the host's GPU.</summary>
    public bool Is3D => _renderer is not null;

    /// <summary>The host's OpenGL the guest renders on (its renderer and version strings), or null without 3D.</summary>
    public string? Renderer => _renderer?.Description;

    public VirtioGpuStatistics Statistics => new(Interlocked.Read(ref _commands), Interlocked.Read(ref _errors), Interlocked.Read(ref _transfers),
        Interlocked.Read(ref _transferBytes), Interlocked.Read(ref _flushes), Interlocked.Read(ref _cursorCommands),
        Interlocked.Read(ref _submits), Interlocked.Read(ref _submitBytes), Interlocked.Read(ref _fences), Interlocked.Read(ref _readbacks));

    /// <summary>The display the device offers: the connector's one mode.</summary>
    public (int Width, int Height, int Dpi) DisplaySize
    {
        get { lock (_displayLock) return _display; }
    }

    /// <summary>The size of the picture on the scanout, or null while a KMS client shows none.</summary>
    public (int Width, int Height)? ScanoutSize => _scanout is { } s ? (s.Rectangle.Width, s.Rectangle.Height) : null;

    /// <summary>
    /// The scanout shows another picture, or none any more. Called on the device's thread (a kernel thread, or with
    /// 3D the renderer's): it must not block.
    /// </summary>
    public event Action? ScanoutChanged;

    /// <summary>The guest flushed a rectangle of the scanout's resource: a frame. Called on the device's thread: it must not block.</summary>
    public event Action<GpuRectangle>? Flushed;

    /// <summary>Resources the device holds.</summary>
    internal int ResourceCount => _resources.Count;

    /// <summary>Contexts the guest has (3D).</summary>
    internal int ContextCount => _contexts.Count;

    /// <summary>
    /// Reads the picture of a 3D resource (a flat texture of 4 bytes a pixel, such as a GBM buffer a guest program
    /// rendered and gave to a compositor) back from the GPU, after every command the guest sent before the call:
    /// rows of width * 4 bytes without padding into <paramref name="pixels"/> (made, or made again when it is too
    /// small), the row the guest has first first, a pixel's bytes blue, green, red, alpha. Null when the device has
    /// no 3D or no such resource. Callable from any thread; it waits for the renderer.
    /// </summary>
    public GpuPicture? ReadResource(uint resourceId, ref byte[]? pixels)
    {
        if (_renderer is not { } renderer) return null;
        byte[]? buffer = pixels;
        GpuPicture? picture = null;
        renderer.Invoke(() =>
        {
            if (_released || !_resources.TryGetValue(resourceId, out var resource) || !resource.Virgl || !resource.Flat) return;
            if (ChannelOrder(resource.Format) is null) return;
            int size = resource.Width * resource.Height * 4;
            if (buffer is null || buffer.Length < size) buffer = new byte[size];
            ReadBack(renderer, resource, buffer, opaque: !HasAlpha(resource.Format));
            picture = new GpuPicture(resource.Width, resource.Height, HasAlpha(resource.Format));
        });
        pixels = buffer;
        return picture;
    }

    /// <summary>
    /// Reads the picture of a 3D resource into the caller's memory, as <see cref="ReadResource(uint, ref byte[])"/>
    /// does, when it is a flat texture of exactly <paramref name="width"/> by <paramref name="height"/> pixels: for a
    /// compositor that shows a buffer whose size and format the guest program named (a Wayland client's dmabuf).
    /// With <paramref name="opaque"/> a pixel's fourth byte is 0xFF whatever the resource has there; with
    /// <paramref name="flip"/> the row the guest has last comes first. False, and <paramref name="destination"/> as
    /// it was, when the device has no 3D, has no such resource, or the resource is not such a picture. Callable from
    /// any thread; it waits for the renderer to have run every command the guest sent before the call.
    /// </summary>
    public unsafe bool ReadResource(uint resourceId, int width, int height, Span<byte> destination, bool opaque = false, bool flip = false)
    {
        if (_renderer is not { } renderer || width <= 0 || height <= 0 || width > MaxSide || height > MaxSide) return false;
        int size = width * height * 4;
        if (destination.Length < size) return false;
        uint format = 0;
        bool read = false;
        fixed (byte* p = destination)
        {
            nint address = (nint)p;
            renderer.Invoke(() =>
            {
                if (_released || !_resources.TryGetValue(resourceId, out var resource) || !resource.Virgl || !resource.Flat) return;
                if (resource.Width != width || resource.Height != height || ChannelOrder(resource.Format) is null) return;
                renderer.ReadPixels(resource.Id, width, height, new Span<byte>((void*)address, size));
                Interlocked.Increment(ref _readbacks);
                format = resource.Format;
                read = true;
            });
        }
        if (!read) return false;
        // On the caller's thread: the renderer goes on with the guest's commands meanwhile
        var pixels = destination[..size];
        Arrange(pixels, format, opaque || !HasAlpha(format));
        if (flip) FlipRows(pixels, width * 4);
        return true;
    }

    /// <summary>
    /// Copies the scanout's picture: <see cref="ScanoutSize"/> rows of width * 4 bytes without padding, a pixel's
    /// bytes blue, green, red and one more (XRGB8888). False when nothing is scanned out or the picture is not of
    /// the size <paramref name="destination"/> has room for. Callable from any thread.
    /// </summary>
    public bool CopyScanout(Span<byte> destination)
    {
        if (_scanout is not { Resource.Host: { } host } s) return false;
        var r = s.Rectangle;
        if (destination.Length < r.Width * r.Height * 4) return false;
        int stride = s.Resource.Width * 4;
        lock (host)
        {
            for (int y = 0; y < r.Height; y++)
                host.AsSpan((r.Y + y) * stride + r.X * 4, r.Width * 4).CopyTo(destination[(y * r.Width * 4)..]);
        }
        return true;
    }

    /// <summary>
    /// The display has another size: when it differs from the one the driver last read, the driver is told
    /// (VIRTIO_GPU_EVENT_DISPLAY with a config interrupt), asks for the EDID and the display info again and sends a
    /// hotplug uevent; a KMS client that probes the connector then finds the new preferred mode. Before the driver has
    /// read a size nothing is raised (it reads one when it probes). True when the driver was told. Callable from any thread.
    /// </summary>
    public bool SetDisplaySize(int width, int height, int dpi = 0)
    {
        lock (_displayLock)
        {
            _display = FitSize(width, height, dpi);
            if (_told is not { } told || told == _display) return false;
            _eventsRead |= EventDisplay;
        }
        _configChanged?.Invoke();
        return true;
    }

    // ---- The device model ----

    int IVirtioDevice.DeviceId => VirtioIdGpu;
    ulong IVirtioDevice.Features => FeatureEdid | (_renderer is null ? 0 : FeatureVirgl);
    /// <summary>The control queue and the cursor queue.</summary>
    IReadOnlyList<int> IVirtioDevice.QueueSizes { get; } = [256, 16];

    void IVirtioDevice.Attach(Action configChanged) => _configChanged = configChanged;

    // struct virtio_gpu_config: events_read, events_clear, num_scanouts, num_capsets
    void IVirtioDevice.ReadConfig(int offset, Span<byte> destination)
    {
        Span<byte> config = stackalloc byte[16];
        lock (_displayLock) BinaryPrimitives.WriteUInt32LittleEndian(config, _eventsRead);
        BinaryPrimitives.WriteUInt32LittleEndian(config[8..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(config[12..], (uint)(_renderer?.Capsets.Count ?? 0));
        if (offset >= config.Length) return;
        config = config[offset..];
        config[..Math.Min(config.Length, destination.Length)].CopyTo(destination);
    }

    void IVirtioDevice.WriteConfig(int offset, ReadOnlySpan<byte> data)
    {
        // events_clear: the bits written are cleared in events_read
        if (offset != 4 || data.Length < 4) return;
        lock (_displayLock) _eventsRead &= ~BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    void IVirtioDevice.SetFeatures(ulong features)
    {
    }

    void IVirtioDevice.Reset()
    {
        if (_renderer is { } renderer)
        {
            // After the commands that were taken before it (whose answers nobody reads any more)
            renderer.Invoke(() =>
            {
                if (!_released) Forget(renderer);
            });
            return;
        }
        Forget(null);
    }

    /// <summary>Everything the driver told is forgotten. On the device's thread.</summary>
    private void Forget(VirglRenderer? renderer)
    {
        if (renderer is not null)
        {
            // Every context and resource of the renderer's goes, and with them its hold on the backings
            renderer.Reset();
            renderer.FencesPending = 0;
        }
        foreach (var resource in _resources.Values) FreeIovec(resource);
        _resources.Clear();
        _contexts.Clear();
        _held.Clear();
        SetScanout(null);
        lock (_displayLock) _eventsRead = 0;
    }

    /// <summary>
    /// The machine is done with the device: the renderer, if it has one, is given back for another machine of the
    /// process. Commands that still come are dropped.
    /// </summary>
    public void Dispose()
    {
        if (_renderer is not { } renderer) return;
        renderer.Invoke(() =>
        {
            if (_released) return;
            Forget(renderer);
            _released = true;
        });
        if (Interlocked.Exchange(ref _renderer, null) is not null) renderer.Release();
    }

    void IVirtioDevice.Notify(Virtqueue queue)
    {
        if (queue.Index == 1)
        {
            // Cursor commands: no answer but the buffer back
            while (queue.Pop() is { } chain)
            {
                Interlocked.Increment(ref _cursorCommands);
                queue.Complete(chain, []);
            }
            return;
        }
        if (_renderer is not { } renderer)
        {
            while (queue.Pop() is { } chain)
            {
                byte[] request = queue.Read(chain);
                Interlocked.Increment(ref _commands);
                queue.Complete(chain, Answer(request));
            }
            return;
        }
        // The commands are read here, where the kernel's memory may be, and run on the renderer's thread
        List<(VirtqChain Chain, byte[] Request)>? batch = null;
        while (queue.Pop() is { } chain) (batch ??= []).Add((chain, queue.Read(chain)));
        if (batch is null) return;
        Interlocked.Add(ref _commands, batch.Count);
        renderer.Post(() =>
        {
            if (_released) return;
            foreach (var (chain, request) in batch) Run(renderer, queue, chain, request);
        });
    }

    /// <summary>One command on the renderer's thread: its answer now, or for a fenced one when the GPU is done.</summary>
    private void Run(VirglRenderer renderer, Virtqueue queue, VirtqChain chain, byte[] request)
    {
        byte[] response = Answer(request);
        if (request.Length >= Header && (U32(request, 4) & FlagFence) != 0 && U32(response, 0) == RespOkNoData)
        {
            // virglrenderer takes 32 bits of the id, and tells them back
            uint fence = (uint)U64(request, 8);
            if (renderer.CreateFence(fence, U32(request, 16)) == 0)
            {
                _held.Add((queue, chain, response, fence));
                renderer.FencesPending = _held.Count;
                Interlocked.Increment(ref _fences);
                return;
            }
        }
        queue.Complete(chain, response);
    }

    /// <summary>
    /// The GPU is done with everything before the fence: the commands that wait for it, or for an earlier one (a
    /// fence may retire without a word when a later one does), are answered. On the renderer's thread.
    /// </summary>
    private void FenceRetired(uint fence)
    {
        for (int i = 0; i < _held.Count;)
        {
            var held = _held[i];
            if ((int)(fence - held.Fence) < 0)
            {
                i++;
                continue;
            }
            _held.RemoveAt(i);
            held.Queue.Complete(held.Chain, held.Response);
        }
        if (_renderer is { } renderer) renderer.FencesPending = _held.Count;
    }

    /// <summary>A command's answer, with the fence of the request in its header.</summary>
    internal byte[] Answer(ReadOnlySpan<byte> request)
    {
        byte[] response;
        try
        {
            response = Execute(request);
        }
        catch (GpuException ex)
        {
            Interlocked.Increment(ref _errors);
            response = Response(ex.Code);
        }
        catch (Exception ex) when (ex is not VirtioException)
        {
            Interlocked.Increment(ref _errors);
            _log($"[host] virtio-gpu: {ex.Message}");
            response = Response(RespErrUnspec);
        }
        if (request.Length >= Header && (U32(request, 4) & FlagFence) != 0)
        {
            // The driver signals the fence when the answer names it
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), U32(response, 4) | (U32(request, 4) & (FlagFence | FlagInfoRingIndex)));
            request.Slice(8, 13).CopyTo(response.AsSpan(8)); // fence_id, ctx_id, ring_idx
        }
        return response;
    }

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    private static ulong U64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);

    /// <summary>A response of <paramref name="size"/> bytes with only the type set.</summary>
    private static byte[] Response(uint type, int size = Header)
    {
        var response = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(response, type);
        return response;
    }

    private byte[] Execute(ReadOnlySpan<byte> request)
    {
        if (request.Length < Header) throw new GpuException(RespErrInvalidParameter, "short command");
        uint type = U32(request, 0);
        switch (type)
        {
            case CmdGetDisplayInfo:
                return DisplayInfo();
            case CmdGetEdid:
            {
                Need(request, Header + 8);
                if (U32(request, Header) != 0) throw new GpuException(RespErrInvalidScanoutId, "edid");
                var response = Response(RespOkEdid, Header + 8 + 1024);
                byte[] edid = MakeEdid(DisplaySize);
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header), (uint)edid.Length);
                edid.CopyTo(response, Header + 8);
                return response;
            }
            case CmdGetCapsetInfo:
            {
                // Without a renderer there are no capsets: every index is past the last
                if (_renderer is not { } renderer) throw new GpuException(RespErrInvalidParameter, "capset index");
                Need(request, Header + 8);
                uint index = U32(request, Header);
                // struct virtio_gpu_resp_capset_info: capset_id, capset_max_version, capset_max_size, padding. Past the
                // last it is a capset of no size (QEMU's answer)
                var response = Response(RespOkCapsetInfo, Header + 16);
                if (index < (uint)renderer.Capsets.Count)
                {
                    var capset = renderer.Capsets[(int)index];
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header), capset.Id);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header + 4), capset.MaxVersion);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header + 8), capset.MaxSize);
                }
                return response;
            }
            case CmdGetCapset:
            {
                var renderer = Renderer3D(type);
                Need(request, Header + 8);
                uint id = U32(request, Header), version = U32(request, Header + 4);
                var capset = renderer.Capsets.FirstOrDefault(c => c.Id == id);
                if (capset.MaxSize == 0) throw new GpuException(RespErrInvalidParameter, "capset id");
                var response = Response(RespOkCapset, Header + (int)capset.MaxSize);
                renderer.FillCaps(id, version, response.AsSpan(Header));
                return response;
            }
            case CmdCtxCreate:
            {
                // struct virtio_gpu_ctx_create: nlen, context_init, debug_name[64]
                var renderer = Renderer3D(type);
                Need(request, Header + 8 + 64);
                uint context = U32(request, 16), nameLength = Math.Min(U32(request, Header), 64);
                if (context == 0 || _contexts.Contains(context)) throw new GpuException(RespErrInvalidContextId, "ctx_create");
                // VIRTIO_GPU_F_CONTEXT_INIT is not offered
                if (U32(request, Header + 4) != 0) throw new GpuException(RespErrInvalidParameter, "context_init");
                if (renderer.ContextCreate(context, request.Slice(Header + 8, (int)nameLength)) != 0) throw new GpuException(RespErrUnspec, "ctx_create");
                _contexts.Add(context);
                return Response(RespOkNoData);
            }
            case CmdCtxDestroy:
            {
                var renderer = Renderer3D(type);
                uint context = U32(request, 16);
                if (!_contexts.Remove(context)) throw new GpuException(RespErrInvalidContextId, "ctx_destroy");
                renderer.ContextDestroy(context);
                return Response(RespOkNoData);
            }
            case CmdCtxAttachResource:
            case CmdCtxDetachResource:
            {
                var renderer = Renderer3D(type);
                Need(request, Header + 8);
                uint context = U32(request, 16);
                if (!_contexts.Contains(context)) throw new GpuException(RespErrInvalidContextId, "ctx_resource");
                // A 2D (dumb) resource is the 2D model's: the renderer does not know it
                var resource = Find(U32(request, Header));
                if (!resource.Virgl) return Response(RespOkNoData);
                if (type == CmdCtxAttachResource) renderer.ContextAttachResource(context, resource.Id);
                else renderer.ContextDetachResource(context, resource.Id);
                return Response(RespOkNoData);
            }
            case CmdResourceCreate3D:
            {
                // struct virtio_gpu_resource_create_3d: resource_id, target, format, bind, width, height, depth,
                // array_size, last_level, nr_samples, flags, padding
                var renderer = Renderer3D(type);
                Need(request, Header + 48);
                var args = new VirglRenderer.ResourceCreateArgs
                {
                    Handle = U32(request, Header),
                    Target = U32(request, Header + 4),
                    Format = U32(request, Header + 8),
                    Bind = U32(request, Header + 12),
                    Width = U32(request, Header + 16),
                    Height = U32(request, Header + 20),
                    Depth = U32(request, Header + 24),
                    ArraySize = U32(request, Header + 28),
                    LastLevel = U32(request, Header + 32),
                    Samples = U32(request, Header + 36),
                    Flags = U32(request, Header + 40),
                };
                if (args.Handle == 0 || _resources.ContainsKey(args.Handle)) throw new GpuException(RespErrInvalidResourceId, "create_3d");
                if (args.Width > int.MaxValue || args.Height > int.MaxValue) throw new GpuException(RespErrInvalidParameter, "create_3d");
                if (renderer.ResourceCreate(args) != 0) throw new GpuException(RespErrInvalidParameter, "create_3d");
                _resources.Add(args.Handle, new Resource(args.Handle, args.Format, (int)args.Width, (int)args.Height)
                {
                    Virgl = true,
                    // PIPE_TEXTURE_2D (2) or PIPE_TEXTURE_RECT (5), one sample, of a size a picture may have
                    Flat = args.Target is 2 or 5 && args.Samples <= 1 && args.Width is > 0 and <= MaxSide && args.Height is > 0 and <= MaxSide,
                });
                return Response(RespOkNoData);
            }
            case CmdTransferToHost3D:
            case CmdTransferFromHost3D:
            {
                // struct virtio_gpu_transfer_host_3d: box (x, y, z, w, h, d), offset u64, resource_id, level, stride, layer_stride
                var renderer = Renderer3D(type);
                Need(request, Header + 48);
                var resource = Find(U32(request, Header + 32));
                if (!resource.Virgl) throw new GpuException(RespErrInvalidResourceId, "a 3D transfer of a 2D resource");
                var box = MemoryMarshal.Read<VirglRenderer.Box>(request[Header..]);
                ulong offset = U64(request, Header + 24);
                uint context = U32(request, 16), level = U32(request, Header + 36), stride = U32(request, Header + 40), layerStride = U32(request, Header + 44);
                int result = type == CmdTransferToHost3D
                    ? renderer.TransferWrite(resource.Id, context, level, stride, layerStride, box, offset)
                    : renderer.TransferRead(resource.Id, context, level, stride, layerStride, box, offset);
                if (result != 0) throw new GpuException(RespErrUnspec, "transfer_3d");
                return Response(RespOkNoData);
            }
            case CmdSubmit3D:
            {
                // struct virtio_gpu_cmd_submit: size, padding, then the context's commands
                var renderer = Renderer3D(type);
                Need(request, Header + 8);
                uint context = U32(request, 16), size = U32(request, Header);
                if (!_contexts.Contains(context)) throw new GpuException(RespErrInvalidContextId, "submit_3d");
                if (size > (uint)(request.Length - Header - 8)) throw new GpuException(RespErrInvalidParameter, "submit_3d size");
                Interlocked.Increment(ref _submits);
                Interlocked.Add(ref _submitBytes, size);
                // The commands start at offset 32 of an array, a multiple of 8 as the renderer wants it
                if (renderer.Submit(context, request.Slice(Header + 8, (int)size)) != 0) throw new GpuException(RespErrUnspec, "submit_3d");
                return Response(RespOkNoData);
            }
            case CmdResourceCreate2D:
            {
                Need(request, Header + 16);
                uint id = U32(request, Header), format = U32(request, Header + 4), width = U32(request, Header + 8), height = U32(request, Header + 12);
                if (id == 0 || _resources.ContainsKey(id)) throw new GpuException(RespErrInvalidResourceId, "create_2d");
                if (ChannelOrder(format) is null || width == 0 || height == 0 || width > MaxSide || height > MaxSide)
                    throw new GpuException(RespErrInvalidParameter, "create_2d");
                _resources.Add(id, new Resource(id, format, (int)width, (int)height));
                return Response(RespOkNoData);
            }
            case CmdResourceUnref:
            {
                Need(request, Header + 8);
                var resource = Find(U32(request, Header));
                if (_scanout?.Resource == resource) SetScanout(null);
                _resources.Remove(resource.Id);
                if (resource.Virgl && _renderer is { } renderer)
                {
                    // QEMU's order: the renderer lets go of the backing first
                    renderer.ResourceDetachBacking(resource.Id);
                    FreeIovec(resource);
                    renderer.ResourceUnref(resource.Id);
                }
                return Response(RespOkNoData);
            }
            case CmdResourceAttachBacking:
            {
                Need(request, Header + 8);
                var resource = Find(U32(request, Header));
                uint entries = U32(request, Header + 4);
                if (entries > (uint)(request.Length - Header - 8) / 16) throw new GpuException(RespErrInvalidParameter, "attach_backing");
                ulong size = _memory().Size;
                var backing = new VirtqBuffer[entries];
                var starts = new long[entries];
                long total = 0;
                for (int i = 0; i < backing.Length; i++)
                {
                    int at = Header + 8 + 16 * i;
                    ulong address = U64(request, at);
                    uint length = U32(request, at + 8);
                    if (address > size || length > size - address) throw new GpuException(RespErrInvalidParameter, "backing outside memory");
                    backing[i] = new VirtqBuffer(address, length);
                    starts[i] = total;
                    total += length;
                }
                if (resource.Virgl)
                {
                    // The renderer reads and writes the guest's pages themselves
                    if (resource.Iovec != 0) throw new GpuException(RespErrUnspec, "attach_backing: the resource has a backing");
                    if (backing.Length > 0) AttachIovec(Renderer3D(type), resource, backing);
                    return Response(RespOkNoData);
                }
                resource.Backing = backing;
                resource.Starts = starts;
                return Response(RespOkNoData);
            }
            case CmdResourceDetachBacking:
            {
                Need(request, Header + 8);
                var resource = Find(U32(request, Header));
                if (resource.Virgl && _renderer is { } renderer)
                {
                    renderer.ResourceDetachBacking(resource.Id);
                    FreeIovec(resource);
                }
                resource.Backing = null;
                resource.Starts = [];
                return Response(RespOkNoData);
            }
            case CmdSetScanout:
            {
                Need(request, Header + 24);
                uint scanout = U32(request, Header + 16), id = U32(request, Header + 20);
                if (scanout != 0) throw new GpuException(RespErrInvalidScanoutId, "set_scanout");
                if (id == 0 || U32(request, Header + 8) == 0 || U32(request, Header + 12) == 0)
                {
                    SetScanout(null);
                    return Response(RespOkNoData);
                }
                var resource = Find(id);
                var r = Rectangle(request, Header, resource, "set_scanout rect");
                if (resource.Virgl)
                {
                    // A KMS client's GL framebuffer: its picture comes back from the GPU, now and at each flush
                    if (!resource.Flat || ChannelOrder(resource.Format) is null) throw new GpuException(RespErrInvalidParameter, "set_scanout: not a picture");
                    byte[] host = resource.Host ??= new byte[resource.Width * resource.Height * 4];
                    lock (host) ReadBack(Renderer3D(type), resource, host, opaque: false);
                }
                else if (resource.Host is null)
                {
                    resource.Host = new byte[resource.Width * resource.Height * 4];
                    Transfer(resource, new GpuRectangle(0, 0, resource.Width, resource.Height), 0);
                }
                SetScanout(new ScanoutState(resource, r));
                return Response(RespOkNoData);
            }
            case CmdTransferToHost2D:
            {
                Need(request, Header + 32);
                var resource = Find(U32(request, Header + 24));
                if (resource.Virgl) throw new GpuException(RespErrInvalidResourceId, "a 2D transfer of a 3D resource");
                var r = Rectangle(request, Header, resource, "transfer rect");
                ulong offset = U64(request, Header + 16);
                if (offset > int.MaxValue) throw new GpuException(RespErrInvalidParameter, "transfer offset");
                Interlocked.Increment(ref _transfers);
                if (resource.Host is not null) Transfer(resource, r, (long)offset);
                return Response(RespOkNoData);
            }
            case CmdResourceFlush:
            {
                Need(request, Header + 24);
                var resource = Find(U32(request, Header + 16));
                if (_scanout?.Resource == resource)
                {
                    Interlocked.Increment(ref _flushes);
                    if (resource.Virgl && _renderer is { } renderer && resource.Host is { } host)
                    {
                        lock (host) ReadBack(renderer, resource, host, opaque: false);
                    }
                    // A flush may name more than the resource has (the whole plane): what a listener gets is inside it
                    long x = Math.Min(U32(request, Header), (uint)resource.Width), y = Math.Min(U32(request, Header + 4), (uint)resource.Height);
                    var r = new GpuRectangle((int)x, (int)y, (int)Math.Min(U32(request, Header + 8), resource.Width - x), (int)Math.Min(U32(request, Header + 12), resource.Height - y));
                    Raise(() => Flushed?.Invoke(r));
                }
                return Response(RespOkNoData);
            }
            default:
                // Blobs, UUIDs
                throw new GpuException(RespErrUnspec, $"command 0x{type:x}");
        }
    }

    private VirglRenderer Renderer3D(uint type) => _renderer ?? throw new GpuException(RespErrUnspec, $"command 0x{type:x} without 3D");

    /// <summary>Gives the renderer the resource's backing: an iovec of the guest's pages, which stay where they are.</summary>
    private unsafe void AttachIovec(VirglRenderer renderer, Resource resource, VirtqBuffer[] backing)
    {
        var iov = (VirglRenderer.Iovec*)NativeMemory.Alloc((nuint)backing.Length, (nuint)sizeof(VirglRenderer.Iovec));
        byte* memory = _memory().Pointer;
        for (int i = 0; i < backing.Length; i++) iov[i] = new VirglRenderer.Iovec { Base = memory + backing[i].Address, Length = backing[i].Length };
        if (renderer.ResourceAttachBacking(resource.Id, iov, backing.Length) != 0)
        {
            NativeMemory.Free(iov);
            throw new GpuException(RespErrUnspec, "attach_backing");
        }
        resource.Iovec = (nint)iov;
    }

    // After the renderer let go of it
    private static unsafe void FreeIovec(Resource resource)
    {
        if (resource.Iovec == 0) return;
        NativeMemory.Free((void*)resource.Iovec);
        resource.Iovec = 0;
    }

    /// <summary>
    /// Reads a flat 3D resource back from the GPU into <paramref name="destination"/> as B, G, R and a fourth byte,
    /// which is the alpha, 0xFF with <paramref name="opaque"/>, and for a format of blue, green, red order without
    /// either whatever the resource has there.
    /// </summary>
    private void ReadBack(VirglRenderer renderer, Resource resource, byte[] destination, bool opaque)
    {
        var pixels = destination.AsSpan(0, resource.Width * resource.Height * 4);
        renderer.ReadPixels(resource.Id, resource.Width, resource.Height, pixels);
        Interlocked.Increment(ref _readbacks);
        Arrange(pixels, resource.Format, opaque);
    }

    /// <summary>
    /// Makes pixels of a format of <see cref="ChannelOrder"/>'s B, G, R and a fourth byte in place: the alpha, or
    /// 0xFF with <paramref name="opaque"/> (without it, a format of that order keeps whatever it has there).
    /// </summary>
    private static void Arrange(Span<byte> pixels, uint format, bool opaque)
    {
        var (blue, green, red) = ChannelOrder(format)!.Value;
        if ((blue, green, red) == (0, 1, 2))
        {
            if (!opaque) return;
            var words = MemoryMarshal.Cast<byte, uint>(pixels);
            int at = 0;
            if (System.Numerics.Vector.IsHardwareAccelerated)
            {
                var alpha = new System.Numerics.Vector<uint>(0xFF000000);
                for (; at <= words.Length - System.Numerics.Vector<uint>.Count; at += System.Numerics.Vector<uint>.Count)
                    (new System.Numerics.Vector<uint>(words[at..]) | alpha).CopyTo(words[at..]);
            }
            for (; at < words.Length; at++) words[at] |= 0xFF000000;
            return;
        }
        // The byte that is none of the three
        int fourth = 6 - blue - green - red;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i + blue], g = pixels[i + green], r = pixels[i + red], a = opaque ? (byte)0xFF : pixels[i + fourth];
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = a;
        }
    }

    /// <summary>Puts the rows of <paramref name="stride"/> bytes in the opposite order.</summary>
    private static void FlipRows(Span<byte> pixels, int stride)
    {
        byte[] row = System.Buffers.ArrayPool<byte>.Shared.Rent(stride);
        var kept = row.AsSpan(0, stride);
        for (int top = 0, bottom = pixels.Length / stride - 1; top < bottom; top++, bottom--)
        {
            var first = pixels.Slice(top * stride, stride);
            var last = pixels.Slice(bottom * stride, stride);
            first.CopyTo(kept);
            last.CopyTo(first);
            kept.CopyTo(last);
        }
        System.Buffers.ArrayPool<byte>.Shared.Return(row);
    }

    /// <summary>A format of <see cref="ChannelOrder"/>'s has alpha (else its fourth byte means nothing).</summary>
    private static bool HasAlpha(uint format) => format is 1 or 3 or 67 or 121;

    private static void Need(ReadOnlySpan<byte> request, int length)
    {
        if (request.Length < length) throw new GpuException(RespErrInvalidParameter, $"command 0x{U32(request, 0):x}: {request.Length} bytes");
    }

    private Resource Find(uint id)
        => _resources.TryGetValue(id, out var resource) ? resource : throw new GpuException(RespErrInvalidResourceId, $"resource {id}");

    /// <summary>struct virtio_gpu_rect at <paramref name="at"/>, which must be inside the resource.</summary>
    private static GpuRectangle Rectangle(ReadOnlySpan<byte> request, int at, Resource resource, string what)
    {
        ulong x = U32(request, at), y = U32(request, at + 4), width = U32(request, at + 8), height = U32(request, at + 12);
        if (x + width > (ulong)resource.Width || y + height > (ulong)resource.Height) throw new GpuException(RespErrInvalidParameter, what);
        return new GpuRectangle((int)x, (int)y, (int)width, (int)height);
    }

    // A listener's failure is not the guest's
    private void Raise(Action notify)
    {
        try
        {
            notify();
        }
        catch (Exception ex)
        {
            _log($"[host] virtio-gpu: a listener failed: {ex.Message}");
        }
    }

    private byte[] DisplayInfo()
    {
        // struct virtio_gpu_resp_display_info: pmodes[16] { rect, enabled u32, flags u32 }
        var response = Response(RespOkDisplayInfo, Header + MaxScanouts * 24);
        (int Width, int Height, int Dpi) size;
        lock (_displayLock) _told = size = _display;
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header + 8), (uint)size.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header + 12), (uint)size.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(Header + 16), 1); // enabled
        return response;
    }

    private void SetScanout(ScanoutState? scanout)
    {
        var was = _scanout;
        // The same picture again (a commit that set the scanout without a change): nothing to tell
        if (was == scanout) return;
        _scanout = scanout;
        Raise(() => ScanoutChanged?.Invoke());
    }

    /// <summary>
    /// The byte offsets of blue, green and red in a pixel of a virtio_gpu_formats format (4 bytes a pixel; the same
    /// numbers as virgl's), or null for a format the device does not take.
    /// </summary>
    private static (int Blue, int Green, int Red)? ChannelOrder(uint format) => format switch
    {
        1 or 2 => (0, 1, 2),     // B8G8R8A8_UNORM, B8G8R8X8_UNORM
        3 or 4 => (3, 2, 1),     // A8R8G8B8_UNORM, X8R8G8B8_UNORM
        67 or 134 => (2, 1, 0),  // R8G8B8A8_UNORM, R8G8B8X8_UNORM
        68 or 121 => (1, 2, 3),  // X8B8G8R8_UNORM, A8B8G8R8_UNORM
        _ => null,
    };

    /// <summary>
    /// TRANSFER_TO_HOST_2D: the rectangle's rows from the backing (row h at <paramref name="offset"/> + h * stride,
    /// stride = width * 4) into the host's copy.
    /// </summary>
    private void Transfer(Resource resource, GpuRectangle r, long offset)
    {
        byte[] host = resource.Host!;
        if (resource.Backing is not { Length: > 0 }) return;
        var mem = _memory();
        int stride = resource.Width * 4, row = r.Width * 4;
        var (blue, green, red) = ChannelOrder(resource.Format)!.Value;
        bool direct = (blue, green, red) == (0, 1, 2);
        byte[]? converted = direct ? null : new byte[row];
        lock (host)
        {
            for (int h = 0; h < r.Height; h++)
            {
                var destination = host.AsSpan((r.Y + h) * stride + r.X * 4, row);
                if (direct)
                {
                    Gather(resource, mem, offset + (long)h * stride, destination);
                    continue;
                }
                Gather(resource, mem, offset + (long)h * stride, converted);
                for (int i = 0; i < row; i += 4)
                {
                    destination[i] = converted![i + blue];
                    destination[i + 1] = converted[i + green];
                    destination[i + 2] = converted[i + red];
                    destination[i + 3] = 0xFF;
                }
            }
        }
        Interlocked.Add(ref _transferBytes, (long)row * r.Height);
    }

    /// <summary>Copies the backing's bytes at <paramref name="offset"/> on (bytes past the backing stay as they are).</summary>
    private static void Gather(Resource resource, LinearMemory mem, long offset, Span<byte> destination)
    {
        var backing = resource.Backing!;
        long[] starts = resource.Starts;
        // The last entry that starts at or before the offset
        int lo = 0, hi = starts.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (starts[mid] <= offset) lo = mid;
            else hi = mid - 1;
        }
        for (int i = lo; destination.Length > 0 && i < backing.Length; i++)
        {
            long skip = offset - starts[i];
            if (skip >= backing[i].Length) continue;
            int n = (int)Math.Min(destination.Length, backing[i].Length - skip);
            mem.Read(backing[i].Address + (ulong)skip, destination[..n]);
            destination = destination[n..];
            offset += n;
        }
    }

    // ---- The display's size and its EDID ----

    // CVT reduced blanking: the vertical blanking lines of a mode `height` lines high at 60 Hz
    private static int VerticalBlanking(int height) => Math.Max(15, (int)Math.Ceiling(460e-6 * 60 * (height + 3) / (1 - 460e-6 * 60)));

    // The EDID's pixel clock in 10 kHz units: (width + 160) x (height + blanking) at 60 Hz
    private static int PixelClock(int width, int height) => (int)Math.Round((width + 160) * (double)(height + VerticalBlanking(height)) * 60 / 10000);

    /// <summary>
    /// The size the device offers for a wanted one (GET_DISPLAY_INFO and GET_EDID agree): 64 to 4095 a side (an EDID
    /// detailed timing has 12 bits a side, and Linux ignores one under 64), and shrunk with its aspect kept until its
    /// 60 Hz pixel clock fits the EDID's 16 bits (655.35 MHz: about 3840x2400). Odd sizes stay as they are: the mode
    /// comes from the EDID, not from a CVT calculation that would round the width down to a multiple of 8.
    /// </summary>
    public static (int Width, int Height, int Dpi) FitSize(int width, int height, int dpi = 0)
    {
        int w = width > 0 ? width : 640, h = height > 0 ? height : 480;
        if (w > 4095 || h > 4095)
        {
            double k = Math.Min(4095.0 / w, 4095.0 / h);
            w = Math.Min(4095, (int)Math.Round(w * k));
            h = Math.Min(4095, (int)Math.Round(h * k));
        }
        w = Math.Max(64, w);
        h = Math.Max(64, h);
        while (PixelClock(w, h) > 0xFFFF)
        {
            w = Math.Max(64, (int)(w * 0.99));
            h = Math.Max(64, (int)(h * 0.99));
        }
        return (w, h, Math.Max(0, dpi));
    }

    /// <summary>
    /// An EDID 1.4 base block for one mode at 60 Hz (CVT reduced blanking timings), with the physical size from the
    /// dots per inch when they are known, named "Nunkernel". The size must fit (<see cref="FitSize"/>).
    /// </summary>
    internal static byte[] MakeEdid((int Width, int Height, int Dpi) size)
    {
        var e = new byte[128];
        new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(e, 0);
        // Manufacturer "NUN" (5 bits a letter), product 1, serial 0, week 1 of 2026
        int id = (14 << 10) | (21 << 5) | 14;
        e[8] = (byte)(id >> 8);
        e[9] = (byte)id;
        e[10] = 1;
        e[16] = 1;
        e[17] = 2026 - 1990;
        e[18] = 1;
        e[19] = 4;
        e[20] = 0xA5; // digital, 8 bits a colour, DisplayPort
        int w = Math.Min(4095, size.Width), h = Math.Min(4095, size.Height);
        int mmW = size.Dpi > 0 ? (int)Math.Round(size.Width * 25.4 / size.Dpi) : 0, mmH = size.Dpi > 0 ? (int)Math.Round(size.Height * 25.4 / size.Dpi) : 0;
        e[21] = (byte)Math.Min(255, (int)Math.Round(mmW / 10.0));
        e[22] = (byte)Math.Min(255, (int)Math.Round(mmH / 10.0));
        e[23] = 120;  // gamma 2.2
        e[24] = 0x06; // RGB 4:4:4, sRGB by default, the preferred timing first
        new byte[] { 0xEE, 0x91, 0xA3, 0x54, 0x4C, 0x99, 0x26, 0x0F, 0x50, 0x54 }.CopyTo(e, 25); // sRGB chromaticity
        for (int i = 38; i < 54; i++) e[i] = 1; // no standard timings
        // The detailed timing: CVT reduced blanking
        const int hBlank = 160, hFront = 48, hSync = 32, vFront = 3, vSync = 6;
        int vBlank = VerticalBlanking(h);
        int clock = Math.Min(0xFFFF, PixelClock(w, h));
        const int d = 54;
        e[d] = (byte)clock;
        e[d + 1] = (byte)(clock >> 8);
        e[d + 2] = (byte)w;
        e[d + 3] = hBlank & 0xFF;
        e[d + 4] = (byte)(((w >> 8) << 4) | (hBlank >> 8));
        e[d + 5] = (byte)h;
        e[d + 6] = (byte)vBlank;
        e[d + 7] = (byte)(((h >> 8) << 4) | (vBlank >> 8));
        e[d + 8] = hFront;
        e[d + 9] = hSync;
        e[d + 10] = (vFront << 4) | vSync;
        e[d + 11] = 0;
        int dw = Math.Min(4095, mmW), dh = Math.Min(4095, mmH);
        e[d + 12] = (byte)dw;
        e[d + 13] = (byte)dh;
        e[d + 14] = (byte)(((dw >> 8) << 4) | (dh >> 8));
        e[d + 17] = 0x1A; // digital separate sync, +hsync, -vsync
        // The monitor's name
        const int n = 72;
        new byte[] { 0, 0, 0, 0xFC, 0 }.CopyTo(e, n);
        "Nunkernel\n   "u8.CopyTo(e.AsSpan(n + 5));
        // Two dummy descriptors
        new byte[] { 0, 0, 0, 0x10, 0 }.CopyTo(e, 90);
        new byte[] { 0, 0, 0, 0x10, 0 }.CopyTo(e, 108);
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += e[i];
        e[127] = (byte)((256 - (sum & 0xFF)) & 0xFF);
        return e;
    }
}
