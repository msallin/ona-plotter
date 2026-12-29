namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The one rule for which world copy a feature is drawn in, shared by
/// everything that has to agree with what is drawn (the hit tester, the
/// label placer, the scene layers).
///
/// <para><b>The rule.</b> A feature's first point goes to the copy the
/// camera shows (<see cref="NearView"/>: on screen, or nearest it); every
/// further point of a line or
/// ring goes next to the point before it (<see cref="Continue"/>), so a
/// line crossing the antimeridian stays one line and is drawn, and hit,
/// where its first point put it. Example: with the camera at X 0.95, a
/// track whose fixes are at X 0.01, 0.99 and 0.97 is drawn at 1.01, 0.99
/// and 0.97 (the first fix in the copy on screen, each next one within half a
/// world of the one before), not split across two copies.</para>
/// </summary>
public static class WorldWrap
{
    /// <summary>Moves <paramref name="p"/> by whole worlds to within half
    /// a world of <paramref name="referenceX"/>: a feature's first point
    /// next to the camera centre.
    /// Example: X 0.01 near reference 0.99 gives 1.01.</summary>
    public static WorldPoint Near(WorldPoint p, double referenceX) => new(Projection.UnwrapNear(p.X, referenceX), p.Y);

    /// <summary>
    /// The world copy of <paramref name="p"/> the camera shows: of the copy
    /// <see cref="Near"/> the centre and the copies one world either side,
    /// the first whose screen point lies inside the viewport (the near one
    /// first), else the one whose screen point is nearest it. Near the
    /// centre on X alone is not enough once the map is zoomed out and
    /// turned: a rotated viewport wider than half a world shows a point in
    /// a copy more than half a world from the centre along X. Every feature
    /// that must agree with what is drawn (labels, hit tests, the layers'
    /// first points) takes its copy here.
    ///
    /// <para>Most points are so much nearer the centre than their other
    /// copies that no projection is needed to tell
    /// (<see cref="IsNearestTheView"/>). The others, zoomed out or about half
    /// a world away, take three projections at most. The rule holds off
    /// screen too: a wide region or a long line takes its copy from one
    /// point, and may reach into the view from there.</para>
    /// </summary>
    public static WorldPoint NearView(WorldPoint p, MapCamera camera)
    {
        var near = Near(p, camera.Center.X);
        if (IsNearestTheView(near, camera)) return near;
        double best = OutsideSquared(camera.WorldToScreen(near), camera);
        if (best == 0) return near;
        var chosen = near;
        for (int k = -1; k <= 1; k += 2)
        {
            var copy = new WorldPoint(near.X + k, near.Y);
            double d = OutsideSquared(camera.WorldToScreen(copy), camera);
            if (d < best)
            {
                best = d;
                chosen = copy;
            }
        }
        return chosen;
    }

    // Whether the near copy is certainly as near the viewport as any other,
    // at any bearing; false when only the projections can tell. In worlds,
    // the near copy is r = |(dx, dy)| from the centre and the next one
    // r' = |(1 - dx, dy)|. The near one is at most r from the viewport, the
    // next at least r' less half the diagonal, and half the diagonal is at
    // most half of width plus height. So r' - r has to be that much, and
    // r' - r = (1 - 2dx) / (r' + r), where r' + r is at most 1 + 2dy.
    private static bool IsNearestTheView(WorldPoint near, MapCamera camera)
    {
        double dx = Math.Abs(near.X - camera.Center.X), dy = Math.Abs(near.Y - camera.Center.Y);
        return (1 - 2 * dx) * camera.Scale >= (1 + 2 * dy) * (camera.ViewportWidth + camera.ViewportHeight) / 2;
    }

    // Squared distance from a screen point to the viewport, 0 inside.
    private static double OutsideSquared(ScreenPoint s, MapCamera camera)
    {
        double dx = Math.Max(0, Math.Max(-s.X, s.X - camera.ViewportWidth));
        double dy = Math.Max(0, Math.Max(-s.Y, s.Y - camera.ViewportHeight));
        return dx * dx + dy * dy;
    }

    /// <summary>Moves <paramref name="x"/> by whole worlds next to the
    /// previous point of the same line, so consecutive points never jump a
    /// world. Example: x 0.99 after a previous 1.01 stays 0.99; x 0.01
    /// after 0.99 gives 1.01.</summary>
    public static double Continue(double x, double previousX) => Projection.UnwrapNear(x, previousX);

    /// <summary><see cref="Continue(double, double)"/> for a point.</summary>
    public static WorldPoint Continue(WorldPoint p, double previousX) => new(Continue(p.X, previousX), p.Y);
}
