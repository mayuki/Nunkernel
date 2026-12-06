namespace Nunkernel.Wayland;

/// <summary>An integer rectangle.</summary>
public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(double x, double y) => x >= X && y >= Y && x < Right && y < Bottom;

    public RectI Intersect(RectI other)
    {
        int x = Math.Max(X, other.X), y = Math.Max(Y, other.Y);
        int r = Math.Min(Right, other.Right), b = Math.Min(Bottom, other.Bottom);
        return r > x && b > y ? new RectI(x, y, r - x, b - y) : default;
    }

    public RectI Offset(int dx, int dy) => this with { X = X + dx, Y = Y + dy };
}

/// <summary>A set of rectangles (wl_region): additions and subtractions, tested point by point.</summary>
public sealed class Region
{
    private readonly List<(RectI Rect, bool Add)> _ops = [];

    public bool IsEmpty => _ops.Count == 0;

    public void Add(RectI r) => _ops.Add((r, true));
    public void Subtract(RectI r) => _ops.Add((r, false));

    public bool Contains(double x, double y)
    {
        bool inside = false;
        foreach (var (rect, add) in _ops)
            if (rect.Contains(x, y)) inside = add;
        return inside;
    }

    public Region Clone()
    {
        var r = new Region();
        r._ops.AddRange(_ops);
        return r;
    }
}
