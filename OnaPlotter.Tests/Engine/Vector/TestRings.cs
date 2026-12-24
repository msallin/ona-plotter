namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>Rings in tile units for the builder's tests, clockwise with y
/// down (exterior) unless reversed.</summary>
internal static class TestRings
{
    public static int[] Rect(int x0, int y0, int x1, int y1) => [x0, y0, x1, y0, x1, y1, x0, y1];

    /// <summary>The ring the other way round: a hole.</summary>
    public static int[] Reversed(int[] ring) => [.. ring.Chunk(2).Reverse().SelectMany(p => p)];

    /// <summary>A ring that never crosses itself: a point per direction,
    /// between <paramref name="inner"/> and <paramref name="outer"/> from the
    /// centre.</summary>
    public static int[] Star(Random rng, int cx, int cy, double inner, double outer, int points)
    {
        var ring = new int[2 * points];
        for (int i = 0; i < points; i++)
        {
            double angle = 2 * Math.PI * (i + 0.5 * rng.NextDouble()) / points;
            double r = inner + (outer - inner) * rng.NextDouble();
            ring[2 * i] = cx + (int)(r * Math.Cos(angle));
            ring[2 * i + 1] = cy + (int)(r * Math.Sin(angle));
        }
        return ring;
    }
}
