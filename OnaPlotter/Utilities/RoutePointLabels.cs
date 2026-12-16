using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Builds the per-waypoint text the chart shows next to a route point
/// (saved-route dot tooltips, active-route waypoint tooltips, the
/// route-edit list) from the route's <c>coordinatesMeta</c>. C# decides
/// the wording; JS only escapes and renders it.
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
        for (int i = 0; i < count && i < meta.Count; i++)
        {
            var name = meta[i]?.Name?.Trim();
            var description = meta[i]?.Description?.Trim();
            bool showName = !string.IsNullOrEmpty(name) && !RoutePointNames.IsGeneric(name);
            bool showDescription = !string.IsNullOrEmpty(description);
            labels[i] = (showName, showDescription) switch
            {
                (true, true) => $"{name} · {description}",
                (true, false) => name,
                (false, true) => description,
                _ => null,
            };
        }
        return labels;
    }

    /// <summary>True when at least one point has a label, so callers
    /// can skip shipping an all-null array over interop.</summary>
    public static bool Any(string?[] labels) => Array.Exists(labels, l => l is not null);
}
