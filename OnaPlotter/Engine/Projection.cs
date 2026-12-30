using OnaPlotter.Utilities;

namespace OnaPlotter.Engine;

/// <summary>
/// A point in Web Mercator world units: the whole z0 world is the unit
/// square, <see cref="X"/> grows east from the antimeridian (lon -180 is
/// 0, lon +180 is 1) and <see cref="Y"/> grows south from the Mercator
/// limit (lat +85.05 is 0, lat -85.05 is 1), the same orientation as XYZ
/// tile indices. <see cref="X"/> is not wrapped: a value past 1 is the
/// next world copy east, which is how geometry near the antimeridian
/// stays continuous around the camera.
/// </summary>
public readonly record struct WorldPoint(double X, double Y)
{
    public static WorldPoint operator +(WorldPoint a, WorldPoint b) => new(a.X + b.X, a.Y + b.Y);
    public static WorldPoint operator -(WorldPoint a, WorldPoint b) => new(a.X - b.X, a.Y - b.Y);
}

/// <summary>
/// A geographic bounding box in decimal degrees. <see cref="West"/> may
/// be greater than 180 or <see cref="East"/> less than -180 only in the
/// unwrapped form <see cref="MapCamera.VisibleBounds"/> produces, so a box
/// that spans the antimeridian is still one west-to-east interval
/// (for example West 170, East 190).
/// </summary>
public readonly record struct GeoBounds(double South, double West, double North, double East)
{
    /// <summary>A chart resource's <c>[west, south, east, north]</c>; null
    /// (the whole world) for anything else.
    /// <see cref="Tiles.ChartTileSource"/> ignores bounds that are not on the
    /// globe.</summary>
    public static GeoBounds? FromChart(double[]? bounds) =>
        bounds is [var w, var s, var e, var n] ? new GeoBounds(s, w, n, e) : null;
}

/// <summary>
/// WGS84 latitude/longitude to spherical Web Mercator world units and
/// back. This is the only place the engine converts between the two:
/// the camera, the tile pyramid and every scene batch work in world
/// units, and the renderer never sees a latitude.
///
/// <para>The ellipsoid is treated as a sphere, exactly as XYZ tile
/// servers (EPSG:3857) do, so tile edges computed here land on the
/// tile server's pixel grid.</para>
/// </summary>
public static class Projection
{
    /// <summary>Latitude where the Mercator square ends,
    /// <c>atan(sinh(pi))</c> in degrees. Positions further north or south
    /// are clamped to this edge.</summary>
    public static readonly double MaxLatitude = Math.Atan(Math.Sinh(Math.PI)) * GeoMath.RadToDeg;

    /// <summary>Length of the equator in metres, i.e. metres per world unit
    /// at latitude 0. On the radius the app measures its distances with
    /// (<see cref="GeoMath.EarthRadiusMeters"/>), not the equatorial one of
    /// EPSG:3857, so that what is drawn at a distance lies where the ruler
    /// measures it. World units, and so the tiles, depend on neither.</summary>
    public const double EquatorMeters = 2.0 * Math.PI * GeoMath.EarthRadiusMeters;

    /// <summary>
    /// Projects a position to world units. Longitude is not wrapped
    /// (lon 190 gives X 1.0278, the next world copy) and latitude is
    /// clamped to <see cref="MaxLatitude"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Either coordinate is
    /// NaN or infinite. A missing fix must be filtered by the caller; a
    /// NaN vertex would silently vanish from the GPU batch.</exception>
    public static WorldPoint ToWorld(double latDeg, double lonDeg)
    {
        if (!double.IsFinite(latDeg)) throw new ArgumentOutOfRangeException(nameof(latDeg), latDeg, "latitude must be finite");
        if (!double.IsFinite(lonDeg)) throw new ArgumentOutOfRangeException(nameof(lonDeg), lonDeg, "longitude must be finite");
        double lat = Math.Clamp(latDeg, -MaxLatitude, MaxLatitude) * GeoMath.DegToRad;
        double x = (lonDeg + 180.0) / 360.0;
        // y = 1/2 - ln(tan(pi/4 + lat/2)) / 2pi, written with asinh(tan)
        // which is the same function but stays accurate near the poles.
        double y = 0.5 - Math.Asinh(Math.Tan(lat)) / (2.0 * Math.PI);
        return new WorldPoint(x, y);
    }

    /// <summary>
    /// Inverse of <see cref="ToWorld"/>. Longitude is not wrapped either
    /// (X 1.0278 gives lon 190); use <see cref="NormalizeLongitude"/> for
    /// display. Y outside 0..1 clamps to the Mercator edge.
    /// </summary>
    public static (double Lat, double Lon) ToLatLon(WorldPoint p)
    {
        double y = Math.Clamp(p.Y, 0.0, 1.0);
        double lat = Math.Atan(Math.Sinh((0.5 - y) * 2.0 * Math.PI)) * GeoMath.RadToDeg;
        double lon = p.X * 360.0 - 180.0;
        return (lat, lon);
    }

    /// <summary>Wraps a longitude into [-180, 180).</summary>
    public static double NormalizeLongitude(double lonDeg)
    {
        double l = (lonDeg + 180.0) % 360.0;
        if (l < 0) l += 360.0;
        return l - 180.0;
    }

    /// <summary>Wraps a world X into [0, 1).</summary>
    public static double WrapX(double x)
    {
        double w = x - Math.Floor(x);
        // x - floor(x) can round up to exactly 1.0 for tiny negative x.
        return w >= 1.0 ? 0.0 : w;
    }

    /// <summary>
    /// Moves <paramref name="x"/> by whole worlds so it lies within half a
    /// world of <paramref name="referenceX"/>. Used to place a vessel west
    /// of the antimeridian next to a camera east of it.
    /// Example: x 0.01 (lon -176.4) near reference 0.99 (lon 176.4) gives 1.01.
    /// </summary>
    public static double UnwrapNear(double x, double referenceX) =>
        x - Math.Round(x - referenceX, MidpointRounding.AwayFromZero);

    /// <summary>Ground metres covered by one world unit along a parallel
    /// at the given latitude (Mercator scale factor 1 / cos(lat)).</summary>
    public static double MetersPerWorldUnit(double latDeg) =>
        EquatorMeters * Math.Cos(Math.Clamp(latDeg, -MaxLatitude, MaxLatitude) * GeoMath.DegToRad);
}
