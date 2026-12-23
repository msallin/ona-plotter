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
    /// <summary>Moves <paramref name="x"/> by whole worlds to within half
    /// a world of <paramref name="referenceX"/>: a feature's first point
    /// next to the camera centre.
    /// Example: x 0.01 near reference 0.99 gives 1.01.</summary>
    public static double Near(double x, double referenceX) => Projection.UnwrapNear(x, referenceX);

    /// <summary><see cref="Near"/> for a point.</summary>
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
    /// <para>Zoomed in (<see cref="ShowsOneCopyAtMost"/>) only the near copy
    /// can be on screen, so it is the answer without a projection. For a
    /// point off screen that is the copy nearest the centre, which can be
    /// another one than the nearest to the viewport only about half a world
    /// away. Zoomed out it takes three projections at most.</para>
    /// </summary>
    public static WorldPoint NearView(WorldPoint p, MapCamera camera)
    {
        var near = Near(p, camera.Center.X);
        if (ShowsOneCopyAtMost(camera)) return near;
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

    // Whether every copy but the near one is off screen, at any bearing:
    // those are at least half a world from the centre, and no point on
    // screen is farther from it than half the diagonal, which is less than
    // half of width plus height.
    private static bool ShowsOneCopyAtMost(MapCamera camera) =>
        camera.Scale >= camera.ViewportWidth + camera.ViewportHeight;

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
}
