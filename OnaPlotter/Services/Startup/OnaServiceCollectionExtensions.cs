using OnaPlotter.Components;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.Places;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Settings;
using OnaPlotter.Services.State;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Services.Startup;

public static class OnaServiceCollectionExtensions
{
    /// <summary>
    /// Registers every service of the app, and its startup
    /// (<see cref="StartupServiceCollectionExtensions.AddOnaStartup"/>). The
    /// host brings the rest: configuration, logging, the page's address and
    /// the JS runtime.
    /// </summary>
    public static IServiceCollection AddOnaServices(this IServiceCollection services) => services
        // Wall-clock provider. Every service reads "now" through this (staleness,
        // alarm snooze, AIS pruning, toast expiry, resource createdAt, ...) so
        // tests can advance time deterministically (FakeTimeProvider from
        // Microsoft.Extensions.TimeProvider.Testing) instead of sleeping.
        .AddSingleton<TimeProvider, GuardedTimeProvider>()
        .AddSettings()
        .AddServerConnection()
        .AddServerApis()
        .AddResources()
        .AddAlarms()
        .AddNavigation()
        .AddChart()
        .AddWeather()
        .AddPlaceSearch()
        .AddPageServices()
        .AddOnaStartup();

    private static IServiceCollection AddSettings(this IServiceCollection services)
    {
        services.AddSingleton<IKeyValueStore, LocalStorageKeyValueStore>();
        services.AddSingleton<IAppSettings, AppSettingsService>();
        // Narrow settings slices that components inject instead of the whole
        // IAppSettings; each forwards to the same singleton.
        services.AddSingleton<IMapDisplaySettings>(sp => sp.GetRequiredService<IAppSettings>());
        services.AddSingleton<INavPreferences>(sp => sp.GetRequiredService<IAppSettings>());
        services.AddSingleton<IChartSettings>(sp => sp.GetRequiredService<IAppSettings>());
        services.AddSingleton<IMarinePoiSettings>(sp => sp.GetRequiredService<IAppSettings>());
        services.AddSingleton<ICrowsNestSettings>(sp => sp.GetRequiredService<IAppSettings>());
        services.AddSingleton<IServerSettings>(sp => sp.GetRequiredService<IAppSettings>());
        services.AddSingleton<IVectorBaseSettings>(sp => sp.GetRequiredService<IAppSettings>());
        // The units on screen. Components take them as a cascading parameter, whose
        // source tells them only of a change.
        services.AddSingleton<IUnitPreferencesApi, UnitPreferencesApi>();
        services.AddSingleton<UnitPreferences>();
        services.AddSingleton<IUnitPreferences>(sp => sp.GetRequiredService<UnitPreferences>());
        services.AddCascadingValue(sp => CascadingUnits.Of(sp.GetRequiredService<IUnitPreferences>()));
        return services;
    }

