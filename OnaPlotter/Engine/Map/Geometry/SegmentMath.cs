namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// Point-to-segment distance in a plane, the C# port of
/// <c>wwwroot/js/geomPixels.js</c> <c>pointToSegmentPixels</c> (its tests
/// are the oracle in <c>SegmentMathTests</c>). Shared by the edit sessions
/// (which leg a tap inserts into) and the hit tester (which line a tap
/// lands on). Callers pass Web Mercator world units: the screen is that
/// plane rotated, scaled uniformly and shifted, so distances scale to CSS
/// pixels by the camera's scale and the nearest segment is the same at
/// every zoom and bearing.
/// </summary>
internal static class SegmentMath
{
    /// <summary>
    /// Squared distance from <paramref name="p"/> to the segment
    /// <paramref name="a"/>-<paramref name="b"/>: to the foot of the
    /// perpendicular when it falls inside the segment, else to the nearer
    /// end; a zero-length segment is its point. Squared, so callers that
    /// only rank segments take no square root.
    /// <code>
    /// p (5, 3),  a (0, 0), b (10, 0) -> 9    (foot inside)
    /// p (13, 4), a (0, 0), b (10, 0) -> 25   (past b)
    /// p (8, 9),  a (5, 5), b (5, 5)  -> 25   (degenerate)
    /// </code>
    /// </summary>
    internal static double DistanceSquaredToSegment(WorldPoint p, WorldPoint a, WorldPoint b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double length2 = dx * dx + dy * dy;
        double t = length2 > 0 ? ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length2 : 0.0;
        // A foot past either end is that end itself, not a + 1 * (b - a),
        // which can round off b: a tap nearest a shared vertex is then an
        // exact tie between its two legs, and the lower leg wins.
        WorldPoint foot = t <= 0.0 ? a : t >= 1.0 ? b : new WorldPoint(a.X + t * dx, a.Y + t * dy);
        double ex = foot.X - p.X;
        double ey = foot.Y - p.Y;
        return ex * ex + ey * ey;
    }
}
