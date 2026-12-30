using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using OnaPlotter.Components;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.Places;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Settings;
using OnaPlotter.Services.Startup;
using OnaPlotter.Services.State;
using OnaPlotter.Services.Weather;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Token store: holds the JWT returned by /signalk/v1/auth/login plus
// its expiry. Singleton so AuthHandler (HTTP) and SignalkClient (WS)
// see the same value and a logout from one path drops it for both.
// Registered BEFORE HttpClient because the AuthHandler factory pulls
// it out of the service provider.
builder.Services.AddSingleton<ITokenStore, TokenStore>();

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
builder.Services.AddSingleton(sp =>
{
    var auth = new AuthHandler(sp.GetRequiredService<ITokenStore>(), sp.GetRequiredService<ISignalKBaseUrl>())
    {
        InnerHandler = new HttpClientHandler(),
    };
    return new HttpClient(auth) { Timeout = TimeSpan.FromSeconds(8) };
});

// Storage + settings.
builder.Services.AddSingleton<IKeyValueStore, LocalStorageKeyValueStore>();
builder.Services.AddSingleton<IAppSettings, AppSettingsService>();
// Narrow settings slices that components inject instead of the whole
// IAppSettings; each forwards to the same singleton.
builder.Services.AddSingleton<IMapDisplaySettings>(
    sp => sp.GetRequiredService<IAppSettings>());
builder.Services.AddSingleton<INavPreferences>(
    sp => sp.GetRequiredService<IAppSettings>());
builder.Services.AddSingleton<IChartSettings>(
    sp => sp.GetRequiredService<IAppSettings>());
builder.Services.AddSingleton<IMarinePoiSettings>(
    sp => sp.GetRequiredService<IAppSettings>());
builder.Services.AddSingleton<IServerSettings>(
    sp => sp.GetRequiredService<IAppSettings>());
builder.Services.AddSingleton<IVectorBaseSettings>(
    sp => sp.GetRequiredService<IAppSettings>());
// In-progress route-edit snapshots survive a page reload via
// localStorage. The store is consulted on app start so a save that
// failed mid-edit (no network, not logged in, accidental refresh)
// can be recovered rather than silently lost.
builder.Services.AddSingleton<ITabHolds, TabHolds>();
builder.Services.AddSingleton<IRouteDraftStore, RouteDraftStore>();
// Detected once per session (navigator.hardwareConcurrency + UA).
// Sizes the chart's tile budget; no user-facing knob.
builder.Services.AddSingleton<IClientCapabilities, ClientCapabilitiesService>();

// Domain state.
builder.Services.AddSingleton<TrackBuffer>();
builder.Services.AddSingleton<AisStore>();

// UI services.
builder.Services.AddSingleton<IToastService, ToastService>();
builder.Services.AddSingleton<ShareService>();
builder.Services.AddSingleton<FileDownload>();
// One for each visit of the History page.
builder.Services.AddTransient<TripActions>();
builder.Services.AddSingleton<OnaPlotter.Services.Js.ClipboardReader>();
builder.Services.AddSingleton<ConfirmationService>();
builder.Services.AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<ConfirmationService>());
builder.Services.AddSingleton<IPendingQuestion>(sp => sp.GetRequiredService<ConfirmationService>());
builder.Services.AddSingleton<IPolarService, PolarService>();
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddSingleton<AppUpdateService>();
// Whether the tab is hidden. The chart engine takes its own the same way.
builder.Services.AddSingleton<IPageVisibility>(
    sp => BrowserPage.Visibility(sp.GetRequiredService<ILogger<IPageVisibility>>())!);
