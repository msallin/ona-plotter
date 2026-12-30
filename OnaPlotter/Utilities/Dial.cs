namespace OnaPlotter.Utilities;

/// <summary>Points on an SVG dial: 0 is at the top, angles run clockwise,
/// and y grows downward.</summary>
public static class Dial
{
    /// <summary>The point <paramref name="r"/> from the centre at an angle in
    /// degrees. Example: centre (250, 250), 90 degrees, r 100 gives (350, 250).</summary>
    public static (double X, double Y) Point(double cx, double cy, double deg, double r) =>
        PointRad(cx, cy, deg * GeoMath.DegToRad, r);

    /// <summary><see cref="Point"/> for an angle in radians.</summary>
    public static (double X, double Y) PointRad(double cx, double cy, double rad, double r) =>
        (cx + Math.Sin(rad) * r, cy - Math.Cos(rad) * r);
}
