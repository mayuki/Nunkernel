using System.Buffers.Binary;
using System.Text;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Wayland;

/// <summary>
/// A Wayland compositor for apps behind the guest's relay (wlandr): the protocol's server side, with no UI of its own.
/// The embedder shows its windows (<see cref="ToplevelCreated"/>), feeds it input and ticks its frame clock.
/// </summary>
/// <remarks>
/// Not thread-safe: every member is called on one thread (a UI thread), the link's messages included
/// (<see cref="HandleMessage"/>). Events go out in one link message at the end of each call.
/// </remarks>
public sealed class WaylandCompositor : ILinkFrameHandler
{
    private readonly Dictionary<uint, WaylandClient> _clients = [];
    private readonly Dictionary<(uint Conn, uint Handle), IBufferHandle?> _handles = [];
    private readonly LinkMessageBuilder _builder = new();
    private readonly List<Global> _globals = [];
    private readonly List<XdgToplevel> _toplevels = [];
    private readonly HashSet<WlSurface> _frameSurfaces = [];
    private readonly HashSet<WlSurface> _forceFull = [];
    private readonly HashSet<uint> _features = [];
    private readonly Dictionary<XdgSurface, bool> _configures = [];
    private readonly List<Action> _notices = [];
    private readonly List<Action> _requests = [];
    private readonly HashSet<object> _updates = [];
    private readonly HashSet<XdgToplevel> _properties = [];
    private ILinkSender? _link;
    private IBufferSource? _bufferSource;
    private IGpuSource? _gpuSource;
    // What the link's relay said of GPU clients' buffers: the formats it takes, and how their commits travel
    // (0: as pixels, like wl_shm's; else the COMMIT kind)
    private DmabufFormats? _dmabufFormats;
    private uint _dmabufKind;
    private bool _dmabufRefused, _gpuReadFailed;
    private int _depth;
    private bool _flushing;
    private uint _serial;
    private uint? _pipeToken;
    private OutputInfo _output = new();
    private string _keymapLayout = "us";
    private long _commits, _bytesCopied, _protocolErrors;
    private long _messages, _messageTicks, _copyTicks, _ticks, _frameCallbacks, _frameWaitTicks;

    public WaylandCompositor()
    {
        Seat = new Seat(this);
        Popups = new PopupGrabs(this);
        DataDevices = new DataDevices(this);
        KeymapText = Encoding.UTF8.GetBytes(Keymaps.Build(_keymapLayout));
        uint name = 1;
        void Add(string iface, uint version, Func<WaylandClient, uint, uint, Resource> bind) => _globals.Add(new Global(name++, iface, version, bind));
        Add("wl_compositor", 6, (c, id, v) => new WlCompositor(c, id, v));
        Add("wl_subcompositor", 1, (c, id, _) => new WlSubcompositor(c, id));
        Add("wl_shm", 2, (c, id, v) => new WlShm(c, id, v));
        Add("wl_output", 4, (c, id, v) => new WlOutput(c, id, v));
        Add("wl_seat", 9, (c, id, v) => new WlSeat(c, id, v));
        Add("wl_data_device_manager", 3, (c, id, v) => new WlDataDeviceManager(c, id, v));
        Add("xdg_wm_base", 6, (c, id, v) => new XdgWmBase(c, id, v));
        Add("zxdg_decoration_manager_v1", 1, (c, id, v) => new DecorationManager(c, id, v));
        Add("wp_viewporter", 1, (c, id, v) => new Viewporter(c, id, v));
        Add("wp_fractional_scale_manager_v1", 1, (c, id, v) => new FractionalScaleManager(c, id, v));
        Add("wp_cursor_shape_manager_v1", 1, (c, id, v) => new CursorShapeManager(c, id, v));
        _globals.Add(new Global(name++, "zwp_linux_dmabuf_v1", 4, (c, id, v) => new LinuxDmabuf(c, id, v), () => Dmabuf is not null));
    }

    internal IEnumerable<Global> Globals => _globals.Where(g => g.Offered?.Invoke() ?? true);

    /// <summary>
    /// The formats GPU clients may use, when linux-dmabuf is offered on this link: its relay takes dmabufs and the
    /// compositor can show their commits (as pixels in the link, or with the embedder's <see cref="IGpuSource"/>).
    /// </summary>
    internal DmabufFormats? Dmabuf => _dmabufFormats is not null && DmabufShowable ? _dmabufFormats : null;

