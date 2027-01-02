using OnaPlotter.Components.Map;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's start, from the first render until the restored chart is up
/// (<see cref="StartAsync"/>). <c>DisposeAsync</c> undoes it, and can run at any
/// of its waits: a step that waited ends the start on a page that has left,
/// which has unsubscribed already and would never do so again.
/// </summary>
public partial class Map
{
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // MainLayout chrome (the alarm banner) makes room for the bottom edit
        // panels (route, region, anchor), the chart's dialogs, whose buttons are
        // at their foot, and the anchor alarm card.
        MapChrome.Set(ShapeEditing || AnchorPanelOpen || _pinDraft is not null || _regionDraft is not null,
            AnchorDragging);
        // An edit ends with a render: a reinit it held runs now.
        PollDeferredReinit();
        if (!firstRender) return;

        // Left during its start, with a call in flight that nobody waits for any
        // more. While the page is mounted a failure is a real bug and surfaces.
        try { await StartAsync(); }
        catch (Exception) when (_disposing) { }
    }

    /// <summary>The steps of the start. Their order is behaviour: each builds
    /// on the ones before it, and the reason stands at the step.</summary>
    private async Task StartAsync()
    {
        if (await LoadChartAsync() is not { } map) return;
        // From here to the mounted chart nothing waits, so that nobody sees a
        // chart that is half there.
        var live = _live = CreateLiveChart(map);
        FollowChart(live);
        StartRadar();
        MountChart(live);
        SubscribeResources();
        await DrawResourcesAsync();
        if (!await PaintAsync()) return;

        // Neither holds up the rest of the start: the charts have an endpoint
        // of their own, and the radars' list waits on every radar's /state
        // (capped at 3 s).
        var firstCharts = DrawFirstChartsAsync();
        _ = RefreshRadarsAsync();
        StateHasChanged();
        if (!await PaintAsync()) return;

        ApplySavedSettings(live);
        SubscribeLiveData();
        if (!await PaintAsync()) return;

        // The step of the AIS tick, so that the helm is told once of marks that
        // fail in both.
        _dataTick.Run("AtoNs", live, static live => live.Atons.Push());
        // Not awaited: it may read the stored POIs.
        _ = AttemptAsync("Show the marine POIs", live.MarinePoi.OnSettingsChangedAsync);
        await FinishStartAsync(firstCharts);
    }

    /// <summary>Lets the browser paint what the start did so far. The steps
    /// would otherwise stack up behind one timer and hold the main thread for
    /// seconds on a slow client.</summary>
    /// <returns>Whether the start goes on: false once the page left.</returns>
    private async Task<bool> PaintAsync()
    {
        await Task.Yield();
        return !_disposing;
    }

    /// <summary>Loads the chart engine.</summary>
    /// <returns>The engine; null when the page left meanwhile.</returns>
    private async Task<MapSession?> LoadChartAsync()
    {
        // Not awaited: the chart does not wait for the HUD's measuring,
        // which reports its own failures.
        _ = _hudLayout.AttachAsync(MapElementId);
        // The engine's tile and frame choices come from the source the page's
        // own perf gates use.
        await ClientCaps.InitializeAsync();
        var map = await MapEngines.CreateAsync(Logger);
        // This map must not reach the topbar, the radar host or the
        // controllers of the next page; what loaded is released.
        if (!_disposing) return map;
        map.Dispose();
        return null;
    }

    /// <summary>Takes over the radar overlays, whose manager lives as long as
    /// the app.</summary>
    private void StartRadar()
    {
        // The last page's engine is gone, but the manager still claims its
        // overlays are running. Told to forget what it sent, its next pass
        // starts them on this engine, whose session attaches its radar once the
        // map is up.
        RadarOverlay.OnEngineReplaced();
        // Its overlay-start failures and warnings are toasted. The singleton
        // keeps these two: they hold the toasts, not the page.
        RadarOverlay.OnError = Toasts.Error;
        RadarOverlay.OnWarning = Toasts.Warning;
        RadarOverlay.OnChanged += Refresh;
        // Live radar state (stream + REST fallback poll) for as long as the
        // page is mounted; DisposeAsync cancels it.
        RadarOverlay.Start(_radarCts.Token);
    }

    /// <summary>Makes what draws on the chart.</summary>
    private LiveChart CreateLiveChart(MapSession map)
    {
        // The helm's last picked window, resolution and clip-to-bounds carry
        // across reloads.
        var serverTrack = new ServerTrackController(
            map, TrackApi, ServerTracks, Time, AisStore.AgeOf, Toasts,
            initialDuration: Settings.ServerTrackDuration,
            initialResolution: Settings.ServerTrackResolution,
            initialWithinBounds: Settings.ServerTrackWithinBounds);
        var pois = new PoiChart(map, PoiLogger);
        var crowsNest = new CrowsNestController(CrowsNestNotesApi, CrowsNestPresence, pois, Settings, SignalkClient, Time, CrowsNestLogger);
        // The panel shows it.
        crowsNest.StatusChanged += () =>
        {
            if (chartPanelOpen) _ = InvokeAsync(StateHasChanged);
        };
        return new LiveChart(map)
        {
            EngineRestart = new MapEngineRestart(
                new PageEdits(this, anchorMove: true), map.Reinit, () => SignalkClient.IsConnected, Time),
            Anchor = new ServerAnchorController(map),
            StopDim = new CourseStopDim(StopFlow, map),
            SavedRoutes = new SavedRoutesController(
                map,
                Settings,
                isDrawnAsActive: id => _live!.ActiveRoute.SuppressesSavedRoute(id),
                onUnreadable: route => Toasts.Warning(
                    $"Route '{RouteLabel(route)}' is not on the chart: its points cannot be read.")),
            ActiveRoute = new ActiveRouteController(
                map,
                RouteApi,
                isCourseStopping: () => CourseStopping,
                // The page has the routes, so the controller calls back through here.
                onRestoreSavedRoute: id =>
                {
                    if (_routes.Find(id) is { } former) _live!.SavedRoutes.Draw(former);
                },
                onRouteMissing: () => Toasts.Warning(
                    "The active route cannot be read from the server, so it is not drawn. The course to the next waypoint goes on."),
                time: Time,
                logger: ActiveRouteLogger),
            Ais = new AisLayerController(
                map, AisStore, MooredVessels, Threats, Settings, UnitPreferences, Time, AisLayerLogger),
            Atons = new AtonLayerController(map, Atons),
            MarinePoi = new MarinePoiController(
                MarinePois, MarinePoiCache, pois, map, Settings, MarinePoiLogger, Time),
            CrowsNest = crowsNest,
            RainRadar = new RainRadarController(map, Settings, RainRadar, Toasts, Time, Logger),
            Forecasts = new ForecastOverlays(
                map, PointForecasts, WeatherStore, TidalCurrents, PageVisibility, Time, ForecastLogger),
            Display = new MapDisplaySettingsController(Settings, UnitPreferences, map, ReportFailure),
            ServerTrack = serverTrack,
            ShipTrack = new ShipTrack(serverTrack, map, TrackBuffer, _frameBuilder, Time, AisStore.AgeOf),
            Charts = new ChartLayerController(
                map, Settings, Settings, ChartLayerLogger,
                toastError: (charts, msg) => Toasts.Error($"Chart {charts}: {msg}"),
                toastInfo: (charts, msg) => Toasts.Info($"Chart {charts}: {msg}"),
                vectorBaseWanted: VectorBase.SetWanted)
            {
                // The markup reads availableCharts, so it takes the new order.
                OnChartOrderChanged = ReSortAvailableCharts,
            },
            Resources = new MapResourceController(map, MobRaiseTime, ReportFailure),
        };
    }

    /// <summary>Takes up what the new chart tells, and gives it to those
    /// beside the page that draw on it.</summary>
    private void FollowChart(LiveChart live)
    {
        PageTheme.Applied += RefreshMapPalette;
        _mapReady.Attach(live.Map.Health, () => _ = InvokeAsync(StateHasChanged));
        MapEngines.Publish(live.Map);
        _anchor.Attach(live.Map, live.Anchor);
        // One that is out already, from another page, dims with the first
        // data tick: the chart takes nothing before MountChart.
        StopFlow.Changed += HandleStopChanged;
        live.RainRadar.StatusChanged += Refresh;
        AttachForecasts(live.Forecasts);
    }

    /// <summary>Mounts the map: the call that makes every other one work.</summary>
    private void MountChart(LiveChart live)
    {
        // Without a saved view or a position the chart opens on the world
        // and goes to the boat at its first fix (HandleDataChanged).
        var opening = OpeningView.For(Settings, Data.Latitude, Data.Longitude);
        _awaitsFirstFix = opening == OpeningView.World;

        var map = live.Map;
        map.Start(new MapInitRequest(
            MapElementId, opening.Lat, opening.Lon, opening.Zoom,
            ClientCaps.IsSlowClient, ChartUpscale.MapMaxZoom,
            Callbacks: this, Edits: new PageEdits(this, anchorMove: false), Popups: _popups));
        // Only now are the layers the chart's own. They go with it.
        map.Layers.Charts.DepthShadesChanged += Refresh;
        map.Layers.RainRadar.DrawnChanged += live.RainRadar.UpdateStatus;
        // Before the first frame, so the chart never shows in the page's
        // colours first.
        Attempt("Set the chart's theme", () => map.Layers.Style.SetChartTheme(Settings.ChartTheme));
        // Context loss and restore, tile stalls: Map.EngineHealth.razor.cs.
        AttachEngineHealth(map.Health);

        // Tell the chart where the SignalK server lives so its origin-bound
        // URLs (flag images) target the configured server rather than the
        // page origin. With the default same-origin setup this pushes "" and
        // existing relative URLs keep working.
        Attempt("Set the server's address for the flags", () => map.Layers.Ais.SetSignalKBaseUrl(SkBaseUrl.BaseUrl));

        // The ship track as the helm left it (default on). Not awaited:
        // the rest of the page's start (charts, routes) doesn't wait for
        // a slow history endpoint.
        if (Settings.ServerTrackVisible) _ = live.ShipTrack.StartAsync();
    }

    /// <summary>Follows the resources, before <see cref="DrawResourcesAsync"/>
    /// reads the store: a change in between would be lost. The mirrors fold a
    /// Replace that fires 50+ events into one batch, and hold it until the
    /// snapshot is drawn (<see cref="_resourceBootstrapDone"/>).</summary>
    private void SubscribeResources()
    {
        ResourceStore.OnRouteChanged += _routes.Changed;
        ResourceStore.OnRouteRemoved += _routes.Removed;
        ResourceStore.OnWaypointChanged += _waypoints.Changed;
        // A MOB's server raise stamp landing after its pin was drawn
        // redraws the pin the same way.
        MobRaiseTime.RaiseTimeChanged += _waypoints.Changed;
        ResourceStore.OnWaypointRemoved += _waypoints.Removed;
        ResourceStore.OnNoteChanged += _notes.Changed;
        ResourceStore.OnNoteRemoved += _notes.Removed;
        ResourceStore.OnRegionChanged += _regions.Changed;
        ResourceStore.OnRegionRemoved += _regions.Removed;
    }

    /// <summary>Draws the resources the store has, which reads them at the app's
    /// start and keeps them fresh, so that opening the page asks the server
    /// for none. What the store has not read yet comes through the mirrors a
    /// moment later.</summary>
    private async Task DrawResourcesAsync()
    {
        // try/finally: a throw before or during the draw must not park
        // the mirrors for the rest of the page's life (an unhandled
        // render exception does not unmount the page). After a teardown
        // they apply nothing: DisposeAsync stopped them.
        try
        {
            // The saved choice of routes first: one that comes later is
            // drawn as it comes, and a save meanwhile keeps the rest.
            // Settings init is idempotent (SettingsBootstrap runs it at the
            // app's start), so this call is essentially free.
            await Settings.InitializeAsync();
            _live!.SavedRoutes.Restore();
            _routes.Load(ResourceStore.Routes);
            _waypoints.Load(ResourceStore.Waypoints);
            _notes.Load(ResourceStore.Notes);
            _regions.Load(ResourceStore.Regions);

            UpdateLayerLists();
            StateHasChanged();
            if (await PaintAsync()) _live!.Resources.DrawAll(_waypoints.Items, _notes.Items, _regions.Items);
        }
        finally
        {
            _resourceBootstrapDone.TrySetResult();
        }
    }

    /// <summary>Puts what the helm had on at the last visit on the chart, and
    /// from then on every change of a setting.</summary>
    private void ApplySavedSettings(LiveChart live)
    {
        foreach (var routeId in EnabledRoutes)
            if (_routes.Find(routeId) is { } route) Attempt($"Show route {routeId}", () => live.SavedRoutes.Draw(route));

        follow = Settings.FollowBoat;
        nightMode = Settings.NightMode;
        mapOrientation = ChartOrientation.Parse(Settings.MapOrientation);

        // The engine opens in day colours, so only a helm in night mode
        // needs the push.
        if (nightMode) Attempt("Show night mode", () => Layers.Style.SetNightMode(true));
        // The rest are pushed whatever the value, so the page does not
        // depend on the engine's own defaults.
        PushHudBoxes();
        HoldChart();
        Attempt("Follow the boat", () => Layers.View.SetFollow(follow));
        Attempt("Turn the chart", () => Layers.View.SetMapOrientation(mapOrientation));
        Attempt("Show the ship lines", () => Layers.OwnShip.SetShipLinesVisible(Settings.ShipLinesVisible));
        ShowForecasts();
        Attempt("Show Harbour mode", () => Layers.Ais.SetHarborMode(Settings.HarborMode));
        Settings.OnSettingsChanged += HandleSettingsChanged;
        // A type ticked before this was told to nobody.
        Attempt("Show the Crow's Nest points", live.CrowsNest.OnSettingsChanged);
        // Every other setting the chart shows. Before the first push of the
        // AtoNs, so that hidden ones never flash.
        live.Display.PushAll();
    }

    /// <summary>Follows what changes while the page is open.</summary>
    private void SubscribeLiveData()
    {
        // The vessels and the AtoNs, at an interval from now on.
        _aisTimer = new AisPushTimer(Time, PageVisibility, HandleAisTick);
        SignalkClient.OnDataChanged += HandleDataChangedThrottled;
        SignalkClient.OnConnectionChanged += HandleConnectionChanged;
        // It may have changed while the page started.
        SyncForecastLink();
        AnchorDrop.Changed += HandleAnchorDropChanged;
        CollisionPause.Changed += Refresh;
        RouteForecasts.Changed += HandleRouteForecastChanged;
        PushRouteForecast();

        // The course's REST seed can raise OnDataChanged before the
        // subscription above, and on a moored boat no delta follows: one pass
        // here, through the throttle, draws the active route.
        _dataThrottle.Request();
    }

    /// <summary>What needs the restored chart: the keys, the tip, what the link
    /// points at, and the draft of an edit that was not saved.</summary>
    private async Task FinishStartAsync(Task firstCharts)
    {
        await AttemptAsync("Set up the keyboard shortcuts", () => Layers.View.EnableKeyboardShortcutsAsync(MapKeyboardShortcuts.Keys));
        if (_disposing) return;
        await _firstRun.ShowTipAsync();
        if (_disposing) return;
        await AttemptAsync("Show what the link points at", ApplyMapDeepLinkAsync);
        if (_disposing) return;
        // After the link, whose target wins, and after the welcome card, which a
        // first-time helm is to see before a question.
        await AttemptAsync("Restore the route draft", MaybeShowRouteDraftRestoreAsync);
        await firstCharts;
        if (_disposing) return;
        // The restored state is on the map: with the first frame, the
        // UI tests' data-map-ready.
        _mapReady.MarkPageReady();
    }
}
