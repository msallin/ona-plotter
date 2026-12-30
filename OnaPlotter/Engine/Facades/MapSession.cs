using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Editing;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Engine.Layers.Forecast;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// What the chart needs to start: the container, the starting view, how far
/// it zooms in and what it calls on the page.
/// </summary>
/// <param name="MaxZoom">Viewport cap (<c>ChartUpscale.MapMaxZoom</c>).</param>
/// <param name="Callbacks">What the chart reports to the page: its view,
/// popups and resource actions.</param>
/// <param name="Edits">The edit the helm has in progress, which owns the
/// presses: the chart's context menu stays shut while it is active.</param>
/// <param name="Popups">The page's host for the chart's popups and
/// tooltips.</param>
public sealed record MapInitRequest(
    string ElementId,
    double Lat,
    double Lon,
    int Zoom,
    bool IsSlowClient,
    int MaxZoom,
    IMapPageCallbacks Callbacks,
    IEditSessionState Edits,
    IMapPopupHost Popups);

/// <summary>
/// The live map of one Map page mount, drawn by <see cref="GlEngineHost"/>
/// and created by <see cref="MapEngineFactory"/>. <see cref="Start"/> mounts the canvas
/// at the page's view with the client's tile budget
/// (<see cref="TileBudget.For"/>), and the host raises
/// <see cref="IMapEngineHealth.FirstFrame"/> on its first draw. The page
/// draws on <see cref="Layers"/>: the features wired in
/// <see cref="Wire"/>, one line per feature, and <see cref="MapLayers.Silent"/> before the start and
/// after the page left. The app's radar host draws on the radar layer while
/// the engine runs.
/// <para>The chart places labels: the engine's label atlas
/// (<see cref="MapLifetime.Glyphs"/>) is its label metrics, so a layer
/// that labels only adds its source. <see cref="MapStyleLayer"/> keeps every
/// label in the theme and type size of the page.</para>
/// <para>Shares its life with the History map (<see cref="MapLifetime"/>):
/// a start without a renderer, or one that throws, raises
/// <see cref="IMapEngineHealth.Failed"/>, and every call after that or after
/// <see cref="MarkDisposed"/> is a silent no-op.</para>
/// <para>Teardown runs in two steps, matching the page's dispose order:
/// <see cref="MarkDisposed"/> first (every call is a no-op while the page
/// stops its timers), then <see cref="Dispose"/> (the engine is released).
/// <see cref="Dispose"/> alone does both.</para>
/// </summary>
public sealed class MapSession : IMapLayerSource, IDisposable
{
    /// <summary>The camera's lowest zoom: the whole world.</summary>
    public const double MinZoom = 0;

    private readonly MapLifetime _life;
    private readonly ILogger _logger;
    private readonly RadarOverlayHost _radarHost;
    private readonly Action<string> _notify;
    private readonly TimeProvider _time;
    private readonly Action? _refreshVectorAddress;
    private readonly Func<MapLayerContext, MapLayers> _wire;
    private readonly Action<MapSession>? _onRetired;
    private MapLayers? _wired;

    /// <param name="bridge">This map's renderer, created with its context;
    /// null when the browser could not load or create one.</param>
    /// <param name="logger">The Map page's logger.</param>
    /// <param name="radarHost">The app's radar host, attached to this
    /// engine's radar layer while the engine runs.</param>
    /// <param name="notify">Tells the helm of something the chart cannot
    /// show.</param>
    /// <param name="time">The app's clock, for the layers that wait or tell
    /// an age, and for the engine's time budgets.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase (tests).</param>
    /// <param name="loadFailure">Why there is no <paramref name="bridge"/>;
    /// unused with one.</param>
    /// <param name="refreshVectorAddress">Told when the vector tiles' address
    /// may be out of date: the network came back, or many tiles are
    /// missing.</param>
    /// <param name="onRetired">Told once, when the page marks the map
    /// disposed.</param>
    /// <param name="wire">Builds the layers, <see cref="Wire"/> when null
    /// (tests stand in their own).</param>
    public MapSession(IGlBridge? bridge, ILogger logger, RadarOverlayHost radarHost,
        Action<string> notify, TimeProvider time, double? gridPhaseMs = null, MapEngineFailure loadFailure = MapEngineFailure.NotLoaded,
        Action? refreshVectorAddress = null, Action<MapSession>? onRetired = null,
        Func<MapLayerContext, MapLayers>? wire = null)
    {
        _refreshVectorAddress = refreshVectorAddress;
        _onRetired = onRetired;
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _wire = wire ?? Wire;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _radarHost = radarHost ?? throw new ArgumentNullException(nameof(radarHost));
        _life = new MapLifetime(bridge, logger, "[map]", time, gridPhaseMs, loadFailure: loadFailure);
    }

