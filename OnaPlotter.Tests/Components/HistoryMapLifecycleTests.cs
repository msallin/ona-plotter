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
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the History page's ownership of its map: a page left while the
/// renderer still loads lets it go when it arrives and starts nothing on
/// it, and an engine that cannot draw says so in the map area while the
/// trips stay usable. Also pins the points an open trip panel is given and
/// what becomes of a trip saved as a route.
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
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(), new TrackBuffer(TimeProvider.System),
            new AisStore(), new HttpClient(), settings, new ServerNotificationStore(), new AtonStore(),
            new RadarStateStore(time, new FakeBaseUrl()), time);

        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton(vectorBase ?? ApiTestHelpers.VectorBase(settings));
        ctx.Services.AddSingleton(pageTheme ?? new PageTheme());
        ctx.Services.AddSingleton(trackApi);
        ctx.Services.AddSingleton(chartApi);
        ctx.Services.AddSingleton(new ResourceStore(routes ?? new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
            new FakeRegionApi(), signalk, NullLogger<ResourceStore>.Instance));
        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton<IConfirmationService>(new ConfirmationService());
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new HistoryPageState(time));
        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton<ILogger<History>>(NullLogger<History>.Instance);
        ctx.Services.AddSingleton(sp => new MapEngineFactory(toasts, NullLogger<MapEngineFactory>.Instance,
            sp.GetRequiredService<NavigationManager>(), new RadarOverlayHost(), new MapSessionHolder(),
            loadGl: _ => loadGl()));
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
            => Task.FromResult(ApiResult<TrackPoint[]>.Ok([.. Enumerable.Range(0, 60).Select(i =>
                new TrackPoint(TestClock.FixedUtcNow + (i - 60) * Step, StartLatitude + i * 0.002, 8, 4, null, null, null, null, null))]));
    }

    /// <summary>A server without track history.</summary>
    private sealed class NoTrackApi : ITrackApi
    {
        public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
            => Task.FromResult(ApiResult<TrackPoint[]>.Fail());
    }

    /// <summary>A server whose answer the test gives.</summary>
    private sealed class PendingTrackApi : ITrackApi
    {
        public TaskCompletionSource<ApiResult<TrackPoint[]>> Answer { get; } = new();
        public CancellationToken Token { get; private set; }
        public (DateTimeOffset? From, TimeSpan? Window, TimeSpan Resolution) Asked { get; private set; }

        public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            Asked = (from, window, resolution);
            Token = ct;
            return Answer.Task.WaitAsync(ct);
        }
    }

    [Test]
    [Arguments(501, "The server has no history provider")]
    [Arguments(500, "Couldn't load the track")]
    [Arguments(null, "No track data for this window")]
    public async Task Without_A_Track_The_Page_Says_Why(int? failedWith, string title)
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        var cut = ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);

        await cut.InvokeAsync(() => api.Answer.SetResult(failedWith is { } status
            ? ApiResult<TrackPoint[]>.Fail("no luck", status) : ApiResult<TrackPoint[]>.Ok([])));

        await Eventually.Is(() => EmptyTitle(cut) == title);
    }

    [Test]
    [Arguments("history", false)]
    [Arguments("history?from=2025-01-01T06:00:00Z&to=2025-01-01T08:00:00Z", true)]
    public async Task The_First_Load_Asks_For_The_Last_Day_Or_The_Range_Of_The_Link(string link, bool range)
    {
        var api = new PendingTrackApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(link);

        ctx.Render<History>();
        await Eventually.Is(() => api.Token.CanBeCanceled);

        await Assert.That(api.Asked).IsEqualTo(range
            ? (new DateTimeOffset(2025, 1, 1, 6, 0, 0, TimeSpan.Zero), null, TimeSpan.FromMinutes(5))
            : (null, TimeSpan.FromDays(1), TimeSpan.FromMinutes(5)));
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
        var api = new PendingTrackApi();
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
        await Eventually.Is(() => cut.FindAll("button").Any(b => b.TextContent.Trim() == "Table"));
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Trim() == "Table").ClickAsync(new()));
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
    public async Task The_Vector_Base_Map_Is_Not_Offered()
    {
        // It is the page's base layer already.
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(),
            new FakeChartApi([.. OnaPlotter.Utilities.BuiltInCharts.All,
                OnaPlotter.Utilities.BuiltInCharts.VectorBase("https://tiles.example/{z}/{x}/{y}.pbf")]));
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll("button").Any(b => b.TextContent.Contains("Charts (")));

        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Contains("Charts (")).ClickAsync(new()));

        await Assert.That(cut.FindAll(".history-charts-item").Select(row => row.TextContent.Trim()))
            .IsEquivalentTo(["OpenStreetMap", "OpenSeaMap"]);
    }

    [Test]
    public async Task The_Charts_In_View_And_Those_Switched_On_Are_Listed()
    {
        static SignalkChart Chart(string name, params double[]? bounds) => new()
        {
            Identifier = name, Name = name, TilemapUrl = $"https://charts/{name}/{{z}}/{{x}}/{{y}}.png", Bounds = bounds,
        };
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), new OneTripApi(),
            new FakeChartApi(Chart("fiji", 170, -25, -170, -10), Chart("solent", -2, 50, -1, 51), Chart("world", null)));
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll("button").Any(b => b.TextContent.Contains("Charts (")));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Contains("Charts (")).ClickAsync(new()));
        IEnumerable<string> Listed() => cut.FindAll(".history-charts-item").Select(row => row.TextContent.Trim());
        Task View(double south, double west, double north, double east) =>
            cut.InvokeAsync(() => cut.Instance.OnHistoryViewportChanged(south, west, north, east));

        await View(-19, 176, -17, 179);
        await Assert.That(Listed()).IsEquivalentTo(["fiji", "world"]);

        await cut.InvokeAsync(() => cut.FindAll(".history-charts-item input")[0].ChangeAsync(new() { Value = true }));
        await View(50.2, -1.8, 50.8, -1.2);
        await Assert.That(Listed()).IsEquivalentTo(["fiji", "solent", "world"]);

        await cut.InvokeAsync(() => cut.FindAll(".history-charts-item input")[0].ChangeAsync(new() { Value = false }));
        await Assert.That(Listed()).IsEquivalentTo(["solent", "world"]);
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
    public async Task The_Open_Trip_Keeps_Its_Points_Through_A_Render_And_Follows_A_New_Load()
    {
        var gl = new FakeGlBridge();
        var api = new OneTripApi();
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => gl.Events is not null && cut.FindAll(".history-trip-row").Count == 1);
        await cut.InvokeAsync(() => cut.Find(".history-trip-row").ClickAsync(new()));
        ArraySegment<TrackPoint> Shown() =>
            cut.FindComponent<Bunit.TestDoubles.Stub<TripDetailPanel>>().Instance.Parameters.Get(p => p.Points);

        var opened = Shown();
        await Assert.That(opened.Count).IsEqualTo(60);
        cut.Render();
        await Assert.That(Shown() == opened).IsTrue();

        api.StartLatitude = 50;
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Load").ClickAsync(new()));
        await Eventually.Is(() => Shown()[0].Latitude == 50);
        await Assert.That(Shown().Count).IsEqualTo(60);
    }

    [Test]
    public async Task Points_With_Gaps_All_Around_Them_Leave_No_Trip_On_The_Map()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi { Step = TimeSpan.FromHours(4) }, new FakeChartApi());
        ctx.Services.GetRequiredService<HistoryPageState>().Resolution = "4h";
        var cut = ctx.Render<History>();
        int Lines()
        {
            gl.Settle();
            return gl.DrawOrder.Count(h => gl.Batches[h].Kind == BatchKind.Lines);
        }
        await Eventually.Is(() => gl.Events is not null && Lines() == 1);

        await cut.InvokeAsync(() => cut.Find("[aria-label='Sampling resolution']").ChangeAsync(new() { Value = "5m" }));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Load").ClickAsync(new()));

        await Eventually.Is(() => Lines() == 0);
    }

    [Test]
    public async Task A_Trip_Whose_Save_Got_No_Answer_Is_One_Route_After_The_Next_Try()
    {
        List<(string Id, string Name)> sent = [];
        bool answers = false;
        var routes = new FakeRouteApi
        {
            CreateHook = (id, name) =>
            {
                sent.Add((id, name));
                var route = new SignalkRoute { Id = id, Name = name };
                return answers
                    ? ResourceWriteResult<SignalkRoute>.Stored(route)
                    : ResourceWriteResult<SignalkRoute>.Failed(route, "timeout", null);
            },
        };
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), new OneTripApi(), new FakeChartApi(), routes: routes);
        var confirmations = new FakeConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(confirmations);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll(".history-trip-row").Count == 1);
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();
        async Task<string> SaveAsync(string name)
        {
            confirmations.AutoPromptValue = name;
            await cut.InvokeAsync(() => cut.FindAll(".trip-action-btn").Single(b => b.TextContent == "Save").ClickAsync(new()));
            return toasts.Shown[^1].Message;
        }

        await Assert.That(await SaveAsync("Out")).Contains("Saving again writes over it");
        answers = true;
        await Assert.That(await SaveAsync("Out and back")).IsEqualTo("Saved as route 'Out and back'");

        await Assert.That(sent).IsEquivalentTo([(sent[0].Id, "Out"), (sent[0].Id, "Out and back")]);
        await Assert.That(Guid.Parse(sent[0].Id).Version).IsEqualTo(4);
    }

    [Test]
    [Arguments("Save")]
    [Arguments("Export")]
    public async Task A_Load_While_The_Helm_Is_Asked_Does_Not_Change_The_Trip_They_Chose(string action)
    {
        var api = new OneTripApi();
        var routes = new FakeRouteApi();
        await using var ctx = NewContext(Loaded(new FakeGlBridge()), api, new FakeChartApi(), routes: routes);
        var files = ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        files.Mode = JSRuntimeMode.Loose;
        var asked = (ConfirmationService)ctx.Services.GetRequiredService<IConfirmationService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await Eventually.Is(() => cut.FindAll(".history-trip-row").Count == 1);

        var done = cut.InvokeAsync(() => cut.FindAll(".trip-action-btn").Single(b => b.TextContent == action).ClickAsync(new()));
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
        await Eventually.Is(() => gl.Events is not null && cut.FindAll("button").Any(b => b.TextContent.Trim() == "Table"));
        // The trip runs through the middle of the map that shows all of it.
        gl.Settle();
        await Eventually.Is(() => Tooltip().Contains("7.8"));
        units.Set(UnitSystem.ImperialUs);
        await Eventually.Is(() => Tooltip().Contains("mph"));
        await Assert.That(ShownUnits.InOnasOwnUnits(Tooltip())).IsEmpty();
        units.Set(UnitSystem.NauticalMetric);

        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Trim() == "Table").ClickAsync(new()));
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

        await Assert.That(Row()).Contains("8.9 mph");
        await Assert.That(Row()).Contains(" mi");
    }
}
