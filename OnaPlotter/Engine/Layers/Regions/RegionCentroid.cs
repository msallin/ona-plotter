using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Layers.Regions;

/// <summary>
/// Where a region without a centre of its own is marked, focused and located
/// in its popup: <c>regionLayer.js</c> <c>ringCentroid</c>, the area
/// centroid of the first ring in degrees.
/// </summary>
internal static class RegionCentroid
{
    /// <summary>The centroid of a ring as given ([lat, lon] corners, all
    /// finite, whether or not it repeats its first), its longitude unwrapped
    /// from the first corner's. A ring without area, or one so tangled that
    /// its lobes cancel and the centroid falls outside its box, answers the
    /// mean of its corners.</summary>
    public static (double Lat, double Lon) Of(double[][] ring)
    {
        var reading = RegionRing.Of(ring);
        // Relative to the first corner: far from the zero meridian a small
        // ring's cross products would cancel to noise. The edges at that
        // corner have none.
        double lat0 = ring[0][0], lon0 = ring[0][1];
        double south = lat0, north = lat0, turn = 0;
        double twiceArea = 0, cx = 0, cy = 0, sx = 0, sy = 0;
        double x1 = 0, y1 = 0;
        int corners = 1;
        for (int i = 1; i < ring.Length; i++)
        {
            double lat = ring[i][0];
            turn += reading.Turn(ring[i][1], ring[i - 1][1]);
            double x2 = ring[i][1] + turn - lon0, y2 = lat - lat0;
            if (i == ring.Length - 1 && x2 == 0 && y2 == 0) break;
            double cross = x1 * y2 - x2 * y1;
            twiceArea += cross;
            cx += (x1 + x2) * cross;
            cy += (y1 + y2) * cross;
            sx += x2;
            sy += y2;
            (south, north) = (Math.Min(south, lat), Math.Max(north, lat));
            (x1, y1) = (x2, y2);
            corners++;
        }
        if (twiceArea != 0)
        {
            double lat = lat0 + cy / (3 * twiceArea), lon = lon0 + cx / (3 * twiceArea);
            if (lat >= south && lat <= north && lon >= reading.West && lon <= reading.East) return (lat, lon);
        }
        return (lat0 + sy / corners, lon0 + sx / corners);
    }
}
