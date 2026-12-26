using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Pure helpers for relating the active SignalK course to the points of its
/// route. The renderers split the route into "passed" and "planned" segments
/// at the index found here.
/// </summary>
public static class RouteProgress
{
    /// <summary>
    /// The one place that relates a route's stored order to the direction
    /// of travel. Signal K counts <c>activeRoute.pointIndex</c> in the
    /// direction of travel, so with <c>reverse</c> index 0 is the last
    /// stored point. Everything that pairs a leg index with the active
    /// route's points holds them in travel order; only the saved route and
    /// its editor use the stored order.
    /// <code>
    /// stored [A, B, C], reverse -> [C, B, A]
    /// </code>
    /// </summary>
    /// <param name="points">Points, or a value per point.</param>
    /// <param name="reverse">True to turn them round.</param>
    /// <returns><paramref name="points"/> itself when nothing is to be
    /// turned round.</returns>
    public static T[] InTravelOrder<T>(T[] points, bool reverse)
    {
        if (!reverse) return points;
        var turned = (T[])points.Clone();
        Array.Reverse(turned);
        return turned;
    }

    /// <summary>
    /// Index of the next waypoint in <paramref name="coords"/>: the
    /// server's <c>pointIndex</c> or, from a server that sends none, the
    /// one waypoint the course's next point lies on. Null when neither
    /// tells it: a next point off the route, or on a spot the route passes
    /// twice, is no evidence of the leg.
    /// </summary>
    /// <param name="serverPointIndex">Leg index the server sent.</param>
    /// <param name="coords">The active route's <c>[lat, lon]</c> points in
    /// travel order (<see cref="InTravelOrder"/>).</param>
    /// <param name="nextLat">Next-point latitude.</param>
    /// <param name="nextLon">Next-point longitude.</param>
    public static int? ResolveLegIndex(
        int? serverPointIndex,
        double[][]? coords,
        double? nextLat,
        double? nextLon)
    {
        if (serverPointIndex is int p && p >= 0) return p;
        int? found = null;
        for (int i = 0; i < (coords?.Length ?? 0); i++)
        {
            if (coords![i] is not { Length: >= 2 } c
                || !NavigationData.IsSameWaypoint((c[0], c[1]), (nextLat, nextLon))) continue;
            if (found is not null) return null;
            found = i;
        }
        return found;
    }

    /// <summary>Legs that are this much further away than the nearest one are
    /// as near: less than what a GPS tells. A route that comes back the way
    /// it went has two everywhere.</summary>
    private const double SameDistanceMeters = 10;

    /// <summary>A route that ends this close to its start is a round
    /// trip.</summary>
    private const double RoundTripMeters = 200;

    /// <summary>
    /// Where a boat at (<paramref name="lat"/>, <paramref name="lon"/>) joins
    /// a route: the waypoint at the end of the nearest leg, of several as near
    /// that of the first. Before its start that is the first waypoint, past
    /// its end the last one, and in the harbour of a round trip the first: the
    /// trip begins there, it is not over.
    /// <code>
    /// A(0,0) B(0,1) C(0,2); boat at (0.1, 0.5) -> 1, at (0.1, -1) -> 0, at (0, 3) -> 2
    /// </code>
    /// Measured on a plane about the boat, which is exact enough for the leg
    /// nearest to it.
    /// </summary>
    /// <param name="coords">The route's <c>[lat, lon]</c> points.</param>
    /// <param name="lat">The boat's latitude.</param>
    /// <param name="lon">The boat's longitude.</param>
    /// <returns>0-based index of the waypoint.</returns>
    public static int JoinIndex(double[][] coords, double lat, double lon)
    {
        if (coords.Length < 2) return 0;
        double nearest = double.PositiveInfinity;
        for (int leg = 1; leg < coords.Length; leg++)
            nearest = Math.Min(nearest, LegFrom(coords[leg - 1], coords[leg], lat, lon).Meters);

        int join = 1;
        (double Meters, double Part) at = LegFrom(coords[0], coords[1], lat, lon);
        while (at.Meters > nearest + SameDistanceMeters)
        {
            at = LegFrom(coords[join], coords[join + 1], lat, lon);
            join++;
        }
        if (join == 1 && at.Part <= 0) return 0;
        double[] first = coords[0], last = coords[^1];
        return join == coords.Length - 1
            && GeoMath.HaversineMeters(first[0], first[1], last[0], last[1]) <= RoundTripMeters
            && GeoMath.HaversineMeters(lat, lon, last[0], last[1]) <= RoundTripMeters ? 0 : join;
    }

    /// <summary>Whether a boat on the leg from <paramref name="from"/> to
    /// <paramref name="to"/> has reached its end or is past it, however far to
    /// the side: beyond the line through <paramref name="to"/> at a right angle
    /// to the leg.</summary>
    public static bool IsPastLeg(double[] from, double[] to, double lat, double lon) =>
        LegFrom(from, to, lat, lon).Part >= 1;

    /// <summary>How far the boat is from the leg <paramref name="a"/> to
    /// <paramref name="b"/>, and which part of it, 0 to 1, lies before the
    /// point nearest to the boat.</summary>
    private static (double Meters, double Part) LegFrom(double[] a, double[] b, double lat, double lon)
    {
        const double metersPerDegree = GeoMath.EarthRadiusMeters * GeoMath.DegToRad;
        double metersPerDegreeLon = metersPerDegree * Math.Cos(lat * GeoMath.DegToRad);
        double ax = GeoMath.LongitudeDelta(lon, a[1]) * metersPerDegreeLon, ay = (a[0] - lat) * metersPerDegree;
        double dx = GeoMath.LongitudeDelta(a[1], b[1]) * metersPerDegreeLon, dy = (b[0] - a[0]) * metersPerDegree;
        double length2 = dx * dx + dy * dy;
        // Two waypoints on one spot: the leg is that spot, passed.
        double part = length2 > 0 ? Math.Clamp(-(ax * dx + ay * dy) / length2, 0, 1) : 1;
        return (double.Hypot(ax + part * dx, ay + part * dy), part);
    }

    /// <summary>
    /// Metres along the route from its first point to each one: the last is
    /// its length.
    /// <code>
    /// legs of 5 and 7 km -> [0, 5000, 12000]
    /// </code>
    /// </summary>
    /// <param name="coords">The route's <c>[lat, lon]</c> points.</param>
    public static double[] AlongMeters(double[][] coords)
    {
        var along = new double[coords.Length];
        for (int i = 1; i < coords.Length; i++)
            along[i] = along[i - 1]
                + GeoMath.HaversineMeters(coords[i - 1][0], coords[i - 1][1], coords[i][0], coords[i][1]);
        return along;
    }

    /// <summary>
    /// Total leg-by-leg distance of the route in metres. Used by the
    /// HUD's "Route total" line to display passed / total NM in one
    /// chip rather than just the remaining distance the SignalK course
    /// API publishes. Haversine on a sphere of mean Earth radius.
    /// </summary>
    public static double TotalDistanceMeters(double[][] coords)
    {
        if (coords is null || coords.Length < 2) return 0;
        double sum = 0;
        for (int i = 1; i < coords.Length; i++)
        {
            var a = coords[i - 1];
            var b = coords[i];
            if (a is null || b is null || a.Length < 2 || b.Length < 2) continue;
            sum += GeoMath.HaversineMeters(a[0], a[1], b[0], b[1]);
        }
        return sum;
    }
}
