using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Js;

/// <summary>
/// Builds the chart engine for a Map page mount: resolves the engine
/// (<c>?mapEngine=</c> override, else the persisted
/// <see cref="IMapEngineSettings.MapEngine"/>, through
/// <see cref="MapEngineBootGuard"/>), imports its module and wires its
/// surfaces, falls back to Leaflet for the session when another engine
/// fails to start, and publishes the result to
/// <see cref="IMapSurfacesHolder"/> when the page asks
/// (<see cref="Publish"/>).
/// <para>Engine setup that can fail (module import, GPU context) belongs
/// in its create step here, so the fallback can still hand back Leaflet.
/// <see cref="MapSurfaces.InitAsync"/> only places the view and wires
/// the page callbacks.</para>
/// <para>The History page's map is created here too
/// (<see cref="CreateHistoryMapAsync"/>): Leaflet, or Engine A when it
/// is chosen, with the same override, boot counting and fallback.</para>
/// <para>Engine A on either page: its renderer and GPU context are made in
/// the create step, within <see cref="GlLoadTimeout"/> (a failure or a
/// hang falls back to Leaflet for the session). An engine that fails after
/// it was created (<see cref="IMapEngineHealth.Failed"/>: a start that
/// throws, frames that keep failing, a renderer or a context that does not
/// come back) is recorded by the boot guard's rule. On the chart the page
/// then reloads straight into Leaflet (<see cref="MapEngine.LeafletFallbackUri"/>),
/// at once or when the page is ready for it (<see cref="MapSurfaces.OnFallback"/>);
/// History says so, and the next boot of a saved choice is Leaflet.</para>
/// </summary>
public sealed class MapEngineFactory
{
    /// <summary>Longest wait for Engine A's module and GPU context; a load
    /// that takes longer falls back to Leaflet.</summary>
    public static readonly TimeSpan GlLoadTimeout = TimeSpan.FromSeconds(12);

    /// <summary>The toast before the chart page reloads into Leaflet after
    /// the GL engine failed.</summary>
    public const string FellBackMessage = "Chart engine failed; switched to the standard engine";

    private readonly IJSRuntime _js;
    private readonly IToastService _toasts;
    private readonly ILogger<MapEngineFactory> _logger;
    private readonly NavigationManager _nav;
    private readonly JsRadarOverlayHost _jsRadarHost;
    private readonly SwitchableRadarOverlayHost _radarHost;
    private readonly MapSurfacesHolder _holder;
    private readonly MapEngineBootGuard _boot;
    private readonly IClientCapabilities? _clientCaps;
    private readonly Func<ILogger, Task<IGlBridge>> _loadGl;
    private readonly TimeProvider _time;
    // The chart reloaded into Leaflet once already this app run: never twice.
    private bool _chartFellBack;

    /// <param name="clientCaps">Sizes Engine A's texture budget; absent
    /// reads as a fast client.</param>
    /// <param name="loadGl">Loads Engine A's renderer with its GPU context
    /// (tests pass a fake); defaults to the browser's.</param>
    /// <param name="time">The clock of <see cref="GlLoadTimeout"/>; the
    /// system's when null.</param>
    public MapEngineFactory(IJSRuntime js, IMapEngineSettings settings, IToastService toasts,
        ILogger<MapEngineFactory> logger, NavigationManager nav, JsRadarOverlayHost jsRadarHost,
        SwitchableRadarOverlayHost radarHost, MapSurfacesHolder holder,
        IClientCapabilities? clientCaps = null, Func<ILogger, Task<IGlBridge>>? loadGl = null,
        TimeProvider? time = null)
    {
        _clientCaps = clientCaps;
        _loadGl = loadGl ?? LoadBrowserGlAsync;
        _time = time ?? TimeProvider.System;
        _js = js;
        _toasts = toasts;
        _logger = logger;
        _nav = nav;
        _jsRadarHost = jsRadarHost;
        _radarHost = radarHost;
        _holder = holder;
        _boot = new MapEngineBootGuard(settings, toasts, logger);
    }

