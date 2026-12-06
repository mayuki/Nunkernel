using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Nunkernel.Wayland;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// Runs the compositor on the UI thread: feeds it the link's messages, ticks its frame clock with WPF's rendering, and
/// gives each mapped toplevel and popup a window.
/// </summary>
internal sealed class CompositorHost
{
    private readonly Dispatcher _dispatcher;
    private readonly ConcurrentQueue<(StreamLinkTransport Link, byte[] Message, long Posted)> _incoming = new();
    private readonly List<SurfaceWindow> _windows = [];
    private StreamLinkTransport? _link;
    private int _drainScheduled;
    private bool _ticking;
    private TimeSpan _lastRenderingTime;
    private long _queueTicks, _queueMaxTicks, _renders, _renderTicks, _renderMaxTicks;

    public CompositorHost(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        // The primary monitor's scale. Apps that only know integer scales (GTK 3) take wl_output's, rounded up:
        // they draw at 2 for 150% and the windows scale that down, which is sharper than drawing at 1 and scaling up
        double scale = Native.GetDpiForSystem() / 96.0;
        Compositor = new WaylandCompositor
        {
            Logger = msg => Log?.Invoke($"[wayland] {msg}"),
            KeymapLayout = KeyCodes.CurrentLayout(),
            DefaultScale = scale,
            Output = new OutputInfo
            {
                Width = (int)Math.Round(SystemParameters.PrimaryScreenWidth * scale),
                Height = (int)Math.Round(SystemParameters.PrimaryScreenHeight * scale),
                Scale = Math.Max(1, (int)Math.Ceiling(scale - 0.01)),
                Name = "WIN-1",
                Description = "Windows desktop",
            },
        };
        Compositor.ToplevelCreated += OnToplevelCreated;
        Compositor.PopupCreated += OnPopupCreated;
        Compositor.CursorChanged += image =>
        {
            foreach (var w in _windows) w.SetCursor(image);
        };
        Compositor.ClientConnected += c => Log?.Invoke($"[wayland] app connected ({c})");
        Compositor.ClientDisconnected += c => Log?.Invoke($"[wayland] app disconnected ({c})");
    }

    public WaylandCompositor Compositor { get; }

    /// <summary>Log lines (on the UI thread).</summary>
    public event Action<string>? Log;

    /// <summary>The number of windows shown changed.</summary>
    public event Action? WindowsChanged;

    public int WindowCount => _windows.Count(w => w is ToplevelWindow);

    /// <summary>A window showed its surfaces again (the pixels written to its bitmaps), in so many Stopwatch ticks.</summary>
    public void CountRender(long ticks)
    {
        _renders++;
        _renderTicks += ticks;
        if (ticks > _renderMaxTicks) _renderMaxTicks = ticks;
    }