    private bool DmabufShowable => _dmabufKind switch
    {
        0 or 1 => true,
        2 => _gpuSource is not null,
        _ => false,
    };

    /// <summary>Whether apps are offered linux-dmabuf (GPU clients render on the GPU) on the link there is.</summary>
    public bool OffersDmabuf => Dmabuf is not null;
    internal Seat Seat { get; }
    internal PopupGrabs Popups { get; }
    internal DataDevices DataDevices { get; }

    /// <summary>Where the compositor's log goes (protocol errors, link trouble).</summary>
    public Action<string>? Logger { get; set; }

    /// <summary>Logs every request to an unknown object and every selection change too.</summary>
    public bool Verbose { get; set; }

    /// <summary>The scale surfaces start with until their window says (the primary monitor's DPI scale).</summary>
    public double DefaultScale { get; set; } = 1.0;

    /// <summary>Lets apps that ask for client-side decorations draw their own frame (else every window gets the host's).</summary>
    public bool HonorClientSideDecorations { get; set; } = true;

    public int RepeatRate { get; set; } = 30;
    public int RepeatDelay { get; set; } = 500;

    internal byte[] KeymapText { get; private set; }
    internal uint LastInputSerial { get; set; }

    public IReadOnlyCollection<WaylandClient> Clients => _clients.Values;
    public IReadOnlyList<XdgToplevel> Toplevels => _toplevels;
    public bool IsLinked => _link is not null;
    public CursorImage Cursor => Seat.Cursor;
    public WlSurface? KeyboardFocus => Seat.KeyboardFocus;
    public WlSurface? PointerFocus => Seat.PointerFocus;

    /// <summary>Whether a popup holds a grab (a menu is open).</summary>
    public bool PopupGrabActive => Popups.Top is not null;

    /// <summary>A window was created (not shown yet: wait for its <see cref="XdgToplevel.Mapped"/>).</summary>
    public event Action<XdgToplevel>? ToplevelCreated;
    public event Action<XdgPopup>? PopupCreated;
    public event Action<CursorImage>? CursorChanged;
    public event Action<WaylandClient>? ClientConnected;
    public event Action<WaylandClient>? ClientDisconnected;
    /// <summary>The link went away (the relay disconnected).</summary>
    public event Action? LinkDetached;

    public OutputInfo Output
    {
        get => _output;
        set
        {
            if (value == _output) return;
            _output = value;
            using (Batch())
                foreach (var c in _clients.Values)
                    foreach (var o in c.Outputs.ToArray()) o.SendAll();
        }
    }

    /// <summary>The keyboard layout apps get: "us" or "jp".</summary>
    public string KeymapLayout
    {
        get => _keymapLayout;
        set
        {
            if (value == _keymapLayout) return;
            _keymapLayout = value;
            KeymapText = Encoding.UTF8.GetBytes(Keymaps.Build(value));
            using (Batch())
                foreach (var c in _clients.Values)
                    foreach (var k in c.Keyboards.ToArray()) k.Keymap(KeymapText);
        }
    }

    public string Statistics => $"{_clients.Count} clients, {_handles.Count} handles, {_commits} commits, {_bytesCopied / (1024 * 1024)} MiB copied, {_protocolErrors} protocol errors";

    /// <summary>Where the compositor's time goes, since it was made: for telling a slow app from a slow compositor.</summary>
    public CompositorCounters Counters => new(_messages, System.Diagnostics.Stopwatch.GetElapsedTime(0, _messageTicks).TotalMilliseconds,
        _commits, _bytesCopied, System.Diagnostics.Stopwatch.GetElapsedTime(0, _copyTicks).TotalMilliseconds,
        _ticks, _frameCallbacks, System.Diagnostics.Stopwatch.GetElapsedTime(0, _frameWaitTicks).TotalMilliseconds);

    // ---- The link ----

    /// <summary>
    /// Starts serving a link (a relay connected); a link that was there is detached first. With a
    /// <paramref name="gpuSource"/>, GPU clients of a relay that names their buffers by GPU resource are offered
    /// linux-dmabuf.
    /// </summary>
    public void AttachLink(ILinkSender sender, IBufferSource? bufferSource, IGpuSource? gpuSource = null)
    {
        if (_link is not null) DetachLink();
        _link = sender;
        _bufferSource = bufferSource;
        _gpuSource = gpuSource;
        _features.Clear();
        _dmabufFormats = null;
        _dmabufKind = 0;
        _dmabufRefused = _gpuReadFailed = false;
        Log("link attached");
    }

