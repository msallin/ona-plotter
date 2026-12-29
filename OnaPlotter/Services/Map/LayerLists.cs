using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The rows of the Layers panel: the charts, routes, waypoints and notes in
/// view whose name has the text the helm typed, so the lists hold what can be
/// used here. One without a place, and everything until the view is known, is
/// listed too: hidden, it would look lost.
/// </summary>
internal sealed class LayerLists(ResourceStore store)
{
    public SignalkChart[] Charts { get; private set; } = [];
    public SignalkRoute[] Routes { get; private set; } = [];
    public SignalkWaypoint[] Waypoints { get; private set; } = [];
    public SignalkNote[] Notes { get; private set; } = [];

    // What the lists were made from. The charts count by the list itself: a
    // new or re-ordered catalog is a new list.
    private (IReadOnlyList<SignalkChart>, GeoBounds?, string, bool, string?, int)? _madeFrom;

    /// <summary>Makes the lists again when something they depend on
    /// changed.</summary>
    /// <param name="charts">All charts, front to back, as they are listed.</param>
    /// <param name="view">What the chart shows; null when not known yet.</param>
    /// <param name="filter">The text to look for, empty for none; spaces
    /// around it do not count.</param>
    /// <param name="allCharts">Also lists the charts out of view.</param>
    /// <param name="activeRouteHref">The route followed; null for none. A
    /// temporary route is listed only as that one.</param>
    public void Update(IReadOnlyList<SignalkChart> charts, GeoBounds? view, string filter, bool allCharts,
        string? activeRouteHref)
    {
        filter = filter.Trim();
        var from = (charts, Rounded(view), filter, allCharts, activeRouteHref, store.Version);
        if (_madeFrom == from) return;
        _madeFrom = from;

        string? activeRouteId = activeRouteHref is null ? null : SignalKUrls.ExtractRouteId(activeRouteHref);
        Charts = [.. charts.Where(c => HasText(c.Name) && (allCharts || IsInView(c, view)))];
        Routes = [.. store.Routes.Where(r => HasText(r.Name ?? r.Id) && (!r.IsTemporary || r.Id == activeRouteId)
            && (RouteShape.Of(r).Bounds is not { } b || Overlaps(b.West, b.South, b.East, b.North)))];
        Waypoints = [.. store.Waypoints.Where(w => (HasText(w.Name) || HasText(w.Id))
            && (w.Latitude is not { } lat || w.Longitude is not { } lon || Overlaps(lon, lat, lon, lat)))];
        Notes = [.. store.Notes.Where(n => (HasText(n.Title) || HasText(n.Description))
            && (n.Position is not { } p || Overlaps(p.Longitude, p.Latitude, p.Longitude, p.Latitude)))];

        bool HasText(string? text) =>
            filter.Length == 0 || text?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

        bool Overlaps(double west, double south, double east, double north) =>
            view is not { } v || ChartPosition.BoxesOverlap(v, new(south, west, north, east));
    }

    /// <summary>Whether a chart covers some of the view: also one whose bounds
    /// are not known, and any while the view is not.</summary>
    public static bool IsInView(SignalkChart chart, GeoBounds? view) =>
        view is not { } v || ChartLayers.BoundsOf(chart.Bounds) is not { } bounds || ChartPosition.BoxesOverlap(v, bounds);

    // A pan of a few metres changes no list worth making again.
    private static GeoBounds? Rounded(GeoBounds? view) => view is { } v
        ? new(Math.Round(v.South, 4), Math.Round(v.West, 4), Math.Round(v.North, 4), Math.Round(v.East, 4))
        : null;
}
