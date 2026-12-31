using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins when the route forecast fetches and re-plans: the route once per
/// activation, a re-plan every minute without new requests inside the
/// cache window, at once on a leg advance, cleared without a route, and
/// going on with the forecasts held while none can be fetched.
/// </summary>
public class RouteForecastServiceTests
{
    private const string Href = "/resources/routes/r1";
    private static readonly double[][] Coords = [[54.0, 11.0], [54.1, 11.0], [54.2, 11.0], [54.3, 11.0]];

    private sealed record Rig(RouteForecastService Service, FakeRouteApi Routes, FakeWeatherApi Weather,
        FakeSignalkClient Client, FakeTimeProvider Time)
    {
        public int Raised { get; set; }
        public Task Tick(bool mayFetch = true) => Service.TickAsync(mayFetch, CancellationToken.None);
    }

    private static Rig Create(double? speedMs = 3.0, FakeUnitPreferences? units = null, bool listen = true)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var routes = new FakeRouteApi();
        routes.CoordsByHref[Href] = Coords;
        var weather = new FakeWeatherApi
        {
            Forecast = (_, _, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok(Enumerable.Range(0, 48)
                .Select(h => new WeatherPoint(TestClock.FixedUtcNow.AddHours(h), WindSpeedMs: 7.2)).ToList()),
        };
        var client = new FakeSignalkClient();
        client.Data.ApplyPosition(53.95, 11.0);
        var source = new PointForecastSource(weather, new PointForecastCache(time), time);
        var service = new RouteForecastService(routes, source, client, units ?? new FakeUnitPreferences(), () => speedMs, time,
            NullLogger<RouteForecastService>.Instance);
        var rig = new Rig(service, routes, weather, client, time);
        if (listen) service.Changed += () => rig.Raised++;
        return rig;
    }

    private static void Activate(FakeSignalkClient client, int pointIndex, string href = Href, bool reverse = false)
    {
        client.Data.ApplyString("navigation.course.activeRoute.href", href);
        client.Data.Apply("navigation.course.activeRoute.pointIndex", pointIndex);
        client.Data.ApplyBool("navigation.course.activeRoute.reverse", reverse);
        var next = Coords[reverse ? ^(pointIndex + 1) : pointIndex];
        client.Data.ApplyCourseNextPointPosition(next[0], next[1]);
    }

    [Test]
    public async Task NoActiveRoute_NoRequests_NoLegs()
    {
        var rig = Create();
        await rig.Tick();

        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(0);
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(0);
        await Assert.That(rig.Service.Legs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Activation_FetchesTheRouteOnce_AndForecastsEachUpcomingWaypoint()
    {
        var rig = Create();
        Activate(rig.Client, 1);

        await rig.Tick();

        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(1);
        await Assert.That(rig.Service.Href).IsEqualTo(Href);
        await Assert.That(rig.Service.Legs.Select(l => l.Index)).IsEquivalentTo(new[] { 1, 2, 3 });
        // Waypoints 0.1 deg apart fall in different cache cells.
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(3);
        await Assert.That(rig.Weather.ForecastCalls.All(c => c.Count == PointForecastSource.MinCount)).IsTrue();
        await Assert.That(rig.Service.Legs.All(l => l.Point is not null && l.EtaUtc is not null)).IsTrue();
        await Assert.That(rig.Raised).IsEqualTo(2).Because("the legs, then their forecasts");
    }

    [Test]
    public async Task Replan_EveryMinute_WithoutNewRequestsInsideTheCacheWindow()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();

        rig.Time.Advance(RouteForecastService.ReplanInterval - TimeSpan.FromSeconds(1));
        await rig.Tick();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Tick();

        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(1);
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(3);

        // Past the cache window the re-plan fetches again.
        rig.Time.Advance(PointForecastSource.MaxAge);
        await rig.Tick();
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(6);
    }

    [Test]
    public async Task LegAdvance_ReplansAtOnce()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();

        Activate(rig.Client, 2);
        await rig.Tick();

        await Assert.That(rig.Service.Legs.Select(l => l.Index)).IsEquivalentTo(new[] { 2, 3 });
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(1);
    }

