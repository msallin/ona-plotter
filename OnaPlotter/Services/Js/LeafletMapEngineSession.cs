using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Services.Js;

/// <summary>
/// <see cref="IMapEngineSession"/> for Leaflet: every surface is a
/// <c>Map*Js</c> wrapper over the one imported <c>leafletInterop.js</c>
/// module, which this session owns and disposes.
/// </summary>
public sealed class LeafletMapEngineSession : IMapEngineSession
{
    public const string ModulePath = "./js/leafletInterop.js";

    private readonly IJSObjectReference _module;
    private readonly JsRadarOverlayHost _jsRadarHost;
    private readonly SwitchableRadarOverlayHost _radarHost;
    private readonly MapEngineHealth _health = new();
    private readonly MapAnchorJs _anchor;
    private readonly MapRouteJs _route;
    private readonly MapControlsJs _controls;
    private readonly MapAisJs _ais;
    private readonly MapMarinePoiJs _marinePoi;
    private readonly MapOverlaysJs _overlays;
    private readonly MapResourceJs _resources;
    private readonly MapEditJs _edit;
    // The bench scene's handle on the module, gated with the surfaces.
    private readonly SafeJsModule _benchJs;

    /// <param name="controlsLogger">Category for the controls wrapper's
    /// handled-error log (the Map page's logger).</param>
    public LeafletMapEngineSession(IJSObjectReference module, ILogger controlsLogger,
        JsRadarOverlayHost jsRadarHost, SwitchableRadarOverlayHost radarHost)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _jsRadarHost = jsRadarHost;
        _radarHost = radarHost;
        _anchor = new MapAnchorJs(module);
        _route = new MapRouteJs(module);
        _controls = new MapControlsJs(module, controlsLogger);
        _ais = new MapAisJs(module);
        _marinePoi = new MapMarinePoiJs(module);
        _overlays = new MapOverlaysJs(module);
        _resources = new MapResourceJs(module);
        _edit = new MapEditJs(module);
        _benchJs = new SafeJsModule(module);
        Bench = new LeafletBenchJs(_benchJs);
    }

    public MapEngineKind Kind => MapEngineKind.Leaflet;
    public IMapControlsJs Controls => _controls;
    public IMapAisJs Ais => _ais;
    public IMapOverlaysJs Overlays => _overlays;
    public IMapResourceJs Resources => _resources;
    public IMapRouteJs Route => _route;
    public IMapAnchorJs Anchor => _anchor;
    public IMapMarinePoiJs MarinePoi => _marinePoi;
    public IMapEditJs Edit => _edit;
    public IMapEngineHealth Health => _health;
    public IMapTestApi TestApi => NoGpuContextTestApi.Instance;
    /// <summary>The bench scene on the chart page (<c>/map?bench=</c>), the
    /// Leaflet rotation baseline: unlike the History map this one turns.</summary>
    public IBenchApi? Bench { get; }

    /// <summary>Raw call: initMap mounts Leaflet and hooks the JS side
    /// into the page's callback reference, so no wrapper covers it. A
    /// JS failure propagates to the page as before (there is nothing
    /// below Leaflet to fall back to). Leaflet draws as soon as the map
    /// exists, so a returned initMap is the first frame.</summary>
    public async Task InitAsync(MapInitRequest request)
    {
        try
        {
            await _module.InvokeVoidAsync("initMap", request.ElementId, request.Lat, request.Lon,
                request.Zoom, request.DotNetRef, request.IsSlowClient, request.Options);
        }
        // The page's bootstrap catch decides: a page going away ends the
        // bootstrap quietly, a JS failure on a mounted page surfaces.
        // The rethrowing catch exists for the BL0016 interop analyzer.
        catch (JSDisconnectedException) { throw; }
        _health.RaiseFirstFrame();
    }

    public ValueTask ReleaseAsync() => _module.DisposeQuietlyAsync();

    /// <summary>Leaflet has no GPU context to rebuild.</summary>
    public bool Reinit() => false;

    public void AttachRadarHost()
    {
        _jsRadarHost.SetModule(_module);
        _radarHost.Attach(_jsRadarHost);
    }

    public void MarkDisposed()
    {
        _anchor.MarkDisposed();
        _route.MarkDisposed();
        _ais.MarkDisposed();
        _marinePoi.MarkDisposed();
        _overlays.MarkDisposed();
        _resources.MarkDisposed();
        _controls.MarkDisposed();
        _edit.MarkDisposed();
        _benchJs.MarkDisposed();
    }

    /// <summary>Bare interop: the wrappers are already gated by
    /// <see cref="MarkDisposed"/>, so the teardown drives the module
    /// reference directly, then disposes it. The wake lock is owned by
    /// MainLayout; releasing it here would briefly drop it when
    /// switching Chart -> Wind.</summary>
    public async ValueTask TeardownAsync()
    {
        await _module.InvokeVoidQuietAsync("clearActiveRoute");
        await _module.InvokeVoidQuietAsync("clearCourseLine");
        await _module.InvokeVoidQuietAsync("clearLaylines");
        await _module.InvokeVoidQuietAsync("clearCurrentArrow");
        await _module.InvokeVoidQuietAsync("clearWeatherOverlay");
        await _module.InvokeVoidQuietAsync("disableKeyboardShortcuts");
        await _module.InvokeVoidQuietAsync("dispose");
        await _module.DisposeQuietlyAsync();
    }
}
