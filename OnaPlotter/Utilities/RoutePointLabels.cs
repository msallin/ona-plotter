using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Builds the per-waypoint text the chart shows next to a route point
/// (saved-route dot tooltips, active-route waypoint tooltips, the
/// route-edit list) from the route's <c>coordinatesMeta</c>.
/// <para>
/// A point's label is its name, unless the name is the generic numbered
/// <c>WPn</c> (the chart already numbers every point), joined with its
/// description. Null when neither is worth showing.
/// <code>
/// (WP3, "2026-12-15 16:00 · TWS 13.9 kn") -> "2026-12-15 16:00 · TWS 13.9 kn"
/// (Buoy A, "Leave to port")              -> "Buoy A · Leave to port"
/// (WP3, null)                            -> null
/// </code>
/// </para>
/// </summary>
internal static class RoutePointLabels
{
    public static string?[] Build(IReadOnlyList<RoutePointMeta?>? meta, int count)
    {
        var labels = new string?[count];
        if (meta is null) return labels;
        for (int i = 0; i < count && i < meta.Count; i++) labels[i] = Of(meta[i]);
        return labels;
    }

    /// <summary>How many of the first <paramref name="count"/> points read the
    /// same to the helm in both lists, which may be missing or shorter. A
    /// generic name is none: it belongs to the place in the order, not to the
    /// point.
    /// <code>
    /// [Out, WP2, Home], [Out, null, Quay], 3 -> 2
    /// </code></summary>
    public static int CountAlike(IReadOnlyList<RoutePointMeta?>? a, IReadOnlyList<RoutePointMeta?>? b, int count)
    {
        int alike = 0;
        for (int i = 0; i < count; i++)
        {
            var (one, other) = (At(a, i), At(b, i));
            // Equal ones, which are most, need no text built.
            if (one == other || Of(one) == Of(other)) alike++;
        }
        return alike;

        static RoutePointMeta? At(IReadOnlyList<RoutePointMeta?>? meta, int i) =>
            i < (meta?.Count ?? 0) ? meta![i] : null;
    }

    private static string? Of(RoutePointMeta? point)
    {
        var name = point?.Name?.Trim();
        var description = point?.Description?.Trim();
        bool showName = !string.IsNullOrEmpty(name) && !RoutePointNames.IsGeneric(name);
        bool showDescription = !string.IsNullOrEmpty(description);
        return (showName, showDescription) switch
        {
            (true, true) => $"{name} · {description}",
            (true, false) => name,
            (false, true) => description,
            _ => null,
        };
    }

    /// <summary>True when at least one point has a label, so that a plain
    /// route holds no labels.</summary>
    public static bool Any(string?[] labels) => Array.Exists(labels, l => l is not null);
}