    private static IServiceCollection AddServerConnection(this IServiceCollection services)
    {
        services.AddSingleton<ISignalKBaseUrl, SignalKBaseUrl>();
        // Token store: holds the JWT returned by /signalk/v1/auth/login plus
        // its expiry. Singleton so AuthHandler (HTTP) and SignalkClient (WS)
        // see the same value and a logout from one path drops it for both.
        services.AddSingleton<ITokenStore, TokenStore>();

        // Shared HttpClient used by every *Api. The 8-second timeout caps the
        // .NET default of 100s so a half-baked TLS handshake on flaky LTE / a
        // dropped sat link surfaces as a fast Toast.Error instead of a frozen
        // UI - Stop Nav, Drop / Raise Anchor, Activate Route, MOB position
        // write would otherwise sit on a dead socket up to 100s before the
        // helm's tap registers a failure. Per-call timeouts on hot paths
        // (NotificationsApi.CallTimeout) override this when they need a tighter
        // budget; longer flows (TrackApi history pages, GPX import) pass an
        // explicit CancellationToken with their own deadline.
        //
        // Wrapped in AuthHandler so every REST call to the SignalK server
        // automatically attaches Authorization: Bearer when a token is set; calls
        // to other hosts never carry it. The platform-default HttpClientHandler
        // routes through the browser fetch API in WASM (no separate
        // WebAssemblyHttpHandler hookup needed - the runtime substitutes it under
        // the hood when HttpClientHandler is constructed in a WASM context).
        services.AddSingleton(sp =>
        {
            var auth = new AuthHandler(sp.GetRequiredService<ITokenStore>(), sp.GetRequiredService<ISignalKBaseUrl>())
            {
                InnerHandler = new HttpClientHandler(),
            };
            return new HttpClient(auth) { Timeout = TimeSpan.FromSeconds(8) };
        });
        services.AddSingleton<IAuthApi, AuthApi>();
        services.AddSingleton<AuthSession>();

        // SignalK WebSocket delta stream. NavigationData is the own-boat
        // store the stream writes into; services that only observe the
        // connection take ISignalkClient (same instance).
        services.AddSingleton<NavigationData>();
        services.AddSingleton<TrackBuffer>();
        services.AddSingleton<AisStore>();
        services.AddSingleton<AtonStore>();
        services.AddSingleton<ServerNotificationStore>();
        // Radar status / range from the stream (radars.*.controls.*), written by
        // SignalkClient's dispatcher and read by RadarOverlayManager.
        services.AddSingleton<RadarStateStore>();
        services.AddSingleton<SignalkClient>();
        services.AddSingleton<ISignalkClient>(sp => sp.GetRequiredService<SignalkClient>());
        // Resolved once at startup so the sampler subscribes before any page renders.
        services.AddSingleton<INavigationAverages, NavigationAverages>();
        return services;
    }

    /// <summary>The SignalK REST API clients, one per concern.</summary>
    private static IServiceCollection AddServerApis(this IServiceCollection services)
    {
        services.AddSingleton<IChartApi, ChartApi>();
        services.AddSingleton<IRouteApi, RouteApi>();
        services.AddSingleton<IWaypointApi, WaypointApi>();
        services.AddSingleton<INoteApi, NoteApi>();
        services.AddSingleton<IRegionApi, RegionApi>();
        services.AddSingleton<ICourseApi, CourseApi>();
        services.AddSingleton<INotificationsApi, NotificationsApi>();
        services.AddSingleton<IAutopilotApi, AutopilotApi>();
        // Optional: signalk-anchoralarm-plugin. Endpoint 404s when the plugin
        // isn't installed; the map surfaces that as a toast rather than failing
        // the app startup.
        services.AddSingleton<IAnchorAlarmApi, AnchorAlarmApi>();
        // Optional: Signal K Collision Alerts plugin pause switch.
        services.AddSingleton<ICollisionAlertsApi, CollisionAlertsApi>();
        services.AddSingleton<IPathApi, PathApi>();
        services.AddSingleton<ITrackApi, TrackApi>();
        // Signal K Radar API 3.4.0. Optional; empty list when no provider plugin.
        services.AddSingleton<IRadarApi, RadarApi>();
        // Optional: detects sbender9/signalk-buddylist-plugin at runtime.
        services.AddSingleton<IBuddyListApi, BuddyListApi>();
        // Optional: SignalK Weather API; needs a provider plugin (open-meteo,
        // openweather, GRIB) on the server.
        services.AddSingleton<IWeatherApi, WeatherApi>();
        // Optional: signalk-tidal-currents.
        services.AddSingleton<ICurrentsApi, CurrentsApi>();
        // Optional: signalk-crows-nest.
        services.AddSingleton<ICrowsNestNotesApi, CrowsNestNotesApi>();
        return services;
    }

    private static IServiceCollection AddResources(this IServiceCollection services)
    {
        // Single source of truth for resources.{routes,waypoints,notes,regions}: WS deltas plus REST load.
        services.AddSingleton<ResourceStore>();
        services.AddSingleton<IRegionStore>(sp => sp.GetRequiredService<ResourceStore>());
        services.AddSingleton<IWaypointCache>(sp => sp.GetRequiredService<ResourceStore>());
        services.AddSingleton<RegionFlawNotices>();
        services.AddSingleton<UnusableResourceNotices>();
        // In-progress route-edit snapshots survive a page reload via
        // localStorage. The store is consulted on app start so a save that
        // failed mid-edit (no network, not logged in, accidental refresh)
        // can be recovered rather than silently lost.
        services.AddSingleton<IRouteDraftStore, RouteDraftStore>();
        return services;
    }