    public IMapEngineHealth Health => _life.Health;

    /// <summary>True once <see cref="MarkDisposed"/> (or a dispose) ran.</summary>
    public bool IsDisposed => _life.IsDisposed;

    /// <summary>The engine, once <see cref="Start"/> started it (tests).</summary>
    internal GlEngineHost? Host => _life.Host;

    /// <summary>The engine's label atlas, the placer's metrics (tests).</summary>
    internal GlyphAtlas? Glyphs => _life.Glyphs;

    /// <summary>The tile budget <see cref="Start"/> started the engine
    /// with (tests).</summary>
    internal TileBudget? Budget => _life.Budget;

    /// <inheritdoc/>
    public MapLayers Layers { get; private set; } = MapLayers.Silent;

    /// <summary>Mounts the canvas into the page's element at its view, with
    /// <see cref="TileBudget.For"/> the page's slow-client flag, and asks for
    /// the first frame. A start that fails is logged and reported as
    /// <see cref="IMapEngineHealth.Failed"/>; it does not throw, so the page
    /// stays up.</summary>
    /// <exception cref="InvalidOperationException">Initialised twice.</exception>
    public void Start(MapInitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var host = _life.Start(request.ElementId, TileBudget.For(request.IsSlowClient), MinZoom, request.MaxZoom,
            host =>
            {
                host.NetworkOnline += _refreshVectorAddress;
                host.VectorTiles.AddressDoubted += _refreshVectorAddress;
                host.Camera.JumpTo(Projection.ToWorld(request.Lat, request.Lon), request.Zoom, 0);
                var context = new MapLayerContext(host, request.ElementId, _logger, _life.Glyphs!,
                    request.Callbacks, request.Edits, request.Popups, _notify, _time);
                try
                {
                    _wired = _wire(context);
                }
                catch
                {
                    // What the wiring built before it threw goes with it.
                    DisposeAll(context.Owned);
                    throw;
                }
                // Not for a page that left meanwhile.
                if (IsDisposed) return;
                Layers = _wired;
                _radarHost.Attach(_wired.Radar.Overlays);
            }, placesLabels: true);
        // A start that failed leaves nothing to draw on: the layers go
        // silent for good, as after a dispose.
        if (host is null) CloseLayers();
    }

