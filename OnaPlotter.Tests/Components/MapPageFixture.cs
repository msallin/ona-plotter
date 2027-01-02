using System.Runtime.CompilerServices;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Components;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Models;
using OnaPlotter.Services;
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
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Settings;
using OnaPlotter.Services.State;
using OnaPlotter.Services.Weather;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Tests.Services.Resources;
using MapPage = OnaPlotter.Components.Pages.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Map page as the app runs it, on a chart engine without a browser:
/// the services of AddOnaServices over a server that has no plugin (every REST
/// call neither the fakes below nor <see cref="Answer"/> answers is a 404),
/// the settings in memory and a fake clock. The chart engine is the real one
/// over a <see cref="FakeGlBridge"/>, and every call of the page to it lands
/// in <see cref="Log"/>. Fill the fakes first, then
/// <see cref="RenderAsync"/>.
/// </summary>
internal sealed class MapPageFixture : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly ChartCallRecorder _recorder = new();
    private readonly Dictionary<string, FakeResourceServer> _kept = [];
    private readonly RecordingLoggerFactory _logs = new();
    private MapLayers? _layers;
    private Exception? _escaped;
    private IRenderedComponent<MapPage>? _cut;

    public FakeGlBridge Bridge { get; } = new();
    public FakePageVisibility Visibility { get; } = new() { Initially = false };
    public FakeSettings Settings { get; } = new() { ServerTrackVisible = false };
    public FakeUnitPreferences Units { get; } = new();
    public ToastService Toasts { get; }
    public FakeConfirmationService Confirmations { get; } = new();
    public TimerAwareFakeTimeProvider Time { get; }
    public FakeRouteApi Routes { get; } = new();
    public FakeWaypointApi Waypoints { get; } = new();
    public FakeNoteApi Notes { get; } = new();
    public FakeRegionApi Regions { get; } = new();
    public List<SignalkChart> Charts { get; } = [];

    /// <summary>The server's answer to each read of the chart list, instead
    /// of <see cref="Charts"/>.</summary>
    public Func<Task<ChartAnswer>>? ChartsHook { get; set; }

    /// <summary>The renderer has loaded once this completes; the browser
    /// has none when it fails.</summary>
    public Task EngineGate { get; set; } = Task.CompletedTask;

    public FakeTrackApi Track { get; } = new();

    /// <summary>The rules the alarm manager evaluates; none by default.</summary>
    public List<IAlarmRule> AlarmRules { get; } = [];

    /// <summary>The server's answer to a REST call no fake below answers;
    /// null for a 404.</summary>
    public Func<HttpRequestMessage, Task<HttpResponseMessage>?>? Answer { get; set; }

    /// <summary>What the browser keeps, for a page opened after another
    /// one.</summary>
    public InMemoryKv Storage { get; init; } = new()
    {
        // The first-visit cards were read on an earlier visit.
        Values = { ["hints.welcome.v1.dismissed"] = "1", ["hints.mapLongPress.v1.dismissed"] = "1" },
    };

    /// <param name="keepsResources">The routes, waypoints, notes and regions
    /// are on a server that keeps what it is given (<see cref="Kept"/>),
    /// instead of in the fakes.</param>
    public MapPageFixture(bool keepsResources = false)
    {
        if (keepsResources)
            foreach (var type in new[] { "routes", "waypoints", "notes", "regions" }) _kept[type] = new(type);
        Time = new PageClock(() => _ctx.Renderer.Dispatcher);
        Toasts = new ToastService(Time);
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        AddServices(_ctx.Services);
#pragma warning disable BL0006 // The one event for what leaves an async void handler.
        _ctx.Renderer.UnhandledSynchronizationException += (_, e) => _escaped ??= (Exception)e.ExceptionObject;
#pragma warning restore BL0006
    }

    private void AddServices(IServiceCollection s)
    {
        s.AddSingleton<ILoggerFactory>(_logs);
        s.AddLogging();
        s.AddSingleton<TimeProvider>(Time);
        s.AddSingleton<IPageVisibility>(Visibility);
        s.AddSingleton(new HttpClient(new Server(this)));
        s.AddSingleton<ISignalKBaseUrl>(ApiTestHelpers.FixedBaseUrl());
        s.AddSingleton<IKeyValueStore>(_ => Storage);
        s.AddSingleton<IToastService>(Toasts);
        s.AddSingleton<IConfirmationService>(Confirmations);
        s.AddSingleton<ITokenStore, TokenStore>();
        s.AddSingleton<ITabHolds, TabHolds>();
        s.AddSingleton<IRouteDraftStore, RouteDraftStore>();
        s.AddSingleton<IClientCapabilities, ClientCapabilitiesService>();

        s.AddSingleton<IAppSettings>(Settings);
        s.AddSingleton<IUnitPreferences>(Units);
        // As AddOnaServices has it.
        s.AddCascadingValue(_ => CascadingUnits.Of(Units));
        s.AddSingleton<IMapDisplaySettings>(Settings);
        s.AddSingleton<INavPreferences>(Settings);
        s.AddSingleton<IChartSettings>(Settings);
        s.AddSingleton<IMarinePoiSettings>(Settings);
        s.AddSingleton<ICrowsNestSettings>(Settings);
        s.AddSingleton<IServerSettings>(Settings);

        s.AddSingleton<NavigationData>();
        s.AddSingleton(new TrackBuffer(Time));
        s.AddSingleton<AisStore>();
        s.AddSingleton<AtonStore>();
        s.AddSingleton<ServerNotificationStore>();
        s.AddSingleton<RadarStateStore>();
        s.AddSingleton<SignalkClient>();
        s.AddSingleton<ISignalkClient>(sp => sp.GetRequiredService<SignalkClient>());
        s.AddSingleton<INavigationAverages, NavigationAverages>();
        s.AddSingleton<MapChromeState>();
        s.AddSingleton<ChartHold>();
        s.AddSingleton<PageTheme>();
        s.AddSingleton<ShareService>();
        s.AddSingleton<OnaPlotter.Services.Js.ClipboardReader>();
        s.AddSingleton<IPolarService, PolarService>();

        s.AddSingleton<IChartApi>(_ => new ChartList(this));
        s.AddSingleton(_ => ApiTestHelpers.VectorBase(Settings));
        s.AddSingleton<RainRadarSource>();
        if (_kept.Count == 0)
        {
            s.AddSingleton<IRouteApi>(Routes);
            s.AddSingleton<IWaypointApi>(Waypoints);
            s.AddSingleton<INoteApi>(Notes);
            s.AddSingleton<IRegionApi>(Regions);
        }
        else
        {
            s.AddSingleton<IRouteApi, RouteApi>();
            s.AddSingleton<IWaypointApi, WaypointApi>();
            s.AddSingleton<INoteApi, NoteApi>();
            s.AddSingleton<IRegionApi, RegionApi>();
        }
        s.AddSingleton<ICourseApi, CourseApi>();
        s.AddSingleton<CourseQueue>();
        s.AddSingleton<IAutopilotApi, AutopilotApi>();
        s.AddSingleton<IAnchorAlarmApi, AnchorAlarmApi>();
        s.AddSingleton<ICollisionAlertsApi, CollisionAlertsApi>();
        s.AddSingleton<INotificationsApi, NotificationsApi>();
        s.AddSingleton<ITrackApi>(Track);
        s.AddSingleton<ServerTrackStore>();
        s.AddSingleton<IRadarApi, RadarApi>();
        s.AddSingleton<IBuddyListApi, BuddyListApi>();
        s.AddSingleton<BuddyFlow>();
        s.AddSingleton<IWeatherApi, WeatherApi>();

        s.AddSingleton<ResourceStore>();
        s.AddSingleton<IWaypointCache>(sp => sp.GetRequiredService<ResourceStore>());
        s.AddSingleton<ResolvedPositionStore>();
        s.AddSingleton<IMobService, MobService>();
        s.AddSingleton<MobRaiseTime>();
        s.AddSingleton<AnchorDropFlow>();
        s.AddSingleton<HarborModeFlow>();
        s.AddSingleton(sp => new StopNavigationFlow(sp.GetRequiredService<CourseQueue>(),
            sp.GetRequiredService<OnaPlotter.Services.Routes.RouteRequests>(), sp.GetRequiredService<ISignalkClient>(), Toasts.Warning, Time));

        s.AddSingleton<OnaPlotter.Services.Routes.RouteRequests>();
        s.AddSingleton<OnaPlotter.Services.Routes.RouteEndFlow>();

        s.AddSingleton<IEnumerable<IAlarmRule>>(AlarmRules);
        s.AddSingleton<IAlarmManager, AlarmManager>();
        s.AddSingleton<IMooredVesselTracker, MooredVesselTracker>();
        s.AddSingleton<ICpaThreatEvaluator, CpaThreatEvaluator>();
        s.AddSingleton<ICollisionAlertSource, CollisionAlertSource>();
        s.AddSingleton<IPublishedAlarmTracker>(NoopPublishedAlarmTracker.Instance);
        s.AddSingleton<CollisionAlertsPauseService>();

        s.AddSingleton<IMarinePoiService, OverpassPoiService>();
        s.AddSingleton<MarinePoiCache>();
        s.AddSingleton<PointForecastCache>();
        s.AddSingleton<PointForecastSource>();
        s.AddSingleton<ICurrentsApi, CurrentsApi>();
        s.AddSingleton<ICrowsNestNotesApi, CrowsNestNotesApi>();
        s.AddSingleton<IAuthApi>(_ => new Startup.LoginStatusPollerTests.FakeAuthApi());
        s.AddSingleton<LoginStatusPoller>();
        s.AddSingleton<CrowsNestPresence>();
        s.AddSingleton<TidalCurrentSource>();
        s.AddSingleton<WeatherForecastStore>();
        s.AddSingleton(sp => new RouteForecastService(sp.GetRequiredService<IRouteApi>(), sp.GetRequiredService<PointForecastSource>(),
            sp.GetRequiredService<ISignalkClient>(), sp.GetRequiredService<IUnitPreferences>(), () => null, Time,
            sp.GetRequiredService<ILogger<RouteForecastService>>()));

        s.AddSingleton<RadarOverlayHost>();
        s.AddSingleton<IRadarOverlayHost>(sp => sp.GetRequiredService<RadarOverlayHost>());
        s.AddSingleton<RadarOverlayManager>();
        s.AddSingleton<MapSessionHolder>();
        s.AddSingleton(sp => new MapEngineFactory(Toasts,
            sp.GetRequiredService<ILogger<MapEngineFactory>>(), sp.GetRequiredService<NavigationManager>(),
            sp.GetRequiredService<RadarOverlayHost>(),
            sp.GetRequiredService<MapSessionHolder>(), sp.GetRequiredService<IClientCapabilities>(),
            Time, ApiTestHelpers.VectorAddress(),
            loadGl: async _ => { await EngineGate; return Bridge; })
        {
            Wire = context =>
            {
                _layers = MapSession.Wire(context);
                return _recorder.Around(_layers);
            },
        });
    }

    public IRenderedComponent<MapPage> Cut => _cut ?? throw new InvalidOperationException("RenderAsync first.");
    public SignalkClient Signalk => _ctx.Services.GetRequiredService<SignalkClient>();
    public MapSession Session => _ctx.Services.GetRequiredService<MapSessionHolder>().Current!;
    public WeatherForecastStore Weather => _ctx.Services.GetRequiredService<WeatherForecastStore>();
    public ChartHold Hold => _ctx.Services.GetRequiredService<ChartHold>();
    public PageTheme Theme => _ctx.Services.GetRequiredService<PageTheme>();
    public ResourceStore Resources => _ctx.Services.GetRequiredService<ResourceStore>();
    /// <summary>Where the radar overlays go to; a test may attach a host of
    /// its own.</summary>
    public RadarOverlayHost RadarHost => _ctx.Services.GetRequiredService<RadarOverlayHost>();
    public RadarOverlayManager Radar => _ctx.Services.GetRequiredService<RadarOverlayManager>();
    public MapChromeState Chrome => _ctx.Services.GetRequiredService<MapChromeState>();
    public AisStore Ais => _ctx.Services.GetRequiredService<AisStore>();
    public IAlarmManager Alarms => _ctx.Services.GetRequiredService<IAlarmManager>();
    public ServerNotificationStore Notifications => _ctx.Services.GetRequiredService<ServerNotificationStore>();

    /// <summary>The page's JavaScript, for what a test wants an answer of.</summary>
    public BunitJSInterop JSInterop => _ctx.JSInterop;

    /// <summary>The resources of this type on the server.</summary>
    public FakeResourceServer Kept(string type) => _kept[type];

    /// <summary>The errors logged so far, oldest first.</summary>
    public IEnumerable<string> LoggedErrors =>
        _logs.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message);

    /// <summary>What the toasts on the screen say.</summary>
    public IEnumerable<string> Told => Toasts.Active.Select(t => t.Message);

    /// <summary>The engine's health as the engine raises it.</summary>
    public MapEngineHealth Health => (MapEngineHealth)Session.Health;

    /// <summary>The chart's own layers, behind <see cref="Log"/>.</summary>
    public MapLayers Layers => _layers!;

    /// <summary>Every call of the page to its chart, oldest first.</summary>
    public IReadOnlyCollection<ChartCall> Log => _recorder.Calls;

    /// <summary>How often the page called each function of
    /// <see cref="Log"/>.</summary>
    public Dictionary<string, int> Calls => Log.CountBy(c => c.Function).ToDictionary();

    /// <summary>The functions called for the object with this id, oldest
    /// first.</summary>
    public IReadOnlyList<string> CallsFor(string id) =>
        [.. Log.Where(c => c.Arguments is [var first, ..] && (first is RegionSpec region ? region.Id : first) is string s && s == id)
            .Select(c => c.Function)];

    /// <summary>The arguments of the last call of this function; null before
    /// the first.</summary>
    public IReadOnlyList<object?>? LastCall(string function) =>
        Log.LastOrDefault(c => c.Function == function)?.Arguments;

    /// <summary>Does this while the page calls the chart's function of
    /// that name, which returns nothing.</summary>
    public void During(string function, Action action) => _recorder.Answers[function] = () =>
    {
        action();
        return null;
    };

    /// <summary>The calls of this function fail.</summary>
    public void Fail(string function) =>
        _recorder.Answers[function] = () => throw new InvalidOperationException("chart broke");

    /// <summary>The chart answers the calls of this function, which returns
    /// whether it took them, with no.</summary>
    public void Refuse(string function) => _recorder.Answers[function] = () => false;

    /// <summary>The calls of this function no longer <see cref="Fail"/>, nor
    /// does the chart <see cref="Refuse"/> them.</summary>
    public void Mend(string function) => _recorder.Answers.Remove(function);

    /// <summary>The address the app is at.</summary>
    public string Address => _ctx.Services.GetRequiredService<NavigationManager>().Uri;

    public void GoTo(string address) => _ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(address);

    /// <summary>The helm dragged the anchor's handle to this position, as
    /// the page reads it.</summary>
    public void DragAnchorTo(double lat, double lon) =>
        _recorder.Answers["GetAnchorMovedLatLng"] = () => new AnchorLatLng(lat, lon);

    /// <summary>The chart has no drawing for the page any more.</summary>
    public void LoseDrawing()
    {
        _recorder.Answers["GetEditRouteState"] = () => null;
        _recorder.Answers["GetPolygonEditCoords"] = () => null;
    }

    /// <summary>Where the page reloaded the app to, oldest first.</summary>
    public IReadOnlyList<string> Reloads =>
        [.. _ctx.Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().History
            .Where(h => h.Options.ForceLoad).Select(h => h.Uri).Reverse()];

    /// <summary>Opens the page (<see cref="OpenAsync"/>) and returns once its
    /// start is through.</summary>
    public async Task<MapPageFixture> RenderAsync()
    {
        await OpenAsync();
        await ReadyAsync();
        return this;
    }

    /// <summary>Opens the page with the link to the server up and the
    /// server's resources read, without waiting for its start.</summary>
    /// <param name="link">What the address asks for, e.g. "focus=route:r1".</param>
    /// <param name="beforeResources">Opens it while the resources are still
    /// being read.</param>
    /// <param name="state">The history entry state the link comes with.</param>
    public async Task OpenAsync(string? link = null, bool beforeResources = false, string? state = null)
    {
        Signalk.MarkConnectionOpened();
        // On the page's dispatcher, as in the app: the page reads what this writes.
        var resources = _ctx.Renderer.Dispatcher.InvokeAsync(() => Resources.RefreshAllAsync(cause: "startup"));
        if (!beforeResources) await resources;
        _ctx.Services.GetRequiredService<NavigationManager>()
            .NavigateTo(link is null ? "map" : "map?" + link, new NavigationOptions { HistoryEntryState = state });
        _cut = _ctx.Render<MapPage>();
    }

    /// <summary>What the page's history entry carries.</summary>
    public string? HistoryState => _ctx.Services.GetRequiredService<NavigationManager>().HistoryEntryState;

    /// <summary>Waits until the start is through and the chart drew.</summary>
    public Task ReadyAsync() => Until(() =>
    {
        if (Bridge.FrameRequested) Bridge.Frame();
        return Cut.FindAll("[data-map-ready='1']").Count == 1;
    });

    /// <summary>The helm leaves the page.</summary>
    public Task LeaveAsync() => _ctx.DisposeComponentsAsync();

    /// <summary>Waits until <paramref name="condition"/>, asked on the
    /// page's dispatcher, is true; throws after a bound far beyond any real
    /// wait.</summary>
    public async Task Until(Func<bool> condition,
        [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await Cut.InvokeAsync(condition))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("not reached: " + what);
            await Task.Delay(1);
        }
    }

    /// <summary>Clicks the one button in <paramref name="within"/> whose
    /// text or title is <paramref name="name"/>.</summary>
    public Task ClickAsync(string name, string within = "")
        => Cut.InvokeAsync(() => Cut.FindAll($"{within} button".Trim())
            .Single(b => b.TextContent.Trim() == name || b.GetAttribute("title") == name).ClickAsync(new()));

    /// <summary>Clicks the one element <paramref name="selector"/> finds.
    /// Found on the page's dispatcher, so no render comes in between.</summary>
    public Task ClickElementAsync(string selector) => Cut.InvokeAsync(() => Cut.Find(selector).ClickAsync(new()));

    /// <summary>Opens the chart's context menu, as a long press at 47 N 8 E.</summary>
    public Task OpenContextMenuAsync() => Cut.InvokeAsync(() => Cut.Instance.OnMapContextMenu(47, 8, 100, 100, 768, 10));

    /// <summary>A tap on the chart at these CSS pixels.</summary>
    public Task TapChartAsync(double x, double y) => Cut.InvokeAsync(() =>
    {
        Bridge.Pointer(PointerEventType.Down, 1, x, y);
        Bridge.Pointer(PointerEventType.Up, 1, x, y, buttons: 0, atMs: 50);
    });

    /// <summary>The server sends <paramref name="context"/>'s values, and the
    /// page takes them up (<see cref="PassDataTick"/>).</summary>
    public async Task ReceiveAsync(string context, params (string Path, string Json)[] values)
    {
        await SendAsync(context, values);
        PassDataTick();
    }

    /// <summary>The server sends <paramref name="context"/>'s values, each a
    /// SignalK path and its JSON, stamped now; more may follow before the
    /// page's next data tick.</summary>
    public Task SendAsync(string context, params (string Path, string Json)[] values) =>
        Cut.InvokeAsync(() => Signalk.ProcessMessage($$"""
            {"context":"{{context}}","updates":[{"$source":"test","timestamp":"{{Time.GetUtcNow():yyyy-MM-ddTHH:mm:ss.fffZ}}",
             "values":[{{string.Join(',', values.Select(v => $$$"""{"path":"{{{v.Path}}}","value":{{{v.Json}}}}"""))}}]}]}
            """));

    /// <summary>Lets the page's data tick, or its look at an edited drawing,
    /// run that is held back because one ran just before.</summary>
    public void PassDataTick() => Time.Advance(TimeSpan.FromMilliseconds(150));

    /// <summary>Ticks or clears the checkbox row <paramref name="name"/> of
    /// the Layers panel's <paramref name="section"/>.</summary>
    public async Task ToggleLayerAsync(string section, string name, bool on) =>
        await await InLayersAsync(section, name, row => row.QuerySelector("input[type=checkbox]"), "checkbox",
            box => box.ChangeAsync(new() { Value = on }));

    /// <summary>Clicks the button that reads, or is titled,
    /// <paramref name="label"/> in the row
    /// <paramref name="name"/> of the Layers panel's
    /// <paramref name="section"/>.</summary>
    public async Task ClickInLayersAsync(string section, string name, string label) =>
        await await InLayersAsync(section, name,
            row => row.QuerySelectorAll("button").FirstOrDefault(b => b.TextContent.Trim() == label || b.GetAttribute("title") == label),
            label, button => button.ClickAsync(new()));

    /// <summary>Starts <paramref name="act"/> on what
    /// <paramref name="find"/> finds in a row of the Layers panel, once
    /// it is there. The panel is opened with its section when closed.</summary>
    private async Task<Task> InLayersAsync(string section, string name, Func<IElement, IElement?> find, string what,
        Func<IElement, Task> act)
    {
        if (Cut.FindAll(".chart-panel").Count == 0) await ClickAsync("Layers panel");
        await Cut.InvokeAsync(() =>
        {
            var header = Cut.FindAll(".section-toggle").Single(h => h.ChildNodes.Any(n => n.TextContent.Trim() == section));
            return header.GetAttribute("aria-expanded") == "false" ? header.ClickAsync(new()) : Task.CompletedTask;
        });
        // Found and acted on in one go, so no render comes in between.
        Task? acted = null;
        await Until(() =>
        {
            var row = Cut.FindAll(".chart-item").SingleOrDefault(r =>
                r.QuerySelector(".chart-name")?.ChildNodes.Any(n => n is IText && n.TextContent.Trim() == name) == true);
            var found = row is null ? null : find(row);
            if (found is not null) acted = act(found);
            return found is not null;
        }, $"'{what}' of '{name}' in {section}");
        return acted!;
    }

    /// <summary>Fails the test when an exception left the page's code with
    /// nobody waiting for it: in the browser it would end the app.</summary>
    public async ValueTask DisposeAsync()
    {
        await _ctx.DisposeAsync();
        if (_escaped is { } escaped) throw new InvalidOperationException("An exception left the page", escaped);
    }

    /// <summary>Its timers fire on the page's dispatcher, as in the browser,
    /// where they share one thread with the page. On the test's thread a
    /// reading that turns stale would run the page's data tick beside the
    /// one on the dispatcher.</summary>
    private sealed class PageClock(Func<Dispatcher> dispatcher) : TimerAwareFakeTimeProvider(TestClock.FixedUtcNow)
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(s =>
            {
                var fired = dispatcher().InvokeAsync(() => callback(s));
                // A failing callback fails the test's Advance.
                if (fired.IsFaulted) fired.GetAwaiter().GetResult();
            }, state, dueTime, period);
    }

    private sealed class Server(MapPageFixture page) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            page.Answer?.Invoke(request)?.WaitAsync(ct)
            ?? page._kept.Values.FirstOrDefault(k => k.Has(request))?.AnswerAsync(request, ct)
            // A pilot plugin is installed.
            ?? (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == SignalKUrls.AutopilotsPath
                ? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"pilot":{"provider":"pilot-plugin","isDefault":true}}""") }) : null)
            // No course is set.
            ?? (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/navigation/course")
                ? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") }) : null)
            ?? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private sealed class ChartList(MapPageFixture page) : IChartApi
    {
        public Task<ChartAnswer> GetAllAsync(CancellationToken ct = default) =>
            page.ChartsHook?.Invoke() ?? Task.FromResult<ChartAnswer>([.. page.Charts]);
        public SignalkChart? Read(string id, System.Text.Json.JsonElement value) => null;
        public IReadOnlyList<SignalkChart> BuiltIns => OnaPlotter.Utilities.BuiltInCharts.All;
        public event Action? BuiltInsChanged { add { } remove { } }
    }
}
