namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Drops points too close to the one before to be told apart on screen. How
/// much that saves is up to the tiles: little where their maker simplified
/// them already. A point on the tile's edge always stays, so two
/// neighbours, each thinned on its own, still meet in the same points: thin
/// after <see cref="TileClip"/>, which puts them there. Works in place on
/// x, y pairs in tile units.
/// </summary>
public static class PointThinning
{
    /// <summary>Thins a ring; 0 when less than three points are
    /// left.</summary>
    /// <returns>The points left.</returns>
    public static int ThinRing(Span<double> ring, int count, double minDistance, int extent)
    {
        int left = ThinLine(ring, count, minDistance, extent);
        return left < 3 ? 0 : left;
    }

    /// <summary>Drops every point nearer than
    /// <paramref name="minDistance"/> to the last one kept, but never the
    /// first, the last or one on the tile's edge.</summary>
    /// <returns>The points left.</returns>
    public static int ThinLine(Span<double> line, int count, double minDistance, int extent)
    {
        if (count <= 2) return count;
        double nearest = minDistance * minDistance;
        int kept = 1;
        for (int i = 1; i < count; i++)
        {
            double x = line[2 * i], y = line[2 * i + 1];
            double dx = x - line[2 * kept - 2], dy = y - line[2 * kept - 1];
            bool onEdge = x == 0 || y == 0 || x == extent || y == extent;
            if (dx * dx + dy * dy < nearest && !onEdge && i < count - 1) continue;
            line[2 * kept] = x;
            line[2 * kept + 1] = y;
            kept++;
        }
        return kept;
    }

    /// <summary>The distance in tile units that is
    /// <paramref name="thinPx"/> on screen, e.g. 0.5 px at 4096 units over
    /// 512 px is 4.</summary>
    public static double DistanceFor(double thinPx, int extent, int displayTilePx) => thinPx * extent / displayTilePx;
}