    private static IServiceCollection AddAlarms(this IServiceCollection services)
    {
        // AlarmManager picks the rules up via IEnumerable<IAlarmRule>. Adding a
        // new rule is a one-line registration.
        services.AddSingleton<IAlarmRule, AisSartAlarmRule>();
        services.AddSingleton<IAlarmRule, ShallowAlarmRule>();
        services.AddSingleton<IAlarmRule, AnchorTideAlarmRule>();
        services.AddSingleton<IAlarmRule, AnchorDragAlarmRule>();
        // ANCHOR NOT ARMED: the tracker stamps the drop-without-radius time (it
        // observes the client itself, so a disabled rule doesn't lose the clock).
        services.AddSingleton<AnchorIncompleteTracker>();
        services.AddSingleton<IAlarmRule, AnchorIncompleteAlarmRule>();
        // One moored-vessel classifier shared by the CPA classifier and the Harbour-mode filter.
        services.AddSingleton<IMooredVesselTracker, MooredVesselTracker>();
        // The one CPA classifier, shared by CpaAlarmRule, the chart chip and the
        // vessel list: it holds each target's band for the hysteresis, and which
        // boat overtakes the other for every COLREGS duty shown.
        services.AddSingleton<ICpaThreatEvaluator, CpaThreatEvaluator>();
        // Which targets the server's Collision Alerts plugin judges: CpaAlarmRule
        // leaves those to the plugin's alarms (CollisionAlertsAlarmRule).
        services.AddSingleton<ICollisionAlertSource, CollisionAlertSource>();
        // Pauses the plugin with Harbour mode and reports its pause to the map.
        services.AddSingleton<CollisionAlertsPauseService>();
        services.AddSingleton<IAlarmRule, CpaAlarmRule>();
        services.AddSingleton<IAlarmRule, HazardousRegionAlarmRule>();
        services.AddSingleton<IAlarmRule, WindShiftAlarmRule>();
        services.AddSingleton<IAlarmRule, WaypointApproachAlarmRule>();
        // The bridge rule takes the action monitor for helm feedback when the
        // server refuses an acknowledge / silence.
        services.AddSingleton<NotificationActionMonitor>();
        services.AddSingleton<IAlarmRule, ServerNotificationsAlarmRule>();
        services.AddSingleton<IAlarmRule, CollisionAlertsAlarmRule>();
        services.AddSingleton<DeadmanTracker>();
        services.AddSingleton<IAlarmRule, DeadmanAlarmRule>();
        services.AddSingleton<IAlarmRule, PositionLostAlarmRule>();
        services.AddSingleton<IAlarmRule, DepthLostAlarmRule>();
        // Warnings from the server's weather provider (WeatherPoller fills the store).
        services.AddSingleton<IAlarmRule, WeatherWarningAlarmRule>();
        services.AddSingleton<IAlarmManager, AlarmManager>();
        services.AddSingleton<AlarmSounder>();
        // Cross-plotter publish: the tracker lets ServerNotificationsAlarmRule skip our
        // own publications; AlarmPublisher POSTs raises / clears to the SK server.
        services.AddSingleton<PublishedAlarmTracker>();
        services.AddSingleton<IPublishedAlarmTracker>(sp => sp.GetRequiredService<PublishedAlarmTracker>());
        services.AddSingleton<AlarmPublisher>();
        // Alarm evaluation (data changes + 1 Hz timer) runs as a service,
        // independent of any mounted component. SafetyBootstrap resolves it so
        // its subscriptions exist from startup.
        services.AddSingleton<AlarmEvaluationDriver>();
        services.AddSingleton<LastAnchorNotice>();

        services.AddSingleton<IMobService, MobService>();
        // App-wide so a MOB without a raise stamp keeps its first-seen time across page switches.
        services.AddSingleton<MobRaiseTime>();
        // Survives a reload so the MOB chart marker reappears when the server's alarm carries no position.
        services.AddSingleton<ResolvedPositionStore>();
        return services;
    }

