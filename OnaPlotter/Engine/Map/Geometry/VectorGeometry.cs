using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The great-circle constructions of <see cref="GeoMath"/> in world units:
/// the shared core of the own-ship figures in this namespace.
///
/// <para><b>World copies.</b> A destination comes out continuous with its
/// start: <see cref="GeoMath.DestPoint"/> never wraps the longitude it
/// returns (it stays within half a turn of the start's), and
/// <see cref="Projection.ToWorld"/> does not wrap either, so a vector
/// from lon 179.99 east ends at X 1.0001, not at 0.0001. A whole figure
/// is moved to the world copy next to the camera with one
/// <see cref="Projection.UnwrapNear"/> on its start.</para>
/// </summary>
public static class VectorGeometry
{
    /// <summary>
    /// The world point reached from (<paramref name="latDeg"/>,
    /// <paramref name="lonDeg"/>) after <paramref name="meters"/> on the
    /// initial bearing <paramref name="bearingRad"/> (radians clockwise
    /// from true north), on the sphere of <see cref="GeoMath.EarthRadiusMeters"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An argument is NaN
    /// or infinite.</exception>
    public static WorldPoint Destination(double latDeg, double lonDeg, double bearingRad, double meters)
    {
        ThrowIfNotFinite(bearingRad, nameof(bearingRad));
        ThrowIfNotFinite(meters, nameof(meters));
        var (lat, lon) = GeoMath.DestPoint(latDeg, lonDeg, bearingRad, meters);
        // A non-finite start makes a non-finite destination, which
        // ToWorld rejects.
        return Projection.ToWorld(lat, lon);
    }

    /// <summary>
    /// Writes a geodesic circle of <paramref name="radiusMeters"/> about
    /// the centre into <paramref name="destination"/> as a closed ring:
    /// <c>destination.Length - 1</c> vertices evenly spaced in bearing,
    /// clockwise from due north, and the first vertex repeated at the end.
    ///
    /// <para>Every vertex lies exactly on the circle (a
    /// <see cref="GeoMath.DestPoint"/> at the radius).</para>
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/>
    /// holds fewer than 4 points (a ring needs 3 vertices).</exception>
    /// <exception cref="ArgumentOutOfRangeException">The radius is not
    /// positive and finite, or the centre is not finite.</exception>
    public static void Circle(double latDeg, double lonDeg, double radiusMeters, Span<WorldPoint> destination)
    {
        if (destination.Length < 4)
            throw new ArgumentException("a ring needs at least 3 vertices plus the closing point", nameof(destination));
        if (!(radiusMeters > 0) || double.IsPositiveInfinity(radiusMeters))
            throw new ArgumentOutOfRangeException(nameof(radiusMeters), radiusMeters, "radius must be positive and finite");
        int vertices = destination.Length - 1;
        double step = 2.0 * Math.PI / vertices;
        for (int i = 0; i < vertices; i++)
            destination[i] = Destination(latDeg, lonDeg, i * step, radiusMeters);
        destination[vertices] = destination[0];
    }

    /// <summary>Whole worlds from <paramref name="reference"/> to <paramref name="x"/>:
    /// <c>Projection.UnwrapNear(x, reference) == x - WorldsAway(x, reference)</c>.
    /// A figure anchored at the boat subtracts it from all its points, so
    /// they move to the boat's world copy together.
    /// Example: x 0.0003 (lon -179.9), reference 0.9997 (lon 179.9) -> -1.</summary>
    internal static double WorldsAway(double x, double reference) =>
        Math.Round(x - reference, MidpointRounding.AwayFromZero);

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for a NaN
    /// or infinite input; the geometry here never draws one (a NaN vertex
    /// vanishes from the GPU batch without a trace).</summary>
    internal static void ThrowIfNotFinite(double value, string paramName)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(paramName, value, "must be finite");
    }

    /// <summary>Throws <see cref="ArgumentException"/> unless a frame
    /// record's own copy of the fix is <paramref name="boat"/>: a figure
    /// starts at the projected boat and must not be handed another
    /// frame's record.</summary>
    internal static void ThrowIfNotAt(in GeoPosition boat, double lat, double lon, string paramName)
    {
        if (!lat.Equals(boat.Lat) || !lon.Equals(boat.Lon))
            throw new ArgumentException($"the record's fix ({lat}, {lon}) is not the boat's ({boat.Lat}, {boat.Lon})", paramName);
    }
}
