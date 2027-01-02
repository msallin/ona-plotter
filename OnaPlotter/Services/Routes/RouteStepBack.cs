using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Services.Routes;

/// <summary>
/// How far back the helm can go on a route that ends early
/// (<see cref="TemporaryRouteCopy"/>): not to the place where the leg began when
/// it was made, nor to a waypoint before it, from where the route would lead on
/// through that place, open water that nobody chose. The stored route has the
/// waypoint in its stead.
/// </summary>
internal static class RouteStepBack
{
    /// <summary>Why waypoint <paramref name="to"/> of the active route cannot
    /// become the next one, for the helm; null when it can.</summary>
    /// <param name="leg">The leg the helm saw.</param>
    /// <param name="to">0-based waypoint index in the direction of
    /// travel.</param>
    /// <param name="find">The stored route of an id; null for none.</param>
    public static string? RefusalOf(RouteLeg leg, int to, Func<string, SignalkRoute?> find)
    {
        if (find(leg.RouteId) is not { } route || TemporaryRoute.LegStartIndex(route, leg.Reverse) is not { } start) return null;
        // Once the helm has made the copy a route of their own, the waypoints
        // before that place are as good as any.
        if (!route.IsTemporary) return to == start ? RouteLegMoves.LegStart : null;
        if (to > start) return null;
        string refusal = $"this shortened route does not go back to WP {to + 1}";
        return !leg.Reverse && TemporaryRoute.SourceIdOf(route) is { } id && find(id) is { } source && LeadsThere(source, route, to)
            ? $"{refusal}. Navigate {(string.IsNullOrWhiteSpace(source.Name) ? "the stored route" : $"'{source.Name}'")} from WP {to + 1} instead"
            : refusal;
    }

    /// <summary>Whether the stored route, started at the same number, leads by
    /// the same waypoints as the copy does. It does not when it was changed
    /// since, or was followed from its end.</summary>
    private static bool LeadsThere(SignalkRoute source, SignalkRoute copy, int from)
    {
        double[][] stored = SavedRoutePoints.Of(source).Line, copied = SavedRoutePoints.Of(copy).Line;
        if (stored.Length < copied.Length) return false;
        // Where the leg began is told by the entries, so the copy has them.
        JsonElement[] entries = [.. copy.Feature!.Properties!.CoordinatesMeta!.Value.EnumerateArray()];
        for (int i = from; i < copied.Length; i++)
        {
            if (!(i < entries.Length && TemporaryRoute.IsLegStart(entries[i]))
                && !NavigationData.IsSameWaypoint((stored[i][0], stored[i][1]), (copied[i][0], copied[i][1]))) return false;
        }
        return true;
    }
}
