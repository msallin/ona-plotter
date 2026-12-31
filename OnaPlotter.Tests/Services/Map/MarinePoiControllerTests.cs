using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Pois;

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
    [Arguments(-75.0, -90.0, -74.0, 90.0, 12.0, true)]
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
        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(1);
        await Assert.That(ctx.Layer.PushedSets[0].Length).IsEqualTo(0);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task CategoryEnabled_RendersFromCache_OnEveryBoundsChange()
    {
        // Cache pre-populated with one marina inside the test bbox.
        // Toggling Marina on + reporting bounds must push the marina
        // to the chart without waiting for the Overpass debounce - the
        // cache is the source of truth for instant paint.
        var ctx = NewContext();
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        await ctx.CacheAsync(Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina));

        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);

        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(1);
        await Assert.That(ctx.Layer.PushedSets[0].Length).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, true, MarinePoiCategory.Harbour)]
    [Arguments(true, false, MarinePoiCategory.Marina)]
    [Arguments(true, true, MarinePoiCategory.Marina)]
    public async Task AMarinaThatIsAHarbour_IsDrawnAsTheFirstOfThemThatIsTicked(
        bool marinas, bool harbours, MarinePoiCategory drawn)
    {
        var ctx = NewContext();
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, marinas);
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Harbour, harbours);
        await ctx.CacheAsync(Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina, MarinePoiCategory.Harbour));

        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);

        await Assert.That(ctx.Layer.PushedSets[^1].Select(p => p.Category)).IsEquivalentTo([drawn]);
    }

    [Test]
    public async Task DegenerateBbox_ShortCircuits()
    {
        // Pre-layout race: the chart gives a 0-area bbox during
        // page reload. The controller must not fire a useless fetch
        // or stamp its viewport state.
        var ctx = NewContext();
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        await ctx.Controller.OnBoundsChangedAsync(7.0, 43.5, 7.0, 43.5, 14);

        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(0);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task SettingsChange_BeforeViewport_NoOp()
    {
        // OnSettingsChangedAsync must not fire a fetch / render when
        // the map hasn't reported its first viewport yet (fresh page
        // mount, helm flips a category before the map settles).
        var ctx = NewContext();
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        await ctx.Controller.OnSettingsChangedAsync();

        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(0);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task SettingsChange_AfterViewport_PushesVisibilityFlag()
    {
        // Toggle a category after the viewport is known: the
        // controller flips the master gate (so the LAYER becomes
        // visible) and re-renders the cache through the new mask.
        var ctx = NewContext();
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);
        var pushesBefore = ctx.Layer.PushedSets.Count;
        var visibilityCallsBefore = ctx.Layer.VisibilityCalls.Count;

        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        await ctx.Controller.OnSettingsChangedAsync();

        // Visibility gate flipped to true (any-category-enabled).
        await Assert.That(ctx.Layer.VisibilityCalls.Count).IsEqualTo(visibilityCallsBefore + 1);
        await Assert.That(ctx.Layer.VisibilityCalls[^1]).IsTrue();
        // Re-rendered the cache through the new mask.
        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(pushesBefore + 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ACategoryWhosePushFailed_IsPushedOnTheNextSettingsChange(bool failsOnTheSet)
    {
        var ctx = NewContext();
        ctx.Controller.Init();
        await ctx.CacheAsync(Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina));
        await ctx.ShowAsync(west: -75);

        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        var failure = new InvalidOperationException("no chart");
        if (failsOnTheSet) ctx.Layer.SetFailure = failure;
        else ctx.Layer.VisibilityFailure = failure;
        await Assert.That(ctx.Controller.OnSettingsChangedAsync).Throws<InvalidOperationException>();
        ctx.Layer.SetFailure = ctx.Layer.VisibilityFailure = null;
        int sets = ctx.Layer.PushedSets.Count;

        await ctx.Controller.OnSettingsChangedAsync();
        await Assert.That(ctx.Layer.VisibilityCalls[^1]).IsTrue();
        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(sets + 1);
        await Assert.That(ctx.Layer.PushedSets[^1].Length).IsEqualTo(1);

        // On the chart now: a change of another setting sends nothing.
        await ctx.Controller.OnSettingsChangedAsync();
        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(sets + 1);
    }

    [Test]
    public async Task ACategorySwitchedBackDuringTheCacheRead_ReachesTheChart()
    {
        var storage = new HeldKv();
        var ctx = NewContext(storage);
        ctx.Controller.Init();
        await ctx.ShowAsync(west: -75);

        // Waits for the stored POIs.
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        var on = ctx.Controller.OnSettingsChangedAsync();
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, false);
        await ctx.Controller.OnSettingsChangedAsync();
        await Assert.That(ctx.Layer.VisibilityCalls[^1]).IsFalse();

        // The first one ends last: the chart shows what the second one sent.
        storage.Read.SetResult(null);
        await on;
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        await ctx.Controller.OnSettingsChangedAsync();
        await Assert.That(ctx.Layer.VisibilityCalls[^1]).IsTrue();
    }

    private static TestContext WithMarinas()
    {
        var ctx = NewContext();
        // The double's setter is done when it returns.
        _ = ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        return ctx;
    }

    [Test]
    public async Task AFetch_CoversHalfAViewMoreOnEachSide_AndItsFindsAreDrawn()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Found(Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina));

        await ctx.ShowAsync(west: -75);

        await Assert.That(ctx.Service.Fetched).IsEquivalentTo([new GeoBounds(39.5, -75.5, 41.5, -73.5)]);
        await Assert.That(ctx.Layer.PushedSets[^1].Length).IsEqualTo(1);
    }

    [Test]
    public async Task AMarinaTheFetchNoLongerFinds_LeavesTheChart()
    {
        var ctx = WithMarinas();
        // One in the view, one in the margin around it.
        await ctx.CacheAsync(
            Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina), Poi("n2", 41.25, -74.5, MarinePoiCategory.Marina));

        await ctx.ShowAsync(west: -75);

        await Assert.That(ctx.Layer.PushedSets[0].Length).IsEqualTo(1);
        await Assert.That(ctx.Layer.PushedSets[^1]).IsEmpty();
        await ctx.ShowAsync(west: -75, south: 40.5);
        await Assert.That(ctx.Layer.PushedSets[^1]).IsEmpty();
    }

    [Test]
    public async Task CategoriesTickedOneAfterTheOther_AreFetchedInOneRequest()
    {
        var ctx = WithMarinas();
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);
        await ctx.Controller.OnSettingsChangedAsync();
        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Pier, true);
        await ctx.Controller.OnSettingsChangedAsync();

        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(1);
        await Assert.That(ctx.Service.LastCategories).IsEquivalentTo(
            [MarinePoiCategory.Marina, MarinePoiCategory.Fuel, MarinePoiCategory.Pier]);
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

        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);
        await ctx.Controller.OnSettingsChangedAsync();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);

        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, false);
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
    public async Task AFetchThatEndsInAFault_IsTriedAgainOnTheNextReport()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Task.FromException<MarinePoiAnswer?>(new InvalidOperationException("simulated"));
        await ctx.ShowAsync(west: -75);
        // Not by itself.
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(1);

        await ctx.ShowAsync(west: -75);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    // Nothing else would ask for it: the helm no longer moves the chart.
    [Test]
    public async Task AViewLeftToAFetchWithoutAMarginThatBringsOnlyAPart_IsAskedForOnceMore()
    {
        var ctx = WithMarinas();
        var answer = new TaskCompletionSource<MarinePoiAnswer?>();
        ctx.Service.Answer = answer.Task;
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, MarinePoiController.MinFetchZoom);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await ctx.Controller.OnBoundsChangedAsync(-74.6, 40.4, -74.4, 40.6, 12);

        ctx.Service.Answer = Found();
        answer.SetResult(new([Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina)], Complete: false));
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task APartialAnswer_IsDrawn_AndTheViewAloneAskedForNext()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Task.FromResult<MarinePoiAnswer?>(
            new([Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina)], Complete: false));
        await ctx.ShowAsync(west: -75);
        await Assert.That(ctx.Layer.PushedSets[^1].Length).IsEqualTo(1);

        ctx.Service.Answer = Found();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);
        await Assert.That(ctx.Service.Fetched[^1]).IsEqualTo(new GeoBounds(40, -75, 41, -74));

        // Now it is all there; the next view starts without a margin.
        await ctx.ShowAsync(west: -75);
        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
        await ctx.ShowAsync(west: -70);
        await Assert.That(ctx.Service.Fetched[^1]).IsEqualTo(new GeoBounds(40, -70, 41, -69));

        // The server may only have been busy: later the margin is back.
        // To the tick: three debounces have passed since it came back short.
        ctx.Clock.Advance(MarinePoiController.TooTallKept - 3 * MarinePoiController.FetchDebounce);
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
        int before = ctx.Layer.PushedSets.Count;

        await ctx.Controller.DisposeAsync();
        answer.SetResult(new([Poi("n1", 40.5, -74.5, MarinePoiCategory.Marina)], Complete: true));

        await Assert.That(ctx.Layer.PushedSets.Count).IsEqualTo(before);
    }

    [Test]
    public async Task AViewReportedAfterThePageLeft_IsNotFetched()
    {
        var ctx = WithMarinas();
        await ctx.Controller.DisposeAsync();

        await ctx.ShowAsync(west: -75);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TheLayer_IsShownFromTheStart_IfACategoryIsTicked(bool ticked)
    {
        var ctx = ticked ? WithMarinas() : NewContext();

        ctx.Controller.Init();

        await Assert.That(ctx.Layer.VisibilityCalls).IsEquivalentTo([ticked]);
    }

    [Test]
    public async Task BelowTheLowestZoomThatFetches_NothingIsAskedFor()
    {
        var ctx = WithMarinas();

        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, MarinePoiController.MinFetchZoom - 0.1);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task OneZoomLevelFurtherIn_TheFetchHasAMargin()
    {
        var ctx = WithMarinas();

        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, MarinePoiController.MinFetchZoom + 1);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.Fetched).IsEquivalentTo([new GeoBounds(39.5, -75.5, 41.5, -73.5)]);
    }

    [Test]
    [Arguments(42.0)]
    [Arguments(38.0)]
    public async Task AViewNorthOrSouthOfTheFetchedBox_IsFetched(double south)
    {
        var ctx = WithMarinas();
        await ctx.ShowAsync(west: -75);

        await ctx.ShowAsync(west: -75, south: south);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(2);
    }

    // Only boxes as tall as the one that was too much go without.
    [Test]
    public async Task AfterAPartialAnswer_ASmallerViewStillGetsAMargin()
    {
        var ctx = WithMarinas();
        ctx.Service.Answer = Task.FromResult<MarinePoiAnswer?>(new([], Complete: false));
        await ctx.ShowAsync(west: -75);
        ctx.Service.Answer = Found();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await ctx.Controller.OnBoundsChangedAsync(-70, 40, -69.5, 40.5, 12);
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.Fetched[^1]).IsEqualTo(new GeoBounds(39.75, -70.25, 40.75, -69.25));
    }

    [Test]
    [Arguments(12)]
    [Arguments(MarinePoiController.MinFetchZoom - 1)]
    public async Task UntickingEverything_DropsTheFetchThatWasDue(int zoom)
    {
        var ctx = WithMarinas();
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, 12);
        await ctx.Controller.OnBoundsChangedAsync(-75, 40, -74, 41, zoom);

        await ctx.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, false);
        await ctx.Controller.OnSettingsChangedAsync();
        ctx.Clock.Advance(MarinePoiController.FetchDebounce);

        await Assert.That(ctx.Service.FetchCallCount).IsEqualTo(0);
    }

    private static Task<MarinePoiAnswer?> Found(params MarinePoi[] pois) =>
        Task.FromResult<MarinePoiAnswer?>(new(pois, Complete: true));

    private static MarinePoi Poi(string id, double lat, double lon, params MarinePoiCategory[] cats) => new(
        Id: id,
        Lat: lat,
        Lon: lon,
        Categories: cats,
        Name: id,
        Tags: new Dictionary<string, string>(),
        LastSeenUtc: new DateTime(2026, 5, 7, 12, 0, 0, DateTimeKind.Utc));

    private static TestContext NewContext(InMemoryKv? storage = null)
    {
        var clock = new FakeTimeProvider();
        var cache = new MarinePoiCache(storage ?? new InMemoryKv(), NullLogger<MarinePoiCache>.Instance, clock);
        var service = new RecordingService();
        var layer = new RecordingPoiLayer();
        var settings = new FakeSettings();
        var controller = new MarinePoiController(
            service, cache, new FakeMapLayers(MapLayers.Silent with { MarinePoi = layer }), settings,
            NullLogger<MarinePoiController>.Instance, clock);
        return new TestContext(controller, cache, service, layer, settings, clock);
    }

    private sealed record TestContext(
        MarinePoiController Controller,
        MarinePoiCache Cache,
        RecordingService Service,
        RecordingPoiLayer Layer,
        FakeSettings Settings,
        FakeTimeProvider Clock)
    {
        /// <summary>POIs of an earlier visit.</summary>
        public Task CacheAsync(params MarinePoi[] pois) => Cache.MergeAsync(
            new(pois, Complete: false), default, new HashSet<MarinePoiCategory>());

        /// <summary>A viewport of a degree each way at zoom 12, left alone
        /// for the debounce.</summary>
        public async Task ShowAsync(double west, double south = 40)
        {
            await Controller.OnBoundsChangedAsync(west, south, west + 1, south + 1, 12);
            Clock.Advance(MarinePoiController.FetchDebounce);
        }
    }

    private sealed class HeldKv : InMemoryKv
    {
        public TaskCompletionSource<string?> Read { get; } = new();

        public override Task<string?> GetAsync(string key, CancellationToken ct = default) => Read.Task;
    }

    private sealed class RecordingPoiLayer : IMarinePoiLayer
    {
        public List<MarinePoiPayload[]> PushedSets { get; } = [];
        public List<bool> VisibilityCalls { get; } = [];
        public Exception? SetFailure { get; set; }
        public Exception? VisibilityFailure { get; set; }

        public void SetMarinePois(MarinePoiPayload[] pois)
        {
            PushedSets.Add(pois);
            if (SetFailure is not null) throw SetFailure;
        }

        public void SetMarinePoisVisible(bool visible)
        {
            VisibilityCalls.Add(visible);
            if (VisibilityFailure is not null) throw VisibilityFailure;
        }
    }

    private sealed class RecordingService : IMarinePoiService
    {
        public int FetchCallCount => Fetched.Count;
        public List<GeoBounds> Fetched { get; } = [];
        public CancellationToken LastToken { get; private set; }
        public IReadOnlySet<MarinePoiCategory> LastCategories { get; private set; } = new HashSet<MarinePoiCategory>();
        public Task<MarinePoiAnswer?> Answer { get; set; } = Found();

        public Task<MarinePoiAnswer?> FetchAsync(
            double south, double west, double north, double east,
            IReadOnlySet<MarinePoiCategory> categories,
            CancellationToken ct = default)
        {
            Fetched.Add(new(south, west, north, east));
            LastToken = ct;
            LastCategories = categories;
            return Answer;
        }
    }
}
