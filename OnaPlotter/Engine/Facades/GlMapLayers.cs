using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

// The chart page's features on Engine A, one contract per feature. The
// facades (GlControls, GlAis, ...) forward each IMap*Js call to the one
// feature that owns it, with the surface's own signature and meaning (see
// the IMap*Js documentation), so a lane that brings a feature to the GL
// chart implements its contract and replaces one line of
// GlMapEngineSession's wiring. A surface that is one feature's alone
// (anchor, editing, marine POI) is its own contract.

/// <summary>Camera, follow, orientation, the keyboard and the range scale
/// (A2).</summary>
public interface IViewLayer
{
    Task SetMapOrientationAsync(string mode);
    Task SetFollowAsync(bool follow);
    Task PanToAsync(double lat, double lon);
    Task ShowFirstFixAsync(double lat, double lon, double zoom);
    Task ZoomToTrackAsync(FitInsets insets);
    Task ZoomByStepAsync(bool zoomIn);
    Task ZoomByLevelsAsync(bool zoomIn, double levels);
    Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets);
    Task FlyToSearchResultAsync(double lat, double lon, double? zoom);
    Task ClearSearchPinAsync();
    // The GL chart's keys reach the page through IMapPageCallbacks
    // (GlMapLayerContext.Page); the reference is Leaflet's, unused here.
    Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class;
    Task<double[]?> GetMapCenterAsync();
    Task SetRangeScaleHiddenAsync(bool hidden);
}

/// <summary>The own boat and its lines: the per-tick frame (position,
/// course line, current arrow, laylines), the COG vector, the distance
/// rings and the own-boat popup's identity.</summary>
public interface IOwnShipLayer
{
    Task ApplyFrameAsync(object frame);
    Task ClearLaylinesAsync();
    Task SetShipLinesVisibleAsync(bool enabled);
    Task SetDistanceRingsAsync(bool enabled, double baseNm, int count);
    Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes);
    Task ClearCourseLineAsync();
    Task SetOwnMmsiAsync(string mmsi);
    Task SetOwnCallsignAsync(string callsign);
    Task RefreshPaletteAsync();
}

/// <summary>The speed-coloured own track and the server track.</summary>
public interface ITrackLayer
{
    Task SetColoredTrackAsync(TrackPolylineRun[] runs);
    Task SetServerTrackAsync(double[][] coords, bool clipToBounds);
    Task SetServerTrackClipToBoundsAsync(bool enabled);
    Task ClearServerTrackAsync();

    /// <summary>Night mode swaps the speed palette
    /// (<see cref="SpeedColor.PaletteFor"/>), as Leaflet's
    /// <c>setNightMode</c> does.</summary>
    Task SetNightModeAsync(bool enabled);
}

/// <summary>AIS targets, their labels, harbor mode and their popups'
/// flag images.</summary>
public interface IAisLayer
{
    Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update);
    Task SetAisLabelsVisibleAsync(bool visible);
    Task SetHarborModeAsync(bool enabled);
    Task<bool> FocusVesselAsync(string context);
    Task SetSignalKBaseUrlAsync(string url);
}

/// <summary>Aids to navigation.</summary>
public interface IAtonLayer
{
    Task SetAtonsAsync(AtonPayload[] atons);
    Task SetAtonsVisibleAsync(bool visible);
}

/// <summary>Chart tile layers, their order and filter, and night mode
/// (A3).</summary>
public interface IChartLayers
{
    Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds,
        int upscaleLevels, string attribution, bool overlay);
    Task RemoveChartLayerAsync(string id);
    Task SetChartLayerOrderAsync(string[] orderedIds);
    Task SetChartFilterAsync(string cssFilter);
    Task SetNightModeAsync(bool enabled);
}

/// <summary>The weather radar tiles (A3).</summary>
public interface IWeatherLayer
{
    Task SetWeatherOverlayAsync(string tileUrl, double opacity);
    Task SetWeatherOverlayOpacityAsync(double opacity);
    Task ClearWeatherOverlayAsync();
}

