using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the controller's contracts: degenerate-bbox guard, the
/// no-categories-enabled short-circuit (push empty, don't fetch),
/// the cache-then-fetch render order, and which viewport reports
/// fetch.
/// </summary>
public class MarinePoiControllerTests
{
    // Predicate signature: IsBboxRenderable(west, south, east, north, zoom).
    // West / east are longitudes; south / north are latitudes. The
    // parameterised cases below test (in order): normal viewport,
    // low-zoom-but-still-renderable, NaN, infinity, lat-out-of-range
    // (south, then north), zero-area degenerate (lat-span,
    // lon-span), and antimeridian-crossing (valid).
    [Test]
    [Arguments(-75.0, 40.0, -74.0, 41.0, 12.0, true)]
    [Arguments(-75.0, 40.0, -74.0, 41.0, 8.0, true)]
    [Arguments(double.NaN, 40.0, -74.0, 41.0, 12.0, false)]
    [Arguments(-75.0, double.NaN, -74.0, 41.0, 12.0, false)]
    [Arguments(-75.0, 40.0, double.PositiveInfinity, 41.0, 12.0, false)]
    [Arguments(-75.0, -91.0, -74.0, 41.0, 12.0, false)]
    [Arguments(-75.0, 40.0, -74.0, 91.0, 12.0, false)]
    [Arguments(-75.0, 40.0, -74.0, 40.0, 12.0, false)]
    [Arguments(-75.0, 40.0, -75.0, 41.0, 12.0, false)]
    [Arguments(175.0, -1.0, -175.0, 1.0, 12.0, true)]
    public async Task IsBboxRenderable_BoundaryCases(
        double west, double south, double east, double north, double zoom, bool expected)
    {
        await Assert.That(MarinePoiController.IsBboxRenderable(west, south, east, north, zoom))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task NoCategoriesEnabled_PushesEmpty_DoesNotFetch()
    {
        // Layers panel still in defaults: helm has not opted in. The
        // controller should push an empty payload (so any leftover
        // markers from a previous category set drop), and skip the
        // Overpass round-trip entirely.
        var ctx = NewContext();
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);
        // Cache push fires once on the bounds change; an empty payload
        // is the no-categories rendering of an empty cache.
        await Assert.That(ctx.Js.PushedSets.Count).IsEqualTo(1);
        await Assert.That(ctx.Js.PushedSets[0].Length).IsEqualTo(0);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task CategoryEnabled_RendersFromCache_OnEveryBoundsChange()
    {
        // Cache pre-populated with one marina inside the test bbox.
        // Toggling Marina on + reporting bounds must push the marina
        // to JS without waiting for the Overpass debounce - the
        // cache is the source of truth for instant paint.
        var ctx = NewContext();
        ctx.Settings.MarinePoiMarinaEnabled = true;
        await ctx.Cache.MergeAsync([
            Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina),
        ]);

        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);