    // The feature layers of this chart, one line each, over context.Host and
    // through context.Own when the layer has a teardown.
    internal static MapLayers Wire(MapLayerContext context)
    {
        var atons = context.Own(new AtonLayer(context.Host, context.Glyphs));
        var pois = context.Own(new MarinePoiLayer(context.Host, context.Glyphs));
        var attribution = new MapAttribution(context.Host.Bridge);
        var view = context.Own(new ViewLayer(context.Host, context.Page, context.Logger,
            context.Edits, context.Time, BrowserPage.Keyboard(), BrowserPage.Overlay(context.ElementId, context.Logger),
            visibility: BrowserPage.Visibility(context.Logger)));
        var track = context.Own(new OwnTrackLayer(context.Host, view.Animator, context.Logger));
        var rangeScale = context.Own(new RangeScaleLayer(context.Host, BrowserPage.RangeScale(context.ElementId, context.Logger)));
        var names = context.Own(new MapNames(context.Host, context.Logger, pois));
        var marks = context.Own(new S57Marks(context.Host, context.Logger));
        context.Own(new ChartLimits(context.Host, context.Page, marks, context.Logger));
        var ais = context.Own(new AisLayer(context.Host, context.Glyphs, view.Animator, context.Logger, marks: [atons, pois]));
        var waypoints = context.Own(new WaypointLayer(context.Host, context.Glyphs, context.Time));
        var radar = context.Own(new RadarLayer(context.Host, context.Glyphs, context.Logger, context.Time,
            visibility: BrowserPage.Visibility(context.Logger)));
        var notes = context.Own(new NotesRegionsLayer(context.Host, context.Glyphs, view, context.Logger, context.Notify));
        var anchor = context.Own(new AnchorLayer(context.Host, context.Glyphs, context.Time));
        // The edit asks the own ship and the routes, which are built after it
        // and with it: no tap comes before the wiring is done.
        OwnShipLayer ownShip = null!;
        RouteLayer routes = null!;
        var edit = context.Own(new EditLayer(context.Host, context.Glyphs, context.Notify,
            BrowserPage.Crosshair(context.ElementId, context.Logger),
            hit => ownShip.IsOwnBoat(hit), hit => routes.WaypointPosition(hit)));
        ownShip = context.Own(new OwnShipLayer(context.Host, context.Glyphs, track, context.Logger,
            frameListeners: [edit, view, radar], listeners: [waypoints, ais, anchor, edit]));
        routes = context.Own(new RouteLayer(context.Host, context.Glyphs, ownShip, context.Page, context.Edits, context.Logger,
            context.Notify));
        context.Own(new MapPopupLayer(context.Host, context.Popups,
            BrowserPage.PopupFrame(context.ElementId, context.Logger), context.Logger, view, context.Edits,
            new OwnBoatPopups(ownShip, ais), new AisPopups(ais), new WaypointPopups(waypoints, ownShip),
            MarkPopups.Atons(atons), MarkPopups.MarinePois(pois), new ChartMarkPopups(marks),
            new NotePopups(notes), new RegionPopups(notes), new RoutePopups(routes)));
        var wind = context.Own(new FlowLayer(context.Host, WindBarbs.Look, FlowLayer.WindOrder));
        return new MapLayers
        {
            View = view,
            RangeScale = rangeScale,
            OwnShip = ownShip,
            Track = track,
            Ais = ais,
            Aton = atons,
            MarinePoi = pois,
            Charts = context.Own(new ChartLayers(context.Host, attribution, context.Logger, marks)),
            RainRadar = context.Own(new RainRadarLayer(context.Host, attribution, context.Logger)),
            Wind = wind,
            Current = context.Own(new CurrentLayer(context.Host, context.Glyphs, above: names.Labels,
                around: new BothObstacles(new BarbObstacles(context.Host.Camera, wind), marks))),
            Waypoints = waypoints,
            NotesRegions = notes,
            Routes = routes,
            Anchor = anchor,
            Edit = edit,
            Radar = radar,
            Style = new MapStyleLayer([context.Glyphs, names.Glyphs], context.Host.Theme),
            Disposables = context.Owned,
            ClosePage = view.ClosePage,
        };
    }

    /// <summary>Rebuilds every GPU resource from the engine's own state (for
    /// a tile stall): the context is dropped and restored
    /// (<see cref="GlEngineHost.Reinit"/>), raising
    /// <see cref="IMapEngineHealth.ContextLost"/> and
    /// <see cref="IMapEngineHealth.ContextRestored"/> as for a real loss.
    /// False, with nothing done, before the start, after a failed start or
    /// teardown, and while the context is lost.</summary>
    public bool Reinit() => _life.Live?.Reinit() ?? false;

    /// <summary>Turns every layer into a silent no-op. Idempotent.</summary>
    public void MarkDisposed()
    {
        if (IsDisposed) return;
        // The page is going: no bounds report, key or menu reaches it
        // between now and the teardown.
        _wired?.ClosePage();
        CloseLayers();
        _life.MarkDisposed();
        _onRetired?.Invoke(this);
    }

    // The page and the app's radar host let go of the engine's layers.
    private void CloseLayers()
    {
        Layers = MapLayers.Silent;
        if (_wired is not null) _radarHost.Detach(_wired.Radar.Overlays);
    }

    /// <summary>Releases the engine and its renderer. Never throws;
    /// idempotent.</summary>
    public void Dispose()
    {
        MarkDisposed();
        DisposeLayers();
        _life.Dispose();
    }

    // The layers the wiring owned, each once, before the engine goes.
    private void DisposeLayers()
    {
        if (_wired is not { } wired) return;
        _wired = null;
        DisposeAll(wired.Disposables);
    }

    // One that throws is logged and the rest still go.
    private void DisposeAll(IReadOnlyList<IDisposable> layers)
    {
        foreach (var layer in layers)
        {
            try { layer.Dispose(); }
            catch (Exception ex) { _life.Logged($"disposing {layer.GetType().Name}", ex); }
        }
    }
}
