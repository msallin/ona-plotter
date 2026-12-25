using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pure rules for the chart list <see cref="ChartCatalog"/> holds.
/// <c>ChartApi</c> answers every failed or early fetch (server down,
/// charts plugin still scanning its MBTiles) with the built-in OSM and
/// OpenSeaMap (and the vector base map while it is on) only, so a
/// built-ins-only answer says nothing about the server's charts and must
/// never take them off the page.
/// </summary>
public static class ChartListMerge
{
    /// <summary>True when <paramref name="charts"/> holds a chart the
    /// Signal K server published, i.e. anything but the built-ins.</summary>
    public static bool HoldsServerCharts(IEnumerable<SignalkChart> charts) =>
        charts.Any(c => !BuiltInCharts.IsBuiltIn(c));

    /// <summary>
    /// The list to hold once a fetch answered <paramref name="fetched"/>.
    /// A built-ins-only answer never takes the server's charts away: they
    /// stay, after the answer's built-ins, but for one with the id of a
    /// built-in that is listed now (the vector base map, just switched on):
    /// an id is listed once. Returns <paramref name="current"/>
    /// itself when nothing changes: the same charts in the same order (every
    /// field equal, see <see cref="SameChart"/>). Otherwise a changed name,
    /// tile URL, zoom range or bounds is never dropped.
    /// </summary>
    public static IReadOnlyList<SignalkChart> Apply(
        IReadOnlyList<SignalkChart> current, IReadOnlyList<SignalkChart> fetched)
    {
        if (!HoldsServerCharts(fetched) && HoldsServerCharts(current))
            fetched = [.. fetched, .. current.Where(c => !BuiltInCharts.IsBuiltIn(c) && !fetched.Any(f => f.Identifier == c.Identifier))];
        return current.SequenceEqual(fetched, ChartComparer.Instance) ? current : fetched;
    }

    /// <summary>
    /// True when two descriptors are the same chart with the same data.
    /// When adding a property to <see cref="SignalkChart"/>, compare it
    /// here; <c>ChartListMergeTests</c> changes every public property in
    /// turn and fails for one this misses.
    /// </summary>
    public static bool SameChart(SignalkChart a, SignalkChart b) =>
        a.Identifier == b.Identifier
        && a.Name == b.Name
        && a.Description == b.Description
        && a.Type == b.Type
        && a.Format == b.Format
        && a.TilemapUrl == b.TilemapUrl
        && a.Url == b.Url
        && a.MinZoom == b.MinZoom
        && a.MaxZoom == b.MaxZoom
        && (a.Bounds is null ? b.Bounds is null : b.Bounds is not null && a.Bounds.SequenceEqual(b.Bounds))
        && a.AllowUpscale == b.AllowUpscale
        && a.Attribution == b.Attribution
        && a.IsTrustedAttribution == b.IsTrustedAttribution
        && a.HasVectorStyle == b.HasVectorStyle
        && a.Opacity.Equals(b.Opacity);

    private sealed class ChartComparer : IEqualityComparer<SignalkChart>
    {
        public static readonly ChartComparer Instance = new();

        public bool Equals(SignalkChart? x, SignalkChart? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && SameChart(x, y));

        // Only Equals is used (SequenceEqual); the id is a valid hash.
        public int GetHashCode(SignalkChart obj) => StringComparer.Ordinal.GetHashCode(obj.Identifier);
    }
}
