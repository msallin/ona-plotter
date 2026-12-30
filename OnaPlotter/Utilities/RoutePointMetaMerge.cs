using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Lines a route's per-point <c>coordinatesMeta</c> (names and
/// descriptions) up with the geometry the chart works on, so a route
/// edit or a tooltip never shows one point's description on another.
/// Pure: no I/O, no state.
/// </summary>
internal static class RoutePointMetaMerge
{
    /// <summary>
    /// The route's point meta, one entry per point of
    /// <c>SavedRoutePoints.ReadablePoints</c>, which skips unreadable positions, so
    /// the raw array is re-indexed by
    /// <see cref="JsonElementExtensions.ReadableLineStringIndices"/>.
    /// <c>RouteApi.GetGeometryAsync</c> refuses a route with such a
    /// position: the server's pointIndex counts every stored point.
    /// Null when the route carries no meta.
    /// <code>
    /// coordinates [[1,2], [null], [3,4]], meta [A, B, C] -> [A, C]
    /// </code>
    /// </summary>
    public static RoutePointMeta?[]? ForParsedRoute(SignalkRoute route)
    {
        var meta = route.Feature?.Properties?.PointMeta;
        var coords = route.Feature?.Geometry?.Coordinates;
        if (meta is null || coords is null) return null;
        var kept = coords.Value.ReadableLineStringIndices();
        var result = new RoutePointMeta?[kept.Length];
        for (int i = 0; i < kept.Length; i++)
            result[i] = kept[i] < meta.Length ? meta[kept[i]] : null;
        return result;
    }

    /// <summary>
    /// Maps the meta of the route as loaded into the editor onto the
    /// edited geometry. <paramref name="origins"/> holds, per edited
    /// point, its index in the loaded route or -1 for a point added
    /// during the edit (<c>RouteEditSession</c> keeps it). A moved point keeps
    /// its meta, an added one gets none (and so a generic WPn name), a
    /// deleted one drops its entry, a reversed route takes its meta
    /// along. Generic names are renumbered on write by
    /// <see cref="RoutePointNames.Resolve"/>.
    /// <code>
    /// source [A, B, C], origins [2, -1, 0] -> [C, null, A]
    /// </code>
    /// When the origins don't describe <paramref name="count"/> points
    /// (missing, or read from a different edit step) the meta is kept
    /// only if it still has one entry per point; otherwise it is dropped
    /// rather than risk pinning a description to the wrong point.
    /// </summary>
    public static RoutePointMeta?[]? Apply(IReadOnlyList<RoutePointMeta?>? source, int[]? origins, int count)
    {
        if (source is null) return null;
        if (origins is null || origins.Length != count)
            return source.Count == count ? [.. source] : null;
        var result = new RoutePointMeta?[count];
        for (int i = 0; i < count; i++)
        {
            int o = origins[i];
            result[i] = o >= 0 && o < source.Count ? source[o] : null;
        }
        return result;
    }
}
