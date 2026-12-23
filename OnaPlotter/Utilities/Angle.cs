namespace OnaPlotter.Utilities;

/// <summary>
/// Wraps angles in degrees, however many turns away they are. A NaN or
/// infinite input gives NaN: a caller that must not show or compare one
/// checks first. Longitudes have <see cref="GeoMath.LongitudeDelta"/>.
/// </summary>
public static class Angle
{
    /// <summary>The angle in [0, 360). Example: -90 gives 270, 360 gives 0.</summary>
    public static double Wrap360(double deg)
    {
        double d = deg % 360.0;
        if (d < 0) d += 360.0;
        // -1e-15 + 360 rounds to exactly 360.
        return d >= 360.0 ? 0.0 : d;
    }

    /// <summary>The angle in (-180, 180]. Example: 350 gives -10, -180 gives 180.</summary>
    public static double Wrap180(double deg)
    {
        // Adding 540 also drops the rounding noise of a radian conversion, so
        // a turn of 30 degrees does not read as just over 30.
        double d = (deg % 360.0 + 540.0) % 360.0 - 180.0;
        return d == -180.0 ? 180.0 : d;
    }

    /// <summary>The short way round from one direction to another, in
    /// (-180, 180], positive clockwise. Example: from 350 to 10 gives 20.</summary>
    public static double Delta(double from, double to) => Wrap180(to - from);
}