    /// <summary>Create the Map page's surfaces. A Leaflet import failure
    /// propagates (<see cref="JSException"/>, or
    /// <see cref="JSDisconnectedException"/> while the page goes away),
    /// as there is nothing to fall back to.</summary>
    /// <param name="mapLogger">The Map page's logger; the controls
    /// wrapper logs its handled JS errors under it.</param>
    public async Task<MapSurfaces> CreateAsync(ILogger mapLogger)
    {
        var decision = await BeginBootAsync();
        MapSurfaces surfaces;
        if (decision.Requested == MapEngine.Fallback)
        {
            surfaces = await CreateSessionAsync(MapEngine.Fallback, mapLogger, decision);
        }
        else
        {
            try
            {
                surfaces = await CreateSessionAsync(decision.Requested, mapLogger, decision);
            }
            catch (JSDisconnectedException)
            {
                // The page goes away: the engine never had its chance.
                await _boot.AbandonQuietlyAsync(decision);
                throw;
            }
            // Any failure of a non-Leaflet engine (import rejected, no GPU
            // context) must leave the helm a chart, so it is caught broadly
            // and Leaflet takes over.
            catch (Exception ex)
            {
                string name = MapEngine.DisplayName(decision.Requested);
                _logger.LogHandledError($"[mapEngine] {name} failed to start; using Leaflet for this session", ex);
                _toasts.Error($"Chart engine {name} failed to start: using Leaflet");
                surfaces = await CreateSessionAsync(MapEngine.Fallback, mapLogger, decision);
            }
        }

        var created = surfaces;
        created.BootDecision = decision;
        if (created.Kind != MapEngine.Fallback)
        {
            created.Health.Settled += () => created.BootRecorded = _boot.RecordSettledAsync(decision);
            FallBackOnFailure(created, decision);
        }
        return created;
    }

    /// <summary>Make <paramref name="surfaces"/> the map the topbar acts
    /// on. The page calls this once it knows it is still mounted, so
    /// surfaces of a page that left during the import never overwrite
    /// the next page's. Disposed surfaces are ignored.</summary>
    public void Publish(MapSurfaces surfaces)
    {
        if (!surfaces.IsDisposed) _holder.Publish(surfaces);
    }

    /// <summary>The page left while <see cref="CreateAsync"/> ran: gate
    /// the surfaces, release this page's module handle without running
    /// the engine teardown (the module's map state is shared with the
    /// next Map page), and take back the boot attempt this mount counted,
    /// since the engine never got the chance to draw. Not when Leaflet
    /// stands in for it: that engine did fail.</summary>
    public async Task AbandonAsync(MapSurfaces surfaces)
    {
        surfaces.MarkDisposed();
        await surfaces.ReleaseAsync();
        if (surfaces.Kind == surfaces.BootDecision?.Requested) await _boot.AbandonAsync(surfaces.BootDecision);
    }

