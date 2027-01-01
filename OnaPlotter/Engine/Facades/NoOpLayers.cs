using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// A chart without features: each call does nothing and answers what a map
/// without that feature would (an AIS push is taken, a vessel or a centre is
/// not found, an edit has no state). <see cref="Silent"/> is the stand-in
/// before the engine starts and after the page leaves
/// (<see cref="MapLayers.Silent"/>).
/// </summary>
public sealed class NoOpLayers : IViewLayer, IOwnShipLayer, ITrackLayer, IAisLayer, IAtonLayer, IMarinePoiLayer,
    IChartLayers, IRainRadarLayer, IWaypointLayer, INotesRegionsLayer, IRouteLayer, IAnchorLayer, IEditLayer,
    IRadarLayer, IMapStyleLayer, ICurrentLayer, IRangeScaleLayer, ICrowsNestLayer
{

    private NoOpLayers() { }

    public static NoOpLayers Silent { get; } = new();

    // The layers with units.
    public void SetUnits(UnitSystem units) { }

    // View.
    public void SetMapOrientation(OrientationMode mode) { }
    public void SetFollow(bool follow) { }
    public void LetGoOfBoat() { }
    public void SetFollowLookAhead(double fraction) { }
    public void SetFollowResume(TimeSpan delay) { }
    public void SetHelmBusy(bool busy) { }
    public void SetHudBoxes(double[] boxes) { }
    public void PanTo(double lat, double lon) { }
    public void ShowFirstFix(double lat, double lon, double zoom) { }
    public void ZoomToBoat() { }
    public void ZoomByStep(bool zoomIn) { }
    public void ZoomByLevels(bool zoomIn, double levels) { }
    public void FitBounds(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets) { }
    public void FlyToSearchResult(double lat, double lon, double? zoom) { }
    public void ClearSearchPin() { }
    public Task EnableKeyboardShortcutsAsync(string[] keys) => Task.CompletedTask;
    public (double Lat, double Lon)? GetMapCenter() => null;

    // Range scale.
    public void SetCovered(RangeScaleCover card, bool covered) { }

    // Style
    public void SetBigType(bool enabled) { }
    public void SetChartTheme(ChartThemeChoice choice) { }
    public void SetNightMode(bool enabled) { }
    public void RefreshPalette() { }

    // Own ship.
    public void ApplyFrame(FramePayload frame) { }
    public void SetShipLinesVisible(bool enabled) { }
    public void SetDistanceRings(bool enabled, double baseNm, int count) { }
    public void SetCogVectorMinutes(double minutes) { }
    public void ClearCourseLine() { }
    public void SetOwnMmsi(string mmsi) { }
    public void SetOwnCallsign(string callsign) { }

    // Tracks.
    public void SetColoredTrack(TrackFix[] fixes) { }
    public void SetServerTrack(TrackFix[] fixes, bool clipToBounds) { }
    public void SetServerTrackClipToBounds(bool enabled) { }
    public void ClearServerTrack() { }

    // AIS: a push is taken, so the controller sends deltas rather than a
    // full snapshot every tick to a layer that draws neither.
    public bool UpdateAisTargets(AisUpdatePayload update) => true;
    public void SetAisLabelsVisible(bool visible) { }
    public void SetHarborMode(bool enabled) { }
    public bool FocusVessel(string context) => false;
    public void SetSignalKBaseUrl(string url) { }

    // AtoN, marine POI.
    public void SetAtons(AtonPayload[] atons) { }
    public void SetAtonsVisible(bool visible) { }
    public void SetMarinePois(MarinePoiPayload[] pois) { }
    public void SetMarinePoisVisible(bool visible) { }
    public void SetPoints(CrowsNestMark[] marks) { }

    // Charts, rain radar.
    public void AddChartLayer(ChartSource source) { }
    public void RemoveChartLayer(string id, string? coveredBy = null) { }
    public void SetChartLayerOrder(string[] orderedIds) { }
    public void SetChartFilter(ChartFilter filter) { }
    public IReadOnlyList<DepthShade> DepthShades => [];
    public event Action? DepthShadesChanged { add { } remove { } }
    public ChartFilterLimits BaseFilterLimits => ChartFilterLimits.None;
    public ChartThemeKind Look => ChartThemeKind.Dark;
    public void SetRainRadar(RainRadarFrame frame, double opacity) { }
    public RainRadarFrame? Drawn => null;
    public bool DrawnInFull => false;
    public event Action? DrawnChanged { add { } remove { } }
    public void SetRainRadarOpacity(double opacity) { }
    public void ClearRainRadar() { }

    // Flows.
    public void Set(IReadOnlyList<FlowSymbol> symbols) { }
    public void Clear() { }

    // Waypoints, notes, regions.
    public void AddWaypointMarker(string id, double lat, double lon, string? name, string? createdAtIso, bool isMob,
        bool isActive) { }
    public void SetPositionFormat(CoordinateFormat format) { }
    public void RemoveWaypointMarker(string id) { }
    public void AddNoteMarker(string id, double lat, double lon, string? title, string? description,
        string? createdAtIso) { }
    public void RemoveNoteMarker(string id) { }
    public void OpenNotePopup(string id) { }
    public void AddRegion(RegionSpec region) { }
    public void RemoveRegion(string id) { }
    public void ClearRegions() { }
    public void FocusRegion(string id, FitInsets insets) { }
    public void SetCirclePreview(double lat, double lon, double radiusMeters) { }
    public void ClearCirclePreview() { }

    // Routes.
    public void UpdateRoute(string id, string? name, double[][] coords, double totalMeters, string?[]? pointLabels) { }
    public void RemoveRoute(string id) { }
    public void SetActiveRoute(double[][] coords, int wpIndex, string routeId, string routeName, double totalMeters, bool stopping) { }
    public void ClearActiveRoute() { }
    public void SetActiveRouteWaypointLabels(RouteWaypointLabel?[] labels) { }
    public void SetActiveOverlayHidden(bool hidden) { }
    public void SetActiveRouteStopping(bool stopping) { }

    // Anchor.
    public void SetAnchor(double lat, double lon, double radiusMeters, bool incomplete) { }
    public void ClearAnchor() { }
    public void SetAnchorRaising(bool raising) { }
    public void UpdateAnchorRadius(double radiusMeters) { }
    public void SetAnchorIncomplete(bool incomplete) { }
    public void SetAnchorMoveMode(bool enable) { }
    public void SetAnchorPosition(double lat, double lon) { }
    public AnchorLatLng? GetAnchorMovedLatLng() => null;
    public AnchorLatLng? AnchorDragPosition => null;

    // Editing and measuring.
    public event Action? DrawingChanged { add { } remove { } }
    public void StartRouteEdit() { }
    public void StopRouteEdit() { }
    public void LoadRouteForEdit(double[][] coords) { }
    public void RemoveRouteEditWaypoint(int index) { }
    public void ReverseEditRoute() { }
    public void UndoRouteEdit() { }
    public RouteEditState? GetEditRouteState() => null;
    public void StartPolygonEdit() { }
    public void LoadPolygonForEdit(double[][] coords) { }
    public void StopPolygonEdit() { }
    public void UndoLastPolygonVertex() { }
    public void RemovePolygonEditVertex(int index) { }
    public double[][]? GetPolygonEditCoords() => null;
    public void SetMeasureMode(bool active) { }
    public void MeasureFromVesselTo(double lat, double lon) { }
    public void MeasureFromPoint(double lat, double lon) { }

    // Radar: a host with no engine attached opens nothing.
    public Services.Radar.IRadarOverlayHost Overlays { get; } = new Services.Radar.RadarOverlayHost();

    public void SetRadarRangeRings(bool enabled, int count) { }
    public void SetRadarUseWireBearing(bool value) { }
    public void SetRadarClutterFilter(bool enabled) { }
    public void SetRadarBearingCorrection(double degrees) { }
}
