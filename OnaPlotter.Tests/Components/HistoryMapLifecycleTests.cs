using System.Reflection;
using Bunit;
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
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the History page's ownership of its map: a page left while the
/// renderer still loads lets it go when it arrives and starts nothing on
/// it, and an engine that cannot draw says so in the map area while the
/// trips stay usable. Also pins the points an open trip panel is given.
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
        FakeSettings? settings = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.ComponentFactories.AddStub<EmptyState>();
        ctx.ComponentFactories.AddStub<TripDetailPanel>();

        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        settings ??= new FakeSettings();
        var toasts = new FakeToastService();
        var baseUrl = new FakeBaseUrl();
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(), new TrackBuffer(),
            new AisStore(), new HttpClient(), settings, new ServerNotificationStore(), new AtonStore(),
            new RadarStateStore(time), time);

        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton(trackApi);
        ctx.Services.AddSingleton(chartApi);
        ctx.Services.AddSingleton(new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
            new FakeRegionApi(), signalk, NullLogger<ResourceStore>.Instance));
        ctx.Services.AddSingleton<ISignalKBaseUrl>(baseUrl);
        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton<IConfirmationService>(new ConfirmationService());
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new HistoryPageState(time));
        ctx.Services.AddSingleton<ILogger<History>>(NullLogger<History>.Instance);
        ctx.Services.AddSingleton(sp => new MapEngineFactory(toasts, NullLogger<MapEngineFactory>.Instance,
            sp.GetRequiredService<NavigationManager>(), new SwitchableRadarOverlayHost(), new MapSurfacesHolder(),
            loadGl: _ => loadGl()));
        return ctx;
    }

    private static Func<Task<IGlBridge>> Loaded(FakeGlBridge gl) => () => Task.FromResult<IGlBridge>(gl);

    /// <summary>An hour under way, from <see cref="StartLatitude"/>.</summary>
    private sealed class OneTripApi : ITrackApi
    {
        public double StartLatitude { get; set; } = 47;

        public Task<double[][]?> GetServerTrackAsync(string timespan = "1d", string resolution = "1m", CancellationToken ct = default)
            => Task.FromResult<double[][]?>(null);

        public Task<TrackPoint[]?> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, string? timespan,
            string resolution = "30s", TrackBbox? bbox = null, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
            => Task.FromResult<TrackPoint[]?>([.. Enumerable.Range(0, 60).Select(i =>
                new TrackPoint(TestClock.FixedUtcNow.AddMinutes(i - 60), StartLatitude + i * 0.002, 8, 4, null, null, null, null, null, null))]);
    }

    /// <summary>A server without track history.</summary>
    private sealed class NoTrackApi : ITrackApi
    {
        public Task<double[][]?> GetServerTrackAsync(string timespan = "1d", string resolution = "1m", CancellationToken ct = default)
            => Task.FromResult<double[][]?>(null);

        public Task<TrackPoint[]?> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, string? timespan,
            string resolution = "30s", TrackBbox? bbox = null, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
            => Task.FromResult<TrackPoint[]?>(null);
    }

    [Test]
    public async Task The_Map_Element_Reads_Ready_Once_The_Map_Drew_And_The_Trip_Load_Ended()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new NoTrackApi(), new FakeChartApi());

        var cut = ctx.Render<History>();
        string? Ready() => cut.Find("#historyMapDiv").GetAttribute("data-map-ready");
        await WaitUntilAsync(() => gl.Events is not null);
        await Assert.That(Ready()).IsEqualTo("0");

        gl.Frame();
        await WaitUntilAsync(() => Ready() == "1");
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

        await WaitUntilAsync(() => gl.Events is not null && Dimmed());
        await cut.InvokeAsync(() => { settings.NightMode = false; settings.InvokeOnSettingsChanged(); });
        await Assert.That(Dimmed()).IsFalse();
        await cut.InvokeAsync(() => { settings.NightMode = true; settings.InvokeOnSettingsChanged(); });
        await Assert.That(Dimmed()).IsTrue();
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
        await WaitUntilAsync(() => gl.Log.Count > 0);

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
            await WaitUntilAsync(() => gl.Events is not null);
            gl.Frame();
            await Assert.That(cut.FindAll(Notice).Count).IsEqualTo(0);
            gl.Events!.OnRendererFailed(gl.Clock);
        }

        await WaitUntilAsync(() => cut.FindAll(Notice).Count == 1);
        await Assert.That(cut.Find(Notice).TextContent).Contains(drewFirst ? "stopped and could not restart" : "could not start");
        // Nothing useful is under it: the only button reloads.
        await Assert.That(cut.FindAll(Notice + " button").Select(b => b.TextContent.Trim())).IsEquivalentTo(["Reload"]);
        await WaitUntilAsync(() => cut.FindAll("button").Any(b => b.TextContent.Trim() == "Table"));
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Table").ClickAsync(new());
        await WaitUntilAsync(() => cut.FindAll(".history-trip-row").Count == 1);
        await Assert.That(nav.History.Any(h => h.Options.ForceLoad)).IsFalse();
    }

    [Test]
    public async Task A_Map_That_Draws_Again_Takes_The_Notice_Away()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(Loaded(gl), new OneTripApi(), new FakeChartApi());
        var cut = ctx.Render<History>();
        const string Notice = "[data-ona-chart-unavailable]";
        await WaitUntilAsync(() => gl.Events is not null);
        gl.Settle();
        gl.Events!.OnRendererFailed(gl.Clock);
        await WaitUntilAsync(() => cut.FindAll(Notice).Count == 1);

        gl.LoseContext();
        gl.RestoreContext();
        gl.Settle();

        await WaitUntilAsync(() => cut.FindAll(Notice).Count == 0);
    }

    [Test]
    public async Task The_Open_Trip_Keeps_Its_Points_Through_A_Render_And_Follows_A_New_Load()
    {
        var gl = new FakeGlBridge();
        var api = new OneTripApi();
        await using var ctx = NewContext(Loaded(gl), api, new FakeChartApi());
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table");
        var cut = ctx.Render<History>();
        await WaitUntilAsync(() => gl.Events is not null && cut.FindAll(".history-trip-row").Count == 1);
        await cut.Find(".history-trip-row").ClickAsync(new());
        IReadOnlyList<TrackPoint> Shown() =>
            cut.FindComponent<Bunit.TestDoubles.Stub<TripDetailPanel>>().Instance.Parameters.Get(p => p.Points);

        var opened = Shown();
        await Assert.That(opened.Count).IsEqualTo(60);
        cut.Render();
        await Assert.That(ReferenceEquals(Shown(), opened)).IsTrue();

        api.StartLatitude = 50;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Load").ClickAsync(new());
        await WaitUntilAsync(() => Shown()[0].Latitude == 50);
        await Assert.That(Shown().Count).IsEqualTo(60);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met within 10 s");
            await Task.Delay(10);
        }
    }
}
