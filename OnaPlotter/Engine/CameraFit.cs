namespace OnaPlotter.Engine;

/// <summary>What a camera fit leaves free at each edge of the chart, CSS px,
/// for what lies over it there. <c>default</c>: the whole chart is used.</summary>
public readonly record struct FitInsets(double Left, double Top, double Right, double Bottom);

/// <summary>
/// Port of Leaflet's <c>fitBounds</c> (<c>getBoundsZoom</c> and
/// <c>_getBoundsCenterZoom</c>): the zoom at which a world box fits the
/// viewport minus the insets and a padding on every side, snapped down to the
/// map's zoom step, and the camera centre that puts the box in the middle of
/// what is left. On a turned camera the box is fitted as it lies on screen:
/// its extent along the screen axes at that bearing, so every corner of it
/// stays inside the padding. <c>fitInView</c> in <c>mapRotation.js</c> is the
/// Leaflet chart's.
/// <para>Example: a box 0.001 world units wide and tall in a 1024 x 768
/// viewport with 40 px padding: scale = min(944, 688) / 0.001 = 688 000 px
/// per world unit, zoom = log2(688 000 / 256) = 11.39, snapped (step 1)
/// to 11.</para>
/// </summary>
public static class CameraFit
{
    /// <summary>The centre and zoom that fit <paramref name="min"/>..<paramref name="max"/>
    /// (world units, any order) into the camera's viewport.</summary>
    /// <param name="paddingPx">Padding on each side, CSS px (Leaflet's
    /// <c>padding: [p, p]</c>).</param>
    /// <param name="snap">The zoom step the result lands on (Leaflet's
    /// <c>zoomSnap</c>); 0 for none.</param>
    /// <param name="bearingDeg">The camera bearing the box is fitted at
    /// (<see cref="MapCamera.BearingDeg"/>); 0 is north up.</param>
    /// <param name="maxZoom">The highest zoom to go to, the camera's own
    /// aside.</param>
    /// <param name="insets">What to leave free at the edges, the padding
    /// aside.</param>
    public static (WorldPoint Center, double Zoom) Fit(MapCamera camera, WorldPoint min, WorldPoint max,
        double paddingPx, double snap, double bearingDeg = 0, double maxZoom = double.PositiveInfinity,
        FitInsets insets = default)
    {
        ArgumentNullException.ThrowIfNull(camera);
        double x0 = Math.Min(min.X, max.X), x1 = Math.Max(min.X, max.X);
        double y0 = Math.Min(min.Y, max.Y), y1 = Math.Max(min.Y, max.Y);
        var center = new WorldPoint((x0 + x1) / 2, (y0 + y1) / 2);
        // At least a px, so that a tiny viewport gives the least zoom.
        double width = Math.Max(1, camera.ViewportWidth - insets.Left - insets.Right - 2 * paddingPx);
        double height = Math.Max(1, camera.ViewportHeight - insets.Top - insets.Bottom - 2 * paddingPx);
        // The box's extent along the screen axes: a w x h box turned by the
        // bearing spans |w cos| + |h sin| across and |w sin| + |h cos| down.
        double w = x1 - x0, h = y1 - y0;
        var (sin, cos) = bearingDeg == 0 ? (0.0, 1.0) : Math.SinCos(bearingDeg * Utilities.GeoMath.DegToRad);
        double extentX = w * Math.Abs(cos) + h * Math.Abs(sin);
        double extentY = w * Math.Abs(sin) + h * Math.Abs(cos);
        // A point (or a line along one axis) fits at any zoom: Leaflet's
        // scale is Infinity there and the zoom clamps to the maximum.
        double scaleX = extentX > 0 ? width / extentX : double.PositiveInfinity;
        double scaleY = extentY > 0 ? height / extentY : double.PositiveInfinity;
        double scale = Math.Min(scaleX, scaleY);
        double zoom = double.IsPositiveInfinity(scale) ? camera.MaxZoom : Math.Log2(scale / MapCamera.TileSizePx);
        if (snap > 0 && double.IsFinite(zoom))
        {
            // Leaflet rounds to a hundredth of the step first, so 10.9999
            // from float noise lands on 11 rather than 10.
            double fine = snap / 100;
            // JS Math.round: halves round up.
            zoom = Math.Floor(zoom / fine + 0.5) * fine;
            zoom = Math.Floor(zoom / snap) * snap;
        }
        zoom = Math.Clamp(Math.Min(zoom, maxZoom), camera.MinZoom, camera.MaxZoom);
        // The middle of the free part is this far from the viewport's; the
        // camera looks as far the other way from the box, on the turned chart.
        double dx = (insets.Left - insets.Right) / 2, dy = (insets.Top - insets.Bottom) / 2;
        double worldPx = MapCamera.TileSizePx * Math.Pow(2, zoom);
        return (new WorldPoint(center.X - (dx * cos - dy * sin) / worldPx, center.Y - (dx * sin + dy * cos) / worldPx), zoom);
    }
}
