using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Nunkernel.Wayland;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// A host window that shows a Wayland surface tree (a toplevel's or a popup's) and turns the mouse and keyboard over
/// it into Wayland input.
/// </summary>
internal abstract class SurfaceWindow : Window
{
    // evdev buttons
    private const uint BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112, BtnSide = 0x113, BtnExtra = 0x114;

    private int _buttonsDown;
    private WlSurface? _grab;

    protected SurfaceWindow(CompositorHost host)
    {
        Host = host;
        View = new SurfaceTreeView { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        Root = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)) };
        Root.Children.Add(View);
        Content = Root;
        InputMethod.SetIsInputMethodEnabled(this, false);
        UseLayoutRounding = true;
        Root.MouseMove += (_, e) => OnPointerMove(e.GetPosition(View));
        Root.MouseLeave += (_, _) => OnPointerLeave();
        Root.MouseDown += (_, e) => OnButton(e, true);
        Root.MouseUp += (_, e) => OnButton(e, false);
        Root.MouseWheel += (_, e) =>
        {
            Compositor.PointerAxis(0, -e.Delta);
            e.Handled = true;
        };
        Root.LostMouseCapture += (_, _) =>
        {
            if (_buttonsDown == 0) return;
            _buttonsDown = 0;
            _grab = null;
            Compositor.ResetPointerButtons();
        };
        Cursor = CursorFactory.Create(host.Compositor.Cursor);
    }

    protected CompositorHost Host { get; }
    protected WaylandCompositor Compositor => Host.Compositor;
    protected SurfaceTreeView View { get; }
    protected Grid Root { get; }
    protected nint Hwnd { get; private set; }
    protected HwndSource? Source { get; private set; }

    /// <summary>The surface at the top of the tree shown.</summary>
    public abstract WlSurface RootSurface { get; }

    /// <summary>The window geometry: the part of the root surface's coordinates the window shows.</summary>
    protected RectI Geometry { get; set; }

    /// <summary>The DPI scale of the window's monitor.</summary>
    public double Scale { get; private set; } = 1.0;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Source = (HwndSource)PresentationSource.FromVisual(this);
        Hwnd = Source.Handle;
        Source.AddHook(WndProc);
        Scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        OnScaleChanged();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Scale = newDpi.DpiScaleX;
        OnScaleChanged();
    }

    protected virtual void OnScaleChanged() => Compositor.SetScale(RootSurface, Scale);

    public void SetCursor(CursorImage image) => Cursor = CursorFactory.Create(image);

    /// <summary>The layout of the window's content, for the control pipe.</summary>
    public string Describe()
    {
        var offset = VisualTreeHelper.GetOffset(Root);
        return $"root {Root.ActualWidth:F1}x{Root.ActualHeight:F1} at {offset.X:F1},{offset.Y:F1} visible={Root.IsVisible}"
            + $" view {View.ActualWidth:F1}x{View.ActualHeight:F1} children={View.Children.Count} geometry={Geometry}"
            + $" surface {RootSurface.Width}x{RootSurface.Height} content={RootSurface.HasContent}";
    }

    /// <summary>The window geometry's origin on the screen, in device pixels.</summary>
    public Point ViewOrigin() => View.PointToScreen(new Point(0, 0));

    /// <summary>Shows the tree as it is now.</summary>
    protected void Render()
    {
        if (RootSurface.IsDestroyed) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        View.Width = Math.Max(1, Geometry.Width);
        View.Height = Math.Max(1, Geometry.Height);
        View.Update(RootSurface, Geometry.X, Geometry.Y);
        Host.CountRender(System.Diagnostics.Stopwatch.GetTimestamp() - start);
    }

    // ---- Pointer ----

    /// <summary>The surface under a point of the view (window geometry coordinates), and the point local to it.</summary>
    private (WlSurface Surface, double X, double Y)? Pick(Point p)
    {
        double x = p.X + Geometry.X, y = p.Y + Geometry.Y;
        if (_grab is { IsDestroyed: false } grab)
        {
            var (ox, oy) = Origin(grab);
            return (grab, x - ox, y - oy);
        }
        return RootSurface.IsDestroyed ? null : Compositor.HitTest(RootSurface, x, y);
    }

    /// <summary>Where a surface of the tree is, in the root's coordinates.</summary>
    private static (int X, int Y) Origin(WlSurface surface)
    {
        int x = 0, y = 0;
        for (var s = surface; s.Role is WlSubsurface { Parent: { } p } sub; s = p)
        {
            x += sub.X;
            y += sub.Y;
        }
        return (x, y);
    }

    private void OnPointerMove(Point p)
    {
        if (Pick(p) is { } hit) Compositor.PointerMotion(hit.Surface, hit.X, hit.Y);
        else if (_buttonsDown == 0) Compositor.PointerMotion(null, 0, 0);
    }

    private void OnPointerLeave()
    {
        if (_buttonsDown == 0 && Compositor.PointerFocus is { } focus && focus.Root == RootSurface) Compositor.PointerMotion(null, 0, 0);
    }

    private void OnButton(MouseButtonEventArgs e, bool pressed)
    {
        uint button = e.ChangedButton switch
        {
            MouseButton.Left => BtnLeft,
            MouseButton.Right => BtnRight,
            MouseButton.Middle => BtnMiddle,
            MouseButton.XButton1 => BtnSide,
            MouseButton.XButton2 => BtnExtra,
            _ => 0,
        };
        if (button == 0) return;
        e.Handled = true;
        Button(button, pressed, e.GetPosition(View));
    }

    /// <summary>Pointer input at a point of the view (window geometry coordinates), as the mouse handlers give it.</summary>
    public void InjectPointer(Point p, uint button)
    {
        OnPointerMove(p);
        if (button == 0) return;
        // No mouse capture: capturing makes WPF report where the real cursor is, which is not the point injected
        Button(button, true, p, capture: false);
        Button(button, false, p, capture: false);
    }

    /// <summary>A wheel turn at a point of the view: 120 per detent, positive down, as <see cref="WaylandCompositor.PointerAxis"/> takes it.</summary>
    public void InjectWheel(Point p, int value120)
    {
        OnPointerMove(p);
        Compositor.PointerAxis(0, value120);
    }

    private void Button(uint button, bool pressed, Point p, bool capture = true)
    {
        if (pressed)
        {
            OnPointerMove(p);
            if (_buttonsDown++ == 0)
            {
                // The implicit grab: the surface pressed gets the pointer until every button is up
                _grab = Compositor.PointerFocus is { } f && f.Root == RootSurface ? f : null;
                if (capture) Root.CaptureMouse();
            }
            OnPressed();
            Compositor.PointerButton(button, true);
        }
        else
        {
            Compositor.PointerButton(button, false);
            if (_buttonsDown > 0 && --_buttonsDown == 0)
            {
                _grab = null;
                if (capture) Root.ReleaseMouseCapture();
                OnPointerMove(p);
            }
        }
    }

    /// <summary>A button went down in the window (before the app hears of it).</summary>
    protected virtual void OnPressed() { }

    /// <summary>The window starts a move or resize loop of its own: the buttons are the system's now.</summary>
    protected void EndPointerGrab()
    {
        if (_buttonsDown > 0)
        {
            for (int i = 0; i < _buttonsDown; i++) Compositor.PointerButton(BtnLeft, false);
            _buttonsDown = 0;
        }
        _grab = null;
        Root.ReleaseMouseCapture();
        Compositor.ResetPointerButtons();
    }

    // ---- Keyboard and the rest of the window messages ----

    protected virtual nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_KEYDOWN:
            case Native.WM_SYSKEYDOWN:
            case Native.WM_KEYUP:
            case Native.WM_SYSKEYUP:
            {
                bool down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
                // Alt+F4 stays the window's (the close request goes to the app)
                if ((int)wParam == Native.VK_F4 && msg == Native.WM_SYSKEYDOWN) break;
                uint key = KeyCodes.FromMessage(wParam, lParam);
                if (key != 0) Compositor.Key(key, down);
                handled = true;
                break;
            }
            case Native.WM_SYSCHAR:
                handled = true; // no menu beeps for Alt+letter
                break;
            case Native.WM_SYSCOMMAND when ((int)wParam & 0xFFF0) == Native.SC_KEYMENU && lParam == 0:
                handled = true; // F10 and Alt alone are the app's
                break;
            case Native.WM_MOUSEHWHEEL:
            {
                int delta = (short)((long)wParam >> 16);
                Compositor.PointerAxis(1, delta);
                handled = true;
                break;
            }
        }
        return 0;
    }
}