/// <summary>Waypoint pins, MOB pins included.</summary>
public interface IWaypointLayer
{
    Task AddWaypointMarkerAsync(string id, double? lat, double? lon, string? name, string? createdAtIso, bool isMob,
        bool isActive);
    Task RemoveWaypointMarkerAsync(string id);
}

/// <summary>Notes, region polygons and the new-region circle preview: one
/// owner (A10b).</summary>
public interface INotesRegionsLayer
{
    Task AddNoteMarkerAsync(string id, double lat, double lon, string? title, string? description, string? createdAtIso);
    Task RemoveNoteMarkerAsync(string id);
    Task ClearNotesAsync();
    Task OpenNotePopupAsync(string id);
    Task AddRegionAsync(string id, IReadOnlyList<double[][]> rings, string? title, string? description, bool isHazard,
        double areaSqM, double? centerLat, double? centerLon, double? radiusMeters, string? createdAtIso);
    Task RemoveRegionAsync(string id);
    Task ClearRegionsAsync();
    Task FocusRegionAsync(string id, double[][] firstRing, FitInsets insets);
    Task SetCirclePreviewAsync(double lat, double lon, double radiusMeters);
    Task ClearCirclePreviewAsync();
}

/// <summary>Saved routes and the active route.</summary>
public interface IRouteLayer
{
    Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels);
    Task RemoveRouteAsync(string id);
    Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm, bool stopping);
    Task ClearActiveRouteAsync();
    Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels);
    Task SetActiveOverlayHiddenAsync(bool hidden);
    Task SetActiveRouteStoppingAsync(bool stopping);
    Task RefreshPaletteAsync();
}

/// <summary>The radar overlay's display settings, and the overlays
/// themselves (<see cref="Overlays"/>), which the app's radar host reaches
/// through <see cref="GlRadarHost"/>.</summary>
public interface IRadarLayer
{
    /// <summary>Opens and stops each radar's overlay
    /// (<see cref="Services.Radar.RadarOverlayManager"/>'s calls).</summary>
    Services.Radar.IRadarOverlayHost Overlays { get; }

    Task SetRadarRangeRingsAsync(bool enabled, int count);
    Task SetRadarUseWireBearingAsync(bool value);
    Task SetRadarClutterFilterAsync(bool enabled);
    Task SetRadarBearingCorrectionAsync(double degrees);
    Task RefreshPaletteAsync();
}

/// <summary>How every chart label is drawn: the theme's looks and big
/// type (<see cref="GlLabelStyle"/>), session-wide rather than a lane's.</summary>
public interface ILabelStyleLayer
{
    /// <summary>The <c>.map-container.big-type</c> size, on or off.</summary>
    Task SetBigTypeAsync(bool enabled);

    /// <summary>The theme or night mode changed: the looks and their
    /// colour tokens are read again.</summary>
    Task RefreshPaletteAsync();
}