// Page-state caches so History / Stats keep their range and data across navigation.
builder.Services.AddSingleton<StatsPageState>();
builder.Services.AddSingleton<HistoryPageState>();
builder.Services.AddSingleton<MapChromeState>();
builder.Services.AddSingleton<ChartHold>();
builder.Services.AddSingleton<ServerNotificationStore>();
builder.Services.AddSingleton<AtonStore>();
// Alarm rules are DI-registered; AlarmManager picks them up via
// IEnumerable<IAlarmRule>. Adding a new rule is a one-line registration.
builder.Services.AddSingleton<IAlarmRule, AisSartAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, ShallowAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, AnchorTideAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, AnchorDragAlarmRule>();
// ANCHOR NOT ARMED: the tracker stamps the drop-without-radius time (it
// observes the client itself, so a disabled rule doesn't lose the clock).
builder.Services.AddSingleton<AnchorIncompleteTracker>();
builder.Services.AddSingleton<IAlarmRule, AnchorIncompleteAlarmRule>();
// One moored-vessel classifier shared by the CPA classifier and the Harbor-mode filter.
builder.Services.AddSingleton<IMooredVesselTracker, MooredVesselTracker>();
// The one CPA classifier, shared by CpaAlarmRule, the chart chip and the
// vessel list: it holds each target's band for the hysteresis, and which
// boat overtakes the other for every COLREGS duty shown.
builder.Services.AddSingleton<ICpaThreatEvaluator, CpaThreatEvaluator>();
// Which targets the server's Collision Alerts plugin judges: CpaAlarmRule
// leaves those to the plugin's alarms (CollisionAlertsAlarmRule).
builder.Services.AddSingleton<ICollisionAlertSource, CollisionAlertSource>();
// Pauses the plugin with Harbor mode and reports its pause to the map.
builder.Services.AddSingleton<CollisionAlertsPauseService>();
builder.Services.AddSingleton<IAlarmRule, CpaAlarmRule>();
builder.Services.AddSingleton<IRegionStore>(
    sp => sp.GetRequiredService<ResourceStore>());
builder.Services.AddSingleton<RegionFlawNotices>();
builder.Services.AddSingleton<UnusableResourceNotices>();
builder.Services.AddSingleton<LastAnchorNotice>();
builder.Services.AddSingleton<IAlarmRule, HazardousRegionAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, WindShiftAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, WaypointApproachAlarmRule>();
// The bridge rule takes the action monitor for helm feedback when the
// server refuses an acknowledge / silence.
builder.Services.AddSingleton<NotificationActionMonitor>();
builder.Services.AddSingleton<IAlarmRule, ServerNotificationsAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, CollisionAlertsAlarmRule>();
builder.Services.AddSingleton<DeadmanTracker>();
builder.Services.AddSingleton<IAlarmRule, DeadmanAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, PositionLostAlarmRule>();
builder.Services.AddSingleton<IAlarmRule, DepthLostAlarmRule>();
// Warnings from the server's weather provider (WeatherPoller fills the store).
builder.Services.AddSingleton<IAlarmRule, WeatherWarningAlarmRule>();
builder.Services.AddSingleton<IAlarmManager, AlarmManager>();
builder.Services.AddSingleton<AlarmSounder>();
// Cross-plotter publish: the tracker lets ServerNotificationsAlarmRule skip our
// own publications; AlarmPublisher POSTs raises / clears to the SK server.
builder.Services.AddSingleton<PublishedAlarmTracker>();
builder.Services.AddSingleton<IPublishedAlarmTracker>(
    sp => sp.GetRequiredService<PublishedAlarmTracker>());
builder.Services.AddSingleton<AlarmPublisher>();
// Alarm evaluation (data changes + 1 Hz timer) and waypoint auto-advance
// run as services, independent of any mounted component. SafetyBootstrap
// resolves them so their subscriptions exist from startup.
builder.Services.AddSingleton<AlarmEvaluationDriver>();
builder.Services.AddSingleton<PassedWaypointBanners>();
builder.Services.AddSingleton<NextWaypointOffers>();
builder.Services.AddSingleton<AutoAdvanceService>();

