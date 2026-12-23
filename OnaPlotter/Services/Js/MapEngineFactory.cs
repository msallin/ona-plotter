using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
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
/// come back) is recorded by the boot guard's rule. The page then reloads
/// straight into Leaflet (<see cref="MapEngine.LeafletFallbackUri"/>), at once
/// or when it is ready for it (<see cref="MapSurfaces.OnFallback"/>, on History
/// the handler passed in), and only once the server answers where nothing
/// else could serve it. The start after the reload says why.</para>
/// </summary>
public sealed class MapEngineFactory
{
    /// <summary>Longest wait for Engine A's module and GPU context; a load
    /// that takes longer falls back to Leaflet.</summary>
    public static readonly TimeSpan GlLoadTimeout = TimeSpan.FromSeconds(12);

    /// <summary>The toast of the start after a failed engine's reload; it
    /// stays until the helm dismisses it.</summary>
    public const string FellBackMessage = "Chart engine failed; switched to the standard engine";

    /// <summary>Shown while the reload waits for the server.</summary>
    public const string ServerSilentMessage =
        "Chart engine failed: the chart has STOPPED. The server does not answer; the standard engine starts once it does";

    /// <summary>How long after an unanswered request the server is asked
    /// again.</summary>
    public static readonly TimeSpan ServerRetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>So long an answer of the server lets the page reload without
    /// another request.</summary>
    public static readonly TimeSpan ServerAnswerHolds = TimeSpan.FromSeconds(2);

    /// <summary>The function of index.html that tells whether a reload would
    /// fail now.</summary>
    public const string ReloadProbe = "onaReloadWouldFail";

    private const string ReloadFailed = "[mapEngine] the reload into Leaflet failed";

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
    // A page reloaded into Leaflet already this app run: never twice.
    private bool _fellBack;

    /// <param name="clientCaps">Sizes Engine A's texture budget; absent
    /// reads as a fast client.</param>
    /// <param name="loadGl">Loads Engine A's renderer with its GPU context
    /// (tests pass a fake); defaults to the browser's.</param>
    /// <param name="time">The clock of <see cref="GlLoadTimeout"/> and of the
    /// boot guard; the system's when null.</param>
    /// <param name="visibility">Whether the page is hidden, for the boot
    /// guard; the browser's when null.</param>
    public MapEngineFactory(IJSRuntime js, IMapEngineSettings settings, IToastService toasts,
        ILogger<MapEngineFactory> logger, NavigationManager nav, JsRadarOverlayHost jsRadarHost,
        SwitchableRadarOverlayHost radarHost, MapSurfacesHolder holder,
        IClientCapabilities? clientCaps = null, Func<ILogger, Task<IGlBridge>>? loadGl = null,
        TimeProvider? time = null, IPageVisibility? visibility = null)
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
        _boot = new MapEngineBootGuard(settings, toasts, logger, visibility ?? BrowserPage.Visibility(logger), _time);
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
                decision.Attempt?.Loaded();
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
                _boot.KeepAttempt(decision);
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
            FallBackOnFailure(created.Health, decision, () => created.IsDisposed, () => created.OnFallback);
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

