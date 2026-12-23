using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// What of a layer the camera shows, for the layers that skip the rest: the
/// upright box around the viewport in world units (a turned viewport's box
/// is larger than what it shows). A feature is drawn in one world copy, so
/// the box is compared with where it is drawn and nothing wraps here.
/// </summary>
internal readonly struct ViewBox
{
    private readonly WorldPoint _center;
    private readonly double _halfWidth;
    private readonly double _halfHeight;
    private readonly double _scale;

    public ViewBox(MapCamera camera)
    {
        _center = camera.Center;
        _scale = camera.Scale;
        // Opposite corners lie on either side of the centre, so two
        // neighbouring ones give the extent.
        var a = camera.ScreenToWorld(new ScreenPoint(0, 0));
        var b = camera.ScreenToWorld(new ScreenPoint(camera.ViewportWidth, 0));
        _halfWidth = Math.Max(Math.Abs(a.X - _center.X), Math.Abs(b.X - _center.X));
        _halfHeight = Math.Max(Math.Abs(a.Y - _center.Y), Math.Abs(b.Y - _center.Y));
    }

    /// <summary>Whether what is drawn within <paramref name="min"/> ..
    /// <paramref name="max"/>, reaching <paramref name="reachPx"/> CSS px
    /// past it (half a line's width), touches the box.</summary>
    public bool Touches(WorldPoint min, WorldPoint max, double reachPx)
    {
        double reach = reachPx / _scale;
        return min.X - reach <= _center.X + _halfWidth && max.X + reach >= _center.X - _halfWidth
            && min.Y - reach <= _center.Y + _halfHeight && max.Y + reach >= _center.Y - _halfHeight;
    }

    /// <summary>The box's left and right side, <paramref name="reachPx"/> CSS
    /// px further out.</summary>
    public (double Left, double Right) SpanX(double reachPx)
    {
        double half = _halfWidth + reachPx / _scale;
        return (_center.X - half, _center.X + half);
    }

    /// <summary>Whether something drawn at <paramref name="at"/> (in the
    /// world copy it is drawn in) that extends <paramref name="reachPx"/>
    /// CSS px from there reaches the viewport; false while the viewport has
    /// no size.</summary>
    public static bool Shows(MapCamera camera, WorldPoint at, double reachPx)
    {
        if (!camera.IsVisible) return false;
        var s = camera.WorldToScreen(at);
        return s.X >= -reachPx && s.Y >= -reachPx
            && s.X <= camera.ViewportWidth + reachPx && s.Y <= camera.ViewportHeight + reachPx;
    }
}
