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

    /// <summary>
    /// Total leg-by-leg distance of the route in metres. Used by the
    /// HUD's "Route total" line to display passed / total NM in one
    /// chip rather than just the remaining distance the SignalK course
    /// API publishes. Haversine on a sphere of mean Earth radius;
    /// matches the JS-side formula in leafletInterop.js so the two
    /// numbers stay reconcilable.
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
