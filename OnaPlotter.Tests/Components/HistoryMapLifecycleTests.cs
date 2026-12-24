using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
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
/// Pins the History page's ownership of its map module: a page left
/// while the module is still importing releases the module when the
/// import lands and starts nothing on it, and a failed engine is not
/// replaced under an open dialog. Also pins the points an open trip
/// panel is given.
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

    /// <summary>The History module: counts calls and disposals.</summary>
    private sealed class CountingModule : IJSObjectReference
    {
        private readonly Counter _counter = new();
        public List<string> Calls => _counter.Calls;
        public int Disposals => _counter.Disposals;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        { _counter.Calls.Add(identifier); return new(default(TValue)!); }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        { _counter.Calls.Add(identifier); return new(default(TValue)!); }

        public ValueTask DisposeAsync() { _counter.Disposals++; return ValueTask.CompletedTask; }

        // Kept off the interop type for the BL0016 analyzer.
        private sealed class Counter
        {
            public List<string> Calls { get; } = [];
            public int Disposals { get; set; }
        }
    }

    /// <summary>The import's outcome, set by the test (kept off the
    /// interop type for the BL0016 analyzer).</summary>
    private sealed class ImportGate
    {
        public TaskCompletionSource<IJSObjectReference> Import { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TValue> Await<TValue>() => (TValue)await Import.Task;
    }

    /// <summary>An import that lands only when the test opens the
    /// gate; any other call is answered at once.</summary>
    private sealed class PendingImportRuntime(ImportGate gate) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => identifier == "import" ? new(gate.Await<TValue>()) : new(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => identifier == "import" ? new(gate.Await<TValue>()) : new(default(TValue)!);
    }

    /// <summary>A History page rig whose map module comes from
    /// <paramref name="gate"/>, or that draws on <paramref name="gl"/> when
    /// the address asks for it.</summary>
    private static BunitContext NewContext(ImportGate gate, ITrackApi trackApi, IChartApi chartApi, FakeGlBridge? gl = null,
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
        var mapJs = new PendingImportRuntime(gate);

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
        ctx.Services.AddSingleton(sp => new MapEngineFactory(mapJs, settings, toasts,
            NullLogger<MapEngineFactory>.Instance, sp.GetRequiredService<NavigationManager>(),
            new JsRadarOverlayHost(), new SwitchableRadarOverlayHost(), new MapSurfacesHolder(),
            loadGl: gl is null ? null : _ => Task.FromResult<IGlBridge>(gl)));
        return ctx;
    }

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
        var gate = new ImportGate();
        await using var ctx = NewContext(gate, new NoTrackApi(), new OnaPlotter.Tests.Bench.FakeChartApi());
        var module = new CountingModule();
        gate.Import.SetResult(module);

        var cut = ctx.Render<History>();

        // Leaflet's first frame is its returned initHistoryMap
        // (HistoryMapJs); the load ends with no track.
        cut.WaitForAssertion(() =>
        {
            var mapDiv = cut.Find("#historyMapDiv");
            if (mapDiv.GetAttribute("data-map-ready") != "1") throw new InvalidOperationException("not ready");
            if (mapDiv.GetAttribute("data-map-engine") != "leaflet") throw new InvalidOperationException("no engine");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(module.Calls).Contains("initHistoryMap");
    }

    [Test]
    public async Task The_Map_Takes_Night_Mode_At_The_Start_And_On_Each_Change()
    {
        var settings = new FakeSettings { NightMode = true };
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(new ImportGate(), new NoTrackApi(), new OnaPlotter.Tests.Bench.FakeChartApi(), gl, settings);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?mapEngine=gl");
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
    public async Task Page_Left_During_The_Import_Releases_The_Module_And_Starts_Nothing()
    {
        var gate = new ImportGate();
        await using var ctx = NewContext(gate, UnusedService<ITrackApi>(), UnusedService<IChartApi>());

        var cut = ctx.Render<History>();
        // The readiness hooks (MapReadyHook) are on the map element from
        // the first render; no engine is named before the map exists.
        var mapDiv = cut.Find("#historyMapDiv");
        await Assert.That(mapDiv.GetAttribute("data-map-ready")).IsEqualTo("0");
        await Assert.That(mapDiv.HasAttribute("data-map-engine")).IsFalse();
        await ctx.DisposeComponentsAsync();

        var module = new CountingModule();
        gate.Import.SetResult(module);
        await WaitUntilAsync(() => module.Disposals > 0);

        await Assert.That(module.Disposals).IsEqualTo(1);
        // Teardown only: the map was never created on the dead page.
        await Assert.That(module.Calls).IsEquivalentTo(["disposeHistoryMap"]);
    }

    [Test]
    public async Task A_Failed_Engine_Is_Replaced_Once_The_Trip_Is_Named()
    {
        var gl = new FakeGlBridge();
        await using var ctx = NewContext(new ImportGate(), new OneTripApi(), new OnaPlotter.Tests.Bench.FakeChartApi(), gl);
        var nav = ctx.Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>();
        nav.NavigateTo("history?view=table&mapEngine=gl");
        var cut = ctx.Render<History>();
        const string SaveTrip = "button[title='Save this trip as a route on the SignalK server']";
        await WaitUntilAsync(() => gl.Events is not null && cut.FindAll(SaveTrip).Count == 1);
        var save = cut.Find(SaveTrip).ClickAsync(new());
        var naming = ctx.Services.GetRequiredService<IConfirmationService>();
        await WaitUntilAsync(() => naming.IsPending);

        gl.Events!.OnRendererFailed(gl.Clock);
        cut.Render();
        await Assert.That(nav.History.Any(h => h.Options.ForceLoad)).IsFalse();
        var toasts = (FakeToastService)ctx.Services.GetRequiredService<IToastService>();
        await Assert.That(toasts.StillPinned.Values).Contains(EngineFallbackHold.HeldMessage);

        naming.Resolve(false);
        await save;
        await Assert.That(nav.History.Count(h => h.Options.ForceLoad)).IsEqualTo(1);
    }

    [Test]
    public async Task The_Open_Trip_Keeps_Its_Points_Through_A_Render_And_Follows_A_New_Load()
    {
        var gl = new FakeGlBridge();
        var api = new OneTripApi();
        await using var ctx = NewContext(new ImportGate(), api, new OnaPlotter.Tests.Bench.FakeChartApi(), gl);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("history?view=table&mapEngine=gl");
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
