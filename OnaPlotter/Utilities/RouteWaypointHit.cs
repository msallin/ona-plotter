namespace OnaPlotter.Utilities;

/// <summary>The waypoint of a route that a long-press / right-click on the
/// chart landed on.</summary>
/// <param name="Index">Its index in the points it was looked for in.</param>
/// <param name="Meters">How far the press was from it.</param>
public readonly record struct RouteWaypointHit(int Index, double Meters)
{
    /// <summary>On-screen reach of the gesture around a waypoint, in layout
    /// pixels. Generous because a hit only adds menu rows; the single-tap
    /// skip on the chart uses a tighter disc.</summary>
    public const double RadiusPx = 24;

    /// <summary>Waypoints this close to each other are one spot to a
    /// finger: the harbour a round trip starts and ends in, a mark passed
    /// twice.</summary>
    private const double SameSpotMeters = 1;

    /// <summary>
    /// The waypoint nearest to (<paramref name="lat"/>,
    /// <paramref name="lon"/>) when it lies within <see cref="RadiusPx"/>
    /// (inclusive). Of several on one spot it is the first the boat has still
    /// to reach, <paramref name="nextIndex"/> or later, or else the first.
    /// <code>
    /// route harbour, buoy, harbour; the buoy is next; press on the harbour -> 2
    /// </code>
    /// </summary>
    /// <param name="coords">Route geometry as <c>[lat, lon]</c> pairs, the
    /// same array the renderer draws. Null / short entries are skipped.</param>
    /// <param name="nextIndex">Index of the next waypoint; null for a route
    /// that is not followed.</param>
    /// <param name="lat">Latitude of the press.</param>
    /// <param name="lon">Longitude of the press.</param>
    /// <param name="metersPerPixel">Map scale at the press point.</param>
    /// <returns>Null when the route is not drawable (fewer than two
    /// coordinates), the scale is unknown (not finite or &lt;= 0), or no
    /// waypoint is in reach.</returns>
    public static RouteWaypointHit? Resolve(double[][]? coords, int? nextIndex,
        double lat, double lon, double metersPerPixel)
    {
        // The renderer draws nothing below two coordinates, so there is
        // nothing on screen to press on.
        if (coords is null || coords.Length < 2) return null;
        if (!double.IsFinite(metersPerPixel) || metersPerPixel <= 0) return null;

        double reach = RadiusPx * metersPerPixel;
        int next = nextIndex ?? 0;
        RouteWaypointHit? best = null;
        for (int i = 0; i < coords.Length; i++)
        {
            if (coords[i] is not { Length: >= 2 } c) continue;
            double d = GeoMath.HaversineMeters(lat, lon, c[0], c[1]);
            if (d > reach) continue;
            if (best is not { } b || d < b.Meters - SameSpotMeters
                || (d <= b.Meters + SameSpotMeters && b.Index < next && i >= next)) best = new(i, d);
        }
        return best;
    }
}