    [Test]
    public async Task ReversedRoute_ForecastsTheWaypointsStillAhead_AndTurningRoundReplansAtOnce()
    {
        var rig = Create();
        rig.Client.Data.ApplyPosition(54.25, 11.0);
        Activate(rig.Client, 1, reverse: true);
        await rig.Tick();
        await Assert.That(rig.Service.Reverse).IsTrue();
        await Assert.That(rig.Service.Legs.Select(l => (l.Index, l.Latitude)))
            .IsEquivalentTo(new[] { (1, 54.2), (2, 54.1), (3, 54.0) });

        // The same index on the way out.
        Activate(rig.Client, 1);
        await rig.Tick();

        await Assert.That(rig.Service.Reverse).IsFalse();
        await Assert.That(rig.Service.Legs.Select(l => (l.Index, l.Latitude)))
            .IsEquivalentTo(new[] { (1, 54.1), (2, 54.2), (3, 54.3) });
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(1);
    }

    [Test]
    public async Task ALegThatIsNoLongerKnown_ClearsTheLegs()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();

        rig.Client.Data.Apply("navigation.course.activeRoute.pointIndex", double.NaN);
        rig.Client.Data.ApplyCourseNextPointPosition(50.0, 5.0);
        await rig.Tick();

        await Assert.That(rig.Service.Legs).IsEmpty();
    }

    [Test]
    public async Task RouteDeactivated_ClearsTheLegs()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();

        rig.Client.Data.ClearActiveRoute();
        await rig.Tick();

        await Assert.That(rig.Service.Legs.Count).IsEqualTo(0);
        await Assert.That(rig.Service.Href).IsNull();
        await Assert.That(rig.Raised).IsEqualTo(3);
    }

    [Test]
    public async Task OtherRoute_FetchesItsCoordinates()
    {
        var rig = Create();
        rig.Routes.CoordsByHref["/resources/routes/r2"] = Coords;
        Activate(rig.Client, 1);
        await rig.Tick();

        Activate(rig.Client, 1, "/resources/routes/r2");
        await rig.Tick();

        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(2);
        await Assert.That(rig.Service.Href).IsEqualTo("/resources/routes/r2");
    }

    [Test]
    public async Task RouteFetchFails_RetriedAfterAMinute()
    {
        var rig = Create();
        rig.Routes.CoordsByHref[Href] = null;
        Activate(rig.Client, 1);

        await rig.Tick();
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.Tick();
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(1);

        rig.Routes.CoordsByHref[Href] = Coords;
        rig.Time.Advance(RouteForecastService.CoordinatesRetry);
        await rig.Tick();
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(2);
        await Assert.That(rig.Service.Legs.Count).IsEqualTo(3);
    }

    private const string Other = "/resources/routes/r2";

    [Test]
    public async Task AnotherRouteThatCannotBeRead_IsNotPlannedOnTheLastOnesPoints()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();
        rig.Routes.CoordsByHref[Other] = null;
        Activate(rig.Client, 1, Other);

        await rig.Tick();
        await Assert.That(rig.Service.Legs).IsEmpty();

        // Nor while it waits to ask again.
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.Tick();
        await Assert.That(rig.Service.Legs).IsEmpty();

        rig.Routes.CoordsByHref[Other] = Coords;
        rig.Time.Advance(RouteForecastService.CoordinatesRetry - TimeSpan.FromSeconds(10));
        await rig.Tick();
        await Assert.That(rig.Service.Legs.Count).IsEqualTo(3);
    }

    [Test]
    public async Task CancelledWhileAnotherRouteIsRead_ItIsNotPlannedOnTheLastOnesPoints()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();
        rig.Routes.CoordsByHref[Other] = Coords;
        Activate(rig.Client, 1, Other);
        using var cts = new CancellationTokenSource();
        rig.Routes.GeometryHook = () => cts.CancelAsync();

        await rig.Service.TickAsync(mayFetch: true, cts.Token);

        await Assert.That(rig.Service.Href).IsEqualTo(Href);
    }

    [Test]
    public async Task APointPastTheEndOfTheRoute_HasNoLegs()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();

        rig.Client.Data.Apply("navigation.course.activeRoute.pointIndex", Coords.Length);
        await rig.Tick();

        await Assert.That(rig.Service.Legs).IsEmpty();
    }

    [Test]
    public async Task ADroppedForecast_IsNeitherReversedNorOffline()
    {
        var rig = Create();
        Activate(rig.Client, 1, reverse: true);
        await rig.Tick(mayFetch: false);
        await Assert.That(rig.Service.Reverse).IsTrue();

        rig.Service.RouteChanged("r1");

        await Assert.That((rig.Service.Reverse, rig.Service.OfflineSinceFetchUtc)).IsEqualTo((false, (DateTime?)null));
    }

    [Test]
    public async Task AfterAClear_TheNextPlanIsNotShownAsOfflineWhileItIsFetched()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();
        await rig.Tick(mayFetch: false);
        rig.Time.Advance(RouteForecastService.ReplanInterval);
        await rig.Tick(mayFetch: false);
        await Assert.That(rig.Service.OfflineSinceFetchUtc).IsNotNull();
        rig.Service.Clear();
        List<DateTime?> shown = [];
        rig.Service.Changed += () => shown.Add(rig.Service.OfflineSinceFetchUtc);

        await rig.Tick();

        await Assert.That(shown).IsNotEmpty();
        await Assert.That(shown.All(since => since is null)).IsTrue();
    }

    [Test]
    public async Task TheSamePlanAgain_TellsNobody()
    {
        // Without a speed there is no ETA that moves on with the clock.
        var rig = Create(speedMs: null);
        rig.Client.Data.ApplyPosition(53.95, 11.0);
        Activate(rig.Client, 1);
        await rig.Tick(mayFetch: false);
        int raised = rig.Raised;

        rig.Time.Advance(RouteForecastService.ReplanInterval);
        rig.Client.Data.ApplyPosition(53.95, 11.0);
        await rig.Tick(mayFetch: false);

        await Assert.That(rig.Raised).IsEqualTo(raised);
    }

    [Test]
    [Arguments(true)]  // the provider fails
    [Arguments(false)] // known to fail: not asked
    public async Task NoFetchPossible_ThePlanGoesOn_WithTheForecastsHeld(bool mayFetch)
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();
        var before = rig.Service.Legs;

        rig.Weather.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(503);
        rig.Time.Advance(PointForecastSource.MaxAge);
        rig.Client.Data.ApplyPosition(54.12, 11.0);
        Activate(rig.Client, 2);
        await rig.Tick(mayFetch);

        var legs = rig.Service.Legs;
        await Assert.That(legs.Select(l => l.Index)).IsEquivalentTo(new[] { 2, 3 });
        // 8.9 km at 3 m/s from now, not 27.8 km from then.
        await Assert.That((legs[0].EtaUtc!.Value - rig.Time.GetUtcNow().UtcDateTime).TotalMinutes).IsEqualTo(49.4).Within(0.5);
        await Assert.That(legs[0].EtaUtc).IsNotEqualTo(before[1].EtaUtc);
        await Assert.That(legs.All(l => l.Point is not null)).IsTrue();
        await Assert.That(rig.Service.OfflineSinceFetchUtc).IsEqualTo(TestClock.FixedUtcNow);
        // The round stopped at the first failure...
        int asked = mayFetch ? 4 : 3;
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(asked);

        // ...and the next try waits for the next re-plan.
        for (int i = 0; i < 5; i++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(10));
            await rig.Tick(mayFetch);
        }
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(asked);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.Tick(mayFetch);
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(mayFetch ? 5 : 3);
        await Assert.That(rig.Service.Legs[0].EtaUtc).IsEqualTo(legs[0].EtaUtc!.Value.AddMinutes(1));
    }

    [Test]
    public async Task TheRoundFailsHalfway_TheNoteGoesByTheOldestForecast_UntilAllAreIn()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();
        var forecast = rig.Weather.Forecast;
        rig.Weather.Forecast = (lat, lon, count) => lat < 54.15
            ? forecast(lat, lon, count)
            : FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(503);
        rig.Time.Advance(PointForecastSource.MaxAge);

        await rig.Tick();
        await Assert.That(rig.Service.OfflineSinceFetchUtc).IsEqualTo(TestClock.FixedUtcNow);

        rig.Weather.Forecast = forecast;
        rig.Time.Advance(RouteForecastService.ReplanInterval);
        await rig.Tick();
        await Assert.That(rig.Service.OfflineSinceFetchUtc).IsNull();
    }

    /// <summary>The waypoint further on was fetched first.</summary>
    [Test]
    public async Task TheNoteGoesByTheOldestForecast_WhicheverWaypointItIsOf()
    {
        var rig = Create();
        Activate(rig.Client, 2);
        await rig.Tick();
        rig.Time.Advance(RouteForecastService.ReplanInterval);
        Activate(rig.Client, 1);
        await rig.Tick();
        rig.Weather.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(503);
        rig.Time.Advance(PointForecastSource.MaxAge);

        await rig.Tick();

        await Assert.That(rig.Service.OfflineSinceFetchUtc).IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task TheLegsAreThereBeforeTheFirstAnswer()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        var pending = rig.Weather.Pending = new HeldAnswers();

        var tick = rig.Tick();

        await Assert.That(rig.Service.Legs.Select(l => l.Index)).IsEquivalentTo(new[] { 1, 2, 3 });
        await Assert.That(rig.Service.Legs.All(l => l.EtaUtc is not null && l.Label.EndsWith("no forecast"))).IsTrue();
        await Assert.That(rig.Service.OfflineSinceFetchUtc).IsNull();

        pending.SetResult();
        await tick;
        await Assert.That(rig.Service.Legs.All(l => l.Point is not null)).IsTrue();
    }

    [Test]
    public async Task CancelledWhileFetching_TheLateAnswerIsNotShown()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        using var cts = new CancellationTokenSource();
        var forecast = rig.Weather.Forecast;
        rig.Weather.Forecast = (lat, lon, count) =>
        {
            cts.Cancel();
            return forecast(lat, lon, count);
        };

        await rig.Service.TickAsync(mayFetch: true, cts.Token);

        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Service.Legs.All(l => l.Point is null)).IsTrue();
    }

    [Test]
    public async Task InPlaceEdit_DropsTheForecastAtOnce_NextTickRefetchesAndReplans()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();
        int raised = rig.Raised;

        // The helm drags WP 3 east on another plotter; the resource delta lands.
        double[][] edited = [[54.0, 11.0], [54.1, 11.0], [54.2, 11.3], [54.3, 11.0]];
        rig.Routes.CoordsByHref[Href] = edited;
        rig.Service.RouteChanged("r1");

        await Assert.That(rig.Service.Legs.Count).IsEqualTo(0);
        await Assert.That(rig.Raised).IsEqualTo(raised + 1);

        await rig.Tick();
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(2);
        await Assert.That(rig.Service.Legs.Single(l => l.Index == 2).Longitude).IsEqualTo(11.3);
    }

    [Test]
    public async Task EditDuringAnInFlightTick_ThePreEditPlanIsNotPublished()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        var forecast = rig.Weather.Forecast;
        // The resource delta for an edit lands while the tick is fetching
        // the waypoint forecasts of the old geometry.
        rig.Weather.Forecast = (lat, lon, count) =>
        {
            rig.Service.RouteChanged("r1");
            return forecast(lat, lon, count);
        };

        await rig.Tick();

        await Assert.That(rig.Service.Legs.Count).IsEqualTo(0);
        await Assert.That(rig.Service.Href).IsNull();

        // The next tick plans from the edited route.
        rig.Weather.Forecast = forecast;
        await rig.Tick();
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(2);
        await Assert.That(rig.Service.Legs.Count).IsEqualTo(3);
    }

    [Test]
    public async Task OtherRouteEdited_IsIgnored()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        await rig.Tick();

        rig.Service.RouteChanged("r2");
        await rig.Tick();

        await Assert.That(rig.Service.Legs.Count).IsEqualTo(3);
        await Assert.That(rig.Routes.GeometryCount).IsEqualTo(1);
    }

    [Test]
    public async Task Stopped_LegsCarryTheForecastForNow_WithoutEtas()
    {
        var rig = Create(speedMs: 0.0);
        Activate(rig.Client, 1);

        await rig.Tick();

        await Assert.That(rig.Service.Legs.All(l => l.EtaUtc is null && l.Point is not null)).IsTrue();
        await Assert.That(rig.Service.Legs[0].Label).StartsWith("ETA --");
    }

    [Test]
    public async Task CountFor_CoversTheLastEtaPlusTwoHours_Within36To72()
    {
        var now = TestClock.FixedUtcNow;
        RouteWaypointEta At(double hours) => new(0, 0, 0, now.AddHours(hours));

        await Assert.That(RouteForecastService.CountFor([At(3)], now)).IsEqualTo(36);
        await Assert.That(RouteForecastService.CountFor([At(3), At(50)], now)).IsEqualTo(52);
        await Assert.That(RouteForecastService.CountFor([At(40.2)], now)).IsEqualTo(43);
        await Assert.That(RouteForecastService.CountFor([At(100)], now)).IsEqualTo(72);
        await Assert.That(RouteForecastService.CountFor([new RouteWaypointEta(0, 0, 0, null)], now)).IsEqualTo(36);
    }

    [Test]
    public async Task CancelledWhileTheRouteIsRead_NothingIsPlanned()
    {
        var rig = Create();
        Activate(rig.Client, 1);
        using var cts = new CancellationTokenSource();
        rig.Routes.GeometryHook = () => cts.CancelAsync();

        await rig.Service.TickAsync(mayFetch: true, cts.Token);

        await Assert.That(rig.Service.Legs).IsEmpty();
        await Assert.That(rig.Weather.ForecastCalls).IsEmpty();
    }

    [Test]
    public async Task AChangedRoute_WithNoneActive_ChangesNothing()
    {
        var rig = Create();

        rig.Service.RouteChanged("r1");

        await Assert.That(rig.Raised).IsEqualTo(0);
    }

    [Test]
    public async Task AnotherUnit_WithNobodyListening_StillWritesTheLabelsAgain()
    {
        var units = new FakeUnitPreferences();
        var rig = Create(units: units, listen: false);
        Activate(rig.Client, 1);
        await rig.Tick();

        units.Set(UnitSystem.ImperialUs);

        await Assert.That(rig.Service.Legs.All(l => l.ShortLabel == "16 mph")).IsTrue();
    }

    [Test]
    public async Task AnotherUnit_WritesTheLabelsAgain_WithoutAskingForAForecast()
    {
        var units = new FakeUnitPreferences();
        var rig = Create(units: units);
        units.Set(UnitSystem.Metric);
        await Assert.That(rig.Raised).IsEqualTo(0).Because("there is no route yet");
        units.Set(UnitSystem.NauticalMetric);
        Activate(rig.Client, 1);
        await rig.Tick();
        await Assert.That(rig.Service.Legs[0].ShortLabel).IsEqualTo("14 kn");
        int asked = rig.Weather.ForecastCalls.Count;

        units.Set(UnitSystem.ImperialUs);

        await Assert.That(rig.Service.Legs.All(l => l.ShortLabel == "16 mph")).IsTrue();
        await Assert.That(rig.Service.Legs[0].Label).Contains("16\u00A0mph");
        await Assert.That(rig.Raised).IsEqualTo(3);
        await Assert.That(rig.Weather.ForecastCalls.Count).IsEqualTo(asked);
    }
}
