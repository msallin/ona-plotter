using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Utilities;

/// <summary>
/// Pure geometry helpers for user-drawn polygons (regions / no-go zones /
/// anchorages). The renderer (JS) emits the vertex array; metrics like
/// area belong here so the formula can be unit-tested without a browser
/// and any future C#-side consumer (CSV export, region overlap check)
/// uses the same number the polygon-edit panel displays.
/// </summary>
public static class PolygonGeometry
{
    /// <summary>True when the rings have the same vertices in the same order,
    /// whether or not either repeats its first vertex at the end. The compare
    /// is exact: an untouched vertex comes back from the editor as the doubles
    /// it was loaded with.
    /// <c>[[a],[b],[c],[a]] vs [[a],[b],[c]] -> true</c></summary>
    public static bool SameRing(double[][] a, double[][] b)
    {
        int n = OpenLength(a);
        if (n != OpenLength(b)) return false;
        for (int i = 0; i < n; i++)
        {
            if (!a[i].AsSpan().SequenceEqual(b[i])) return false;
        }
        return true;
    }

    /// <summary>The number of vertices without the one that closes the
    /// ring.</summary>
    public static int OpenLength(double[][] ring) =>
        ring.Length > 1 && ring[0].AsSpan().SequenceEqual(ring[^1]) ? ring.Length - 1 : ring.Length;

    /// <summary>
    /// Area of a polygon defined by [lat, lon] vertex pairs, in square
    /// metres. Uses the shoelace formula on an equirectangular projection
    /// anchored at the first vertex's latitude - accurate to a small
    /// fraction of a percent for the typical 100 m to 10 km regions
    /// sailors draw, and avoids the cost of a proper geodesic area for a
    /// metric the helm reads as "roughly this many hectares".
    /// </summary>
    /// <remarks>
    /// Returns 0 for fewer than three vertices (no enclosed area). The
    /// ring is treated as closed implicitly - the last vertex links back
    /// to the first; callers do not need to repeat the opening point.
    /// Sign of the signed area is discarded so winding order does not
    /// matter (helms drawing clockwise vs counter-clockwise both get a
    /// positive metric). Edges go the way <see cref="RegionRing"/> reads
    /// them, so a ring over the antimeridian has the area the chart shows.
    /// </remarks>
    public static double AreaSquareMeters(double[][] coords)
    {
        if (coords is null || coords.Length < 3) return 0;

        // Anchor scale at the first vertex's latitude; sailing-scale
        // regions span well under a degree of latitude, so the cosine
        // is effectively constant across the polygon.
        double lat0Rad = coords[0][0] * Math.PI / 180.0;
        double cosLat = Math.Cos(lat0Rad);
        double metersPerDegLon = CircleGeometry.MetersPerDegLatitude * cosLat;

        var reading = RegionRing.Of(coords);
        // Whole turns of a's longitude and b's.
        double turnA = 0, turnB = 0;
        double signedDoubleArea = 0;
        int n = coords.Length;
        for (int i = 0; i < n; i++)
        {
            double[] a = coords[i];
            double[] b = coords[(i + 1) % n];
            if (a is null || b is null || a.Length < 2 || b.Length < 2) continue;

            turnA = turnB;
            // Closed at the first vertex as it was, not a turn further on.
            turnB = i + 1 == n ? 0 : turnA + reading.Turn(b[1], a[1]);
            double x1 = (a[1] + turnA) * metersPerDegLon;
            double y1 = a[0] * CircleGeometry.MetersPerDegLatitude;
            double x2 = (b[1] + turnB) * metersPerDegLon;
            double y2 = b[0] * CircleGeometry.MetersPerDegLatitude;
            signedDoubleArea += (x1 * y2) - (x2 * y1);
        }

        return Math.Abs(signedDoubleArea) / 2.0;
    }
}
