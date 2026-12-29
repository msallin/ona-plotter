using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The routes' popups and tooltips. A popup opens where the line was tapped and
/// stays there while its route is drawn, showing it as it is now; a second
/// tap on the line moves it. The tooltips name a saved route's vertices and
/// the active route's waypoints, the next one by what its label leaves out.
/// </summary>
public sealed class RoutePopups(RouteLayer routes) : IPopupSource
{
    /// <summary>A waypoint's tooltip starts right of it: 8 px and the 6 px
    /// of its tip.</summary>
    public const double WaypointTooltipGapPx = 14;

    // The tooltips last asked for: the mouse moving over one asks for the
    // same again and again.
    private VertexTip? _lastVertex;
    private WaypointTip? _lastWaypoint;

    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        routes.TryResolveRoute(hit, out string id, out bool active) ? new Feature(routes, id, active, at) : null;

    public IPopupFeature? Tooltip(in HitResult hit)
    {
        if (routes.TryResolveVertex(hit, out var route, out int vertex))
        {
            if (_lastVertex is not { } last || !ReferenceEquals(last.Route, route) || last.Index != vertex)
                _lastVertex = new VertexTip(routes, route, vertex);
            return _lastVertex;
        }
        _lastVertex = null;
        if (!routes.TryResolveWaypoint(hit, out int index)) return null;
        if (_lastWaypoint is not { } tip || tip.Index != index || !string.Equals(tip.RouteId, routes.ActiveRouteId, StringComparison.Ordinal))
            _lastWaypoint = new WaypointTip(routes, routes.ActiveRouteId, index);
        // Null for the next waypoint with nothing left out of its label.
        return _lastWaypoint.TryAnchor(out _, out _) ? _lastWaypoint : null;
    }

    private sealed class Feature : IPopupFeature
    {
        private readonly RouteLayer _routes;
        private readonly WorldPoint _at;
        private readonly double _centerX;
        private RouteInfo _shown;

        public Feature(RouteLayer routes, string id, bool active, WorldPoint at)
        {
            (_routes, Id, Active, _at) = (routes, id, active, at);
            routes.TryGetRoute(id, active, out _, out _centerX);
        }

        public string Id { get; }
        public bool Active { get; }
        public bool AnchorIsPlaced => true;
        public double GapPx => PopupGaps.Marker;
        public bool AutoPan => true;
        // A tap opens the popup where it landed, it never toggles.
        public bool TapCloses => false;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            bool drawn = _routes.TryGetRoute(Id, Active, out var now, out double centerX);
            // It goes along when the route is drawn in another world copy.
            world = new WorldPoint(_at.X + Math.Round(centerX - _centerX), _at.Y);
            changed = drawn && now != _shown;
            return drawn;
        }

        public MapAnchored Content()
        {
            _routes.TryGetRoute(Id, Active, out _shown, out _);
            return new RoutePopup(Id, _shown.Name, _shown.WaypointCount, _shown.TotalMeters, Active);
        }

        public bool Is(IPopupFeature other) => other is Feature f && f.Active == Active && string.Equals(f.Id, Id, StringComparison.Ordinal);
    }

    private sealed class VertexTip(RouteLayer routes, SavedRoutes.Route route, int index) : IPopupFeature
    {
        private string? _name, _label;

        public SavedRoutes.Route Route => route;
        public int Index => index;
        public bool AnchorIsPlaced => true;
        public double GapPx => PopupGaps.TooltipRight;
        public bool AutoPan => false;
        public bool TapCloses => false;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            changed = false;
            world = default;
            if (!routes.Holds(route) || index >= route.Shape.Count) return false;
            world = route.Shape.Drawn(index);
            changed = !string.Equals(route.Name, _name, StringComparison.Ordinal)
                || !string.Equals(route.PointLabel(index), _label, StringComparison.Ordinal);
            return true;
        }

        public MapAnchored Content()
        {
            (_name, _label) = (route.Name, route.PointLabel(index));
            return new RouteVertexTooltip(RouteTexts.SavedVertex(_name, index, _label));
        }

        public bool Is(IPopupFeature other) => ReferenceEquals(this, other);
    }

    private sealed class WaypointTip(RouteLayer routes, string routeId, int index) : IPopupFeature
    {
        private RouteWaypointLabel? _label;
        private bool _isNext;

        public string RouteId => routeId;
        public int Index => index;
        public bool AnchorIsPlaced => true;
        public double GapPx => WaypointTooltipGapPx;
        public bool AutoPan => false;
        public bool TapCloses => false;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            changed = false;
            if (!routes.TryGetWaypoint(routeId, index, out world, out var label, out bool isNext)) return false;
            if (isNext && string.IsNullOrEmpty(label?.Point) && string.IsNullOrEmpty(label?.Full)) return false;
            changed = isNext != _isNext || label != _label;
            return true;
        }

        public MapAnchored Content()
        {
            routes.TryGetWaypoint(routeId, index, out _, out _label, out _isNext);
            return _isNext
                ? new RouteWaypointTooltip(routeId, index, RouteTexts.NextTitle(_label), null, TellsForecast: _label?.Full is { Length: > 0 })
                : new RouteWaypointTooltip(routeId, index, RouteTexts.Waypoint(index, _label), _label?.Full);
        }

        public bool Is(IPopupFeature other) => ReferenceEquals(this, other);
    }
}
