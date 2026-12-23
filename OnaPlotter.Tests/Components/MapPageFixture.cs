using System.Runtime.CompilerServices;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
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
using OnaPlotter.Tests.Bench;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Tests.Services.Resources;
using MapPage = OnaPlotter.Components.Pages.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Map page as the app runs it, on a chart engine without a browser:
/// the services of Program.cs over a server that has no plugin (every REST
/// call neither the fakes below nor <see cref="Answer"/> answers is a 404),
/// the settings in memory and
/// a fake clock. The GL engine is the real one over a
/// <see cref="FakeGlBridge"/>; on Leaflet every call of the page to its map
/// module lands in <see cref="LeafletCalls"/>. Fill the fakes first, then
/// <see cref="RenderAsync"/>.
/// </summary>
internal sealed class MapPageFixture : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly MapEngineKind _engine;
    private readonly BunitJSModuleInterop _leaflet;
    private IRenderedComponent<MapPage>? _cut;

    public FakeGlBridge Bridge { get; } = new();
    public FakeSettings Settings { get; } = new() { ServerTrackVisible = false };
    public ToastService Toasts { get; }
    public FakeConfirmationService Confirmations { get; } = new();
    public TimerAwareFakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
    public FakeRouteApi Routes { get; } = new();
    public FakeWaypointApi Waypoints { get; } = new();
    public FakeNoteApi Notes { get; } = new();
    public FakeRegionApi Regions { get; } = new();
    public List<SignalkChart> Charts { get; } = [];

    /// <summary>The server's answer to each read of the chart list, instead
    /// of <see cref="Charts"/>.</summary>
    public Func<Task<List<SignalkChart>>>? ChartsHook { get; set; }

    /// <summary>The engine starts once this completes.</summary>
    public Task EngineGate { get; set; } = Task.CompletedTask;

    public FakeTrackApi Track { get; } = new();
    public HookedKv Storage { get; } = new()
    {
        // The first-visit cards were read on an earlier visit.
        Values = { ["hints.welcome.v1.dismissed"] = "1", ["hints.mapLongPress.v1.dismissed"] = "1" },
    };

    /// <summary>The server's answer to a REST call no fake below answers;
    /// null for a 404.</summary>
    public Func<HttpRequestMessage, Task<HttpResponseMessage>?>? Answer { get; set; }

    public MapPageFixture(MapEngineKind engine = MapEngineKind.Gl)
    {
        _engine = engine;
        Toasts = new ToastService(Time);
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _leaflet = _ctx.JSInterop.SetupModule(LeafletMapEngineSession.ModulePath);
        _leaflet.Mode = JSRuntimeMode.Loose;
        AddServices(_ctx.Services);
    }

    private void AddServices(IServiceCollection s)
    {
        s.AddLogging();
        s.AddSingleton<TimeProvider>(Time);
        s.AddSingleton(new HttpClient(new Server(this)));
        s.AddSingleton<ISignalKBaseUrl>(ApiTestHelpers.FixedBaseUrl());
        s.AddSingleton<IKeyValueStore>(Storage);
        s.AddSingleton<IToastService>(Toasts);
        s.AddSingleton<IConfirmationService>(Confirmations);
        s.AddSingleton<ITokenStore, TokenStore>();
        s.AddSingleton<ITabHolds, TabHolds>();
        s.AddSingleton<IRouteDraftStore, RouteDraftStore>();
        s.AddSingleton<IClientCapabilities, ClientCapabilitiesService>();

        s.AddSingleton<IAppSettings>(Settings);
        s.AddSingleton<IMapDisplaySettings>(Settings);
        s.AddSingleton<INavPreferences>(Settings);
        s.AddSingleton<IChartSettings>(Settings);
        s.AddSingleton<IMarinePoiSettings>(Settings);
        s.AddSingleton<IServerSettings>(Settings);
        s.AddSingleton<IMapEngineSettings>(Settings);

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
        s.AddSingleton<ShareService>();
        s.AddSingleton<IPolarService, PolarService>();

        s.AddSingleton<IChartApi>(_ => new ChartList(this));
        s.AddSingleton<IRouteApi>(Routes);
        s.AddSingleton<IWaypointApi>(Waypoints);
        s.AddSingleton<INoteApi>(Notes);
        s.AddSingleton<IRegionApi>(Regions);
        s.AddSingleton<ICourseApi, CourseApi>();
        s.AddSingleton<IAutopilotApi, AutopilotApi>();
        s.AddSingleton<IAnchorAlarmApi, AnchorAlarmApi>();
        s.AddSingleton<ICollisionAlertsApi, CollisionAlertsApi>();
        s.AddSingleton<INotificationsApi, NotificationsApi>();
        s.AddSingleton<ITrackApi>(Track);
        s.AddSingleton<IRadarApi, RadarApi>();
        s.AddSingleton<IBuddyListApi, BuddyListApi>();
        s.AddSingleton<IWeatherApi, WeatherApi>();

        s.AddSingleton<ResourceStore>();
        s.AddSingleton<IWaypointReader>(sp => sp.GetRequiredService<ResourceStore>());
        s.AddSingleton<ResolvedPositionStore>();
        s.AddSingleton<IMobService, MobService>();
        s.AddSingleton<MobRaiseTime>();
        s.AddSingleton<AnchorDropFlow>();
        s.AddSingleton<HarborModeFlow>();
        s.AddSingleton(sp => new StopNavigationFlow(sp.GetRequiredService<ICourseApi>(),
            sp.GetRequiredService<ISignalkClient>(), Toasts.Warning, Time));

        s.AddSingleton<IAlarmManager, AlarmManager>();
        s.AddSingleton<IMooredVesselTracker, MooredVesselTracker>();
        s.AddSingleton<ICpaThreatEvaluator, CpaThreatEvaluator>();
        s.AddSingleton<ICollisionAlertSource, CollisionAlertSource>();
        s.AddSingleton<CollisionAlertsPauseService>();

        s.AddSingleton<IMarinePoiService, OverpassPoiService>();
        s.AddSingleton<MarinePoiCache>();
        s.AddSingleton<PointForecastCache>();
        s.AddSingleton<PointForecastSource>();
        s.AddSingleton<WeatherForecastStore>();
        s.AddSingleton(sp => new RouteForecastService(Routes, sp.GetRequiredService<PointForecastSource>(),
            sp.GetRequiredService<ISignalkClient>(), () => null, Time,
            sp.GetRequiredService<ILogger<RouteForecastService>>()));

        s.AddSingleton<JsRadarOverlayHost>();
        s.AddSingleton<SwitchableRadarOverlayHost>();
        s.AddSingleton<IRadarOverlayHost>(sp => sp.GetRequiredService<SwitchableRadarOverlayHost>());
        s.AddSingleton<RadarOverlayManager>();
        s.AddSingleton<MapSurfacesHolder>();
        s.AddSingleton(sp => new MapEngineFactory(sp.GetRequiredService<IJSRuntime>(), Settings, Toasts,
            sp.GetRequiredService<ILogger<MapEngineFactory>>(), sp.GetRequiredService<NavigationManager>(),
            sp.GetRequiredService<JsRadarOverlayHost>(), sp.GetRequiredService<SwitchableRadarOverlayHost>(),
            sp.GetRequiredService<MapSurfacesHolder>(), sp.GetRequiredService<IClientCapabilities>(),
            loadGl: async _ => { await EngineGate; return Bridge; }, Time));
    }

    public IRenderedComponent<MapPage> Cut => _cut ?? throw new InvalidOperationException("RenderAsync first.");
    public SignalkClient Signalk => _ctx.Services.GetRequiredService<SignalkClient>();
    public MapSurfaces Surfaces => _ctx.Services.GetRequiredService<MapSurfacesHolder>().Current!;
    public ResourceStore Resources => _ctx.Services.GetRequiredService<ResourceStore>();
    public AisStore Ais => _ctx.Services.GetRequiredService<AisStore>();

    /// <summary>The engine's health as the engine raises it.</summary>
    public MapEngineHealth Health => (MapEngineHealth)Surfaces.Health;

    /// <summary>How often the page called each function of the Leaflet map
    /// module. Read it on the page's dispatcher (<see cref="Until"/>).</summary>
    public Dictionary<string, int> LeafletCalls => _leaflet.Invocations.CountBy(i => i.Identifier).ToDictionary();

    /// <summary>The calls <see cref="LeafletCalls"/> counts, grouped by
    /// function; <see cref="RecordLeaflet"/> has them in order.</summary>
    public IReadOnlyList<JSRuntimeInvocation> LeafletLog => [.. _leaflet.Invocations];

    /// <summary>The page's void calls to the Leaflet map module from here
    /// on, in the order they are made (unlike
    /// <see cref="LeafletLog"/>). Read it on the page's dispatcher.</summary>
    public IReadOnlyList<JSRuntimeInvocation> RecordLeaflet()
    {
        var calls = new List<JSRuntimeInvocation>();
        _leaflet.SetupVoid(call =>
        {
            calls.Add(call);
            return false;
        });
        return calls;
    }

    /// <summary>The Leaflet calls that took <paramref name="id"/> as their
    /// first argument, oldest first. Read it on the page's
    /// dispatcher.</summary>
    public IReadOnlyList<string> LeafletCallsFor(string id) =>
        [.. _leaflet.Invocations.Where(i => i.Arguments.Count > 0 && Equals(i.Arguments[0], id)).Select(i => i.Identifier)];

    /// <summary>Keeps every call of this Leaflet function waiting for the
    /// returned handler's result.</summary>
    public JSRuntimeInvocationHandler HoldLeaflet(string function) => _leaflet.SetupVoid(function, _ => true);

    /// <summary>The address the app is at.</summary>
    public string Address => _ctx.Services.GetRequiredService<NavigationManager>().Uri;

    public void GoTo(string address) => _ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(address);

    /// <summary>The helm dragged the anchor's handle on the Leaflet chart to
    /// this position, as the page reads it.</summary>
    public void DragAnchorTo(double lat, double lon) =>
        _leaflet.Setup<AnchorLatLng?>("getAnchorMovedLatLng").SetResult(new(lat, lon));

    /// <summary>Reading where the anchor was dragged to fails.</summary>
    public void FailAnchorDrag() =>
        _leaflet.Setup<AnchorLatLng?>("getAnchorMovedLatLng").SetException(new JSException("chart broke"));

    /// <summary>The arguments of the last call of this Leaflet function; null
    /// before the first. Read it on the page's dispatcher.</summary>
    public IReadOnlyList<object?>? LastLeafletCall(string function) =>
        _leaflet.Invocations[function].LastOrDefault().Arguments;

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
    public async Task OpenAsync(string? link = null, bool beforeResources = false)
    {
        if (!EngineGate.IsCompleted) _ = HoldLeafletAsync(_leaflet.SetupVoid("initMap", _ => true));
        Signalk.MarkConnectionOpened();
        // On the page's dispatcher, as in the app: the page reads what this writes.
        var resources = _ctx.Renderer.Dispatcher.InvokeAsync(() => Resources.RefreshAllAsync(cause: "startup"));
        if (!beforeResources) await resources;
        _ctx.Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"map?mapEngine={(_engine == MapEngineKind.Gl ? "gl" : "leaflet")}{(link is null ? "" : "&" + link)}");
        _cut = _ctx.Render<MapPage>();
    }

    private async Task HoldLeafletAsync(JSRuntimeInvocationHandler start)
    {
        await EngineGate;
        start.SetVoidResult();
    }

    /// <summary>Waits until the start is through and the chart drew.</summary>
    public Task ReadyAsync() => Until(() =>
    {
        if (_engine == MapEngineKind.Gl && Bridge.Events is not null) Bridge.Settle();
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

    /// <summary>The server sends <paramref name="context"/>'s values, each a
    /// SignalK path and its JSON, stamped now, and the page takes them up
    /// (<see cref="PassDataTick"/>).</summary>
    public async Task ReceiveAsync(string context, params (string Path, string Json)[] values)
    {
        await Cut.InvokeAsync(() => Signalk.ProcessMessage($$"""
            {"context":"{{context}}","updates":[{"$source":"test","timestamp":"{{Time.GetUtcNow():yyyy-MM-ddTHH:mm:ss.fffZ}}",
             "values":[{{string.Join(',', values.Select(v => $$$"""{"path":"{{{v.Path}}}","value":{{{v.Json}}}}"""))}}]}]}
            """));
        PassDataTick();
    }

    /// <summary>Lets the page's data tick run that is held back because one
    /// ran just before.</summary>
    public void PassDataTick() => Time.Advance(TimeSpan.FromMilliseconds(150));

    /// <summary>Ticks or clears the checkbox row <paramref name="name"/> of
    /// the Layers panel's <paramref name="section"/>, opening either when
    /// closed.</summary>
    public async Task ToggleLayerAsync(string section, string name, bool on)
    {
        if (Cut.FindAll(".chart-panel").Count == 0) await ClickAsync("Layers panel");
        var header = Cut.FindAll(".section-toggle").Single(h => h.ChildNodes.Any(n => n.TextContent.Trim() == section));
        if (header.GetAttribute("aria-expanded") == "false") await header.ClickAsync(new());
        await Cut.FindAll(".chart-item").Single(r => r.QuerySelector(".chart-name")?.TextContent.Trim() == name)
            .QuerySelector("input[type=checkbox]")!.ChangeAsync(new() { Value = on });
    }

    /// <summary>The helm goes to another page.</summary>
    public Task LeaveAsync() => _ctx.DisposeComponentsAsync();

    public ValueTask DisposeAsync() => _ctx.DisposeAsync();

    internal sealed class HookedKv : InMemoryKv
    {
        /// <summary>Runs before a key is removed.</summary>
        public Func<string, Task>? RemoveHook { get; set; }
        public override async Task RemoveAsync(string key, CancellationToken ct = default)
        {
            if (RemoveHook is { } hook) await hook(key);
            await base.RemoveAsync(key, ct);
        }
    }

    private sealed class Server(MapPageFixture page) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            page.Answer?.Invoke(request) ?? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private sealed class ChartList(MapPageFixture page) : IChartApi
    {
        public Task<List<SignalkChart>> GetAllAsync(CancellationToken ct = default) =>
            page.ChartsHook?.Invoke() ?? Task.FromResult(page.Charts.ToList());
    }

    /// <summary>The server's position history: <see cref="Points"/>, whatever
    /// was asked for, unless <see cref="Answer"/> looks at the timespan and
    /// the resolution.</summary>
    internal sealed class FakeTrackApi : ITrackApi
    {
        public TrackPoint[]? Points { get; set; }
        public Func<string?, string, TrackPoint[]?>? Answer { get; set; }
        /// <summary>Holds the answers to the requests made from here on back
        /// until it is done.</summary>
        public Task Gate { get; set; } = Task.CompletedTask;
        public Task<double[][]?> GetServerTrackAsync(string timespan = "1d", string resolution = "1m", CancellationToken ct = default)
            => Task.FromResult(Points?.Select(p => new[] { p.Latitude, p.Longitude }).ToArray());
        public async Task<TrackPoint[]?> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, string? timespan,
            string resolution = "30s", TrackBbox? bbox = null, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            var points = Answer is null ? Points : Answer(timespan, resolution);
            await Gate;
            return points;
        }
    }
}