        await Assert.That(ctx.Js.PushedSets.Count).IsEqualTo(1);
        await Assert.That(ctx.Js.PushedSets[0].Length).IsEqualTo(1);
    }

    [Test]
    public async Task DegenerateBbox_ShortCircuits()
    {
        // Pre-layout race: Leaflet hands C# a 0-area bbox during
        // page reload. The controller must not fire a useless fetch
        // or stamp its viewport state.
        var ctx = NewContext();
        ctx.Settings.MarinePoiMarinaEnabled = true;
        await ctx.Controller.OnBoundsChangedAsync(7.0, 43.5, 7.0, 43.5, 14);

        await Assert.That(ctx.Js.PushedSets.Count).IsEqualTo(0);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task SettingsChange_BeforeViewport_NoOp()
    {
        // OnSettingsChangedAsync must not fire a fetch / render when
        // the map hasn't reported its first viewport yet (fresh page
        // mount, helm flips a category before the map settles).
        var ctx = NewContext();
        ctx.Settings.MarinePoiMarinaEnabled = true;
        await ctx.Controller.OnSettingsChangedAsync();

        await Assert.That(ctx.Js.PushedSets.Count).IsEqualTo(0);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task SettingsChange_AfterViewport_PushesVisibilityFlag()
    {
        // Toggle a category after the viewport is known: the
        // controller flips the JS master gate (so the LAYER becomes
        // visible) and re-renders the cache through the new mask.
        var ctx = NewContext();
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);
        var pushesBefore = ctx.Js.PushedSets.Count;
        var visibilityCallsBefore = ctx.Js.VisibilityCalls.Count;

        ctx.Settings.MarinePoiMarinaEnabled = true;
        await ctx.Controller.OnSettingsChangedAsync();

        // Visibility gate flipped to true (any-category-enabled).
        await Assert.That(ctx.Js.VisibilityCalls.Count).IsEqualTo(visibilityCallsBefore + 1);
        await Assert.That(ctx.Js.VisibilityCalls[^1]).IsTrue();
        // Re-rendered the cache through the new mask.
        await Assert.That(ctx.Js.PushedSets.Count).IsEqualTo(pushesBefore + 1);
    }

    private static TestContext WithMarinas()
    {
        var ctx = NewContext();
        ctx.Settings.MarinePoiMarinaEnabled = true;
        return ctx;
    }

    [Test]
    public async Task AFetch_CoversHalfAViewMoreOnEachSide_AndItsFindsAreDrawn()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Found(Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina));

        await ctx.ShowAsync(west: -75);

        await Assert.That(ctx.Service.Fetched).IsEquivalentTo([new GeoBounds(39.5, -75.5, 41.5, -73.5)]);
        await Assert.That(ctx.Js.PushedSets[^1].Length).IsEqualTo(1);
    }

    [Test]
    [Arguments(179.0, 178.5, 180.0)]    // up to the antimeridian
    [Arguments(-180.0, -180.0, -178.5)]
    [Arguments(179.5, 179.0, 180.5)]    // already across it
    public async Task AFetch_GoesNoFurtherAcrossTheAntimeridian(double west, double boxWest, double boxEast)
    {
        var ctx = WithMarinas();
        await ctx.ShowAsync(west);
        await Assert.That(ctx.Service.Fetched).IsEquivalentTo([new GeoBounds(39.5, boxWest, 41.5, boxEast)]);
    }

    [Test]
    public async Task AViewInsideTheFetchedBox_IsNotFetchedAgain_OneBeyondItIs()
    {
        // The chart follows the boat, reporting every quarter view.
        var ctx = WithMarinas();
        await ctx.ShowAsync(west: -75);
        await ctx.ShowAsync(west: -74.75);
        await ctx.ShowAsync(west: -74.5);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(1);

        await ctx.ShowAsync(west: -74.25);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task AViewAcrossTheAntimeridian_IsNotTakenForOneInsideTheBox()
    {
        var ctx = WithMarinas();
        await ctx.Controller.OnBoundsChangedAsync(170, 40, 180, 41, 12);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await ctx.Controller.OnBoundsChangedAsync(175, 40, -175, 41, 12);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task AFailedFetch_IsTriedAgainOnTheNextReport()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Task.FromResult<MarinePoiAnswer?>(null);
        await ctx.ShowAsync(west: -75);
        await ctx.ShowAsync(west: -75);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task ACategorySwitchedOn_IsFetched_OneSwitchedOffIsNot()
    {
        var ctx = WithMarinas();
        await ctx.ShowAsync(west: -75);

        ctx.Settings.MarinePoiFuelEnabled = true;
        await ctx.Controller.OnSettingsChangedAsync();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);

        ctx.Settings.MarinePoiMarinaEnabled = false;
        await ctx.Controller.OnSettingsChangedAsync();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task AFetchUnderWay_IsKeptWhileItsBoxHoldsTheView_AndReplacedBeyond()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = new TaskCompletionSource<MarinePoiAnswer?>().Task;
        await ctx.ShowAsync(west: -75);
        var first = ctx.Service.LastToken;

        await ctx.ShowAsync(west: -74.75);
        await Assert.That(first.IsCancellationRequested).IsFalse();
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(1);

        await ctx.ShowAsync(west: -70);
        await Assert.That(first.IsCancellationRequested).IsTrue();
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task ViewsPassedWithinTheDebounce_AreNotFetched()
    {
        var ctx = WithMarinas();
        await ctx.Controller.OnBoundsChangedAsync(-90, 40, -89, 41, 12);
        await ctx.ShowAsync(west: -75);
        await Assert.That(ctx.Service.Fetched).IsEquivalentTo([new GeoBounds(39.5, -75.5, 41.5, -73.5)]);
    }

    [Test]
    public async Task AViewLeftToAFetchThatFails_IsAskedForOnceMore()
    {
        var ctx = WithMarinas();
        var answer = new TaskCompletionSource<MarinePoiAnswer?>();
        ctx.Service.Answer = answer.Task;
        await ctx.ShowAsync(west: -75);
        await ctx.ShowAsync(west: -74.75);

        answer.SetResult(null);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);

        // That one fails too: only a new report asks again.
        ctx.Clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task APartialAnswer_IsDrawn_AndTheViewAloneAskedForNext()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Task.FromResult<MarinePoiAnswer?>(
            new([Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina)], Complete: false));
        await ctx.ShowAsync(west: -75);
        await Assert.That(ctx.Js.PushedSets[^1].Length).IsEqualTo(1);

        ctx.Service.Answer = Found();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.Fetched[^1]).IsEqualTo(new GeoBounds(40, -75, 41, -74));

        // Now it is all there; the next view starts without a margin.
        await ctx.ShowAsync(west: -75);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
        await ctx.ShowAsync(west: -70);
        await Assert.That(ctx.Service.Fetched[^1]).IsEqualTo(new GeoBounds(40, -70, 41, -69));

        // The server may only have been busy: later the margin is back.
        ctx.Clock.Advance(MarinePoiController.TooTallKept);
        await ctx.ShowAsync(west: -65);
        await Assert.That(ctx.Service.Fetched[^1]).IsEqualTo(new GeoBounds(39.5, -65.5, 41.5, -63.5));
    }

    [Test]
    public async Task MoreThanTheCacheHolds_IsFetchedAgainZoomedIn()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Found([.. Enumerable.Range(0, MarinePoiCache.MaxEntries + 1)
            .Select(i => Poi($"n{i}", 40.5, -74.5, MarinePoiCategory.Marina))]);
        await ctx.ShowAsync(west: -75);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        int before = ctx.Service.FetchCallCount;

        await ctx.Controller.OnBoundsChangedAsync(-74.6, 40.4, -74.4, 40.6, 14);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(before + 1);
    }

    [Test]
    public async Task AtTheLowestZoomThatFetches_TheViewAloneIsAskedFor()
    {
        var ctx = WithMarinas();
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, MarinePoiController.MinFetchZoom);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.Fetched).IsEquivalentTo([new GeoBounds(40, -75, 41, -74)]);
    }

    [Test]
    public async Task AnAnswerAfterThePageLeft_IsNotDrawn()
    {
        var ctx = WithMarinas();
        var answer = new TaskCompletionSource<MarinePoiAnswer?>();
        ctx.Service.Answer = answer.Task;
        await ctx.ShowAsync(west: -75);
        int before = ctx.Js.PushedSets.Count;

        await ctx.Controller.DisposeAsync();
        answer.SetResult(new([Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina)], Complete: true));

        await Assert.That(ctx.Js.PushedSets.Count).IsEqualTo(before);
    }

    [Test]
    public async Task AViewReportedAfterThePageLeft_IsNotFetched()
    {
        var ctx = WithMarinas();
        await ctx.Controller.DisposeAsync();

        await ctx.ShowAsync(west: -75);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    private static Task<MarinePoiAnswer?> Found(params MarinePoi[] pois) =>
        Task.FromResult<MarinePoiAnswer?>(new(pois, Complete: true));

    private static MarinePoi Poi(string id, double lat, double lon, MarinePoiCategory cat) => new(
        Id: id,
        Lat: lat,
        Lon: lon,
        Category: cat,
        Name: id,
        Tags: new Dictionary<string, string>(),
        LastSeenUtc: new DateTime(2026, 5, 7, 12, 0, 0, DateTimeKind.Utc));

    private static TestContext NewContext()
    {
        var kv = new InMemoryKv();
        var cache = new MarinePoiCache(kv, NullLogger<MarinePoiCache>.Instance);
        var service = new RecordingService();
        var js = new RecordingJs();
        var settings = new MutableSettings();
        var clock = new FakeTimeProvider();
        var controller = new MarinePoiController(
            service, cache, js, settings,
            NullLogger<MarinePoiController>.Instance, clock);
        return new TestContext(controller, cache, service, js, settings, clock);
    }

    private sealed record TestContext(
        MarinePoiController Controller,
        MarinePoiCache Cache,
        RecordingService Service,
        RecordingJs Js,
        MutableSettings Settings,
        FakeTimeProvider Clock)
    {
        /// <summary>A viewport of a degree each way at zoom 12, left alone
        /// for the debounce.</summary>
        public async Task ShowAsync(double west, double south = 40)
        {
            await Controller.OnBoundsChangedAsync(west, south, west + 1, south + 1, 12);
            Clock.Advance(MarinePoiController.FetchDebounce);
        }
    }

    private sealed class RecordingJs : IMapMarinePoiJs
    {
        public List<object[]> PushedSets { get; } = [];
        public List<bool> VisibilityCalls { get; } = [];

        public Task SetMarinePoisAsync(object[] pois)
        {
            PushedSets.Add(pois);
            return Task.CompletedTask;
        }

        public Task SetMarinePoisVisibleAsync(bool visible)
        {
            VisibilityCalls.Add(visible);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingService : IMarinePoiService
    {
        public int FetchCallCount => Fetched.Count;
        public List<GeoBounds> Fetched { get; } = [];
        public CancellationToken LastToken { get; private set; }
        public Task<MarinePoiAnswer?> Answer { get; set; } = Found();

        public Task<MarinePoiAnswer?> FetchAsync(
            double south, double west, double north, double east,
            IReadOnlySet<MarinePoiCategory> categories,
            CancellationToken ct = default)
        {
            Fetched.Add(new(south, west, north, east));
            LastToken = ct;
            return Answer;
        }
    }

    private sealed class MutableSettings : IMarinePoiSettings
    {
        public bool MarinePoiFuelEnabled { get; set; }
        public bool MarinePoiMarinaEnabled { get; set; }
        public bool MarinePoiHarbourEnabled { get; set; }
        public bool MarinePoiMooringEnabled { get; set; }
        public bool MarinePoiSlipwayEnabled { get; set; }
        public bool MarinePoiPierEnabled { get; set; }
        public bool MarinePoiChandleryEnabled { get; set; }
        public bool MarinePoiDrinkingWaterEnabled { get; set; }
        public bool MarinePoiPumpOutEnabled { get; set; }
        public Task SetMarinePoiFuelEnabledAsync(bool v) { MarinePoiFuelEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiMarinaEnabledAsync(bool v) { MarinePoiMarinaEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiHarbourEnabledAsync(bool v) { MarinePoiHarbourEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiMooringEnabledAsync(bool v) { MarinePoiMooringEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiSlipwayEnabledAsync(bool v) { MarinePoiSlipwayEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiPierEnabledAsync(bool v) { MarinePoiPierEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiChandleryEnabledAsync(bool v) { MarinePoiChandleryEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiDrinkingWaterEnabledAsync(bool v) { MarinePoiDrinkingWaterEnabled = v; return Task.CompletedTask; }
        public Task SetMarinePoiPumpOutEnabledAsync(bool v) { MarinePoiPumpOutEnabled = v; return Task.CompletedTask; }
    }

    private sealed class InMemoryKv : IKeyValueStore
    {
        public Dictionary<string, string> Store { get; } = [];
        public Task<string?> GetAsync(string k, CancellationToken ct = default)
            => Task.FromResult(Store.TryGetValue(k, out var v) ? v : null);
        public Task SetAsync(string k, string v, CancellationToken ct = default)
        { Store[k] = v; return Task.CompletedTask; }
        public Task RemoveAsync(string k, CancellationToken ct = default)
        { Store.Remove(k); return Task.CompletedTask; }
    }

    [Test]
    public async Task Reset_Re_Pushes_The_Drawn_Markers_And_Visibility_As_Last_Handed_Over()
    {
        // Marinas showing when the context is lost: the same marker array
        // and the master flag go back, with no cache query or fetch.
        // Zoom 8 stays below the fetch gate so no background fetch runs.
        var kv = new InMemoryKv();
        var cache = new MarinePoiCache(kv, NullLogger<MarinePoiCache>.Instance);
        var service = new RecordingService();
        var settings = new MutableSettings { MarinePoiMarinaEnabled = true };
        var js = new RecordingJsRef();
        var controller = new MarinePoiController(service, cache, new MapMarinePoiJs(js), settings,
            NullLogger<MarinePoiController>.Instance, new FakeTimeProvider());
        await cache.MergeAsync([Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina)]);
        await controller.InitAsync();
        await controller.OnBoundsChangedAsync(-75, 40, -74, 41, 8);
        var drawnPois = js.Calls.Last(c => c.id == "setMarinePois").args[0];
        await cache.MergeAsync([Poi("n2", 40.6, -74.6, MarinePoiCategory.Marina)]);

        js.Calls.Clear();
        await controller.ResetAsync();
        var first = js.Calls.ToArray();
        var second = await js.WireOf(controller.ResetAsync);

        await Assert.That(first.Select(c => c.id)).IsEquivalentTo(["setMarinePoisVisible", "setMarinePois"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That((bool)first[0].args[0]!).IsTrue();
        await Assert.That(ReferenceEquals(first[1].args[0], drawnPois)).IsTrue();
        await Assert.That(second).IsEquivalentTo(first.Select(c => c.id + System.Text.Json.JsonSerializer.Serialize(c.args)),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Reset_Before_Anything_Was_Pushed_Sends_Nothing()
    {
        var ctx = NewContext();
        await ctx.Controller.ResetAsync();

        await Assert.That(ctx.Js.PushedSets).IsEmpty();
        await Assert.That(ctx.Js.VisibilityCalls).IsEmpty();
    }
}
