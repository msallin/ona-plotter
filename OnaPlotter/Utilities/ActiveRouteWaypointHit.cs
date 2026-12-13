namespace OnaPlotter.Utilities;

/// <summary>
/// Decides which waypoint of the active route a long-press / right-click
/// on the chart landed on, so the context menu can offer "Make WP N next".
/// Pure and side-effect free: the page feeds it the drawn geometry, the
/// current leg and the map scale at the press point.
/// </summary>
public static class ActiveRouteWaypointHit
{
    /// <summary>On-screen reach of the gesture around a waypoint, in layout
    /// pixels. Generous because a hit only adds a menu row; the single-tap
    /// skip on the chart uses a tighter disc.</summary>
    public const double HitRadiusPx = 24;

    /// <summary>
    /// Index of the waypoint nearest to (<paramref name="lat"/>,
    /// <paramref name="lon"/>) when it lies within
    /// <paramref name="hitRadiusPx"/> * <paramref name="metersPerPixel"/>
    /// (inclusive), excluding the waypoint that is already next
    /// (<paramref name="currentLegIndex"/>).
    /// </summary>
    /// <param name="coords">Route geometry as <c>[lat, lon]</c> pairs, the
    /// same array the renderer draws. Null / short entries are skipped.</param>
    /// <param name="currentLegIndex">Index of the next waypoint, or null when
    /// the leg is unknown (then every waypoint is eligible).</param>
    /// <param name="lat">Latitude of the press.</param>
    /// <param name="lon">Longitude of the press.</param>
    /// <param name="metersPerPixel">Map scale at the press point.</param>
    /// <param name="hitRadiusPx">Reach in layout pixels.</param>
    /// <returns>Null when the route is not drawable (fewer than two
    /// coordinates), the scale is unknown (not finite or &lt;= 0), the nearest
    /// waypoint is out of reach, or it is already the next one.</returns>
    public static int? Resolve(double[][]? coords, int? currentLegIndex,
        double lat, double lon, double metersPerPixel, double hitRadiusPx = HitRadiusPx)
    {
        // The renderer draws nothing below two coordinates, so there is
        // nothing on screen to press on.
        if (coords is null || coords.Length < 2) return null;
        if (!double.IsFinite(metersPerPixel) || metersPerPixel <= 0) return null;
        if (!double.IsFinite(hitRadiusPx) || hitRadiusPx <= 0) return null;

        // Haversine rather than RouteProgress.FindClosestWaypointIndex: the
        // latter compares squared degrees, which can't be held against a
        // reach in metres.
        int best = -1;
        double bestMeters = double.PositiveInfinity;
        for (int i = 0; i < coords.Length; i++)
        {
            var c = coords[i];
            if (c is null || c.Length < 2) continue;
            double d = GeoMath.HaversineMeters(lat, lon, c[0], c[1]);
            if (d < bestMeters)
            {
                bestMeters = d;
                best = i;
            }
        }

        if (best < 0 || bestMeters > hitRadiusPx * metersPerPixel) return null;
        if (best == currentLegIndex) return null;
        return best;
    }
}
