namespace OnaPlotter.Utilities;

/// <summary>A geographic circle as a closed GeoJSON ring: the outline of a
/// circle region.</summary>
public static class CircleGeometry
{
    /// <summary>Default vertex count for circle approximation. 32 is
    /// visually indistinguishable from a true circle at chart zooms up
    /// to ~100 m/px and is 64 floats on the wire, trivially cheap.</summary>
    public const int DefaultVertexCount = 32;

    /// <summary>
    /// Builds a closed linear ring approximating a circle of the given
    /// radius (metres) about a lat/lon centre. Output is GeoJSON order:
    /// each vertex is <c>[lon, lat]</c>, and the first vertex is
    /// repeated at the end to close the ring.
    /// </summary>
    /// <param name="lat">Centre latitude, degrees.</param>
    /// <param name="lon">Centre longitude, degrees.</param>
    /// <param name="radiusMeters">Circle radius, metres.</param>
    /// <param name="vertices">Corners of the ring, without the closing
    /// point; at least 3, as fewer enclose nothing. See
    /// <see cref="DefaultVertexCount"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when
    /// <paramref name="vertices"/> is below 3.</exception>
    public static double[][] BuildRing(double lat, double lon, double radiusMeters, int vertices)
    {
        if (vertices < 3)
            throw new ArgumentOutOfRangeException(nameof(vertices), vertices,
                "A circle ring needs at least 3 vertices.");

        double cosLat = Math.Cos(lat * GeoMath.DegToRad);
        double metersPerDegLon = GeoMath.MetersPerDegree * cosLat;
        // Pole safety: cos(lat) approaches 0 near the poles, so dividing
        // by metersPerDegLon would explode dLon. Floor at 1 m/deg means
        // the ring degenerates to a north-south line near the pole
        // rather than producing NaN coordinates.
        if (metersPerDegLon < 1) metersPerDegLon = 1;

        var ring = new double[vertices + 1][];
        for (int i = 0; i < vertices; i++)
        {
            double angle = 2 * Math.PI * i / vertices;
            double dLat = (radiusMeters * Math.Cos(angle)) / GeoMath.MetersPerDegree;
            double dLon = (radiusMeters * Math.Sin(angle)) / metersPerDegLon;
            // Wrap longitude into [-180, 180). A circle whose centre is
            // within ~radiusMeters of the antimeridian (Pacific
            // anchorages, dateline crossings) would otherwise emit
            // vertices at lon=180.04 / lon=-179.96 next to each other,
            // and a renderer draws that as a giant globe-girdling shape
            // smearing across the whole map width.
            double newLon = GeoMath.LongitudeDelta(0, lon + dLon);
            ring[i] = [newLon, lat + dLat];
        }
        ring[vertices] = ring[0]; // close
        return ring;
    }
}
