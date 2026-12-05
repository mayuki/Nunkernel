using System.ComponentModel;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;
using Nunkernel.Wayland;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// The window of an app's toplevel. Apps that let the host decorate them (xdg-decoration server-side) get a normal
/// Windows frame; the others draw their own and get a borderless window they move and resize through requests.
/// </summary>
internal sealed class ToplevelWindow : SurfaceWindow
{
    private readonly XdgToplevel _toplevel;
    private bool _closingByApp;
    private bool _sizing;
    private bool _userSized;
    private bool _fullscreen;
    private bool _csd;
    private Size _sizeAtEnter;
    private (WindowState State, WindowStyle Style, ResizeMode Resize) _beforeFullscreen;

    public ToplevelWindow(CompositorHost host, XdgToplevel toplevel) : base(host)
    {
        _toplevel = toplevel;
        toplevel.Tag = this;
        ShowActivated = true;
        if (toplevel.Parent?.Tag is ToplevelWindow owner && owner.IsLoaded)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Geometry = toplevel.XdgSurface.WindowGeometry;
        ApplyDecoration();
        ApplyProperties();
        Render();
        Loaded += (_, _) => ApplyMinMax();

        toplevel.Updated += _ => OnUpdated();
        toplevel.PropertiesChanged += _ => ApplyProperties();
        toplevel.MoveRequested += _ => StartSystemLoop(Native.HTCAPTION);
        toplevel.ResizeRequested += (_, edges) => StartSystemLoop(edges switch
        {
            1 => Native.HTTOP,
            2 => Native.HTBOTTOM,
            4 => Native.HTLEFT,
            8 => Native.HTRIGHT,
            5 => Native.HTTOPLEFT,
            9 => Native.HTTOPRIGHT,
            6 => Native.HTBOTTOMLEFT,
            10 => Native.HTBOTTOMRIGHT,
            _ => 0,
        });
        toplevel.MaximizeRequested += (_, on) =>
        {
            if (on) StopSizingToContent();
            WindowState = on ? WindowState.Maximized : WindowState.Normal;
        };
        toplevel.MinimizeRequested += _ => WindowState = WindowState.Minimized;
        toplevel.FullscreenRequested += (_, on) => SetFullscreen(on);
        toplevel.WindowMenuRequested += (_, x, y) => ShowSystemMenu(x, y);

        Activated += (_, _) => OnActivation(true);
        Deactivated += (_, _) => OnActivation(false);
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized && SizeToContent != SizeToContent.Manual)
            {
                // Maximized some other way (Aero Snap): WPF kept sizing the window to its content, so maximize again
                StopSizingToContent();
                WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
                return;
            }
            SendConfigure();
            // The new size is known once the layout has run
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, SendConfigure);
        };
        Root.SizeChanged += (_, _) => SendConfigure();
        LocationChanged += (_, _) => UpdateConstraints();
    }

    public XdgToplevel Toplevel => _toplevel;
    public override WlSurface RootSurface => _toplevel.Surface;

    /// <summary>
    /// From now on the window decides its size and the app follows (configures carry it); before, the window followed
    /// the size the app drew at. WPF keeps a window that sizes to its content at that size even maximized.
    /// </summary>
    private void StopSizingToContent()
    {
        _userSized = true;
        SizeToContent = SizeToContent.Manual;
    }

    /// <summary>Until the window decides its size, it takes the size the app draws at.</summary>
    private void FollowAppSize()
    {
        if (_userSized || _sizing || _fullscreen || WindowState != WindowState.Normal) return;
        if (_csd)
        {
            // WindowChrome takes the frame away, but WPF still adds one when it sizes a window to its content (the
            // window would be larger than the app by the frame): size the window itself
            SizeToContent = SizeToContent.Manual;
            Width = Math.Max(1, Geometry.Width);
            Height = Math.Max(1, Geometry.Height);
        }
        else SizeToContent = SizeToContent.WidthAndHeight;
    }

    private void OnUpdated()
    {
        Geometry = _toplevel.XdgSurface.WindowGeometry;
        Render();
        FollowAppSize();
        Host.RepositionPopupsOf(this);
    }

    private void ApplyProperties()
    {
        string title = _toplevel.Title.Length > 0 ? _toplevel.Title : _toplevel.AppId.Length > 0 ? _toplevel.AppId : "Wayland";
        Title = title;
        if (_csd != _toplevel.ClientSideDecoration) ApplyDecoration();
        ApplyMinMax();
    }

    /// <summary>The app's minimum and maximum sizes, on the content and on the window (with its frame).</summary>
    private void ApplyMinMax()
    {
        var (minW, minH) = _toplevel.MinSize;
        var (maxW, maxH) = _toplevel.MaxSize;
        Root.MinWidth = minW;
        Root.MinHeight = minH;
        Root.MaxWidth = maxW > 0 ? maxW : double.PositiveInfinity;
        Root.MaxHeight = maxH > 0 ? maxH : double.PositiveInfinity;
        if (_fullscreen) return;
        double frameW = 0, frameH = 0;
        if (!_csd)
        {
            if (!IsLoaded) return;
            frameW = Math.Max(0, ActualWidth - Root.ActualWidth);
            frameH = Math.Max(0, ActualHeight - Root.ActualHeight);
        }
        MinWidth = minW + frameW;
        MinHeight = minH + frameH;
        MaxWidth = maxW > 0 ? maxW + frameW : double.PositiveInfinity;
        MaxHeight = maxH > 0 ? maxH + frameH : double.PositiveInfinity;
    }

    private void ApplyDecoration()
    {
        _csd = _toplevel.ClientSideDecoration;
        if (_fullscreen) return;
        FollowAppSize();
        if (_csd)
        {
            WindowStyle = WindowStyle.None;
            // Resize borders just inside the edges; the app draws its own title bar and asks for moves
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(5),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });
        }
        else
        {
            WindowChrome.SetWindowChrome(this, null);
            WindowStyle = WindowStyle.SingleBorderWindow;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // A dark title bar, like the apps' dark variants the guest asks for
        int dark = 1;
        Native.DwmSetWindowAttribute(Hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        UpdateConstraints();
    }

    protected override void OnScaleChanged()
    {
        base.OnScaleChanged();
        foreach (var popup in Host.PopupsOf(this)) Compositor.SetScale(popup.RootSurface, Scale);
    }

    private void OnActivation(bool active)
    {
        if (active)
        {
            Compositor.SetLocks(Native.IsKeyToggled(Native.VK_CAPITAL), Native.IsKeyToggled(Native.VK_NUMLOCK));
            if (Compositor.KeyboardFocus is not { } f || f.Client != _toplevel.Client || !Compositor.PopupGrabActive)
                Compositor.SetKeyboardFocus(_toplevel.Surface);
        }
        else
        {
            Compositor.ReleaseAllKeys();
            if (Compositor.KeyboardFocus is { } f && f.Client == _toplevel.Client) Compositor.SetKeyboardFocus(null);
            Compositor.DismissPopups();
        }
        SendConfigure();
    }

    /// <summary>Tells the app the window's state, and its size once the window decides it (resized, maximized).</summary>
    private void SendConfigure()
    {
        if (_toplevel.IsDestroyed) return;
        _toplevel.SetStates(new ToplevelStates(
            Maximized: WindowState == WindowState.Maximized && !_fullscreen,
            Fullscreen: _fullscreen,
            Resizing: _sizing,
            Activated: IsActive,
            Suspended: WindowState == WindowState.Minimized,
            Tiled: false));
        if (WindowState == WindowState.Minimized) return;
        if (_userSized || _sizing || WindowState == WindowState.Maximized || _fullscreen)
        {
            int w = (int)Math.Round(Root.ActualWidth), h = (int)Math.Round(Root.ActualHeight);
            if (w > 0 && h > 0) _toplevel.Configure(w, h);
        }
    }

    /// <summary>Popups are kept inside the work area of the window's monitor (window geometry coordinates).</summary>
    private void UpdateConstraints()
    {
        if (Hwnd == 0 || !IsLoaded) return;
        var work = Native.WorkArea(Hwnd);
        var origin = View.PointToScreen(new Point(0, 0));
        _toplevel.ConstraintArea = new RectI(
            (int)Math.Floor((work.Left - origin.X) / Scale), (int)Math.Floor((work.Top - origin.Y) / Scale),
            (int)((work.Right - work.Left) / Scale), (int)((work.Bottom - work.Top) / Scale));
        _toplevel.SetBounds((int)((work.Right - work.Left) / Scale), (int)((work.Bottom - work.Top) / Scale));
        Host.RepositionPopupsOf(this);
    }

    /// <summary>The app asked for a move or resize: the system's loop does it, as if the frame was dragged.</summary>
    private void StartSystemLoop(int hitTest)
    {
        if (hitTest == 0 || Hwnd == 0 || WindowState == WindowState.Maximized && hitTest != Native.HTCAPTION) return;
        EndPointerGrab();
        Native.ReleaseCapture();
        Native.SendMessage(Hwnd, Native.WM_NCLBUTTONDOWN, hitTest, 0);
    }

    private void ShowSystemMenu(int x, int y)
    {
        if (Hwnd == 0) return;
        var p = View.PointToScreen(new Point(x - Geometry.X, y - Geometry.Y));
        nint menu = Native.GetSystemMenu(Hwnd, false);
        int cmd = Native.TrackPopupMenuEx(menu, 0x0100 /* TPM_RETURNCMD */, (int)p.X, (int)p.Y, Hwnd, 0);
        if (cmd != 0) Native.PostMessage(Hwnd, Native.WM_SYSCOMMAND, cmd, 0);
    }

    private void SetFullscreen(bool on)
    {
        if (on == _fullscreen) return;
        if (on)
        {
            _beforeFullscreen = (WindowState, WindowStyle, ResizeMode);
            StopSizingToContent();
            _fullscreen = true;
            MinWidth = MinHeight = 0;
            MaxWidth = MaxHeight = double.PositiveInfinity;
            WindowChrome.SetWindowChrome(this, null);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
        }
        else
        {
            _fullscreen = false;
            ResizeMode = _beforeFullscreen.Resize;
            WindowState = _beforeFullscreen.State;
            ApplyDecoration();
            ApplyMinMax();
        }
        SendConfigure();
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_ENTERSIZEMOVE:
                _sizing = true;
                _sizeAtEnter = RenderSize;
                break;
            case Native.WM_EXITSIZEMOVE:
                _sizing = false;
                // Resized (not only moved): the window keeps the size the user gave it
                if (RenderSize != _sizeAtEnter) StopSizingToContent();
                SendConfigure();
                UpdateConstraints();
                break;
            case Native.WM_SYSCOMMAND when ((int)wParam & 0xFFF0) == Native.SC_MAXIMIZE:
                StopSizingToContent();
                break;
            case Native.WM_GETMINMAXINFO when _csd && !_fullscreen:
                Native.MaximizeToWorkArea(hwnd, lParam);
                break;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closingByApp || _toplevel.IsDestroyed || !Compositor.IsLinked) return;
        // The close button asks the app; the window goes when the app unmaps it
        e.Cancel = true;
        _toplevel.Close();
    }

    /// <summary>The app unmapped or destroyed the toplevel.</summary>
    public void CloseByApp()
    {
        _closingByApp = true;
        if (_toplevel.Tag == this) _toplevel.Tag = null;
        Close();
    }
}