    // When adding a MapEngineKind: create its session here. Engine A's
    // renderer and GPU context are made here, so a failure falls back.
    private async Task<MapSurfaces> CreateSessionAsync(MapEngineKind kind, ILogger mapLogger,
        MapEngineBootDecision decision)
    {
        var controlState = new MapControlState();
        IMapEngineSession session = kind switch
        {
            MapEngineKind.Leaflet => new LeafletMapEngineSession(
                await ImportAsync(LeafletMapEngineSession.ModulePath),
                mapLogger, _jsRadarHost, _radarHost),
            MapEngineKind.Gl => new GlMapEngineSession(await LoadGlAsync(mapLogger), mapLogger, _radarHost,
                _toasts.Warning, () => _ = _boot.AbandonQuietlyAsync(decision), time: _time),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        return new MapSurfaces(session, controlState, _holder.Withdraw);
    }

    // Engine A's renderer with its GPU context, within GlLoadTimeout. A
    // load that comes in late is let go, so its renderer and context do not
    // outlive a page that already fell back.
    private async Task<IGlBridge> LoadGlAsync(ILogger logger)
    {
        var load = _loadGl(logger);
        try
        {
            return await load.WaitAsync(GlLoadTimeout, _time);
        }
        catch (TimeoutException)
        {
            _ = ReleaseLateAsync(load);
            throw new TimeoutException($"Engine A did not load in {GlLoadTimeout.TotalSeconds:F0} s");
        }
    }

    private async Task ReleaseLateAsync(Task<IGlBridge> load)
    {
        try { (await load).Unmount(); }
        catch (Exception ex) { _logger.LogHandledError("[mapEngine] a late GL load failed or could not be released", ex); }
    }

    // A chart engine that fails after it was created: the boot guard's rule
    // (a saved choice reverts), a toast, and the page reloads straight into
    // Leaflet, when it says so if it wants a say. The reload's address always names Leaflet: once for an
    // override, through the rollback link for a saved choice.
    // A page that already left reloads nothing; a second failure in the
    // same app run neither.
    private void FallBackOnFailure(MapSurfaces surfaces, MapEngineBootDecision decision)
    {
        surfaces.Health.Failed += () =>
        {
            _ = _boot.RecordFailureAsync(decision);
            if (surfaces.IsDisposed || _chartFellBack) return;
            _logger.LogHandledError($"[mapEngine] {MapEngine.DisplayName(decision.Requested)} failed on the chart; falling back to Leaflet");
            if (surfaces.OnFallback is { } page) page(Reload);
            else Reload();
        };

        void Reload()
        {
            if (surfaces.IsDisposed || _chartFellBack) return;
            _chartFellBack = true;
            _toasts.Error(FellBackMessage);
            _nav.NavigateTo(MapEngine.LeafletFallbackUri(_nav.Uri, decision.FromOverride), forceLoad: true);
        }
    }

    // History: the helm hears it, and the boot guard makes the next boot of
    // a saved choice Leaflet (an override is the address's to undo).
    private void WatchHistoryFailure(IMapEngineHealth health, MapEngineBootDecision decision)
    {
        health.Failed += () =>
        {
            string name = MapEngine.DisplayName(decision.Requested);
            string what = health.HasDrawnFirstFrame ? "stopped drawing" : "failed to start";
            _toasts.Error(decision.FromOverride
                ? $"Chart engine {name} {what}"
                : $"Chart engine {name} {what}: reload to use Leaflet");
            _ = _boot.RecordFailureAsync(decision);
        };
    }

    // The override and the boot guard, for either page. The rollback is
    // persisted by the guard: drop its flag from the address (same page,
    // no reload), so Back, a reload or a bookmark of this entry is a plain
    // one-boot override and never undoes a later pick.
    private async Task<MapEngineBootDecision> BeginBootAsync()
    {
        var requested = MapEngine.FromQuery(_nav.Uri);
        var decision = await _boot.BeginAsync(requested);
        if (requested is { Rollback: true })
            _nav.NavigateTo(MapEngine.WithoutRollback(_nav.Uri), new NavigationOptions { ReplaceHistoryEntry = true });
        return decision;
    }

    /// <summary>Create the History page's map on the chosen engine
    /// (<c>?mapEngine=</c>, else the setting). Engine A's renderer and GPU
    /// context are created here, so a failure falls back to Leaflet with a
    /// toast; once it has settled the boot counter clears, and a page that
    /// leaves before it drew takes its attempt back. Leaflet import
    /// failures propagate to the page, which logs them and shows an empty
    /// map.</summary>
    /// <param name="pageLogger">The History page's logger.</param>
    public async Task<IHistoryMapJs> CreateHistoryMapAsync(ILogger pageLogger)
    {
        var decision = await BeginBootAsync();
        if (decision.Requested == MapEngineKind.Gl)
        {
            try
            {
                var bridge = await LoadGlAsync(pageLogger);
                var map = new GlHistoryMap(bridge, TileBudget.For(_clientCaps?.IsSlowClient ?? false), pageLogger,
                    () => _ = _boot.AbandonQuietlyAsync(decision), time: _time);
                map.Health.Settled += () => _ = _boot.RecordSettledAsync(decision);
                WatchHistoryFailure(map.Health, decision);
                return map;
            }
            catch (JSDisconnectedException)
            {
                await _boot.AbandonQuietlyAsync(decision);
                throw;
            }
            // No WebGL2, a module that did not load, a context the browser
            // refused: the History page still gets a map.
            catch (Exception ex)
            {
                string name = MapEngine.DisplayName(MapEngineKind.Gl);
                _logger.LogHandledError($"[mapEngine] {name} failed to start on History; using Leaflet", ex);
                _toasts.Error($"Chart engine {name} failed to start: using Leaflet");
            }
        }
        return new HistoryMapJs(await ImportAsync(HistoryMapJs.ModulePath), pageLogger);
    }

    // Engine A exists only in the browser; anywhere else (tests without a
    // loader) it fails like a missing GPU and the caller falls back.
    private async Task<IGlBridge> LoadBrowserGlAsync(ILogger logger)
    {
        if (!OperatingSystem.IsBrowser()) throw new PlatformNotSupportedException("Engine A needs a browser");
        var url = new Uri(new Uri(_nav.BaseUri), GlBridge.ModulePath).AbsoluteUri;
        return await GlBridge.LoadAsync(url, logger, MapEngine.AllowsSoftwareGl(_nav.Uri), GlLoadTimeout);
    }

    private async Task<IJSObjectReference> ImportAsync(string path)
    {
        try
        {
            return await _js.ImportModuleAsync(path);
        }
        // The calling page owns the import's failure handling (a page
        // going away ends its bootstrap quietly; a rejected import on a
        // mounted page is reported there). The rethrowing catch exists
        // for the BL0016 interop analyzer, which needs a guarded call.
        catch (JSDisconnectedException) { throw; }
    }
}