    /// <summary>The relay went away: its apps are gone.</summary>
    public void DetachLink()
    {
        if (_link is null) return;
        using (Batch())
        {
            foreach (var conn in _clients.Keys.ToArray()) RemoveClient(conn, sendClose: false);
            foreach (var h in _handles.Values) h?.Dispose();
            _handles.Clear();
            _builder.Take();
            _link = null;
        }
        Log("link detached");
        LinkDetached?.Invoke();
    }

    /// <summary>Handles one link message from the relay.</summary>
    public void HandleMessage(byte[] message)
    {
        if (_link is null) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        using (Batch())
        {
            try
            {
                LinkFrameParser.Parse(message, this);
            }
            catch (InvalidDataException ex)
            {
                Log($"link: bad message ({message.Length} bytes): {ex.Message}");
            }
        }
        _messages++;
        _messageTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
    }

    void ILinkFrameHandler.OnConnOpen(uint conn)
    {
        if (conn == 0 || _clients.ContainsKey(conn))
        {
            Log($"link: CONN_OPEN of conn {conn}, which is open already");
            return;
        }
        var client = new WaylandClient(this, conn);
        _clients[conn] = client;
        Trace($"conn {conn}: open");
        QueueNotice(() => ClientConnected?.Invoke(client));
    }

    void ILinkFrameHandler.OnConnClose(uint conn)
    {
        Trace($"conn {conn}: closed");
        RemoveClient(conn, sendClose: false);
    }

    void ILinkFrameHandler.OnConnScale(uint conn, uint scale)
    {
        if (_clients.TryGetValue(conn, out var c)) c.ScaleOverride = (int)Math.Min(scale, 8);
    }

    void ILinkFrameHandler.OnWire(uint conn, ReadOnlySpan<byte> bytes)
    {
        if (!_clients.TryGetValue(conn, out var client)) return; // closed meanwhile
        Dispatch(client, bytes);
    }

    void ILinkFrameHandler.OnFdMsg(uint conn, uint kind, ReadOnlySpan<byte> wire, ReadOnlySpan<byte> aux)
    {
        if (!_clients.TryGetValue(conn, out var client))
        {
            if (kind == FdKind.Pipe && aux.Length >= 4) ClosePipe(conn, BinaryPrimitives.ReadUInt32LittleEndian(aux));
            return;
        }
        switch (kind)
        {
            case FdKind.ShmPool:
                Dispatch(client, wire);
                break;
            case FdKind.Dmabuf when Dmabuf is not null:
                // zwp_linux_buffer_params_v1.add: the relay kept the plane's fd
                Dispatch(client, wire);
                break;
            case FdKind.Pipe:
            {
                if (aux.Length < 4)
                {
                    Log($"conn {conn}: pipe FDMSG without a token");
                    return;
                }
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(aux);
                _pipeToken = token;
                Dispatch(client, wire);
                // A receive the compositor could not route (an unknown offer) is answered with EOF
                if (_pipeToken is { } left && !client.IsClosed) ClosePipe(client, left);
                _pipeToken = null;
                break;
            }
            default:
                // dmabuf was not advertised; pipe_read is never asked for
                KillClient(client, new ProtocolErrorException(1, 0, $"unsupported fd kind {kind}"));
                break;
        }
    }

    void ILinkFrameHandler.OnHandleOpen(uint conn, uint handle, uint kind, ReadOnlySpan<byte> bytes)
    {
        IBufferHandle? h = null;
        if (_bufferSource is null) Log($"conn {conn}: handle {handle} of kind {kind} with no buffer source");
        else
        {
            try
            {
                h = _bufferSource.Open(kind, bytes);
            }
            catch (Exception ex)
            {
                Log($"conn {conn}: handle {handle} (kind {kind}) cannot be opened: {ex.Message}");
            }
        }
        if (_handles.Remove((conn, handle), out var old)) old?.Dispose();
        _handles[(conn, handle)] = h;
    }

    void ILinkFrameHandler.OnHandleClose(uint conn, uint handle)
    {
        if (_handles.Remove((conn, handle), out var h)) h?.Dispose();
    }