/// <summary>
/// What <see cref="GlMapEngineSession"/>'s wiring builds the layers from:
/// the started engine, the id of the page's element it draws in
/// (<see cref="MapInitRequest.ElementId"/>), the page's logger, the
/// engine's label atlas (the host's label metrics: a lane that labels adds
/// its source to
/// <see cref="GlEngineHost.AddLabelSource"/> and draws from
/// <see cref="Glyphs"/>), and <see cref="Own"/>, which hands a layer's
/// teardown to the session, so a lane's wiring line is the whole of its
/// wiring.
/// <code>View = context.Own(new ViewLayer(context.Host)),</code>
/// The atlas itself belongs to the engine's <see cref="GlMapLifetime"/>,
/// which releases it after the layers. <see cref="Page"/> is the page's
/// callbacks (<see cref="MapInitRequest.Callbacks"/>, or
/// <see cref="UnwiredPageCallbacks"/> when it gave none) and
/// <see cref="Edits"/> its edit in progress (null: none). <see cref="Popups"/>
/// is the page's popup host (<see cref="MapInitRequest.Popups"/>, or
/// <see cref="NoPopupHost"/> when it gave none). <see cref="Notify"/> tells
/// the helm of something the chart cannot show (a toast; null: nobody).
/// </summary>
public sealed record GlMapLayerContext(GlEngineHost Host, string ElementId, ILogger Logger, GlyphAtlas Glyphs,
    IMapPageCallbacks Page, IEditSessionState? Edits = null, IMapPopupHost? Popups = null,
    Action<string>? Notify = null)
{
    private readonly List<IDisposable> _owned = [];

    /// <summary>The layers' teardowns, in wiring order.</summary>
    public IReadOnlyList<IDisposable> Owned => _owned;

    /// <summary>Returns <paramref name="layer"/>; when it is
    /// <see cref="IDisposable"/> the session disposes it at teardown (once,
    /// however many features it serves).</summary>
    public T Own<T>(T layer) where T : class
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer is IDisposable d && !_owned.Contains(d)) _owned.Add(d);
        return layer;
    }
}

/// <summary>
/// The feature layers of one GL chart, which the facades forward to. Built
/// once per session (<see cref="GlMapEngineSession"/>'s wiring, one line
/// per feature); <see cref="Silent"/> stands in before the engine starts
/// and after the page leaves. <see cref="Disposables"/> are what the
/// wiring <see cref="GlMapLayerContext.Own">owned</see>; the session's
/// teardown drains them.
/// </summary>
public sealed class GlMapLayers
{
    /// <summary>Every feature a silent no-op: no engine to draw on.</summary>
    public static GlMapLayers Silent { get; } = All(NoOpLayers.Silent);

    public required IViewLayer View { get; init; }
    public required IOwnShipLayer OwnShip { get; init; }
    public required ITrackLayer Track { get; init; }
    public required IAisLayer Ais { get; init; }
    public required IAtonLayer Aton { get; init; }
    public required IMapMarinePoiJs MarinePoi { get; init; }
    public required IChartLayers Charts { get; init; }
    public required IWeatherLayer Weather { get; init; }
    public required IWaypointLayer Waypoints { get; init; }
    public required INotesRegionsLayer NotesRegions { get; init; }
    public required IRouteLayer Routes { get; init; }
    public required IMapAnchorJs Anchor { get; init; }
    public required IMapEditJs Edit { get; init; }
    public required IRadarLayer Radar { get; init; }
    public required ILabelStyleLayer LabelStyle { get; init; }

    /// <summary>The layers' teardowns (<see cref="GlMapLayerContext.Owned"/>).</summary>
    public IReadOnlyList<IDisposable> Disposables { get; init; } = [];

    private static GlMapLayers All(NoOpLayers layers) => new()
    {
        View = layers, OwnShip = layers, Track = layers, Ais = layers, Aton = layers, MarinePoi = layers,
        Charts = layers, Weather = layers, Waypoints = layers, NotesRegions = layers, Routes = layers,
        Anchor = layers, Edit = layers, Radar = layers, LabelStyle = layers,
    };
}

/// <summary>
/// The layers the facades reach: <see cref="GlMapLayers.Silent"/> until the
/// engine starts (<see cref="Open"/>), the session's layers while it runs,
/// and silent again once the page marks the session disposed
/// (<see cref="Close"/>), so calls parked between awaits draw nothing.
/// </summary>
public sealed class GlMapLayerRoute
{
    private bool _closed;

    public GlMapLayers Current { get; private set; } = GlMapLayers.Silent;

    /// <summary>Routes to <paramref name="layers"/>; ignored once closed.</summary>
    public void Open(GlMapLayers layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (!_closed) Current = layers;
    }

    /// <summary>Routes to the silent layers for good. Idempotent.</summary>
    public void Close()
    {
        _closed = true;
        Current = GlMapLayers.Silent;
    }
}
