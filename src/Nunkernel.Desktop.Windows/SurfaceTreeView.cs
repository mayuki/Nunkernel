using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Nunkernel.Wayland;
using Nunkernel.Wayland.Protocol;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// Shows a surface and its sub-surfaces: one rectangle per surface, filled with its pixels, in their z-order. Units are
/// the surfaces' logical pixels, which are WPF's device-independent pixels (so a window at 150 % shows a scale-2
/// buffer, or a fractional one, at its monitor's pixels).
/// </summary>
internal sealed class SurfaceTreeView : Canvas
{
    private sealed class Layer
    {
        public required Rectangle Shape;
        public required ImageBrush Brush;
        public WriteableBitmap? Bitmap;
        public SurfaceContent? Content;
        public int Version = -1;
    }

    private readonly Dictionary<WlSurface, Layer> _layers = [];
    private readonly List<WlSurface> _seen = [];

    public SurfaceTreeView()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    /// <summary>
    /// Shows the tree of <paramref name="root"/> with (<paramref name="originX"/>, <paramref name="originY"/>) of the
    /// root's coordinates at the view's top-left corner (the window geometry's origin).
    /// </summary>
    public void Update(WlSurface root, int originX, int originY)
    {
        _seen.Clear();
        int z = 0;
        AddTree(root, -originX, -originY, ref z);
        // Surfaces that left the tree
        if (_layers.Count != _seen.Count)
        {
            foreach (var s in _layers.Keys.Except(_seen).ToArray())
            {
                Children.Remove(_layers[s].Shape);
                _layers.Remove(s);
            }
        }
    }

    public void Clear()
    {
        Children.Clear();
        _layers.Clear();
    }

    private void AddTree(WlSurface surface, int x, int y, ref int z)
    {
        foreach (var child in surface.Stack)
        {
            if (child is null) AddSurface(surface, x, y, z++);
            else if (child.Surface.HasCommitted) AddTree(child.Surface, x + child.X, y + child.Y, ref z);
        }
    }

    private void AddSurface(WlSurface surface, int x, int y, int z)
    {
        if (!surface.HasContent || surface.Width <= 0 || surface.Height <= 0) return;
        _seen.Add(surface);
        if (!_layers.TryGetValue(surface, out var layer))
        {
            var brush = new ImageBrush { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
            layer = new Layer { Shape = new Rectangle { Fill = brush, SnapsToDevicePixels = true }, Brush = brush };
            _layers[surface] = layer;
            Children.Add(layer.Shape);
        }
        var shape = layer.Shape;
        if (Children.IndexOf(shape) != z && z < Children.Count)
        {
            Children.Remove(shape);
            Children.Insert(Math.Min(z, Children.Count), shape);
        }
        SetLeft(shape, x);
        SetTop(shape, y);
        shape.Width = surface.Width;
        shape.Height = surface.Height;
        UpdatePixels(layer, surface.Content!);

        // wp_viewport's source: a part of the buffer (surface coordinates before scaling)
        if (surface.ViewportSource is { } src && layer.Bitmap is { } bmp)
        {
            double bw = (double)bmp.PixelWidth / surface.BufferScale, bh = (double)bmp.PixelHeight / surface.BufferScale;
            layer.Brush.Viewbox = new Rect(src.X / bw, src.Y / bh, src.W / bw, src.H / bh);
        }
        else layer.Brush.Viewbox = new Rect(0, 0, 1, 1);
    }

    private static void UpdatePixels(Layer layer, SurfaceContent content)
    {
        var format = content.Opaque ? PixelFormats.Bgr32 : PixelFormats.Pbgra32;
        bool fresh = layer.Bitmap is null || layer.Content != content || layer.Bitmap.PixelWidth != content.Width
            || layer.Bitmap.PixelHeight != content.Height || layer.Bitmap.Format != format;
        if (!fresh && layer.Version == content.Version) return;
        var damage = content.TakeDamage();
        if (fresh)
        {
            layer.Bitmap = new WriteableBitmap(content.Width, content.Height, 96, 96, format, null);
            layer.Brush.ImageSource = layer.Bitmap;
            layer.Content = content;
            damage = new RectI(0, 0, content.Width, content.Height);
        }
        damage = damage.Intersect(new RectI(0, 0, content.Width, content.Height));
        if (!damage.IsEmpty)
        {
            // The damage rectangle of the content's pixels, to the same place in the bitmap
            layer.Bitmap!.WritePixels(new Int32Rect(damage.X, damage.Y, damage.Width, damage.Height), content.Pixels, content.Stride,
                damage.X, damage.Y);
        }
        layer.Version = content.Version;
    }
}