    void ILinkFrameHandler.OnCommit(in CommitFrame commit)
    {
        _commits++;
        try
        {
            if (!_clients.TryGetValue(commit.Conn, out var client) || client.Find(commit.Surface) is not WlSurface surface) return;
            if (commit.TryGetGpu(out var gpu))
            {
                ShowGpu(surface, gpu, commit);
                return;
            }
            if (!commit.TryGetShm(out uint handleId, out uint offset, out int width, out int height, out int stride, out uint format))
            {
                Trace($"conn {commit.Conn}: commit {commit.Serial} of kind {commit.Kind} not shown");
                _forceFull.Add(surface);
                return;
            }
            if (!_handles.TryGetValue((commit.Conn, handleId), out var handle) || handle is null)
            {
                _forceFull.Add(surface);
                return;
            }
            var content = surface.Content;
            bool full = content is null || content.Width != width || content.Height != height || _forceFull.Remove(surface);
            if (content is null || content.Width != width || content.Height != height)
            {
                content = new SurfaceContent(width, height, format == WlShm.FormatXrgb8888);
                surface.Content = content;
            }
            content.Opaque = format == WlShm.FormatXrgb8888;
            long copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (full) CopyRect(handle, offset, stride, content, new RectI(0, 0, width, height));
                else
                    for (int i = 0; i < commit.RectCount; i++)
                    {
                        var r = commit.Rect(i).Intersect(new RectI(0, 0, width, height));
                        if (!r.IsEmpty) CopyRect(handle, offset, stride, content, r);
                    }
            }
            catch (Exception ex)
            {
                Log($"conn {commit.Conn}: reading the pixels of commit {commit.Serial}: {ex.Message}");
                _forceFull.Add(surface);
                return;
            }
            _copyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - copyStart;
            content.Version++;
            OnContentChanged(surface);
        }
        finally
        {
            // Exactly one ACK per COMMIT: the relay releases the buffer
            _builder.Ack(commit.Conn, commit.Serial);
        }
    }

    /// <summary>
    /// A GPU client's commit: the picture of its buffer is read back from the embedder's renderer, whole (each buffer
    /// of a swapchain holds the whole surface), and the commit's rects are what changed of it.
    /// </summary>
    private void ShowGpu(WlSurface surface, in GpuBuffer buffer, in CommitFrame commit)
    {
        if (_gpuSource is not { } source)
        {
            Trace($"conn {commit.Conn}: commit {commit.Serial} names a GPU resource and there is no GPU source");
            _forceFull.Add(surface);
            return;
        }
        int width = buffer.Width, height = buffer.Height;
        var content = surface.Content;
        bool sameSize = content is not null && content.Width == width && content.Height == height;
        bool full = !sameSize || _forceFull.Remove(surface);
        // A read that fails leaves what the surface shows as it is
        var target = sameSize ? content! : new SurfaceContent(width, height, buffer.Opaque);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool read = false;
        try
        {
            read = source.Read(buffer, target.Pixels);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log($"conn {commit.Conn}: reading GPU resource {buffer.Resource} of commit {commit.Serial}: {ex.Message}");
        }
        _copyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        if (!read)
        {
            if (!_gpuReadFailed) Log($"conn {commit.Conn}: GPU resource {buffer.Resource} ({width}x{height}, format 0x{buffer.Format:x8}) cannot be read: its commits show nothing");
            _gpuReadFailed = true;
            _forceFull.Add(surface);
            return;
        }
        _bytesCopied += (long)width * height * 4;
        surface.Content = target;
        target.Opaque = buffer.Opaque;
        if (full) target.AddDamage(new RectI(0, 0, width, height));
        else
            for (int i = 0; i < commit.RectCount; i++) target.AddDamage(commit.Rect(i));
        target.Version++;
        OnContentChanged(surface);
    }

    private void CopyRect(IBufferHandle handle, uint offset, int stride, SurfaceContent content, RectI r)
    {
        int rowBytes = r.Width * 4;
        if (r.X == 0 && r.Width == content.Width && stride == content.Stride)
        {
            handle.Read(offset + (ulong)r.Y * (ulong)stride, content.Pixels.AsSpan(r.Y * content.Stride, rowBytes * r.Height));
        }
        else
        {
            for (int y = r.Y; y < r.Bottom; y++)
                handle.Read(offset + (ulong)y * (ulong)stride + (ulong)r.X * 4, content.Pixels.AsSpan(y * content.Stride + r.X * 4, rowBytes));
        }
        _bytesCopied += (long)rowBytes * r.Height;
        content.AddDamage(r);
    }

    void ILinkFrameHandler.OnBuffer(uint conn, uint surfaceId, int width, int height, ReadOnlySpan<byte> rects, ReadOnlySpan<byte> rgba)
    {
        _commits++;
        if (!_clients.TryGetValue(conn, out var client) || client.Find(surfaceId) is not WlSurface surface) return;
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384) return;
        bool opaque = surface.Buffer?.Opaque == true;
        var content = surface.Content;
        if (content is null || content.Width != width || content.Height != height)
        {
            content = new SurfaceContent(width, height, opaque);
            surface.Content = content;
        }
        content.Opaque = opaque;
        int at = 0;
        for (int i = 0; i < rects.Length / 16; i++)
        {
            var r = LinkFrameParser.ReadRect(rects[(i * 16)..]);
            var clipped = r.Intersect(new RectI(0, 0, width, height));
            for (int y = 0; y < r.Height; y++)
            {
                var src = rgba.Slice(at + y * r.Width * 4, r.Width * 4);
                int dy = r.Y + y;
                if (dy < clipped.Y || dy >= clipped.Bottom) continue;
                var dst = content.Pixels.AsSpan(dy * content.Stride + clipped.X * 4, clipped.Width * 4);
                var s = src.Slice((clipped.X - r.X) * 4, clipped.Width * 4);
                for (int p = 0; p < dst.Length; p += 4)
                {
                    dst[p] = s[p + 2];
                    dst[p + 1] = s[p + 1];
                    dst[p + 2] = s[p];
                    dst[p + 3] = s[p + 3];
                }
            }
            at += r.Width * r.Height * 4;
            _bytesCopied += (long)r.Width * r.Height * 4;
            content.AddDamage(clipped);
        }
        content.Version++;
        OnContentChanged(surface);
    }

    void ILinkFrameHandler.OnFeature(uint feature, ReadOnlySpan<byte> bytes)
    {
        _features.Add(feature);
        Trace($"link: feature {feature} ({bytes.Length} bytes)");
        switch (feature)
        {
            case LinkFeature.DmabufKind:
                // A kind the compositor does not know (or no kind at all) is one it cannot show
                _dmabufKind = bytes.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : uint.MaxValue;
                break;
            case LinkFeature.LinuxDmabuf:
                _dmabufFormats = DmabufFormats.Parse(bytes);
                if (_dmabufFormats is null) Log($"link: a linux_dmabuf feature of {bytes.Length} bytes is not a format table");
                break;
            default:
                return;
        }
        // Either order: without a way to show them, GPU clients find no linux-dmabuf and render in software
        if (_dmabufFormats is not null && !DmabufShowable && !_dmabufRefused)
        {
            _dmabufRefused = true;
            Log(_dmabufKind == 2
                ? "link: the relay names GPU buffers by resource and there is no GPU source: linux-dmabuf is not offered (GPU apps render in software)"
                : $"link: the relay's GPU buffers travel as commits of kind {_dmabufKind}, which cannot be shown: linux-dmabuf is not offered");
        }
        else if (_dmabufFormats is { } formats && DmabufShowable && feature == LinkFeature.LinuxDmabuf)
            Log($"link: linux-dmabuf offered ({formats.Count} formats{(_dmabufKind == 2 ? ", buffers read from the GPU" : "")})");
    }

    void ILinkFrameHandler.OnUnknownFrame(byte type) => Log($"link: unknown frame type 0x{type:x2}; the rest of the message is dropped");

    private void Dispatch(WaylandClient client, ReadOnlySpan<byte> bytes)
    {
        try
        {
            client.Dispatch(bytes);
        }
        catch (ProtocolErrorException ex)
        {
            KillClient(client, ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log($"{client}: compositor failure: {ex}");
            KillClient(client, new ProtocolErrorException(1, 3 /* implementation */, ex.Message));
        }
    }

    /// <summary>A protocol error: wl_display.error, then the relay closes the app's connection.</summary>
    private void KillClient(WaylandClient client, ProtocolErrorException error)
    {
        if (client.IsClosed) return;
        _protocolErrors++;
        Log($"{client}: protocol error on object {error.ObjectId} (code {error.Code}): {error.Message}");
        client.Events.Clear();
        client.Display.Error(error.ObjectId, error.Code, error.Message);
        _builder.Wire(client.ConnectionId, client.Events.Written);
        client.Events.Clear();
        RemoveClient(client.ConnectionId, sendClose: true);
    }

    private void RemoveClient(uint conn, bool sendClose)
    {
        if (!_clients.Remove(conn, out var client)) return;
        if (sendClose) _builder.ConnClose(conn);
        client.Disconnect();
        Seat.OnClientGone(client);
        foreach (var key in _handles.Keys.Where(k => k.Conn == conn).ToArray())
            if (_handles.Remove(key, out var h)) h?.Dispose();
        _frameSurfaces.RemoveWhere(s => s.Client == client);
        _forceFull.RemoveWhere(s => s.Client == client);
        _toplevels.RemoveAll(t => t.Client == client);
        QueueNotice(() => ClientDisconnected?.Invoke(client));
    }

    // ---- File descriptors (FDMSG) ----

    /// <summary>
    /// Sends an event that carries a file descriptor: <paramref name="wire"/> is the event just written to the client's
    /// events (their tail); the client's earlier events go out first, as WIRE.
    /// </summary>
    internal void SendFdMessage(WaylandClient client, uint kind, ReadOnlySpan<byte> wire, ReadOnlySpan<byte> aux)
    {
        var all = client.Events.Written;
        _builder.Wire(client.ConnectionId, all[..^wire.Length]);
        _builder.FdMsg(client.ConnectionId, kind, wire, aux);
        client.Events.Clear();
    }

    /// <summary>
    /// Tells the relay which wl_buffer the compositor made for a params object's create (the relay ties the planes it
    /// holds to it). The caller writes <c>created</c> next: the frame goes before the WIRE frame with that event,
    /// after the client's earlier events.
    /// </summary>
    internal void AnnounceDmabufBuffer(WaylandClient client, uint paramsId, uint bufferId)
    {
        _builder.Wire(client.ConnectionId, client.Events.Written);
        client.Events.Clear();
        _builder.DmabufCreated(client.ConnectionId, paramsId, bufferId);
    }

    internal uint? TakePipeToken()
    {
        var t = _pipeToken;
        _pipeToken = null;
        return t;
    }

    /// <summary>Answers a parked receive with nothing: the relay closes the pipe and the app reads EOF.</summary>
    internal void ClosePipe(WaylandClient client, uint token)
    {
        _builder.Wire(client.ConnectionId, client.Events.Written);
        client.Events.Clear();
        ClosePipe(client.ConnectionId, token);
    }

    private void ClosePipe(uint conn, uint token)
    {
        Span<byte> aux = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(aux, token);
        _builder.FdMsg(conn, FdKind.Pipe, [], aux);
    }

    // ---- Batching: queued configures and notices, one link message per call ----

    internal BatchScope Batch()
    {
        _depth++;
        return new BatchScope(this);
    }

    internal readonly struct BatchScope(WaylandCompositor compositor) : IDisposable
    {
        public void Dispose() => compositor.EndBatch();
    }

    private void EndBatch()
    {
        if (--_depth > 0 || _flushing) return;
        _flushing = true;
        _depth++;
        try
        {
            for (int round = 0; round < 32; round++)
            {
                // The host answers apps' requests first, so the configure that answers a request carries its answer
                RaiseRequests();
                FlushConfigures();
                FlushLink();
                if (_notices.Count == 0 && _updates.Count == 0 && _properties.Count == 0 && _requests.Count == 0) break;
                RaiseNotices();
            }
        }
        finally
        {
            _depth--;
            _flushing = false;
        }
    }

    internal void QueueConfigure(XdgSurface xdg, bool force = false)
    {
        _configures[xdg] = force || _configures.GetValueOrDefault(xdg);
    }

    internal void QueueNotice(Action notice) => _notices.Add(notice);
    internal void QueueRequest(Action request) => _requests.Add(request);
    internal void QueueUpdate(object windowRole) => _updates.Add(windowRole);
    internal void QueueProperties(XdgToplevel toplevel) => _properties.Add(toplevel);

    private void FlushConfigures()
    {
        if (_configures.Count == 0) return;
        var list = _configures.ToArray();
        _configures.Clear();
        foreach (var (xdg, force) in list)
        {
            if (xdg.IsDestroyed || xdg.Client.IsClosed || !xdg.Configured) continue;
            if (xdg.Toplevel is { IsDestroyed: false } t && !force && !t.ConfigureNeeded) continue;
            xdg.Configure();
        }
    }

    private void FlushLink()
    {
        foreach (var c in _clients.Values)
        {
            if (c.Events.Length == 0) continue;
            _builder.Wire(c.ConnectionId, c.Events.Written);
            c.Events.Clear();
        }
        if (_builder.Take() is { } message && _link is { } link)
        {
            try
            {
                link.Send(message);
            }
            catch (Exception ex)
            {
                Log($"link: send failed: {ex.Message}");
            }
        }
    }

    private void RaiseRequests()
    {
        if (_requests.Count == 0) return;
        var requests = _requests.ToArray();
        _requests.Clear();
        foreach (var r in requests) Guard(r);
    }

    private void RaiseNotices()
    {
        var notices = _notices.ToArray();
        _notices.Clear();
        var properties = _properties.ToArray();
        _properties.Clear();
        var updates = _updates.ToArray();
        _updates.Clear();
        foreach (var n in notices) Guard(n);
        foreach (var t in properties) if (!t.IsDestroyed) Guard(t.RaisePropertiesChanged);
        foreach (var u in updates)
        {
            switch (u)
            {
                case XdgToplevel { IsDestroyed: false, IsMapped: true } t: Guard(t.RaiseUpdated); break;
                case XdgPopup { IsDestroyed: false, IsMapped: true } p: Guard(p.RaiseUpdated); break;
            }
        }
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log($"an event handler failed: {ex}");
        }
    }

    // ---- Surfaces ----

    internal uint NextSerial()
    {
        if (++_serial == 0) _serial = 1;
        return _serial;
    }

    internal void ScheduleFrame(WlSurface surface)
    {
        if (_frameSurfaces.Add(surface)) surface.FrameRequestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>Whether a surface waits for a frame callback (the embedder ticks <see cref="Tick"/> while so).</summary>
    public bool NeedsTick => _frameSurfaces.Count > 0;

    /// <summary>The frame clock: apps that asked for a frame callback may draw their next frame.</summary>
    public void Tick()
    {
        if (_frameSurfaces.Count == 0) return;
        uint time = (uint)Environment.TickCount64;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _ticks++;
        using (Batch())
        {
            var surfaces = _frameSurfaces.ToArray();
            _frameSurfaces.Clear();
            foreach (var s in surfaces)
            {
                if (s.IsDestroyed || s.Client.IsClosed) continue;
                var callbacks = s.FrameCallbacks.ToArray();
                s.FrameCallbacks.Clear();
                foreach (var cb in callbacks) cb.Done(time);
                _frameCallbacks += callbacks.Length;
                _frameWaitTicks += now - s.FrameRequestedAt;
            }
        }
    }

    internal void OnSurfaceCommitted(WlSurface surface)
    {
        if (surface.Buffer is not null) surface.EnterOutputs();
        QueueUpdateOf(surface);
    }

    internal void OnSurfaceTreeChanged(WlSurface surface) => QueueUpdateOf(surface);

    private void OnContentChanged(WlSurface surface)
    {
        if (surface.Role is CursorRole) Seat.OnCursorContent(surface);
        else QueueUpdateOf(surface);
    }

    private void QueueUpdateOf(WlSurface surface)
    {
        if (surface.Root.Role is XdgSurface xdg)
        {
            if (xdg.Toplevel is { IsDestroyed: false } t) QueueUpdate(t);
            else if (xdg.Popup is { IsDestroyed: false } p) QueueUpdate(p);
        }
    }

    internal void OnSurfaceDestroyed(WlSurface surface)
    {
        _frameSurfaces.Remove(surface);
        _forceFull.Remove(surface);
        surface.Viewport?.OnSurfaceDestroyed();
        Seat.OnSurfaceDestroyed(surface);
    }

    internal void OnToplevelCreated(XdgToplevel toplevel)
    {
        _toplevels.Add(toplevel);
        QueueNotice(() => ToplevelCreated?.Invoke(toplevel));
    }

    internal void OnToplevelDestroyed(XdgToplevel toplevel)
    {
        _toplevels.Remove(toplevel);
        if (Seat.KeyboardFocus == toplevel.Surface) Seat.SetKeyboardFocus(null);
    }

    internal void OnPopupCreated(XdgPopup popup)
    {
        popup.Surface.SetPreferredScale(popup.RootToplevel?.Surface.PreferredScale ?? DefaultScale);
        QueueNotice(() => PopupCreated?.Invoke(popup));
    }

    internal void OnPopupDestroyed(XdgPopup popup) { }

    internal void RaiseCursorChanged(CursorImage image) => QueueNotice(() => CursorChanged?.Invoke(image));

    /// <summary>The bounding box of a surface and its sub-surfaces, in its surface-local coordinates.</summary>
    public RectI TreeExtents(WlSurface surface)
    {
        var box = new RectI(0, 0, surface.Width, surface.Height);
        foreach (var child in surface.Stack)
        {
            if (child is null || !child.Surface.HasCommitted) continue;
            var c = TreeExtents(child.Surface).Offset(child.X, child.Y);
            if (c.IsEmpty) continue;
            if (box.IsEmpty) box = c;
            else
            {
                int x = Math.Min(box.X, c.X), y = Math.Min(box.Y, c.Y);
                box = new RectI(x, y, Math.Max(box.Right, c.Right) - x, Math.Max(box.Bottom, c.Bottom) - y);
            }
        }
        return box;
    }

    /// <summary>The surface of a tree under a point (surface-local to <paramref name="root"/>), and the point local to it.</summary>
    public (WlSurface Surface, double X, double Y)? HitTest(WlSurface root, double x, double y)
    {
        var stack = root.Stack;
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            var child = stack[i];
            if (child is null)
            {
                if (root.HasContent && x >= 0 && y >= 0 && x < root.Width && y < root.Height
                    && (root.InputRegion is null || root.InputRegion.Contains((int)Math.Floor(x), (int)Math.Floor(y))))
                    return (root, x, y);
            }
            else if (child.Surface.HasContent || child.Surface.Stack.Count > 1)
            {
                if (HitTest(child.Surface, x - child.X, y - child.Y) is { } hit) return hit;
            }
        }
        return null;
    }

    /// <summary>Tells a surface and its sub-surfaces the scale they are shown at (the window's DPI scale).</summary>
    public void SetScale(WlSurface root, double scale)
    {
        using (Batch())
            SetScaleTree(root, scale);
    }

    private static void SetScaleTree(WlSurface surface, double scale)
    {
        surface.SetPreferredScale(scale);
        foreach (var child in surface.Stack)
            if (child is not null) SetScaleTree(child.Surface, scale);
    }

    // ---- Input ----

    private static uint Now => (uint)Environment.TickCount64;

    /// <summary>The pointer moved over <paramref name="surface"/> at (x, y) surface-local, or left every surface (null).</summary>
    public void PointerMotion(WlSurface? surface, double x, double y)
    {
        using (Batch()) Seat.PointerMotion(surface, x, y, Now);
    }

    /// <summary>A button (evdev code: 0x110 left, 0x111 right, 0x112 middle, 0x113 side, 0x114 extra).</summary>
    public void PointerButton(uint button, bool pressed)
    {
        using (Batch())
        {
            if (pressed && Popups.Top is not null && !Popups.Keeps(Seat.PointerFocus)) Popups.DismissAll();
            Seat.PointerButton(button, pressed, Now);
        }
    }

    /// <summary>A wheel turn: axis 0 vertical, 1 horizontal; 120 per detent, positive down or right.</summary>
    public void PointerAxis(uint axis, int value120)
    {
        using (Batch()) Seat.PointerAxis(axis, value120, Now);
    }

    /// <summary>The embedder's pointer buttons are all up (a capture was lost).</summary>
    public void ResetPointerButtons() => Seat.ResetButtons();

    public void SetKeyboardFocus(WlSurface? surface)
    {
        using (Batch()) Seat.SetKeyboardFocus(surface);
    }

    /// <summary>A key (evdev code).</summary>
    public void Key(uint key, bool pressed)
    {
        using (Batch()) Seat.Key(key, pressed, Now);
    }

    public void ReleaseAllKeys()
    {
        using (Batch()) Seat.ReleaseAllKeys(Now);
    }

    public void SetLocks(bool capsLock, bool numLock)
    {
        using (Batch()) Seat.SetLocks(capsLock, numLock);
    }

    /// <summary>Closes every open menu (a click on another window, the app's window lost activation).</summary>
    public void DismissPopups()
    {
        using (Batch()) Popups.DismissAll();
    }

    // ---- Log ----

    internal void Log(string message) => Logger?.Invoke(message);

    internal void Trace(string message)
    {
        if (Verbose) Logger?.Invoke(message);
    }
}
