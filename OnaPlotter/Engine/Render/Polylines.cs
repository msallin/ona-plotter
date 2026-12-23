using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// Polylines in world units, the one polyline storage of the engine: a span
/// of <see cref="WorldPoint"/>s placed by <see cref="WorldWrap"/> (the first
/// point in the copy on screen, each next one continuing from it, so the
/// line is continuous across the antimeridian). The same span is what a
/// layer writes its <see cref="LineRecord"/>s from and what it offers to
/// <see cref="HitTester.TestPolyline"/>. Pure and allocation free.
/// </summary>
public static class Polylines
{
    /// <summary>
    /// Writes one record per segment of <paramref name="world"/> into
    /// <paramref name="destination"/>, relative to <paramref name="origin"/>,
    /// with the running path length for dashes. Returns the number of
    /// records (points - 1, or 0 for fewer than two points).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    public static int WriteRecords(ReadOnlySpan<WorldPoint> world, WorldPoint origin, float widthPx, float dashPx, float gapPx,
        Rgba color, Span<float> destination)
    {
        int segments = Math.Max(0, world.Length - 1);
        if (destination.Length < segments * LineRecord.Floats) throw new ArgumentException("destination too short", nameof(destination));
        double length = 0;
        for (int i = 0; i < segments; i++)
        {
            var a = world[i];
            var b = world[i + 1];
            LineRecord.Write(destination.Slice(i * LineRecord.Floats), (float)(a.X - origin.X), (float)(a.Y - origin.Y),
                (float)(b.X - origin.X), (float)(b.Y - origin.Y), (float)length, widthPx, dashPx, gapPx, color);
            double dx = b.X - a.X, dy = b.Y - a.Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
        return segments;
    }

    /// <summary>The bounding box of the points.</summary>
    public static (WorldPoint Min, WorldPoint Max) Bounds(ReadOnlySpan<WorldPoint> world)
    {
        double x0 = double.PositiveInfinity, y0 = double.PositiveInfinity;
        double x1 = double.NegativeInfinity, y1 = double.NegativeInfinity;
        foreach (var p in world)
        {
            x0 = Math.Min(x0, p.X);
            x1 = Math.Max(x1, p.X);
            y0 = Math.Min(y0, p.Y);
            y1 = Math.Max(y1, p.Y);
        }
        return (new WorldPoint(x0, y0), new WorldPoint(x1, y1));
    }
}
