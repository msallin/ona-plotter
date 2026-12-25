using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Editing;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapEngineSession"/> on the engine: the chart page's map drawn
/// by <see cref="GlEngineHost"/>. <see cref="InitAsync"/> mounts the canvas
/// at the page's view with the client's tile budget
/// (<see cref="TileBudget.For"/>), and the host raises
/// <see cref="IMapEngineHealth.FirstFrame"/> on its first draw. Every
/// surface is a facade (<see cref="GlControls"/>, <see cref="GlAis"/>, ...)
/// over the feature layers wired in <see cref="Wire"/>, one line per
/// feature, and over <see cref="GlMapLayers.Silent"/> before the start and
/// after the page left. The app's radar host draws on the radar layer while
/// the engine runs.
/// <para>The chart places labels: the engine's label atlas
/// (<see cref="GlMapLifetime.Glyphs"/>) is its label metrics, so a layer
/// that labels only adds its source. <see cref="GlLabelStyle"/> keeps every
/// label in the theme and type size of the page.</para>
/// <para>Shares its life with the History map (<see cref="GlMapLifetime"/>):
/// a start without a renderer, or one that throws, raises
/// <see cref="IMapEngineHealth.Failed"/>, and every call after that or after
/// <see cref="MarkDisposed"/> is a silent no-op.</para>
/// </summary>
public sealed class GlMapEngineSession : IMapEngineSession
{
    /// <summary>The chart's zoom step: gestures, buttons and fitting land on
    /// half zoom levels.</summary>
    public const double ZoomStep = 0.5;

    /// <summary>The camera's lowest zoom: the whole world.</summary>
    public const double MinZoom = 0;

    private readonly GlMapLifetime _life;
    private readonly ILogger _logger;
    private readonly RadarOverlayHost _radarHost;
    private readonly Action<string> _notify;
    private readonly Action? _refreshVectorAddress;
    private readonly GlMapLayerRoute _layers = new();
    private readonly Func<GlMapLayerContext, GlMapLayers> _wire;
    private GlMapLayers? _wired;

    /// <param name="bridge">This map's renderer, created with its context;
    /// null when the browser could not load or create one.</param>
    /// <param name="logger">The Map page's logger.</param>
    /// <param name="radarHost">The app's radar host, attached to this
    /// engine's radar layer while the engine runs.</param>
    /// <param name="notify">Tells the helm of something the chart cannot
    /// show.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase (tests).</param>
    /// <param name="loadFailure">Why there is no <paramref name="bridge"/>;
    /// unused with one.</param>
    /// <param name="refreshVectorAddress">Told when the vector tiles' address
    /// may be out of date: the network came back, or many tiles are
    /// missing.</param>
    public GlMapEngineSession(IGlBridge? bridge, ILogger logger, RadarOverlayHost radarHost,
        Action<string> notify, double? gridPhaseMs = null, MapEngineFailure loadFailure = MapEngineFailure.NotLoaded,
        Action? refreshVectorAddress = null)
        : this(bridge, logger, radarHost, Wire, notify, gridPhaseMs, loadFailure, refreshVectorAddress)
    {
    }

    /// <param name="wire">Builds the layers (tests stand in their own).</param>
    internal GlMapEngineSession(IGlBridge? bridge, ILogger logger, RadarOverlayHost radarHost,
        Func<GlMapLayerContext, GlMapLayers> wire, Action<string> notify, double? gridPhaseMs = null,
        MapEngineFailure loadFailure = MapEngineFailure.NotLoaded, Action? refreshVectorAddress = null)
    {
        _refreshVectorAddress = refreshVectorAddress;
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _wire = wire;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _radarHost = radarHost ?? throw new ArgumentNullException(nameof(radarHost));
        _life = new GlMapLifetime(bridge, logger, "[map]", gridPhaseMs, loadFailure: loadFailure);
        Controls = new GlControls(_layers);
        Ais = new GlAis(_layers);
        Overlays = new GlOverlays(_layers);
        Resources = new GlResources(_layers);
        Route = new GlRoute(_layers);
        Anchor = new GlAnchor(_layers);
        MarinePoi = new GlMarinePoi(_layers);
        Edit = new GlEdit(_layers);
    }

