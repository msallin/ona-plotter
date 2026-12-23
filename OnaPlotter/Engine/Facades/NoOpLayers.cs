using Microsoft.JSInterop;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// A chart without features: each call does nothing and answers what a map
/// without that feature would (an AIS push is taken, a vessel or a centre is
/// not found, an edit has no state). <see cref="Silent"/> is the stand-in
/// before the engine starts and after the page leaves
/// (<see cref="GlMapLayers.Silent"/>).
/// </summary>
public sealed class NoOpLayers : IViewLayer, IOwnShipLayer, ITrackLayer, IAisLayer, IAtonLayer, IMapMarinePoiJs,
    IChartLayers, IWeatherLayer, IWaypointLayer, INotesRegionsLayer, IRouteLayer, IMapAnchorJs, IMapEditJs,
    IRadarLayer, ILabelStyleLayer
{
    private static readonly Task<bool> Taken = Task.FromResult(true);
    private static readonly Task<bool> NotFound = Task.FromResult(false);
    private static readonly Task<double[]?> NoCenter = Task.FromResult<double[]?>(null);
    private static readonly Task<AnchorLatLng?> NoAnchorMove = Task.FromResult<AnchorLatLng?>(null);
    private static readonly Task<RouteEditState?> NoRouteEdit = Task.FromResult<RouteEditState?>(null);
    private static readonly Task<double[][]?> NoPolygonEdit = Task.FromResult<double[][]?>(null);

    private NoOpLayers() { }

    public static NoOpLayers Silent { get; } = new();

    // View.
    public Task SetMapOrientationAsync(string mode) => Task.CompletedTask;
    public Task SetFollowAsync(bool follow) => Task.CompletedTask;
    public Task PanToAsync(double lat, double lon) => Task.CompletedTask;
    public Task ShowFirstFixAsync(double lat, double lon, double zoom) => Task.CompletedTask;
    public Task ZoomToTrackAsync(FitInsets insets) => Task.CompletedTask;
    public Task ZoomByStepAsync(bool zoomIn) => Task.CompletedTask;
    public Task ZoomByLevelsAsync(bool zoomIn, double levels) => Task.CompletedTask;
    public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets) => Task.CompletedTask;
    public Task FlyToSearchResultAsync(double lat, double lon, double? zoom) => Task.CompletedTask;
    public Task ClearSearchPinAsync() => Task.CompletedTask;
    public Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class => Task.CompletedTask;
    public Task<double[]?> GetMapCenterAsync() => NoCenter;
    public Task SetRangeScaleHiddenAsync(bool hidden) => Task.CompletedTask;

    // Label style (only the silent stand-in: the session wires GlLabelStyle).
    public Task SetBigTypeAsync(bool enabled) => Task.CompletedTask;

    // Own ship; RefreshPaletteAsync also stands for the routes, the radar
    // and the label style.
    public Task ApplyFrameAsync(object frame) => Task.CompletedTask;
    public Task ClearLaylinesAsync() => Task.CompletedTask;
    public Task SetShipLinesVisibleAsync(bool enabled) => Task.CompletedTask;
    public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count) => Task.CompletedTask;
    public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) => Task.CompletedTask;
    public Task ClearCourseLineAsync() => Task.CompletedTask;
    public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
    public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
    public Task RefreshPaletteAsync() => Task.CompletedTask;

    // Tracks.
    public Task SetColoredTrackAsync(TrackPolylineRun[] runs) => Task.CompletedTask;
    public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => Task.CompletedTask;
    public Task SetServerTrackClipToBoundsAsync(bool enabled) => Task.CompletedTask;
    public Task ClearServerTrackAsync() => Task.CompletedTask;

    // AIS: a push is taken, so the controller sends deltas rather than a
    // full snapshot every tick to a layer that draws neither.
    public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => Taken;
    public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
    public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
    public Task<bool> FocusVesselAsync(string context) => NotFound;
    public Task SetSignalKBaseUrlAsync(string url) => Task.CompletedTask;

    // AtoN, marine POI.
    public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
    public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
    public Task SetMarinePoisAsync(object[] pois) => Task.CompletedTask;
    public Task SetMarinePoisVisibleAsync(bool visible) => Task.CompletedTask;

    // Charts, weather.
    public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds,
        int upscaleLevels, string attribution, bool overlay) => Task.CompletedTask;
    public Task RemoveChartLayerAsync(string id) => Task.CompletedTask;
    public Task SetChartLayerOrderAsync(string[] orderedIds) => Task.CompletedTask;
    public Task SetChartFilterAsync(string cssFilter) => Task.CompletedTask;
    public Task SetNightModeAsync(bool enabled) => Task.CompletedTask;
    public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => Task.CompletedTask;
    public Task SetWeatherOverlayOpacityAsync(double opacity) => Task.CompletedTask;
    public Task ClearWeatherOverlayAsync() => Task.CompletedTask;

    // Waypoints, notes, regions.
    public Task AddWaypointMarkerAsync(string id, double? lat, double? lon, string? name, string? createdAtIso, bool isMob,
        bool isActive) => Task.CompletedTask;
    public Task RemoveWaypointMarkerAsync(string id) => Task.CompletedTask;
    public Task AddNoteMarkerAsync(string id, double lat, double lon, string? title, string? description,
        string? createdAtIso) => Task.CompletedTask;
    public Task RemoveNoteMarkerAsync(string id) => Task.CompletedTask;
    public Task ClearNotesAsync() => Task.CompletedTask;
    public Task OpenNotePopupAsync(string id) => Task.CompletedTask;
    public Task AddRegionAsync(string id, IReadOnlyList<double[][]> rings, string? title, string? description,
        bool isHazard, double areaSqM, double? centerLat, double? centerLon, double? radiusMeters,
        string? createdAtIso) => Task.CompletedTask;
    public Task RemoveRegionAsync(string id) => Task.CompletedTask;
    public Task ClearRegionsAsync() => Task.CompletedTask;
    public Task FocusRegionAsync(string id, double[][] firstRing, FitInsets insets) => Task.CompletedTask;
    public Task SetCirclePreviewAsync(double lat, double lon, double radiusMeters) => Task.CompletedTask;
    public Task ClearCirclePreviewAsync() => Task.CompletedTask;

    // Routes.
    public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels) => Task.CompletedTask;
    public Task RemoveRouteAsync(string id) => Task.CompletedTask;
    public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm, bool stopping) => Task.CompletedTask;
    public Task ClearActiveRouteAsync() => Task.CompletedTask;
    public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels) => Task.CompletedTask;
    public Task SetActiveOverlayHiddenAsync(bool hidden) => Task.CompletedTask;
    public Task SetActiveRouteStoppingAsync(bool stopping) => Task.CompletedTask;

    // Anchor.
    public Task SetAnchorAsync(double lat, double lon, double radiusMeters, bool incomplete) => Task.CompletedTask;
    public Task ClearAnchorAsync() => Task.CompletedTask;
    public Task SetAnchorRaisingAsync(bool raising) => Task.CompletedTask;
    public Task UpdateAnchorRadiusAsync(double radiusMeters) => Task.CompletedTask;
    public Task SetAnchorIncompleteAsync(bool incomplete) => Task.CompletedTask;
    public Task SetAnchorMoveModeAsync(bool enable) => Task.CompletedTask;
    public Task SetAnchorPositionAsync(double lat, double lon) => Task.CompletedTask;
    public Task<AnchorLatLng?> GetAnchorMovedLatLngAsync() => NoAnchorMove;

    // Editing and measuring.
    public Task StartRouteEditAsync() => Task.CompletedTask;
    public Task StopRouteEditAsync() => Task.CompletedTask;
    public Task LoadRouteForEditAsync(double[][] coords) => Task.CompletedTask;
    public Task RemoveRouteEditWaypointAsync(int index) => Task.CompletedTask;
    public Task ReverseEditRouteAsync() => Task.CompletedTask;
    public Task<RouteEditState?> GetEditRouteStateAsync() => NoRouteEdit;
    public Task StartPolygonEditAsync() => Task.CompletedTask;
    public Task LoadPolygonForEditAsync(double[][] coords) => Task.CompletedTask;
    public Task StopPolygonEditAsync() => Task.CompletedTask;
    public Task UndoLastPolygonVertexAsync() => Task.CompletedTask;
    public Task RemovePolygonEditVertexAsync(int index) => Task.CompletedTask;
    public Task<double[][]?> GetPolygonEditCoordsAsync() => NoPolygonEdit;
    public Task SetMeasureModeAsync(bool active) => Task.CompletedTask;
    public Task MeasureFromVesselToAsync(double lat, double lon) => Task.CompletedTask;
    public Task MeasureFromPointAsync(double lat, double lon) => Task.CompletedTask;

    // Radar: no overlay, and the reason (a wiring without the radar layer).
    public Services.Radar.IRadarOverlayHost Overlays => NoRadarHost.NoEngine;

    public Task SetRadarRangeRingsAsync(bool enabled, int count) => Task.CompletedTask;
    public Task SetRadarUseWireBearingAsync(bool value) => Task.CompletedTask;
    public Task SetRadarClutterFilterAsync(bool enabled) => Task.CompletedTask;
    public Task SetRadarBearingCorrectionAsync(double degrees) => Task.CompletedTask;
}
