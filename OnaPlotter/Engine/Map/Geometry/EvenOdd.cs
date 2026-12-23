namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The even-odd rule's one step, shared by everything that asks whether a
/// point is in a ring: the fills, the hits and the hazard alarm.
/// </summary>
public static class EvenOdd
{
    /// <summary>
    /// Whether a ray from (<paramref name="x"/>, <paramref name="y"/>) towards
    /// greater X crosses the edge a b. A point is in a ring whose edges it
    /// crosses an odd number of times. An end exactly at
    /// <paramref name="y"/> counts as below it, so a corner between two edges
    /// is crossed once.
    /// </summary>
    public static bool Crosses(double ax, double ay, double bx, double by, double x, double y) =>
        ay > y != by > y && x < (bx - ax) * (y - ay) / (by - ay) + ax;

    /// <summary>Whether <paramref name="p"/> is in <paramref name="ring"/>,
    /// closed implicitly and unwrapped.</summary>
    public static bool Contains(ReadOnlySpan<WorldPoint> ring, WorldPoint p)
    {
        bool inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            inside ^= Crosses(ring[i].X, ring[i].Y, ring[j].X, ring[j].Y, p.X, p.Y);
        return inside;
    }
}