// SignalK REST API clients (one per concern).
builder.Services.AddSingleton<ISignalKBaseUrl, SignalKBaseUrl>();
builder.Services.AddSingleton<IChartApi, ChartApi>();
// The vector base map's tile address, read with a plain HttpClient:
// openfreemap.org needs nothing of the Signal K one.
builder.Services.AddSingleton(sp => new OnaPlotter.Services.Map.OpenFreeMapSource(
    new HttpClient { Timeout = TimeSpan.FromSeconds(8) },
    sp.GetRequiredService<IVectorBaseSettings>(),
    sp.GetRequiredService<ISignalkClient>(),
    sp.GetRequiredService<ILogger<OnaPlotter.Services.Map.OpenFreeMapSource>>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<OnaPlotter.Services.Map.VectorBaseMap>();
// Likewise rainviewer.com.
builder.Services.AddSingleton(sp => new OnaPlotter.Services.Map.RainRadarSource(
    new HttpClient { Timeout = TimeSpan.FromSeconds(8) },
    sp.GetRequiredService<ILogger<OnaPlotter.Services.Map.RainRadarSource>>()));
builder.Services.AddSingleton<OnaPlotter.Services.Map.PageTheme>();
builder.Services.AddSingleton<IRouteApi, RouteApi>();
builder.Services.AddSingleton<IWaypointApi, WaypointApi>();
builder.Services.AddSingleton<INoteApi, NoteApi>();
builder.Services.AddSingleton<IRegionApi, RegionApi>();
builder.Services.AddSingleton<ICourseApi, CourseApi>();
builder.Services.AddSingleton<CourseQueue>();
// The one owner of a Stop Navigation. Scoped is per app in WASM, so a
// stop started on one page is still followed (and dimmed) on the chart.
builder.Services.AddScoped(sp =>
{
    var toasts = sp.GetRequiredService<IToastService>();
    return new StopNavigationFlow(
        sp.GetRequiredService<CourseQueue>(),
        sp.GetRequiredService<OnaPlotter.Services.Routes.RouteRequests>(),
        sp.GetRequiredService<ISignalkClient>(),
        warning: msg => toasts.Warning(msg),
        sp.GetRequiredService<TimeProvider>());
});
// Ends the active route early through a temporary copy of it.
builder.Services.AddSingleton<OnaPlotter.Services.Routes.RouteRequests>();
builder.Services.AddScoped<OnaPlotter.Services.Routes.RouteEndFlow>();
builder.Services.AddScoped<OnaPlotter.Services.Map.AnchorDropFlow>();
builder.Services.AddScoped<OnaPlotter.Services.Map.HarborModeFlow>();
builder.Services.AddSingleton<INotificationsApi, NotificationsApi>();

// Survives a reload so the MOB chart marker reappears when the server's alarm carries no position.
builder.Services.AddSingleton<ResolvedPositionStore>();

builder.Services.AddSingleton<IWaypointCache>(
    sp => sp.GetRequiredService<ResourceStore>());
builder.Services.AddSingleton<IMobService, MobService>();
// App-wide so a MOB without a raise stamp keeps its first-seen time across page switches.
builder.Services.AddSingleton<MobRaiseTime>();

builder.Services.AddSingleton<IAutopilotApi, AutopilotApi>();
// Optional: signalk-anchoralarm-plugin. Endpoint 404s when the plugin
// isn't installed; the map surfaces that as a toast rather than failing
// the app startup.
builder.Services.AddSingleton<IAnchorAlarmApi, AnchorAlarmApi>();
// Optional: Signal K Collision Alerts plugin pause switch.
builder.Services.AddSingleton<ICollisionAlertsApi, CollisionAlertsApi>();
builder.Services.AddSingleton<IPathApi, PathApi>();
builder.Services.AddSingleton<IAuthApi, AuthApi>();
builder.Services.AddSingleton<AuthSession>();
builder.Services.AddSingleton<ITrackApi, TrackApi>();
builder.Services.AddSingleton<OnaPlotter.Services.Map.ServerTrackStore>();
// Signal K Radar API 3.4.0. Optional; empty list when no provider plugin.
builder.Services.AddSingleton<IRadarApi, RadarApi>();
// Radar status / range from the stream (radars.*.controls.*), written by
// SignalkClient's dispatcher and read by RadarOverlayManager.
builder.Services.AddSingleton<RadarStateStore>();
// The manager drives one host for the app's life; each Map page's engine
// attaches its radar layer to it.
builder.Services.AddSingleton<RadarOverlayHost>();
builder.Services.AddSingleton<IRadarOverlayHost>(
    sp => sp.GetRequiredService<RadarOverlayHost>());
// Chart engine seam: the factory builds the Map page's surfaces, the
// holder publishes them to the topbar.
builder.Services.AddScoped<OnaPlotter.Services.Map.MapSessionHolder>();
builder.Services.AddScoped<OnaPlotter.Services.Map.IMapSessionHolder>(
    sp => sp.GetRequiredService<OnaPlotter.Services.Map.MapSessionHolder>());
builder.Services.AddScoped<OnaPlotter.Services.Map.MapEngineFactory>();
builder.Services.AddSingleton<RadarOverlayManager>();
// Optional: detects sbender9/signalk-buddylist-plugin at runtime.
builder.Services.AddSingleton<IBuddyListApi, BuddyListApi>();
builder.Services.AddSingleton<OnaPlotter.Services.Map.BuddyFlow>();
// Optional: SignalK Weather API; needs a provider plugin (open-meteo,
// openweather, GRIB) on the server.
builder.Services.AddSingleton<IWeatherApi, WeatherApi>();
// The units on screen. Components take them as a cascading parameter, whose
// source tells them only of a change.
builder.Services.AddSingleton<IUnitPreferencesApi, UnitPreferencesApi>();
builder.Services.AddSingleton<UnitPreferences>();
builder.Services.AddSingleton<IUnitPreferences>(sp => sp.GetRequiredService<UnitPreferences>());
builder.Services.AddCascadingValue(sp => CascadingUnits.Of(sp.GetRequiredService<IUnitPreferences>()));
// Weather state and the shared ~5 km forecast cache; WeatherPoller
// (started in AddOnaStartup) fills the store.
builder.Services.AddSingleton<PointForecastCache>();
builder.Services.AddSingleton<PointForecastSource>();
// Optional: signalk-tidal-currents.
builder.Services.AddSingleton<ICurrentsApi, CurrentsApi>();
builder.Services.AddSingleton<TidalCurrentSource>();
builder.Services.AddSingleton<WeatherForecastStore>();
// ETAs use the 30 s SOG mean. INavigationAverages is resolved on the
// first re-plan, after SafetyBootstrap has built it, not with the poller.
builder.Services.AddSingleton(sp =>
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

// Wall-clock provider. Every service reads "now" through this (staleness,
// alarm snooze, AIS pruning, toast expiry, resource createdAt, ...) so
// tests can advance time deterministically (FakeTimeProvider from
// Microsoft.Extensions.TimeProvider.Testing) instead of sleeping.
builder.Services.AddSingleton(TimeProvider.System);

// SignalK WebSocket delta stream. NavigationData is the own-boat
// store the stream writes into; services that only observe the
// connection take ISignalkClient (same instance).
builder.Services.AddSingleton<NavigationData>();
builder.Services.AddSingleton<SignalkClient>();
builder.Services.AddSingleton<ISignalkClient>(sp => sp.GetRequiredService<SignalkClient>());

// Resolved once at startup so the sampler subscribes before any page renders.
builder.Services.AddSingleton<INavigationAverages, NavigationAverages>();

// Entry point for explicitly relaying a caught exception to the SignalK plugin's /log
// (the global handler is installed by wwwroot/js/errorRelayBoot.js).
builder.Services.AddSingleton<ClientErrorRelay>();

// Single source of truth for resources.{routes,waypoints,notes,regions}: WS deltas plus REST load.
builder.Services.AddSingleton<ResourceStore>();

// Place search: Merged(own places, Caching(Fallback(Photon, Nominatim))).
// Photon ranks by proximity to the helm's fix, and the cache holds an
// answer only near where it was asked for. Null before the SK feed has
// yielded a position.
static Func<(double Lat, double Lon)?> SelfPosition(IServiceProvider sp)
{
    var nav = sp.GetRequiredService<NavigationData>();
    return () => nav.Latitude is double lat && nav.Longitude is double lon ? (lat, lon) : null;
}
builder.Services.AddSingleton<PhotonPlaceSearchService>(sp =>
    new PhotonPlaceSearchService(
        sp.GetRequiredService<HttpClient>(),
        sp.GetRequiredService<ILogger<PhotonPlaceSearchService>>(),
        SelfPosition(sp)));
builder.Services.AddSingleton<NominatimPlaceSearchService>();
builder.Services.AddSingleton<PlaceSearchCache>();
builder.Services.AddSingleton<OwnPlacesSearch>();
builder.Services.AddSingleton(sp =>
{
    var fallback = new FallbackPlaceSearchService(
        primary:   sp.GetRequiredService<PhotonPlaceSearchService>(),
        secondary: sp.GetRequiredService<NominatimPlaceSearchService>());
    var caching = new CachingPlaceSearchService(
        fallback,
        sp.GetRequiredService<PlaceSearchCache>(),
        SelfPosition(sp));
    return new MergedPlaceSearchService(
        sp.GetRequiredService<OwnPlacesSearch>(),
        caching);
});

// MarinePoiController is built by Map.razor once the chart engine has opened.
// Overpass has a client of its own: a busy area takes it longer than the
// shared client waits, and the service limits its calls itself.
builder.Services.AddSingleton<IMarinePoiService>(sp => new OverpassPoiService(
    new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
    sp.GetRequiredService<ILogger<OverpassPoiService>>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<MarinePoiCache>();

// Startup work runs as hosted services; see StartupServiceCollectionExtensions.
builder.Services.AddOnaStartup();

await builder.Build().RunAsync();