    /// <summary>The course: following it, ending it, and what the chart's
    /// buttons start.</summary>
    private static IServiceCollection AddNavigation(this IServiceCollection services)
    {
        services.AddSingleton<CourseQueue>();
        services.AddSingleton<PassedWaypointBanners>();
        services.AddSingleton<NextWaypointOffers>();
        // Resolved by SafetyBootstrap, as the alarm evaluation is.
        services.AddSingleton<AutoAdvanceService>();
        // The one owner of a Stop Navigation. Scoped is per app in WASM, so a
        // stop started on one page is still followed (and dimmed) on the chart.
        services.AddScoped(sp =>
        {
            var toasts = sp.GetRequiredService<IToastService>();
            return new StopNavigationFlow(
                sp.GetRequiredService<CourseQueue>(),
                sp.GetRequiredService<RouteRequests>(),
                sp.GetRequiredService<ISignalkClient>(),
                warning: msg => toasts.Warning(msg),
                sp.GetRequiredService<TimeProvider>());
        });
        // Ends the active route early through a temporary copy of it.
        services.AddSingleton<RouteRequests>();
        services.AddScoped<RouteEndFlow>();
        services.AddScoped<AnchorDropFlow>();
        services.AddScoped<HarborModeFlow>();
        return services;
    }

