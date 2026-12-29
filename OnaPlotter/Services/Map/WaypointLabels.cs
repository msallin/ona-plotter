using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The labels at the waypoints of the active route: each point's own text and
/// the forecast for it. They reach the chart only when they differ from what
/// it shows.
/// </summary>
/// <param name="map">The chart.</param>
internal sealed class WaypointLabels(IMapLayerSource map)
{
    /// <summary>A forecast leg labels the drawn waypoint only while that
    /// waypoint is still where the forecast was planned (~1 cm), so an
    /// edit that moved or renumbered waypoints never shows a forecast on
    /// the wrong one.</summary>
    private const double SamePlaceDegrees = 1e-7;

    private string? _forecastHref;
    private bool _forecastReverse;
    private IReadOnlyList<RouteLegForecast> _forecastLegs = [];
    // What the chart holds; null after the route was cleared there.
    private RouteWaypointLabel?[]? _pushed;
    // The chart may hold other labels than _pushed.
    private bool _isUnsure;

    /// <summary>Takes the forecast planned for the route at
    /// <paramref name="href"/> in the direction <paramref name="reverse"/>, for
    /// the next <see cref="Push"/>; no <paramref name="legs"/> to remove
    /// it.</summary>
    public void SetForecast(string? href, bool reverse, IReadOnlyList<RouteLegForecast> legs)
    {
        _forecastHref = href;
        _forecastReverse = reverse;
        _forecastLegs = legs;
    }

    /// <summary>Shows the labels of a route. When the chart throws, the next
    /// call sends them again.</summary>
    /// <param name="href">Href of the route; a forecast for another one is not
    /// shown.</param>
    /// <param name="route">Its points.</param>
    public void Push(string? href, RoutePoints route)
    {
        var labels = Build(href, route);
        // A freshly cleared layer holds no labels: nothing to push for none.
        bool same = !_isUnsure && (_pushed is null
            ? labels.All(l => l is null)
            : _pushed.SequenceEqual(labels));
        _pushed = labels;
        if (same) return;
        _isUnsure = true;
        map.Layers.Routes.SetActiveRouteWaypointLabels(labels);
        _isUnsure = false;
    }

    /// <summary>Sends the labels last pushed to an overlay that was drawn
    /// anew.</summary>
    public void Resend()
    {
        if (_pushed is { } labels && Array.Exists(labels, static l => l is not null))
            map.Layers.Routes.SetActiveRouteWaypointLabels(labels);
    }

    /// <summary>The chart dropped the labels with the overlay.</summary>
    public void Forget() => _pushed = null;

    /// <summary>A call to the chart failed: the next <see cref="Push"/> sends
    /// the labels whatever they are.</summary>
    public void Distrust() => _isUnsure = true;

    private RouteWaypointLabel?[] Build(string? href, RoutePoints route)
    {
        var labels = new RouteWaypointLabel?[route.Coords.Length];
        for (int i = 0; i < labels.Length; i++)
            if (route.Labels?[i] is { } point) labels[i] = new(null, null, point);
        if (_forecastHref is null || _forecastHref != href || _forecastReverse != route.Reverse) return labels;
        foreach (var leg in _forecastLegs)
        {
            if (leg.Index < 0 || leg.Index >= labels.Length) continue;
            var c = route.Coords[leg.Index];
            if (Math.Abs(c[0] - leg.Latitude) > SamePlaceDegrees
                || Math.Abs(c[1] - leg.Longitude) > SamePlaceDegrees) continue;
            labels[leg.Index] = new(leg.Label, leg.ShortLabel, labels[leg.Index]?.Point);
        }
        return labels;
    }
}