    // An engine that fails after it was created: the boot guard's rule (a
    // saved choice reverts), and the page reloads straight into Leaflet, when
    // it says so if it wants a say. The address always names Leaflet: once
    // for an override, through the rollback for a saved choice; the start
    // after it tells the helm. A page that already left reloads nothing; a
    // second failure in the same app run neither.
    private void FallBackOnFailure(IMapEngineHealth health, MapEngineBootDecision decision, Func<bool> hasLeft,
        Func<Action<Action>?> pageSay)
    {
        bool isAsking = false;
        long? answeredAt = null;
        health.Failed += () =>
        {
            _ = _boot.RecordFailureAsync(decision);
            if (hasLeft() || _fellBack) return;
            _logger.LogHandledError($"[mapEngine] {MapEngine.DisplayName(decision.Requested)} failed; reloading into Leaflet");
            Offer();
        };

        void Offer()
        {
            if (pageSay() is { } page) page(Reload);
            else Reload();
        }

        void Reload()
        {
            if (hasLeft() || _fellBack || isAsking) return;
            if (answeredAt is { } at && _time.GetElapsedTime(at) <= ServerAnswerHolds)
            {
                _fellBack = true;
                try
                {
                    _nav.NavigateTo(MapEngine.LeafletFallbackUri(_nav.Uri, decision.FromOverride), forceLoad: true);
                }
                catch (Exception ex)
                {
                    // The next failure may try again.
                    _fellBack = false;
                    _logger.LogHandledError(ReloadFailed, ex);
                }
                return;
            }
            isAsking = true;
            _ = AskServerAsync();
        }

        // Then the page is asked anew: the helm may have opened something
        // meanwhile.
        async Task AskServerAsync()
        {
            try
            {
                if (await WouldReloadFailAsync()) await WaitForServerAsync(hasLeft);
                answeredAt = _time.GetTimestamp();
                isAsking = false;
                if (!hasLeft()) Offer();
            }
            catch (Exception ex)
            {
                isAsking = false;
                _logger.LogHandledError(ReloadFailed, ex);
            }
        }
    }

    // The server is silent: the helm is told, and it is asked again until it
    // answers or the page is left.
    private async Task WaitForServerAsync(Func<bool> hasLeft)
    {
        var toast = _toasts.Pinned(ServerSilentMessage, ToastLevel.Error);
        try
        {
            do await Task.Delay(ServerRetryInterval, _time);
            while (!hasLeft() && await WouldReloadFailAsync());
        }
        finally { _toasts.Dismiss(toast); }
    }

    // Whether a reload would end on the browser's error page, which has no
    // way back once the server is up again: nothing but the server serves
    // this page, and it does not answer (index.html).
    private async Task<bool> WouldReloadFailAsync()
    {
        try { return await _js.InvokeAsync<bool>(ReloadProbe); }
        catch (JSDisconnectedException) { return false; }
        // A cached index.html without the probe: reload as without one.
        catch (JSException ex)
        {
            _logger.LogHandledError("[mapEngine] asking for the server failed", ex);
            return false;
        }
    }

    // The override and the boot guard, for either page. The guard persists a
    // rollback, and a failure before the reload is told here: drop their
    // flags from the address (same page, no reload), so Back, a reload or a
    // bookmark of this entry is a plain one-boot override, never undoes a
    // later pick and tells of no old failure.
    private async Task<MapEngineBootDecision> BeginBootAsync()
    {
        var requested = MapEngine.FromQuery(_nav.Uri);
        var decision = await _boot.BeginAsync(requested);
        if (requested is { AfterFailure: true }) _toasts.Pinned(FellBackMessage, ToastLevel.Warning);
        if (requested is { Rollback: true } or { AfterFailure: true })
            _nav.NavigateTo(MapEngine.WithoutOneStartFlags(_nav.Uri), new NavigationOptions { ReplaceHistoryEntry = true });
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
    /// <param name="onFallback">Gets the reload into Leaflet when the engine
    /// failed, to make now or later (<see cref="MapSurfaces.OnFallback"/>).</param>
    public async Task<IHistoryMapJs> CreateHistoryMapAsync(ILogger pageLogger, Action<Action> onFallback)
    {
        var decision = await BeginBootAsync();
        if (decision.Requested == MapEngineKind.Gl)
        {
            try
            {
                var bridge = await LoadGlAsync(pageLogger);
                decision.Attempt?.Loaded();
                var map = new GlHistoryMap(bridge, TileBudget.For(_clientCaps?.IsSlowClient ?? false), pageLogger,
                    () => _ = _boot.AbandonQuietlyAsync(decision), time: _time);
                map.Health.Settled += () => _ = _boot.RecordSettledAsync(decision);
                FallBackOnFailure(map.Health, decision, () => map.IsDisposed, () => onFallback);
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
                _boot.KeepAttempt(decision);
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