    /// <summary>
    /// The counters of the compositor and of this host as name=value pairs, for scripts that compare two readings:
    /// the times are sums in milliseconds since the start (t is the reading's own time), the two maxima are since the
    /// reading before.
    /// </summary>
    public string Counters()
    {
        var c = Compositor.Counters;
        static double Ms(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
        string line = FormattableString.Invariant($"t={Ms(Stopwatch.GetTimestamp()):F1} messages={c.Messages} messageMs={c.MessageMilliseconds:F1} queueMs={Ms(_queueTicks):F1} queueMaxMs={Ms(_queueMaxTicks):F1}")
            + FormattableString.Invariant($" commits={c.Commits} copiedBytes={c.BytesCopied} copyMs={c.CopyMilliseconds:F1} renders={_renders} renderMs={Ms(_renderTicks):F1} renderMaxMs={Ms(_renderMaxTicks):F1}")
            + FormattableString.Invariant($" ticks={c.Ticks} frameCallbacks={c.FrameCallbacks} frameWaitMs={c.FrameWaitMilliseconds:F1} renderTier={RenderCapability.Tier >> 16}");
        _queueMaxTicks = _renderMaxTicks = 0;
        return line;
    }

    // ---- The link (called on any thread) ----

    /// <summary>A relay connected: serves it until it goes away.</summary>
    public async Task ServeAsync(StreamLinkTransport link, IBufferSource buffers, IGpuSource? gpu, CancellationToken cancellationToken)
    {
        await _dispatcher.InvokeAsync(() =>
        {
            _link = link;
            Compositor.AttachLink(link, buffers, gpu);
        });
        try
        {
            await link.RunAsync(message => Post(link, message), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = _dispatcher.InvokeAsync(() => Log?.Invoke($"[wayland] link failed: {ex.Message}"));
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                Drain();
                if (_link == link)
                {
                    _link = null;
                    Compositor.DetachLink();
                }
            });
            await link.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Post(StreamLinkTransport link, byte[] message)
    {
        _incoming.Enqueue((link, message, Stopwatch.GetTimestamp()));
        if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            _dispatcher.BeginInvoke(DispatcherPriority.Input, Drain);
    }

    /// <summary>Handles the messages that arrived, for a frame's worth of time at most.</summary>
    private void Drain()
    {
        Volatile.Write(ref _drainScheduled, 0);
        var sw = Stopwatch.StartNew();
        while (_incoming.TryDequeue(out var item))
        {
            long waited = Stopwatch.GetTimestamp() - item.Posted;
            _queueTicks += waited;
            if (waited > _queueMaxTicks) _queueMaxTicks = waited;
            if (item.Link == _link) Compositor.HandleMessage(item.Message);
            if (sw.ElapsedMilliseconds > 12 && !_incoming.IsEmpty)
            {
                if (Interlocked.Exchange(ref _drainScheduled, 1) == 0) _dispatcher.BeginInvoke(DispatcherPriority.Input, Drain);
                break;
            }
        }
        EnsureTicking();
    }

    // ---- The frame clock ----

    private void EnsureTicking()
    {
        if (_ticking || !Compositor.NeedsTick) return;
        _ticking = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        // Rendering can be raised more than once per frame: one tick per frame rendered
        var time = ((RenderingEventArgs)e).RenderingTime;
        if (time == _lastRenderingTime) return;
        _lastRenderingTime = time;
        Compositor.Tick();
        if (!Compositor.NeedsTick)
        {
            CompositionTarget.Rendering -= OnRendering;
            _ticking = false;
        }
    }

    // ---- Windows ----

    private void OnToplevelCreated(XdgToplevel toplevel)
    {
        toplevel.Mapped += t =>
        {
            var window = new ToplevelWindow(this, t);
            Track(window);
            window.Show();
            Log?.Invoke($"[wayland] window: {t.Title} ({t.AppId}){(t.ClientSideDecoration ? ", app-drawn frame" : "")}");
        };
        toplevel.Unmapped += t =>
        {
            if (t.Tag is ToplevelWindow w) w.CloseByApp();
        };
        toplevel.Destroyed += t =>
        {
            if (t.Tag is ToplevelWindow w) w.CloseByApp();
        };
    }

    private void OnPopupCreated(XdgPopup popup)
    {
        popup.Mapped += p =>
        {
            SurfaceWindow? parent = p.Parent.Toplevel?.Tag as SurfaceWindow ?? p.Parent.Popup?.Tag as SurfaceWindow;
            if (parent is null || !parent.IsLoaded)
            {
                Log?.Invoke("[wayland] a popup without a parent window: dismissed");
                p.Dismiss();
                return;
            }
            Compositor.SetScale(p.Surface, parent.Scale);
            var window = new PopupWindow(this, p, parent);
            Track(window);
            window.Show();
        };
        popup.Unmapped += p =>
        {
            if (p.Tag is PopupWindow w) w.CloseByApp();
        };
        popup.Destroyed += p =>
        {
            if (p.Tag is PopupWindow w) w.CloseByApp();
        };
    }

    private void Track(SurfaceWindow window)
    {
        _windows.Add(window);
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);
            WindowsChanged?.Invoke();
        };
        WindowsChanged?.Invoke();
    }

    public IEnumerable<PopupWindow> PopupsOf(SurfaceWindow parent)
    {
        foreach (var w in _windows)
        {
            if (w is not PopupWindow p) continue;
            for (SurfaceWindow? s = p.ParentWindow; s is not null; s = (s as PopupWindow)?.ParentWindow)
            {
                if (s == parent)
                {
                    yield return p;
                    break;
                }
            }
        }
    }

    /// <summary>The window moved or its geometry changed: its popups follow.</summary>
    public void RepositionPopupsOf(SurfaceWindow parent)
    {
        foreach (var p in PopupsOf(parent).ToArray())
        {
            p.Place();
            p.Popup.Reposition();
        }
    }

    /// <summary>Closes every window (the guest went away).</summary>
    public void CloseAll()
    {
        foreach (var w in _windows.ToArray())
        {
            if (w is ToplevelWindow t) t.CloseByApp();
            else if (w is PopupWindow p) p.CloseByApp();
        }
    }
}
