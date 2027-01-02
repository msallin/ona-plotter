using System.Globalization;
using System.Reflection;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Components.Shared;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Settings;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the History page's ownership of its map: a page left while the
/// renderer still loads lets it go when it arrives and starts nothing on
/// it, and an engine that cannot draw says so in the map area while the
/// trips stay usable. Also pins the load: what is asked for, what the page and
/// the chart show of its outcome, the boat marker, the points an open trip
/// panel is given and which trip an action is about.
/// </summary>
public class HistoryMapLifecycleTests
{
    /// <summary>A service the page injects but this test never reaches:
    /// any call fails the test.</summary>
    private class Unused : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException($"unexpected call to {targetMethod?.Name}");
    }

    private static T UnusedService<T>() where T : class => DispatchProxy.Create<T, Unused>();

    /// <summary>A History page rig that draws on what <paramref name="loadGl"/>
    /// gives (null: a renderer that did not load).</summary>
    private static BunitContext NewContext(Func<Task<IGlBridge>> loadGl, ITrackApi trackApi, IChartApi chartApi,
        FakeSettings? settings = null, IRouteApi? routes = null, VectorBaseMap? vectorBase = null, PageTheme? pageTheme = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.ComponentFactories.AddStub<EmptyState>();
        ctx.ComponentFactories.AddStub<TripDetailPanel>();

        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        settings ??= new FakeSettings();
        var toasts = new FakeToastService();
        var baseUrl = new FakeBaseUrl();
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(time), new TrackBuffer(time),
            TestAis.Store(time), new HttpClient(), settings, new ServerNotificationStore(TestClock.New()), TestAis.Atons(time),
            new RadarStateStore(time, new FakeBaseUrl()), time, new FakeTokens());

        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton(vectorBase ?? ApiTestHelpers.VectorBase(settings));
        ctx.Services.AddSingleton(pageTheme ?? new PageTheme());
        ctx.Services.AddSingleton(trackApi);
        ctx.Services.AddSingleton(chartApi);
        ctx.Services.AddSingleton(new ResourceStore(routes ?? new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
            new FakeRegionApi(), signalk, NullLogger<ResourceStore>.Instance, TestClock.New()));
        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton<IConfirmationService>(new ConfirmationService());
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new FileDownload(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<IMapDisplaySettings>(settings);
        ctx.Services.AddSingleton<IUnitPreferences>(new FakeUnitPreferences());
        ctx.Services.AddTransient<TripActions>();
        ctx.Services.AddSingleton(new HistoryPageState(time));
        ctx.Services.AddSingleton(new StatsPageState(time));
        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton<ILogger<History>>(NullLogger<History>.Instance);
        ctx.Services.AddSingleton(sp => new MapEngineFactory(toasts, NullLogger<MapEngineFactory>.Instance,
            sp.GetRequiredService<NavigationManager>(), new RadarOverlayHost(), new MapSessionHolder(),
            new ClientCapabilitiesService(ctx.JSInterop.JSRuntime), time, ApiTestHelpers.VectorAddress(), _ => loadGl()));
        return ctx;
    }

    private static Func<Task<IGlBridge>> Loaded(FakeGlBridge gl) => () => Task.FromResult<IGlBridge>(gl);

    /// <summary>Under way, from <see cref="StartLatitude"/>: 60 points, one
    /// each <see cref="Step"/>.</summary>
    private sealed class OneTripApi : ITrackApi
    {
        public double StartLatitude { get; set; } = 47;
        public TimeSpan Step { get; set; } = TimeSpan.FromMinutes(1);

        public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
            => Task.FromResult(ApiResult<TrackPoint[]>.Ok(Trip(StartLatitude, Step)));
    }

    private static TrackPoint[] Trip(double startLatitude, TimeSpan? step = null) =>
        [.. Enumerable.Range(0, 60).Select(i => new TrackPoint(
            TestClock.FixedUtcNow + (i - 60) * (step ?? TimeSpan.FromMinutes(1)), startLatitude + i * 0.002, 8, 4,
            null, null, null, null, null))];

    /// <summary>A server without track history.</summary>
    private sealed class NoTrackApi : ITrackApi
    {
        public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
            => Task.FromResult(ApiResult<TrackPoint[]>.Fail());
    }

    /// <summary>A server whose answers the test gives, one request after the
    /// other.</summary>
    private sealed class PendingTrackApi : ITrackApi
    {
        public TaskCompletionSource<ApiResult<TrackPoint[]>> Answer { get; private set; } = new();
        public int Requests { get; private set; }
        /// <summary>Answers a cancelled request all the same.</summary>
        public bool Deaf { get; init; }
        public CancellationToken Token { get; private set; }
        public (DateTimeOffset? From, DateTimeOffset? To, TimeSpan? Window, TimeSpan Resolution) Asked { get; private set; }

        public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            Asked = (from, to, window, resolution);
            Token = ct;
            Requests++;
            if (Answer.Task.IsCompleted) Answer = new();
            return Deaf ? Answer.Task : Answer.Task.WaitAsync(ct);
        }
    }

    [Test]
    [Arguments(501, "The server has no history provider", "signalk-parquet")]
    [Arguments(500, "Couldn't load the track", "no luck")]
    [Arguments(null, "No track data for this window", "default history provider")]
    public async Task Without_A_Track_The_Page_Says_Why(int? failedWith, string title, string message)
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);

        await cut.InvokeAsync(() => api.Answer.SetResult(failedWith is { } status
            ? ApiResult<TrackPoint[]>.Fail("no luck", status) : ApiResult<TrackPoint[]>.Ok([])));

        await Eventually.Is(() => EmptyTitle(cut) == title);
        await Assert.That(cut.FindComponent<Stub<EmptyState>>().Instance.Parameters.Get(e => e.Message)).Contains(message);
    }

    [Test]
    [Arguments("", false)]
    [Arguments("?from=2025-01-01T06:00:00Z&to=2025-01-01T08:30:15Z", true)]
    [Arguments("?from=2025-01-01T08:30:15Z&to=2025-01-01T06:00:00Z", false)]
    [Arguments("?from=2025-01-01T06:00:00Z&to=soon", false)]
    public async Task The_First_Load_Asks_For_The_Last_Day_Or_The_Range_Of_The_Link(string link, bool range)
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        SetHelmZone(ctx);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history" + link);

        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);

        await Assert.That(cut.Find("[aria-label='Sampling resolution']").GetAttribute("value")).IsEqualTo("5m");
        await Assert.That(api.Asked).IsEqualTo(range
            ? (new DateTimeOffset(2025, 1, 1, 6, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 1, 1, 8, 30, 15, TimeSpan.Zero),
                null, TimeSpan.FromMinutes(5))
            : (null, null, TimeSpan.FromDays(1), TimeSpan.FromMinutes(5)));
    }

    private static void SetHelmZone(BunitContext ctx) => ((FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>())
        .SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(2), "helm", "helm"));

    [Test]
    public async Task The_Link_Of_Stats_Opens_The_Same_Window()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        SetHelmZone(ctx);
        var stats = ctx.Render<Stats>();
        var compute = stats.InvokeAsync(() => stats.FindAll("button").Single(b => b.TextContent.Trim() == "Compute").ClickAsync(new()));
        await stats.InvokeAsync(() => api.Answer.SetResult(ApiResult<TrackPoint[]>.Ok(Trip(47))));
        await compute;

        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(stats.Find("a[href^='history?']").GetAttribute("href")!);
        ctx.Render<History>();

        await Eventually.Is(() => api.Requests == 2);
        DateTimeOffset now = new(TestClock.FixedUtcNow);
        await Assert.That(api.Asked).IsEqualTo((now.AddDays(-7), now, null, TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task An_Own_Range_Is_There_On_The_Next_Visit_And_Loads_Once_It_Is_In_Order()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        SetHelmZone(ctx);
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        Task EnterAsync(int field, string time) => cut.InvokeAsync(() =>
            cut.FindAll("input[type=datetime-local]")[field].ChangeAsync(new() { Value = time }));
        await cut.InvokeAsync(() => cut.Find("[aria-label='Window mode']").ChangeAsync(new() { Value = "custom" }));
        await EnterAsync(0, "2025-01-01T10:00");
        await EnterAsync(1, "2025-01-01T09:00");
        await ctx.DisposeComponentsAsync();

        cut = ctx.Render<History>();
        await Eventually.Is(() => EmptyTitle(cut) == "Pick a timespan and tap Load" && cut.FindAll("[role=status]").Count == 1);
        await Assert.That(cut.FindAll("button").Single(b => b.TextContent.Trim() == "Load").HasAttribute("disabled")).IsTrue();
        await Assert.That(api.Requests).IsEqualTo(1);
        await EnterAsync(1, "2025-01-01T12:00");
        _ = LoadAsync(cut);

        await Eventually.Is(() => api.Requests == 2);
        DateTimeOffset from = new(2025, 1, 1, 8, 0, 0, TimeSpan.Zero);
        await Assert.That(api.Asked).IsEqualTo((from, from.AddHours(2), null, TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task A_Load_That_Timed_Out_Is_Not_A_Window_Without_Data()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);

        ((FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromSeconds(30));

        await Eventually.Is(() => EmptyTitle(cut) == "Couldn't load the track");
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();
        await Assert.That(toasts.Shown.Single().Message).Contains("timed out");
    }

    // On the renderer: a render between finding the component and reading it
    // would take it away.
    private static string? EmptyTitle(IRenderedComponent<History> cut) => cut.InvokeAsync(() =>
        cut.FindComponents<Stub<EmptyState>>() is [var empty] ? empty.Instance.Parameters.Get(e => e.Title) : null)
        .GetAwaiter().GetResult();

    [Test]
    public async Task A_Start_That_Fails_Tells_The_Helm()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();

        api.Answer.SetException(new InvalidOperationException("no track"));

        await Eventually.Is(() => toasts.Shown.Count > 0);
        await Assert.That(toasts.Shown.Single().Message).Contains("Show the history failed");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Page_That_Has_Left_Says_Nothing_About_Its_Start(bool cancelled)
    {
        var api = new PendingTrackApi { Deaf = !cancelled };
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();
        await ctx.DisposeComponentsAsync();
        await Assert.That(api.Token.IsCancellationRequested).IsTrue();

        // The answer is taken up on the renderer, before the call returns.
        await ctx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            if (cancelled) api.Answer.SetCanceled(api.Token);
            else api.Answer.SetException(new InvalidOperationException("no track"));
        });

        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Late_Answer_Of_A_Cancelled_Load_Changes_Nothing()
    {
        var gl = new FakeGlBridge();
        var api = new PendingTrackApi { Deaf = true };
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);

        var load = LoadAsync(cut);
        await LoadAsync(cut);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok([]));
        await load;

        await Assert.That(Lines(gl)).IsEqualTo(1);
        await Assert.That(cut.FindAll(".history-scrub").Count).IsEqualTo(1);
        await Assert.That(((FakeToastService)ctx.Services.GetRequiredService<IToastService>()).Shown).IsEmpty();
    }

    [Test]
    public async Task The_Map_Element_Reads_Ready_Once_The_Map_Drew_And_The_Trip_Load_Ended()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi());

        var cut = ctx.Render<History>();
        string? Ready() => cut.Find("#historyMapDiv").GetAttribute("data-map-ready");
        await Eventually.Is(() => gl.Events is not null);
        await Assert.That(Ready()).IsEqualTo("0");

        gl.Frame();
        await Eventually.Is(() => Ready() == "1");
    }

    [Test]
    public async Task The_Map_Takes_Night_Mode_At_The_Start_And_On_Each_Change()
    {
        var settings = new FakeSettings { NightMode = true };
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi(), settings);
        var cut = ctx.Render<History>();
        bool Dimmed()
        {
            gl.Frame();
            return gl.SlotMatrices.TryGetValue(SceneSlot.BaseCharts, out var m)
                && !m.AsSpan().SequenceEqual(ColorMatrixLayout.Identity);
        }

        await Eventually.Is(() => gl.Events is not null && Dimmed());
        await cut.InvokeAsync(() => { settings.NightMode = false; settings.InvokeOnSettingsChanged(); });
        await Assert.That(Dimmed()).IsFalse();
        await cut.InvokeAsync(() => { settings.NightMode = true; settings.InvokeOnSettingsChanged(); });
        await Assert.That(Dimmed()).IsTrue();
    }

    [Test]
    public async Task The_Map_Takes_The_Chart_Theme_At_The_Start_And_On_Each_Change()
    {
        var settings = new FakeSettings { ChartTheme = ChartThemeChoice.HighContrast };
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi(), settings);
        var cut = ctx.Render<History>();

        await Eventually.Is(() => gl.CanvasTheme == ChartThemeKind.HighContrast);
        await cut.InvokeAsync(() => { settings.ChartTheme = ChartThemeChoice.Light; settings.InvokeOnSettingsChanged(); });
        await Assert.That(gl.CanvasTheme).IsEqualTo(ChartThemeKind.Light);
    }

    [Test]
    public async Task Page_Left_While_The_Renderer_Loads_Lets_It_Go_And_Starts_Nothing()
    {
        var load = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ctx = NewContext(() => load.Task, UnusedService<ITrackApi>(), UnusedService<IChartApi>());

        var cut = ctx.Render<History>();
        // The readiness hook (MapReadyHook) is on the map element from the
        // first render.
        await Assert.That(cut.Find("#historyMapDiv").GetAttribute("data-map-ready")).IsEqualTo("0");
        await ctx.DisposeComponentsAsync();

        var gl = new FakeGlBridge();
        load.SetResult(gl);
        await Eventually.Is(() => gl.Log.Count > 0);

        // Let go only: the map was never created on the dead page.
        await Assert.That(gl.Log).IsEquivalentTo(["unmount"]);
        await Assert.That(gl.MountedIn).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Map_That_Cannot_Draw_Says_So_And_The_Trips_Stay_Usable(bool drewFirst)
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(
            drewFirst ? Loaded(gl) : () => Task.FromException<IGlBridge>(new InvalidOperationException("no WebGL2")),
            new OneTripApi(), new FakeChartApi());
        var nav = ctx.Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>();
        var cut = ctx.Render<History>();
        const string Notice = "[data-ona-chart-unavailable]";
        if (drewFirst)
        {
            await Eventually.Is(() => gl.Events is not null);
            gl.Frame();
            await Assert.That(cut.FindAll(Notice).Count).IsEqualTo(0);
            gl.Events!.OnRendererFailed(gl.Clock);
        }

        await Eventually.Is(() => cut.FindAll(Notice).Count == 1);
        await Assert.That(cut.Find(Notice).TextContent).Contains(drewFirst ? "The chart stopped" : "could not be loaded");
        // Nothing useful is under it: the only button reloads.
        await Assert.That(cut.FindAll(Notice + " button").Select(b => b.TextContent.Trim())).IsEquivalentTo(["Reload"]);
        await Eventually.Is(() => cut.FindAll(".segmented label").Any(l => l.TextContent.Trim() == "Table"));
        await cut.ChooseAsync("Table");
        await Eventually.Is(() => cut.FindAll(".history-trip-row").Count == 1);
        await Assert.That(nav.History.Any(h => h.Options.ForceLoad)).IsFalse();
    }

    [Test]
    public async Task A_Map_That_Draws_Again_Takes_The_Notice_Away()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi());
        var cut = ctx.Render<History>();
        const string Notice = "[data-ona-chart-unavailable]";
        await Eventually.Is(() => gl.Events is not null);
        gl.Settle();
        gl.Events!.OnRendererFailed(gl.Clock);
        await Eventually.Is(() => cut.FindAll(Notice).Count == 1);

        gl.LoseContext();
        gl.RestoreContext();
        gl.Settle();

        await Eventually.Is(() => cut.FindAll(Notice).Count == 0);
    }

    [Test]
    public async Task The_Chart_Picker_Follows_The_Map_And_Keeps_Its_Choice_Under_The_Table()
    {
        SignalkChart[] charts = [HistoryChartsTests.Chart("fiji", 170, -25, -170, -10), HistoryChartsTests.Chart("solent", -2, 50, -1, 51)];
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi(charts));
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);
        bool Hidden() => cut.Find(".history-controls").HasAttribute("hidden");
        async Task<string> ListedAsync(double south, double west, double north, double east)
        {
            await cut.InvokeAsync(() => cut.Instance.OnHistoryViewportChanged(south, west, north, east));
            return string.Join(",", cut.FindAll(".history-charts-item").Select(row =>
                row.TextContent.Trim() + (row.QuerySelector("input")!.HasAttribute("checked") ? " on" : "")));
        }
        await cut.InvokeAsync(() => cut.Instance.OnHistoryViewportChanged(-19, 176, -17, 179));
        cut.Render();
        await TapAsync(cut, "Charts (0 / 1)");
        await Assert.That(await ListedAsync(-19, 176, -17, 179)).IsEqualTo("fiji");
        await cut.InvokeAsync(() => cut.Find(".history-charts-item input").ChangeAsync(new() { Value = true }));

        await cut.ChooseAsync("Table");
        await Assert.That(Hidden()).IsTrue();
        await cut.ChooseAsync("Map");

        await Assert.That(Hidden()).IsFalse();
        await Assert.That(await ListedAsync(50.2, -1.8, 50.8, -1.2)).IsEqualTo("fiji on,solent");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Trip_Opened_On_The_Map_Fills_It(bool fromItsDetail)
    {
        var gl = new FakeGlBridge();
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi(
            HistoryChartsTests.Chart("first", 7, 46, 9, 48), HistoryChartsTests.Chart("second", 7, 49, 9, 51)));
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        TrackPoint[] track = [.. Trip(47).Select(p => p with { Timestamp = p.Timestamp.AddHours(-5) }), .. Trip(50)];
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(track));
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 2);
        await TapAsync(cut, "Charts (0 / 2)");
        await cut.ChooseAsync("Table");

        if (fromItsDetail)
        {
            await cut.InvokeAsync(() => cut.FindAll(".history-trip-row")[1].ClickAsync(new()));
            var detail = cut.FindComponent<Stub<TripDetailPanel>>().Instance.Parameters;
            await cut.InvokeAsync(() => detail.Get(p => p.OnOpenOnMap).InvokeAsync());
        }
        else await cut.InvokeAsync(() => cut.FindAll(".history-trip-actions button").Last(b => b.TextContent == "Show").ClickAsync(new()));

        await Assert.That(cut.FindAll(".history-table-view")).IsEmpty();
        await Assert.That(cut.FindComponents<Stub<TripDetailPanel>>()).IsEmpty();
        gl.Settle();
        await Eventually.Is(() => string.Join(",", cut.FindAll(".history-charts-item").Select(row => row.TextContent.Trim())) == "second");
    }

    [Test]
    public async Task The_Map_Reads_Its_Colours_Again_Once_The_Page_Has_Its_Theme_Classes()
    {
        var gl = new FakeGlBridge();
        var theme = new PageTheme();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi(), pageTheme: theme);
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null);
        int Reads() => gl.Log.Count(c => c == "pageTheme");

        int before = Reads();
        await cut.InvokeAsync(theme.Announce);
        await Assert.That(Reads()).IsGreaterThan(before);

        await ctx.DisposeComponentsAsync();
        int left = Reads();
        theme.Announce();
        await Assert.That(Reads()).IsEqualTo(left);
    }

    [Test]
    public async Task The_Names_Take_The_Big_Type_At_The_Start_And_On_Each_Change()
    {
        var settings = new FakeSettings { BigType = true };
        // Where the page opens without a position of the boat.
        var at = OnaPlotter.Engine.Projection.ToWorld(47.4, 8.5);
        var gl = new FakeGlBridge
        {
            TileFile = t =>
            {
                int x = (int)Math.Round((at.X * (1 << t.Z) - t.X) * 4096), y = (int)Math.Round((at.Y * (1 << t.Z) - t.Y) * 4096);
                var tile = new Engine.Vector.MvtWriter();
                if (x is >= 0 and < 4096 && y is >= 0 and < 4096)
                    tile.Layer("place", l => l.Points([x, y], ("class", "city"), ("rank", 1), ("name", "Zug")));
                return tile.ToArray();
            },
        };
        var vector = ApiTestHelpers.VectorBase(settings, ApiTestHelpers.MockClient(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("""{"tiles":["https://tiles.example/{z}/{x}/{y}.pbf"]}"""),
        }));
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi(), settings, vectorBase: vector);
        var cut = ctx.Render<History>();
        // The name's height once drawn anew.
        async Task<int> Height(int but = 0)
        {
            int height = but;
            await Eventually.Is(() =>
            {
                if (gl.Events is null) return false;
                gl.Settle(5000);
                gl.Clock += OnaPlotter.Engine.MapFrame.RingSettleMs;
                if (gl.FrameRequested) gl.Frame();
                height = gl.MapNameSlots.LastOrDefault(s => s.Text == "Zug").H;
                return height != 0 && height != but;
            });
            return height;
        }

        int big = await Height();
        await cut.InvokeAsync(() => { settings.BigType = false; settings.InvokeOnSettingsChanged(); });
        await Assert.That(await Height(big)).IsLessThan(big);
    }

    [Test]
    public async Task A_Map_That_Failed_To_Start_Asks_For_No_Address()
    {
        var settings = new FakeSettings();
        int requests = 0;
        var vector = ApiTestHelpers.VectorBase(settings, ApiTestHelpers.MockClient(_ =>
        {
            requests++;
            throw new System.Net.Http.HttpRequestException("no internet");
        }));
        await using var ctx = NewContext(Loaded(new FakeGlBridge { ThrowOnMount = true }), new OneTripApi(), new FakeChartApi(),
            settings, vectorBase: vector);
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll("#historyMapDiv[data-map-ready]").Count == 1 || cut.Markup.Contains("unavailable", StringComparison.OrdinalIgnoreCase));

        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    public async Task The_Page_Draws_The_Vector_Base_Map_And_Asks_For_Its_Address_Only_While_It_Is_There()
    {
        var gl = new FakeGlBridge();
        var settings = new FakeSettings();
        int requests = 0;
        var vector = ApiTestHelpers.VectorBase(settings, ApiTestHelpers.MockClient(_ =>
        {
            requests++;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("""{"tiles":["https://tiles.example/{z}/{x}/{y}.pbf"]}"""),
            };
        }));
        await using (var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi(), settings, vectorBase: vector))
        {
            ctx.Render<History>();

            await Eventually.Is(() => gl.Sources.Values.Contains("https://tiles.example/{z}/{x}/{y}.pbf"));
            await Assert.That(requests).IsEqualTo(1);
            await ctx.DisposeComponentsAsync();
        }
        // The chart has it switched off, so nothing asks any more: a new hold
        // starts over.
        using (vector.Hold()) await Eventually.Is(() => requests == 2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_Open_Trip_Keeps_Its_Points_Through_A_Render_And_Closes_On_A_New_Result(bool empty)
    {
        var gl = new FakeGlBridge();
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));
        await cut.InvokeAsync(() => cut.Find(".history-trip-row").ClickAsync(new()));
        ArraySegment<TrackPoint> Shown() =>
            cut.FindComponent<Bunit.TestDoubles.Stub<TripDetailPanel>>().Instance.Parameters.Get(p => p.Points);

        var opened = Shown();
        await Assert.That(opened.Count).IsEqualTo(60);
        cut.Render();
        await Assert.That(Shown() == opened).IsTrue();

        var load = LoadAsync(cut);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(empty ? [] : Trip(50)));
        await load;
        await Assert.That(cut.FindComponents<Bunit.TestDoubles.Stub<TripDetailPanel>>()).IsEmpty();
    }

    [Test]
    public async Task A_Tap_On_Load_While_The_Chart_List_Is_Out_Is_The_Only_Request()
    {
        var api = new PendingTrackApi();
        var charts = new HeldChartApi();
        var load = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ctx = NewContext(() => load.Task, api, charts);
        var cut = ctx.Render<History>();

        // Asked for while the map's module is still on its way.
        var tap = LoadAsync(cut);
        var gl = new FakeGlBridge();
        load.SetResult(gl);
        await Eventually.Is(() => charts.Asked);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));
        await tap;
        await cut.InvokeAsync(() => charts.Answer.SetResult([]));

        await Assert.That(api.Requests).IsEqualTo(1);
        await Assert.That(api.Token.IsCancellationRequested).IsFalse();
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);
    }

    [Test]
    public async Task The_First_Load_Does_Not_Wait_For_The_Chart_List()
    {
        var api = new PendingTrackApi();
        var charts = new HeldChartApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, charts);

        ctx.Render<History>();

        await Eventually.Is(() => api.Requests == 1);
        await Assert.That(charts.Answer.Task.IsCompleted).IsFalse();
    }

    private sealed class HeldChartApi : IChartApi
    {
        public TaskCompletionSource<ChartAnswer> Answer { get; } = new();
        public bool Asked { get; private set; }
        public Task<ChartAnswer> GetAllAsync(CancellationToken ct = default)
        {
            Asked = true;
            return Answer.Task;
        }
        public SignalkChart? Read(string id, System.Text.Json.JsonElement value) => null;
        public IReadOnlyList<SignalkChart> BuiltIns => [];
        public event Action? BuiltInsChanged { add { } remove { } }
    }

    [Test]
    public async Task The_Open_Trip_Acts_On_Itself_And_Closes()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var asked = new FakeConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(asked);
        var files = ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        files.Mode = JSRuntimeMode.Loose;
        // The share service takes its module when it is made, so it is made after the setup.
        ctx.Services.AddSingleton(sp => new ShareService(ctx.JSInterop.JSRuntime, sp.GetRequiredService<IToastService>()));
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));
        await cut.InvokeAsync(() => cut.Find(".history-trip-row").ClickAsync(new()));
        var detail = cut.FindComponent<Stub<TripDetailPanel>>().Instance.Parameters;

        await cut.InvokeAsync(() => detail.Get(p => p.OnSave).InvokeAsync());
        await Assert.That(asked.LastMessage).StartsWith("Save this trip (59m00s");
        await cut.InvokeAsync(() => detail.Get(p => p.OnExport).InvokeAsync());
        await Assert.That(asked.LastMessage).IsEqualTo("Export this trip as which format?");
        await cut.InvokeAsync(() => detail.Get(p => p.OnShare).InvokeAsync());
        await Assert.That(files.Invocations["shareOrCopy"].Count).IsEqualTo(1);
        await cut.InvokeAsync(() => detail.Get(p => p.OnClose).InvokeAsync());

        await Assert.That(cut.FindComponents<Stub<TripDetailPanel>>()).IsEmpty();
    }

    [Test]
    public async Task The_Page_Is_Used_While_Its_Map_Is_Still_On_The_Way()
    {
        var load = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new FakeSettings();
        var api = new PendingTrackApi();
        await using var ctx = NewContext(() => load.Task, api, new FakeChartApi(), settings);
        var signalk = ctx.Services.GetRequiredService<SignalkClient>();
        var cut = ctx.Render<History>();
        await cut.InvokeAsync(() => signalk.ProcessMessage(Fix(47)));
        var tap = LoadAsync(cut);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));
        await tap;

        await cut.InvokeAsync(() => { settings.NightMode = true; settings.InvokeOnSettingsChanged(); });
        await TapAsync(cut, "Boat");
        await cut.InvokeAsync(() => cut.Find(".history-scrub").InputAsync(new() { Value = "5" }));
        await cut.ChooseAsync("Table");
        await cut.InvokeAsync(() => cut.FindAll(".history-trip-actions button").Last(b => b.TextContent == "Show").ClickAsync(new()));

        var gl = new FakeGlBridge();
        load.SetResult(gl);
        await Eventually.Is(() => gl.Events is not null);
        // Behind the rest of the map's start: a frame of the test's would else run into it.
        await cut.InvokeAsync(() => { });
        await Eventually.Is(() => Lines(gl) == 1);
        await Assert.That(cut.Find(".history-scrub").GetAttribute("value")).IsEqualTo("5");
    }

    [Test]
    public async Task The_Map_Opens_On_The_Boat_And_A_Tap_Of_A_Trip_That_Is_Not_There_Opens_Nothing()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi());
        ctx.Services.GetRequiredService<SignalkClient>().ProcessMessage(Fix(50));

        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null);
        await cut.InvokeAsync(() => cut.Instance.OpenTripDetailFromMap(0));
        await cut.InvokeAsync(() => cut.Instance.OpenTripDetailFromMap(-1));

        await Assert.That(ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
        await Assert.That(cut.FindComponents<Stub<TripDetailPanel>>()).IsEmpty();
        await cut.InvokeAsync(async () =>
        {
            gl.Settle();
            gl.Pointer(PointerEventType.Move, 1, gl.Width / 2, gl.Height / 2, PointerKind.Mouse, buttons: 0);
            gl.Settle();
            await Assert.That(gl.Tooltip).IsEqualTo(HistoryMap.BoatTooltip);
        });
    }

    [Test]
    public async Task Without_A_Fix_The_Boat_Button_Does_Nothing()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null);

        await TapAsync(cut, "Boat");

        await Assert.That(Markers(gl)).IsEqualTo(0);
    }

    [Test]
    public async Task A_Failure_Without_A_Reason_Says_So_Where_The_Former_Track_Stays()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));

        var load = LoadAsync(cut);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Fail(null, 500));
        await load;

        await Assert.That(toasts.Shown.Single().Message).Contains("former one stays: no reason given");
    }

    private static Task LoadAsync(IRenderedComponent<History> cut) => cut.InvokeAsync(() =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() is "Load" or "Cancel").ClickAsync(new()));

    private static Task AnswerAsync(IRenderedComponent<History> cut, PendingTrackApi api, ApiResult<TrackPoint[]> answer) =>
        cut.InvokeAsync(() => api.Answer.SetResult(answer));

    private static int Lines(FakeGlBridge gl)
    {
        gl.Settle();
        return gl.DrawOrder.Count(h => gl.Batches[h].Kind == BatchKind.Lines);
    }

    private static int Markers(FakeGlBridge gl)
    {
        gl.Settle();
        return gl.DrawOrder.Count(h => gl.Batches[h] is { Slot: SceneSlot.Icons, Kind: BatchKind.TexturedQuads });
    }

    [Test]
    public async Task A_Window_Without_Points_Clears_The_Chart_And_A_Failed_Load_Does_Not()
    {
        var gl = new FakeGlBridge();
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi());
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok(Trip(47)));
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);
        await Assert.That(Markers(gl)).IsEqualTo(1);

        var load = LoadAsync(cut);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Fail("no luck", 500));
        await load;
        await Assert.That((Lines(gl), Markers(gl))).IsEqualTo((1, 1));
        await Assert.That(toasts.Shown.Single().Message).Contains("former one stays: no luck");
        await Assert.That(cut.FindAll(".history-scrub").Count).IsEqualTo(1);

        load = LoadAsync(cut);
        ((FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromSeconds(30));
        await load;
        await Assert.That((Lines(gl), Markers(gl))).IsEqualTo((1, 1));

        load = LoadAsync(cut);
        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok([]));
        await load;
        await Assert.That((Lines(gl), Markers(gl))).IsEqualTo((0, 0));
        await Assert.That(EmptyTitle(cut)).IsEqualTo("No track data for this window");
    }

    [Test]
    [Arguments("history")]
    [Arguments("history?view=table")]
    public async Task While_Loading_The_Page_Says_So_And_Claims_No_Empty_Window(string link)
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(link);
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);

        await Assert.That(cut.Find(".history-status .loading-state-label").TextContent).IsEqualTo("Loading track...");
        await Assert.That(cut.FindComponents<Stub<EmptyState>>()).IsEmpty();

        await AnswerAsync(cut, api, ApiResult<TrackPoint[]>.Ok([]));
        await Eventually.Is(() => EmptyTitle(cut) == "No track data for this window");
        await Assert.That(cut.FindAll(".loading-state")).IsEmpty();
    }

    [Test]
    public async Task A_Cancelled_First_Load_Claims_Nothing_About_The_Window()
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Requests == 1);

        await LoadAsync(cut);

        await Eventually.Is(() => EmptyTitle(cut) == "Pick a timespan and tap Load");
        await Assert.That(api.Token.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task A_Table_Of_Points_That_Make_No_Trip_Says_So()
    {
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), new OneTripApi { Step = TimeSpan.FromHours(4) }, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");

        var cut = ctx.Render<History>();

        await Eventually.Is(() => EmptyTitle(cut) == "No trips in this window");
    }

    [Test]
    [Arguments("1h", 60)]
    [Arguments("2m", 5)]
    public async Task A_Link_Gives_The_Resolution_If_It_Is_One_Of_The_Choices(string wanted, int minutes)
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"history?resolution={wanted}");

        ctx.Render<History>();

        await Eventually.Is(() => api.Requests == 1);
        await Assert.That(api.Asked.Resolution).IsEqualTo(TimeSpan.FromMinutes(minutes));
    }

    [Test]
    public async Task The_Boat_Marker_Follows_The_Boat_And_Says_When_The_Fix_Is_Old()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi());
        var time = (FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>();
        var signalk = ctx.Services.GetRequiredService<SignalkClient>();
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null);
        await Assert.That(Markers(gl)).IsEqualTo(0).Because("there is no fix yet");

        Task FixAsync(double latitude, double longitude = 8) =>
            cut.InvokeAsync(() => signalk.ProcessMessage(Fix(latitude, longitude)));
        // Centred on the boat, where the pointer then is.
        string? Hovered()
        {
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Boat").Click();
            gl.Settle();
            gl.Pointer(PointerEventType.Move, 1, gl.Width / 2, gl.Height / 2, PointerKind.Mouse, buttons: 0);
            gl.Settle();
            return gl.Tooltip;
        }
        WorldPoint Boat()
        {
            gl.Settle();
            return gl.DrawOrder.Select(h => gl.Batches[h]).Single(b => b is { Slot: SceneSlot.Icons, Kind: BatchKind.TexturedQuads }).Origin;
        }

        await FixAsync(47);
        await Assert.That(Boat().Y).IsEqualTo(OnaPlotter.Engine.Projection.ToWorld(47, 8).Y).Within(1e-6);
        await cut.InvokeAsync(async () => await Assert.That(Hovered()).IsEqualTo(HistoryMap.BoatTooltip));

        // Not on every delta, but again a few seconds later.
        await FixAsync(47.01);
        await Assert.That(Boat().Y).IsEqualTo(OnaPlotter.Engine.Projection.ToWorld(47, 8).Y).Within(1e-6);
        time.Advance(TimeSpan.FromSeconds(3));
        await FixAsync(47.02);
        await Assert.That(Boat().Y).IsEqualTo(OnaPlotter.Engine.Projection.ToWorld(47.02, 8).Y).Within(1e-6);

        // A boat that lies still is not drawn again; one that moves due east is.
        time.Advance(TimeSpan.FromSeconds(3));
        gl.Settle();
        int drawn = gl.Log.Count;
        await FixAsync(47.02);
        gl.Settle();
        await Assert.That(gl.Log.Count).IsEqualTo(drawn);
        await FixAsync(47.02, 8.01);
        await Assert.That(Boat().X).IsEqualTo(OnaPlotter.Engine.Projection.ToWorld(47.02, 8.01).X).Within(1e-6);

        // No delta tells of a fix that goes stale.
        await cut.InvokeAsync(async () => await Assert.That(Hovered()).IsEqualTo(HistoryMap.BoatTooltip));
        time.Advance(TimeSpan.FromMinutes(5));
        await Eventually.Is(() => gl.Tooltip == HistoryMap.LastBoatTooltip);

        await ctx.DisposeComponentsAsync();
        var left = gl.Log.Count;
        await ctx.Renderer.Dispatcher.InvokeAsync(() => signalk.ProcessMessage(Fix(48)));
        await Assert.That(gl.Log.Count).IsEqualTo(left);
    }

    private static string Fix(double latitude, double longitude = 8) =>
        """{"context":"vessels.self","updates":[{"values":[{"path":"navigation.position","value":{"latitude":"""
        + latitude.ToString(CultureInfo.InvariantCulture) + ""","longitude":"""
        + longitude.ToString(CultureInfo.InvariantCulture) + "}}]}]}";

    private static Task TapAsync(IRenderedComponent<History> cut, string button) => cut.InvokeAsync(() =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == button).ClickAsync(new()));

    private static WorldPoint PlaybackMarker(FakeGlBridge gl)
    {
        gl.Settle();
        return gl.DrawOrder.Select(h => gl.Batches[h]).Single(b => b is { Slot: SceneSlot.Icons, Kind: BatchKind.TexturedQuads }).Origin;
    }

    [Test]
    public async Task Playback_Moves_The_Marker_Without_A_Render_Of_The_Page()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi());
        var time = (FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>();
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);
        await TapAsync(cut, "Play");
        var start = PlaybackMarker(gl);
        // The open trip is rendered whenever the page is.
        await cut.InvokeAsync(() => cut.Instance.OpenTripDetailFromMap(0));
        var trip = cut.FindComponent<Stub<TripDetailPanel>>();
        int renders = trip.RenderCount;

        time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(cut.Find(".history-scrub").GetAttribute("value")).IsEqualTo("5");
        await Assert.That(PlaybackMarker(gl).Y).IsLessThan(start.Y);
        await Assert.That(trip.RenderCount).IsEqualTo(renders);
    }

    [Test]
    public async Task Playback_Rests_In_The_Table_View_And_Keeps_Its_Place_And_Speed()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi());
        var time = (FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>();
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);
        await cut.InvokeAsync(() => cut.Find("[aria-label='Playback speed']").ChangeAsync(new() { Value = "10" }));
        await TapAsync(cut, "Play");
        time.Advance(TimeSpan.FromMilliseconds(200));

        await cut.ChooseAsync("Table");
        var left = PlaybackMarker(gl);
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(PlaybackMarker(gl)).IsEqualTo(left);
        await cut.ChooseAsync("Map");

        await Assert.That(cut.Find(".history-scrub").GetAttribute("value")).IsEqualTo("10");
        await Assert.That(cut.Find("[aria-label='Playback speed']").GetAttribute("value")).IsEqualTo("10");
        await Assert.That(cut.FindAll("button").Count(b => b.TextContent == "Play")).IsEqualTo(1);
    }

    [Test]
    public async Task Another_Track_Is_Played_From_Its_Start()
    {
        var gl = new FakeGlBridge();
        var api = new OneTripApi();
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi());
        var time = (FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>();
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);
        await TapAsync(cut, "Play");
        time.Advance(TimeSpan.FromSeconds(1));

        api.StartLatitude = 50;
        await LoadAsync(cut);
        time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(cut.Find(".history-scrub").GetAttribute("value")).IsEqualTo("0");
        await Assert.That(PlaybackMarker(gl).Y).IsEqualTo(OnaPlotter.Engine.Projection.ToWorld(50, 8).Y).Within(1e-6);
    }

    [Test]
    public async Task Points_With_Gaps_All_Around_Them_Leave_No_Trip_On_The_Map()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi { Step = TimeSpan.FromHours(4) }, new FakeChartApi());
        ctx.Services.GetRequiredService<HistoryPageState>().Resolution = "4h";
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && Lines(gl) == 1);

        await cut.InvokeAsync(() => cut.Find("[aria-label='Sampling resolution']").ChangeAsync(new() { Value = "5m" }));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Load").ClickAsync(new()));

        await Eventually.Is(() => Lines(gl) == 0);
    }

    // The order of a stored item's actions (ItemActions).
    [Test]
    public async Task A_Trips_Actions_Stand_In_The_Apps_Order()
    {
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), new OneTripApi(), new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll(".history-trip-row").Count == 1);

        var read = cut.FindAll(".history-trip-actions button").Select(b => b.TextContent);

        await Assert.That(string.Join("|", read)).IsEqualTo("Show|Save|Share|Export");
    }

    [Test]
    [Arguments("Save")]
    [Arguments("Export")]
    public async Task A_Load_While_The_Helm_Is_Asked_Does_Not_Change_The_Trip_They_Chose(string action)
    {
        var api = new OneTripApi();
        var routes = new FakeRouteApi { CreateHook = FakeRouteApi.Stores };
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi(), routes: routes);
        var files = ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        files.Mode = JSRuntimeMode.Loose;
        var asked = (ConfirmationService)ctx.Services.GetRequiredService<IConfirmationService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll(".history-trip-row").Count == 1);

        var done = cut.InvokeAsync(() => cut.FindAll(".history-trip-actions button").Single(b => b.TextContent == action).ClickAsync(new()));
        api.StartLatitude = 50;
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Load").ClickAsync(new()));
        if (asked.Pending is ChoiceQuestion) asked.Pick("GeoJSON");
        else asked.Resolve(true);
        await done;

        if (action == "Save") await Assert.That(routes.CreatedLatLon[0][0]).IsEqualTo(47);
        else await Assert.That((string)files.Invocations["triggerFileDownload"].Single().Arguments[1]!).Contains("47.002");
    }

    [Test]
    public async Task Another_Unit_Is_In_The_Table_And_In_The_Trips_Tooltip_On_The_Map()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi());
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && cut.FindAll(".segmented label").Any(l => l.TextContent.Trim() == "Table"));
        // The trip runs through the middle of the map that shows all of it.
        gl.Settle();
        await Eventually.Is(() => Tooltip().Contains("7.8"));
        units.Set(UnitSystem.ImperialUs);
        await Eventually.Is(() => Tooltip().Contains("mph"));
        await Assert.That(ShownUnits.InOnasOwnUnits(Tooltip())).IsEmpty();
        units.Set(UnitSystem.NauticalMetric);

        await cut.ChooseAsync("Table");
        await Eventually.Is(() => cut.FindAll(".history-trip-row").Count > 0);
        string Tooltip()
        {
            gl.Pointer(PointerEventType.Move, 1, 10, 10, PointerKind.Mouse, buttons: 0);
            gl.Settle();
            gl.Pointer(PointerEventType.Move, 1, gl.Width / 2.0, gl.Height / 2.0, PointerKind.Mouse, buttons: 0);
            gl.Settle();
            return gl.Tooltip ?? "";
        }
        string Row() => cut.Find(".history-trip-row").TextContent;
        await Assert.That(Row()).Contains("7.8 kn");

        units.Set(UnitSystem.ImperialUs);

        await Eventually.Is(() => Row().Contains("8.9 mph"));
        await Assert.That(Row()).Contains(" mi");
    }
}
