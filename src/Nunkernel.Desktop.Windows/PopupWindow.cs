using System.Windows;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// The window of an app's popup (a menu, a tooltip): borderless, never activated (the keyboard stays with the
/// toplevel's window, which passes it on to the popup holding the grab), placed relative to its parent's window.
/// </summary>
internal sealed class PopupWindow : SurfaceWindow
{
    private readonly XdgPopup _popup;
    private bool _closingByApp;

    public PopupWindow(CompositorHost host, XdgPopup popup, SurfaceWindow parent) : base(host)
    {
        _popup = popup;
        ParentWindow = parent;
        popup.Tag = this;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Owner = parent;
        Geometry = popup.XdgSurface.WindowGeometry;
        Render();
        popup.Updated += _ => OnUpdated();
        popup.Moved += _ => Place();
        SizeChanged += (_, _) => Place();
    }

    public XdgPopup Popup => _popup;
    public SurfaceWindow ParentWindow { get; }
    public override WlSurface RootSurface => _popup.Surface;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        long ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, (nint)(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
        Place();
    }

    private void OnUpdated()
    {
        Geometry = _popup.XdgSurface.WindowGeometry;
        Render();
        Place();
    }

    /// <summary>Puts the window where the popup's configure says, relative to the parent's window geometry.</summary>
    public void Place()
    {
        if (Hwnd == 0 || !ParentWindow.IsLoaded || _popup.IsDestroyed) return;
        var g = _popup.Geometry;
        var origin = ParentWindow.ViewOrigin();
        int x = (int)Math.Round(origin.X + g.X * ParentWindow.Scale);
        int y = (int)Math.Round(origin.Y + g.Y * ParentWindow.Scale);
        Native.SetWindowPos(Hwnd, 0, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE)
        {
            handled = true;
            return Native.MA_NOACTIVATE;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closingByApp && !_popup.IsDestroyed)
        {
            e.Cancel = true;
            _popup.Dismiss();
        }
    }

    public void CloseByApp()
    {
        _closingByApp = true;
        if (_popup.Tag == this) _popup.Tag = null;
        Close();
    }
}