    public IMapControlsJs Controls { get; }
    public IMapAisJs Ais { get; }
    public IMapOverlaysJs Overlays { get; }
    public IMapResourceJs Resources { get; }
    public IMapRouteJs Route { get; }
    public IMapAnchorJs Anchor { get; }
    public IMapMarinePoiJs MarinePoi { get; }
    public IMapEditJs Edit { get; }
    public IMapEngineHealth Health => _life.Health;
    public IMapTestApi TestApi => _life.TestApi;

    /// <summary>The engine, once <see cref="InitAsync"/> started it (tests).</summary>
    internal GlEngineHost? Host => _life.Host;

    /// <summary>The engine's label atlas, the placer's metrics (tests).</summary>
    internal GlyphAtlas? Glyphs => _life.Glyphs;

    /// <summary>The tile budget <see cref="InitAsync"/> started the engine
    /// with (tests).</summary>
    internal TileBudget? Budget => _life.Budget;

    /// <summary>The layers the facades reach now (tests).</summary>
    internal GlMapLayers Layers => _layers.Current;

    /// <summary>Mounts the canvas into the page's element at its view, with
    /// <see cref="TileBudget.For"/> the page's slow-client flag, and asks for
    /// the first frame. A start that fails is logged and reported as
    /// <see cref="IMapEngineHealth.Failed"/>; it does not throw, so the page
    /// stays up.</summary>
    /// <exception cref="InvalidOperationException">Initialised twice.</exception>
    public Task InitAsync(MapInitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var host = _life.Start(request.ElementId, TileBudget.For(request.IsSlowClient), MinZoom, request.MaxZoom,
            host =>
            {
                host.Camera.ZoomStep = ZoomStep;
                host.NetworkOnline += _refreshVectorAddress;
                host.VectorTiles.AddressDoubted += _refreshVectorAddress;
                host.Camera.JumpTo(Projection.ToWorld(request.Lat, request.Lon), request.Zoom, 0);
                var context = new GlMapLayerContext(host, request.ElementId, _logger, _life.Glyphs!,
                    request.Callbacks, request.Edits, request.Popups, _notify);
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
                _layers.Open(_wired);
                // Not for a page that already left (the route stays silent).
                if (ReferenceEquals(_layers.Current, _wired)) _radarHost.Attach(_wired.Radar.Overlays);
            }, placesLabels: true);
        // A start that failed leaves nothing to draw on: the facades go
        // silent for good, as after a dispose.
        if (host is null)
        {
            CloseLayers();
        }
        return Task.CompletedTask;
    }