    private static IServiceCollection AddChart(this IServiceCollection services)
    {
        // Detected once per session (navigator.hardwareConcurrency + UA).
        // Sizes the chart's tile budget; no user-facing knob.
        services.AddSingleton<IClientCapabilities, ClientCapabilitiesService>();
        // Chart engine seam: the factory builds the Map page's surfaces, the
        // holder publishes them to the topbar.
        services.AddScoped<MapSessionHolder>();
        services.AddScoped<IMapSessionHolder>(sp => sp.GetRequiredService<MapSessionHolder>());
        services.AddScoped<MapEngineFactory>();
        services.AddSingleton<MapChromeState>();
        services.AddSingleton<ChartHold>();
        services.AddSingleton<PageTheme>();
        // The vector base map's tile address, read with a plain HttpClient:
        // openfreemap.org needs nothing of the Signal K one.
        services.AddSingleton(sp => new OpenFreeMapSource(
            new HttpClient { Timeout = TimeSpan.FromSeconds(8) },
            sp.GetRequiredService<IVectorBaseSettings>(),
            sp.GetRequiredService<ISignalkClient>(),
            sp.GetRequiredService<ILogger<OpenFreeMapSource>>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<VectorBaseMap>();
        // Likewise rainviewer.com.
        services.AddSingleton(sp => new RainRadarSource(
            new HttpClient { Timeout = TimeSpan.FromSeconds(8) },
            sp.GetRequiredService<ILogger<RainRadarSource>>()));
        services.AddSingleton<ServerTrackStore>();
        services.AddSingleton<BuddyFlow>();
        services.AddSingleton<CrowsNestPresence>();
        // The manager drives one host for the app's life; each Map page's engine
        // attaches its radar layer to it.
        services.AddSingleton<RadarOverlayHost>();
        services.AddSingleton<IRadarOverlayHost>(sp => sp.GetRequiredService<RadarOverlayHost>());
        services.AddSingleton<RadarOverlayManager>();
        // MarinePoiController is built by Map.razor once the chart engine has opened.
        // Overpass has a client of its own: a busy area takes it longer than the
        // shared client waits, and the service limits its calls itself.
        services.AddSingleton<IMarinePoiService>(sp => new OverpassPoiService(
            new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            sp.GetRequiredService<ILogger<OverpassPoiService>>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<MarinePoiCache>();
        return services;
    }

    private static IServiceCollection AddWeather(this IServiceCollection services)
    {
        // Weather state and the shared ~5 km forecast cache; WeatherPoller
        // (started in AddOnaStartup) fills the store.
        services.AddSingleton<PointForecastCache>();
        services.AddSingleton<PointForecastSource>();
        services.AddSingleton<TidalCurrentSource>();
        services.AddSingleton<WeatherForecastStore>();
        // ETAs use the 30 s SOG mean. INavigationAverages is resolved on the
        // first re-plan, after SafetyBootstrap has built it, not with the poller.
        services.AddSingleton(sp =>
        {
            var service = new RouteForecastService(
                sp.GetRequiredService<IRouteApi>(),
                sp.GetRequiredService<PointForecastSource>(),
                sp.GetRequiredService<ISignalkClient>(),
                sp.GetRequiredService<IUnitPreferences>(),
                () => sp.GetRequiredService<INavigationAverages>().SogMean30Sec
                      ?? sp.GetRequiredService<NavigationData>().SpeedOverGround,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<RouteForecastService>>());
            // An in-place edit of the active route (here or on another plotter)
            // refetches its waypoints.
            sp.GetRequiredService<ResourceStore>().OnRouteChanged += service.RouteChanged;
            return service;
        });
        return services;
    }

    /// <summary>Merged(own places, Caching(Fallback(Photon, Nominatim))).
    /// Photon ranks by proximity to the helm's fix, and the cache holds an
    /// answer only near where it was asked for.</summary>
    private static IServiceCollection AddPlaceSearch(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PhotonPlaceSearchService(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ILogger<PhotonPlaceSearchService>>(),
            SelfPosition(sp)));
        services.AddSingleton<NominatimPlaceSearchService>();
        services.AddSingleton<PlaceSearchCache>();
        services.AddSingleton<OwnPlacesSearch>();
        services.AddSingleton(sp =>
        {
            var fallback = new FallbackPlaceSearchService(
                primary: sp.GetRequiredService<PhotonPlaceSearchService>(),
                secondary: sp.GetRequiredService<NominatimPlaceSearchService>());
            var caching = new CachingPlaceSearchService(
                fallback,
                sp.GetRequiredService<PlaceSearchCache>(),
                SelfPosition(sp));
            return new MergedPlaceSearchService(
                sp.GetRequiredService<OwnPlacesSearch>(),
                caching);
        });
        return services;
    }

    /// <summary>Where the boat is; null before the stream has given a
    /// position.</summary>
    private static Func<(double Lat, double Lon)?> SelfPosition(IServiceProvider sp)
    {
        var nav = sp.GetRequiredService<NavigationData>();
        return () => nav.Latitude is double lat && nav.Longitude is double lon ? (lat, lon) : null;
    }

    private static IServiceCollection AddPageServices(this IServiceCollection services)
    {
        services.AddSingleton<ITabHolds, TabHolds>();
        // Whether the tab is hidden. The chart engine takes its own the same way.
        services.AddSingleton<IPageVisibility>(
            sp => BrowserPage.Visibility(sp.GetRequiredService<ILogger<IPageVisibility>>()));
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<ConfirmationService>();
        services.AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<ConfirmationService>());
        services.AddSingleton<IPendingQuestion>(sp => sp.GetRequiredService<ConfirmationService>());
        services.AddSingleton<ShareService>();
        services.AddSingleton<FileDownload>();
        services.AddSingleton<ClipboardReader>();
        services.AddSingleton<IPolarService, PolarService>();
        services.AddSingleton<UpdateChecker>();
        services.AddSingleton<AppUpdateService>();
        // Entry point for explicitly relaying a caught exception to the SignalK plugin's /log
        // (the global handler is installed by wwwroot/js/errorRelayBoot.js).
        services.AddSingleton<ClientErrorRelay>();
        // Page-state caches so History / Stats keep their range and data across navigation.
        services.AddSingleton<StatsPageState>();
        services.AddSingleton<HistoryPageState>();
        // One for each visit of the History page.
        services.AddTransient<TripActions>();
        return services;
    }
}
