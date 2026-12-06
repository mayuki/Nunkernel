using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Desktop.Windows;

/// <summary>Turns the compositor's pointer images into WPF cursors.</summary>
internal static class CursorFactory
{
    private static CursorImage? s_lastImage;
    private static Cursor? s_lastCursor;

    public static Cursor Create(CursorImage image)
    {
        if (image.Hidden) return Cursors.None;
        if (image.Pixels is null) return FromShape(image.Shape);
        if (ReferenceEquals(image, s_lastImage) && s_lastCursor is not null) return s_lastCursor;
        try
        {
            var cursor = FromPixels(image);
            s_lastImage = image;
            s_lastCursor = cursor;
            return cursor;
        }
        catch (Exception)
        {
            return Cursors.Arrow;
        }
    }

    private static Cursor FromShape(uint shape) => shape switch
    {
        CursorShapes.ContextMenu or CursorShapes.Default => Cursors.Arrow,
        CursorShapes.Help => Cursors.Help,
        CursorShapes.Pointer => Cursors.Hand,
        CursorShapes.Progress => Cursors.AppStarting,
        CursorShapes.Wait => Cursors.Wait,
        CursorShapes.Cell or CursorShapes.Crosshair => Cursors.Cross,
        CursorShapes.Text => Cursors.IBeam,
        CursorShapes.VerticalText => Cursors.IBeam,
        CursorShapes.Alias or CursorShapes.Copy => Cursors.Arrow,
        CursorShapes.Move or CursorShapes.AllScroll or CursorShapes.AllResize => Cursors.SizeAll,
        CursorShapes.NoDrop or CursorShapes.NotAllowed => Cursors.No,
        CursorShapes.Grab or CursorShapes.Grabbing => Cursors.Hand,
        CursorShapes.EResize or CursorShapes.WResize or CursorShapes.EwResize or CursorShapes.ColResize => Cursors.SizeWE,
        CursorShapes.NResize or CursorShapes.SResize or CursorShapes.NsResize or CursorShapes.RowResize => Cursors.SizeNS,
        CursorShapes.NeResize or CursorShapes.SwResize or CursorShapes.NeswResize => Cursors.SizeNESW,
        CursorShapes.NwResize or CursorShapes.SeResize or CursorShapes.NwseResize => Cursors.SizeNWSE,
        CursorShapes.ZoomIn or CursorShapes.ZoomOut => Cursors.Arrow,
        _ => Cursors.Arrow,
    };

    /// <summary>An icon from the premultiplied BGRA pixels (Windows wants them premultiplied too: AlphaBlend's convention).</summary>
    private static Cursor FromPixels(CursorImage image)
    {
        int w = image.Width, h = image.Height;
        var header = new Native.BITMAPV5HEADER
        {
            bV5Size = Marshal.SizeOf<Native.BITMAPV5HEADER>(),
            bV5Width = w,
            bV5Height = -h, // top-down
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = 3, // BI_BITFIELDS
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000,
        };
        nint color = Native.CreateDIBSection(0, ref header, 0, out nint bits, 0, 0);
        if (color == 0) throw new InvalidOperationException("CreateDIBSection failed");
        nint mask = Native.CreateBitmap(w, h, 1, 1, 0);
        try
        {
            Marshal.Copy(image.Pixels!, 0, bits, w * h * 4);
            var info = new Native.ICONINFO { fIcon = 0, xHotspot = image.HotspotX, yHotspot = image.HotspotY, hbmMask = mask, hbmColor = color };
            nint icon = Native.CreateIconIndirect(ref info);
            if (icon == 0) throw new InvalidOperationException("CreateIconIndirect failed");
            return CursorInteropHelper.Create(new IconHandle(icon));
        }
        finally
        {
            Native.DeleteObject(color);
            Native.DeleteObject(mask);
        }
    }

    private sealed class IconHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public IconHandle(nint handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() => Native.DestroyIcon(handle);
    }
}
