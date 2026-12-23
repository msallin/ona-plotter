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
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the History page's ownership of its map module: a page left
/// while the module is still importing releases the module when the
/// import lands and starts nothing on it.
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

    /// <summary>An import that lands only when the test opens the gate.</summary>
    private sealed class PendingImportRuntime(ImportGate gate) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => new(gate.Await<TValue>());

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => new(gate.Await<TValue>());
    }

    /// <summary>A History page rig whose map module comes from
    /// <paramref name="gate"/>.</summary>
    private static BunitContext NewContext(ImportGate gate, ITrackApi trackApi, IChartApi chartApi)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.ComponentFactories.AddStub<EmptyState>();
        ctx.ComponentFactories.AddStub<TripDetailPanel>();

        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings();
        var toasts = new FakeToastService();
        var baseUrl = new OnaPlotter.Tests.Services.Resources.FakeBaseUrl();
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(), new TrackBuffer(),
            new AisStore(), new HttpClient(), settings, new ServerNotificationStore(), new AtonStore(),
            new RadarStateStore(time), time);
        var mapJs = new PendingImportRuntime(gate);

        ctx.Services.AddSingleton(trackApi);
        ctx.Services.AddSingleton(chartApi);
        ctx.Services.AddSingleton(new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
            new FakeRegionApi(), signalk, NullLogger<ResourceStore>.Instance));
        ctx.Services.AddSingleton<ISignalKBaseUrl>(baseUrl);
        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton(UnusedService<IConfirmationService>());
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new HistoryPageState(time));
        ctx.Services.AddSingleton<ILogger<History>>(NullLogger<History>.Instance);
        ctx.Services.AddSingleton(sp => new MapEngineFactory(mapJs, settings, toasts,
            NullLogger<MapEngineFactory>.Instance, sp.GetRequiredService<NavigationManager>(),
            new JsRadarOverlayHost(), new SwitchableRadarOverlayHost(), new MapSurfacesHolder()));
        return ctx;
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
