using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Map.Editing;

/// <summary>A vertex of an edit session, in decimal degrees.</summary>
internal interface IGeoVertex
{
    double Lat { get; }
    double Lon { get; }
}

/// <summary>
/// Plane geometry the edit sessions share: which leg of a polyline a tap
/// is closest to, and the finite-coordinate guard every session entry
/// point applies.
///
/// <para>"Closest" is measured in Web Mercator world units. The screen is
/// that plane scaled, rotated and shifted uniformly, so the leg nearest
/// in world units is the leg nearest on screen at every zoom and bearing,
/// and no camera is needed to pick it. Each leg goes the short way round
/// the world, as it is drawn, and counts in whichever world copy the position
/// is nearest.</para>
/// </summary>
internal static class EditGeometry
{
    /// <summary>
    /// Index of the leg (vertex <c>k</c> to <c>k + 1</c>) closest to the
    /// given position, the lowest index on a tie. A tap nearest a vertex
    /// therefore picks the leg arriving at it, so the new vertex goes in
    /// before that vertex. The caller guarantees at least two vertices.
    /// <code>
    /// vertices (0,0) (0,1) (0,2) [lat, lon], tap (0.1, 1.6) -> 1
    /// </code>
    /// </summary>
    internal static int NearestLeg<T>(ReadOnlySpan<T> vertices, double lat, double lon)
        where T : struct, IGeoVertex
    {
        WorldPoint p = Projection.ToWorld(lat, lon);
        WorldPoint a = FromTap(vertices[0], p);
        int best = 0;
        double bestDistance2 = double.PositiveInfinity;
        for (int k = 0; k < vertices.Length - 1; k++)
        {
            WorldPoint b = FromTap(vertices[k + 1], p);
            // Worlds are taken off the vertices' own offsets, so a vertex is
            // as far from the tap in both its legs: a tie, to the bit.
            double worlds = Math.Round(b.X - a.X);
            double shift = Math.Round((a.X + b.X - worlds) / 2);
            // The copy whose middle is nearest, and its neighbours: a slanted
            // leg across the oceans can end closer to the tap in one of them.
            for (int copy = -1; copy <= 1; copy++)
            {
                double x = shift + copy;
                double d2 = SegmentMath.DistanceSquaredToSegment(default, new WorldPoint(a.X - x, a.Y),
                    new WorldPoint(b.X - (worlds + x), b.Y));
                if (d2 < bestDistance2)
                {
                    bestDistance2 = d2;
                    best = k;
                }
            }
            a = b;
        }
        return best;
    }

    private static WorldPoint FromTap<T>(in T vertex, WorldPoint tap) where T : struct, IGeoVertex
    {
        WorldPoint at = Projection.ToWorld(vertex.Lat, vertex.Lon);
        return new WorldPoint(at.X - tap.X, at.Y - tap.Y);
    }

    /// <summary>The squared point-to-segment distance the legs are ranked
    /// by; <see cref="SegmentMath.DistanceSquaredToSegment"/> is the one
    /// implementation and this forwards to it.</summary>
    internal static double DistanceSquaredToSegment(WorldPoint p, WorldPoint a, WorldPoint b) =>
        SegmentMath.DistanceSquaredToSegment(p, a, b);

    /// <summary>Throws for a NaN or infinite coordinate. A non-finite
    /// vertex would poison every leg distance and vanish from the GPU
    /// batch, so it is a caller bug, never data to keep.</summary>
    internal static void RequireFinite(double lat, double lon)
    {
        if (!double.IsFinite(lat)) throw new ArgumentOutOfRangeException(nameof(lat), lat, "latitude must be finite");
        if (!double.IsFinite(lon)) throw new ArgumentOutOfRangeException(nameof(lon), lon, "longitude must be finite");
    }

    /// <summary>
    /// Checks a <c>[lat, lon]</c> row of a coordinate list handed to a
    /// session (load or restore), so a bad row is refused before any state
    /// changes.
    /// </summary>
    internal static void RequireLatLonRow(double[]? row, int index, string paramName)
    {
        if (row is null || row.Length < 2)
            throw new ArgumentException($"coordinate {index} is not a [lat, lon] pair", paramName);
        if (!double.IsFinite(row[0]) || !double.IsFinite(row[1]))
            throw new ArgumentException($"coordinate {index} is not finite", paramName);
    }
}