    // The feature layers of this chart, one line each, over context.Host and
    // through context.Own when the layer has a teardown.
    private static GlMapLayers Wire(GlMapLayerContext context)
    {
        var atons = context.Own(new AtonLayer(context.Host, context.Glyphs));
        var pois = context.Own(new MarinePoiLayer(context.Host, context.Glyphs));
        var track = context.Own(new OwnTrackLayer(context.Host, context.Logger));
        var attribution = new MapAttribution(context.Host.Bridge);
        var view = context.Own(new ViewLayer(context.Host, context.Page, context.Logger,
            context.Edits, Interop.BrowserPage.Keyboard(), Interop.BrowserPage.Overlay(context.ElementId, context.Logger)));
        track.Animator = view.Animator;
        context.Own(new RangeScaleLayer(context.Host, view, Interop.BrowserPage.RangeScale(context.ElementId, context.Logger)));
        var ais = context.Own(new GlAisLayer(context.Host, context.Glyphs, view.Animator, context.Logger));
        var waypoints = context.Own(new WaypointLayer(context.Host, context.Glyphs));
        var radar = context.Own(new GlRadarLayer(context.Host, context.Glyphs, context.Logger,
            visibility: Interop.BrowserPage.Visibility(context.Logger)));
        var notes = context.Own(new NotesRegionsLayer(context.Host, context.Glyphs, view, context.Logger, context.Notify));
        var anchor = context.Own(new AnchorLayer(context.Host, context.Glyphs));
        var edit = context.Own(new EditLayer(context.Host, context.Glyphs, context.Notify,
            Interop.BrowserPage.Crosshair(context.ElementId, context.Logger)));
        var ownShip = context.Own(new OwnShipLayer(context.Host, context.Glyphs, track, context.Logger, [waypoints, ais, anchor, edit]));
        edit.IsOwnBoat = hit => ownShip.IsOwnBoat(hit);
        var routes = context.Own(new RouteLayer(context.Host, context.Glyphs, ownShip, context.Page, context.Edits, context.Logger,
            context.Notify));
        edit.SnapTo = routes.WaypointPosition;
        context.Own(new MapPopupLayer(context.Host, context.Popups,
            Interop.BrowserPage.PopupFrame(context.ElementId, context.Logger), context.Logger, view, context.Edits,
            new OwnBoatPopups(ownShip, ais), new AisPopups(ais), new WaypointPopups(waypoints, ownShip),
            MarkPopups.Atons(atons), MarkPopups.MarinePois(pois),
            new NotePopups(notes), new RegionPopups(notes), new RoutePopups(routes)));
        return new GlMapLayers
        {
            View = view,
            // The view reads its follow fix and up-angles from the frame: the
            // own-ship layer stays wrapped in the tap (contract §10).
            // The radar takes its fix and heading from the frame too (§10.5).
            // The ruler shows its bearings in the frame's reference (§10.9).
            OwnShip = new ViewFrameTap(view, new RadarFrameTap(radar, ownShip), frame =>
            {
                edit.SetBearingReference(frame.BearingRef);
                return ViewFrame.From(frame);
            }),
            Track = track,
            // The AIS labels toggle and harbour mode hide the AtoN and POI
            // names too (contract §10.2).
            Ais = new ChartNamesTap(ais, atons, pois),
            Aton = atons,
            MarinePoi = pois,
            Charts = context.Own(new GlChartLayers(context.Host, attribution, context.Logger)),
            Weather = context.Own(new GlWeatherLayer(context.Host, attribution, context.Logger)),
            Waypoints = waypoints,
            NotesRegions = notes,
            Routes = routes,
            Anchor = anchor,
            Edit = edit,
            Radar = radar,
            LabelStyle = new GlLabelStyle(context.Glyphs, context.Host.Theme),
            Theme = context.Host.Theme,
            Disposables = context.Owned,
        };
    }

    /// <summary><see cref="GlEngineHost.Reinit"/> on the live engine: the
    /// context is dropped and restored, so the restore path (and the page's
    /// reset on <see cref="IMapEngineHealth.ContextRestored"/>) runs. False
    /// before the start, after a failed start or teardown, and while the
    /// context is lost.</summary>
    public bool Reinit() => _life.Live?.Reinit() ?? false;

    public void MarkDisposed()
    {
        // The page is going: no bounds report, key or menu reaches it
        // between now and the teardown.
        if (_wired?.View is ViewLayer view) view.ClosePage();
        CloseLayers();
        _life.MarkDisposed();
    }

    // The facades and the app's radar host let go of the engine's layers.
    private void CloseLayers()
    {
        _layers.Close();
        if (_wired is not null) _radarHost.Detach(_wired.Radar.Overlays);
    }

    /// <summary>Releases the engine and its renderer. Never throws.</summary>
    public ValueTask TeardownAsync()
    {
        MarkDisposed();
        DisposeLayers();
        _life.Dispose();
        return ValueTask.CompletedTask;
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
