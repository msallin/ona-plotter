using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the diff-and-watchdog logic of <see cref="ActiveRouteController"/>.
/// The href / next-WP / pointIndex precedence is the highest-value
/// surface to lock in: a regression silently leaves the helm with a
/// bearing line pointing at the wrong leg.
/// </summary>
public class ActiveRouteControllerTests
{
    /// <summary>The chart's routes: what was drawn, and what fails.</summary>
    private sealed class FakeRoutes : IRouteLayer
    {
        public List<(double[][] coords, int idx, string id, string name, double totalMeters, bool stopping)> ActiveRoutes { get; } = [];
        public int ActiveRouteClears { get; private set; }
        public List<string> Removed { get; } = [];
        public List<RouteWaypointLabel?[]> Labels { get; } = [];

        /// <summary>The function that throws, after it is noted.</summary>
        public string? Failing { get; set; }

        // The controller draws no saved routes: the page does.
        public void UpdateRoute(string id, string? name, double[][] coords, double totalMeters, string?[]? pointLabels) { }

        public void RemoveRoute(string id)
        {
            Removed.Add(id);
            FailIfAsked(nameof(RemoveRoute));
        }

        public void SetActiveRoute(double[][] coords, int wpIndex, string routeId, string routeName, double totalMeters,
            bool stopping)
        {
            ActiveRoutes.Add((coords, wpIndex, routeId, routeName, totalMeters, stopping));
            FailIfAsked(nameof(SetActiveRoute));
        }

        public void ClearActiveRoute()
        {
            ActiveRouteClears++;
            FailIfAsked(nameof(ClearActiveRoute));
        }

        public void SetActiveRouteWaypointLabels(RouteWaypointLabel?[] labels)
        {
            Labels.Add(labels);
            FailIfAsked(nameof(SetActiveRouteWaypointLabels));
        }

        public void SetActiveOverlayHidden(bool hidden) { }

        public void SetActiveRouteStopping(bool stopping) { }

        private void FailIfAsked(string function)
        {
            if (function == Failing) throw new InvalidOperationException("the chart failed");
        }
    }

    /// <summary>Holds the fetches from here on until the gate is
    /// done.</summary>
    private static TaskCompletionSource Hold(FakeRouteApi api)
    {
        var gate = new TaskCompletionSource();
        api.GeometryHook = () => gate.Task;
        return gate;
    }

    /// <summary>What the controller asked of the page.</summary>
    private sealed class PageCalls
    {
        /// <summary>Ids of the saved lines to be put back.</summary>
        public List<string> Restored { get; } = [];
        /// <summary>How often the helm was told that the route is
        /// missing.</summary>
        public int Missing { get; set; }
        /// <summary>Putting a line back throws, after it is noted.</summary>
        public bool IsRestoreFailing { get; set; }

        public void Restore(string id)
        {
            Restored.Add(id);
            if (IsRestoreFailing) throw new InvalidOperationException("the chart failed");
        }
    }

    private static (
        ActiveRouteController sync,
        FakeRoutes layer,
        FakeRouteApi api,
        ChartCallRecorder chart,
        System.Runtime.CompilerServices.StrongBox<bool> stopPending,
        FakeTimeProvider time,
        PageCalls page)
    NewSync()
    {
        var layer = new FakeRoutes();
        var api = new FakeRouteApi();
        var chart = new ChartCallRecorder();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        // Stands in for StopNavigationFlow.StopInProgress.
        var stopPending = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var page = new PageCalls();
        var sync = new ActiveRouteController(
            new FakeMapLayers(chart.Around(MapLayers.Silent) with { Routes = layer }), api,
            isCourseStopping: () => stopPending.Value,
            onRestoreSavedRoute: page.Restore,
            onRouteMissing: () => page.Missing++,
            time: time,
            logger: NullLogger<ActiveRouteController>.Instance);
        return (sync, layer, api, chart, stopPending, time, page);
    }

    private static NavigationData ActiveRoute(string href, double nextLat, double nextLon, int? pointIndex = 0,
        bool reverse = false)
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.activeRoute.href", href);
        data.ApplyString("navigation.course.activeRoute.name", "Test Route");
        data.ApplyCourseNextPointPosition(nextLat, nextLon);
        if (pointIndex is int idx) data.Apply("navigation.course.activeRoute.pointIndex", idx);
        data.ApplyBool("navigation.course.activeRoute.reverse", reverse);
        return data;
    }

    [Test]
    public async Task First_Activation_Fetches_Geometry_And_Draws()
    {
        // Helm activates route; controller fetches the coords once,
        // resolves the leg index, and draws the route.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes[0].id).IsEqualTo("r1");
        await Assert.That(layer.ActiveRoutes[0].idx).IsEqualTo(1);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNotNull();
        // The popup is given the length in metres.
        await Assert.That(layer.ActiveRoutes[0].totalMeters).IsEqualTo(sync.ActiveRouteDistanceTotal!.Value);
        await Assert.That(layer.ActiveRoutes[0].totalMeters).IsBetween(24_000, 28_000);
    }

    /// <summary>A route as the store has it, with these <c>[lon, lat]</c>
    /// coordinates.</summary>
    private static SignalkRoute Stored(string id, string coordinates) => new()
    {
        Id = id,
        Feature = new GeoJsonFeature
        {
            Geometry = new GeoJsonGeometry { Type = "LineString", Coordinates = JsonDocument.Parse(coordinates).RootElement },
        },
    };

    [Test]
    public async Task A_Route_The_Store_Has_Is_Drawn_Without_Asking_The_Server_And_Follows_Its_Changes()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);

        await sync.SyncAsync(data, new HashSet<string>(), [Stored("r1", "[[11.2, 54.5], [11.3, 54.6]]")]);

        await Assert.That(api.GeometryCount).IsEqualTo(0);
        await Assert.That(layer.ActiveRoutes[^1].coords[0]).IsEquivalentTo([54.5, 11.2], CollectionOrdering.Matching);

        var edited = Stored("r1", "[[11.25, 54.55], [11.3, 54.6]]");
        await sync.SyncAsync(data, new HashSet<string>(), [edited], changed: edited);

        await Assert.That(api.GeometryCount).IsEqualTo(0);
        await Assert.That(layer.ActiveRoutes[^1].coords[0]).IsEquivalentTo([54.55, 11.25], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("[[11.2, 54.5], [11.3, null]]", false)]  // the store's copy cannot be read
    [Arguments("[[11.2, 54.5], [11.3, 54.6]]", true)]   // the server's word is asked for
    public async Task A_Route_The_Store_Cannot_Give_Is_Fetched(string stored, bool force)
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(),
            [Stored("r1", stored)], force);

        await Assert.That(api.GeometryCount).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(api.CoordsByHref["/resources/routes/r1"]);
    }

    [Test]
    public async Task Repeat_Sync_Same_Href_And_Wp_No_Refetch_No_Redraw()
    {
        // Diff state: once drawn, an unchanged tick is a full no-op.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(54.7, 11.3)]
    [Arguments(54.6, 11.4)]
    public async Task A_Next_Point_That_Moves_In_One_Coordinate_Is_Drawn(double lat, double lon)
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", lat, lon, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Redraw_During_A_Refetch_Sends_What_Is_Drawn_But_Not_The_Route_Before()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        api.CoordsByHref["/resources/routes/r2"] = R1;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var gate = Hold(api);

        var refetch = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        sync.Redraw();
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
        var switched = sync.SyncAsync(ActiveRoute("/resources/routes/r2", 54.6, 11.3), new HashSet<string>(), []);
        sync.Redraw();

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
        gate.SetResult();
        await Task.WhenAll(refetch, switched);
    }

    [Test]
    public async Task A_Kept_Change_Is_Not_Overwritten_By_A_Fetch_That_Was_On_Its_Way()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var gate = Hold(api);
        var fetching = sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        sync.KeepChanged("r1", StoredRoute("[[7.80,48.00],[7.95,48.05]]"));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        gate.SetResult();
        await fetching;

        await Assert.That(layer.ActiveRoutes[^1].coords.Length).IsEqualTo(2);
    }

    [Test]
    public async Task New_Points_Are_Drawn_By_The_Next_Tick_When_The_Course_Was_Away_At_The_Answer()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.CoordsByHref[href] = R1;
        var gate = Hold(api);
        var fetching = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        data.ApplyBool("navigation.course.activeRoute.reverse", true);
        gate.SetResult();
        await fetching;
        data.ApplyBool("navigation.course.activeRoute.reverse", false);

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(R1);
    }

    [Test]
    public async Task Turning_Round_With_No_Leg_Known_Takes_The_Former_Direction_Off()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var back = new NavigationData(TestClock.New());
        back.ApplyString("navigation.course.activeRoute.href", href);
        back.ApplyBool("navigation.course.activeRoute.reverse", true);

        await sync.SyncAsync(back, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(1);
    }

    [Test]
    public async Task Turning_Round_Sends_The_Labels_Again_Also_When_They_Read_The_Same()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        api.MetaByHref[href] = [null, new RoutePointMeta("Fuel", null), null];
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        int pushes = layer.Labels.Count;

        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1, reverse: true), new HashSet<string>(), []);

        await Assert.That(layer.Labels.Count).IsEqualTo(pushes + 1);
    }

    [Test]
    public async Task A_Failed_Label_Push_Of_A_Forecast_Is_Made_Up_For_By_The_Next_Tick()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        layer.Failing = nameof(layer.SetActiveRouteWaypointLabels);
        await Assert.That(() => sync.SetWaypointForecast(href, false, [Leg(2, "12 kn", PressRoute)]))
            .Throws<InvalidOperationException>();
        layer.Failing = null;

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(layer.Labels[^1][2]?.Full).IsEqualTo("12 kn");
        await Assert.That(layer.Labels.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Next_Wp_Change_Redraws_Without_Refetch()
    {
        // Leg advance: same href, different next-WP coords. Reuses
        // cached coords (no second HTTP) but redraws with the new idx.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(1);     // cached
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
        await Assert.That(layer.ActiveRoutes[1].idx).IsEqualTo(2);
    }

    [Test]
    public async Task Point_Index_Change_Alone_Triggers_Redraw()
    {
        // pointIndex landing before nextPoint.position on page reload:
        // the redraw mustn't wait for nextPoint.position. A pointIndex
        // delta with the same next-WP coords should still fire.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Deactivation_Clears_Active_Overlay()
    {
        // Route deactivated (StopNavigation, server clears href);
        // controller clears the polyline + course line.
        var (sync, layer, api, chart, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        // Now no active route.
        await sync.SyncAsync(new NavigationData(TestClock.New()), new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(1);
        await Assert.That(chart.Count("ClearCourseLine")).IsEqualTo(1);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
    }

    [Test]
    public async Task Force_Refresh_Fetch_Fails_Keeps_Overlay_And_Retries_Later()
    {
        // Another client changed only the point descriptions, so the page
        // forces a refresh; the server answers 503 (API returns null).
        // The route the helm is following must stay on the chart, and a
        // later ordinary tick (nothing in the course moved) fetches again.
        var (sync, layer, api, _, _, time, _) = NewSync();
        const string href = "/resources/routes/r1";
        double[][] original = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        api.CoordsByHref[href] = original;
        var data = ActiveRoute(href, 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = layer.ActiveRouteClears;

        api.CoordsByHref[href] = null;
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(clears);
        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(original);
        // Stale until refetched: no "make WP n next" on it.
        await Assert.That(sync.ResolvePressedWaypoint(data, 54.7, 11.4, 50)).IsNull();

        // Same tick state, before the retry delay: no fetch storm.
        int fetches = api.GeometryCount;
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.GeometryCount).IsEqualTo(fetches);

        // Server back; after the delay an ordinary tick refetches and redraws.
        double[][] updated = [[54.5, 11.2], [54.6, 11.3], [54.8, 11.5]];
        api.CoordsByHref[href] = updated;
        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(fetches + 1);
        await Assert.That(layer.ActiveRouteClears).IsEqualTo(clears + 1);
        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(updated);
        await Assert.That(sync.ResolvePressedWaypoint(data, 54.8, 11.5, 50)?.Index).IsEqualTo(2);

        // Settled: the next ordinary tick doesn't fetch again.
        time.Advance(TimeSpan.FromSeconds(10));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.GeometryCount).IsEqualTo(fetches + 1);
    }

    [Test]
    public async Task Failed_Retry_Does_Not_Redraw()
    {
        // Server down for a while: each retry that fails again must not
        // push the same geometry, or the route blinks every 5 s.
        var (sync, layer, api, _, _, time, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = [[54.5, 11.2], [54.6, 11.3]];
        var data = ActiveRoute(href, 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.CoordsByHref[href] = null;
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        int draws = layer.ActiveRoutes.Count;
        int fetches = api.GeometryCount;

        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(fetches + 2);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws);

        // A real leg change during the outage still redraws (on the kept geometry).
        var advanced = ActiveRoute(href, 54.6, 11.3, pointIndex: 0);
        await sync.SyncAsync(advanced, new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws + 1);
    }

    [Test]
    public async Task Press_Null_While_A_Refetch_Is_In_Flight_Even_After_A_Concurrent_Redraw()
    {
        // The route is edited in place (forced sync, slow fetch). Meanwhile
        // the next point moves and a second tick redraws the old geometry.
        // A "make WP n next" press must not resolve against that geometry:
        // its indices may no longer match the route the server holds.
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        var gate = Hold(api);
        var forced = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        await Assert.That(forced.IsCompleted).IsFalse();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)).IsNull();

        var moved = ActiveRoute(href, 48.02, 7.84, pointIndex: 2);
        int draws = layer.ActiveRoutes.Count;
        await sync.SyncAsync(moved, new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws + 1);   // the concurrent redraw happened
        await Assert.That(sync.ResolvePressedWaypoint(moved, 48.00, 7.80, PressMpp)).IsNull();

        gate.SetResult();
        await forced;

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)?.Index).IsEqualTo(0);
    }

    [Test]
    public async Task A_Route_Stopped_During_Its_Fetch_Is_Not_Drawn()
    {
        var (sync, layer, api, chart, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var gate = Hold(api);
        var fetching = sync.SyncAsync(ActiveRoute(href, 48.01, 7.82), new HashSet<string>(), []);

        await sync.SyncAsync(new NavigationData(TestClock.New()), new HashSet<string>(), []);
        gate.SetResult();
        await fetching;

        await Assert.That(layer.ActiveRoutes).IsEmpty();
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
        await Assert.That((bool)chart.Calls.Last(c => c.Function == "SetCovered").Arguments[1]!).IsFalse();
    }

    [Test]
    public async Task A_Former_Routes_Late_Failure_Leaves_The_Next_One_Alone()
    {
        var (sync, _, api, _, _, time, _) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref[next] = PressRoute;
        var gate = Hold(api);
        var fetching = sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        api.GeometryHook = null;
        var data = ActiveRoute(next, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        gate.SetResult();
        await fetching;

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)?.Route.RouteId).IsEqualTo("r2");
        time.Advance(TimeSpan.FromMinutes(1));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.GeometryCount).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Route_Switched_During_Its_Fetch_Draws_Only_The_Next_One(bool nextAnswersFirst)
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string first = "/resources/routes/r1";
        const string next = "/resources/routes/r2";
        double[][] nextCoords = [[48.10, 7.80], [48.11, 7.82]];
        api.CoordsByHref[first] = PressRoute;
        api.CoordsByHref[next] = nextCoords;
        var firstGate = Hold(api);
        var firstSync = sync.SyncAsync(ActiveRoute(first, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var nextGate = Hold(api);
        var data = ActiveRoute(next, 48.11, 7.82, pointIndex: 1);
        var nextSync = sync.SyncAsync(data, new HashSet<string>(), []);

        if (nextAnswersFirst)
        {
            nextGate.SetResult();
            await nextSync;
            // The first one's answer, still out, holds up no press.
            await Assert.That(sync.ResolvePressedWaypoint(data, 48.10, 7.80, PressMpp)?.Route.RouteId).IsEqualTo("r2");
            firstGate.SetResult();
            await firstSync;
        }
        else
        {
            firstGate.SetResult();
            await firstSync;
            await Assert.That(layer.ActiveRoutes).IsEmpty();
            nextGate.SetResult();
            await nextSync;
        }

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes[0].id).IsEqualTo("r2");
        await Assert.That(layer.ActiveRoutes[0].coords).IsSameReferenceAs(nextCoords);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.10, 7.80, PressMpp)?.Index).IsEqualTo(0);
    }

    [Test]
    [Arguments("ClearActiveRoute")]
    [Arguments("SetCovered")]
    [Arguments("RemoveRoute")]
    [Arguments("SetActiveRoute")]
    public async Task A_Failed_Chart_Call_Of_A_Switch_Is_Made_Up_For_By_The_Next_Tick(string failing)
    {
        var (sync, layer, api, chart, _, _, _) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        api.CoordsByHref[next] = [[48.10, 7.80], [48.11, 7.82]];
        var enabled = new HashSet<string> { "r2" };
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), enabled, []);
        layer.Failing = failing;
        chart.Answers[failing] = () => throw new InvalidOperationException("the chart failed");
        var data = ActiveRoute(next, 48.11, 7.82, pointIndex: 1);
        await Assert.That(async () => await sync.SyncAsync(data, enabled, [])).Throws<InvalidOperationException>();
        // The line of the route before may still be hidden; it is not the
        // one drawn as active.
        await Assert.That(sync.SuppressesSavedRoute("r1")).IsFalse();
        layer.Failing = null;
        chart.Answers.Clear();
        int clears = layer.ActiveRouteClears, removals = layer.Removed.Count, draws = layer.ActiveRoutes.Count;

        await sync.SyncAsync(data, enabled, []);

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws + 1);
        await Assert.That(layer.ActiveRoutes[^1].id).IsEqualTo("r2");
        bool applied = failing == "SetActiveRoute";
        await Assert.That(layer.ActiveRouteClears).IsEqualTo(failing == "ClearActiveRoute" ? clears + 1 : clears);
        await Assert.That(layer.Removed.Count).IsEqualTo(applied ? removals : removals + 1);
    }

    [Test]
    public async Task A_Failed_Clear_Of_A_Stopped_Route_Is_Repeated()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        layer.Failing = nameof(layer.ClearActiveRoute);
        var stopped = new NavigationData(TestClock.New());
        await Assert.That(async () => await sync.SyncAsync(stopped, new HashSet<string>(), []))
            .Throws<InvalidOperationException>();
        layer.Failing = null;

        await sync.SyncAsync(stopped, new HashSet<string>(), []);
        await sync.SyncAsync(stopped, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(2);
    }

    [Test]
    public async Task A_Switch_Found_By_A_Forced_Sync_Clears_The_Former_Route_Even_If_The_Fetch_Fails()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);

        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.11, 7.82), new HashSet<string>(), [], force: true);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.12, 7.83, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Saved_Line_Shown_Between_Two_Activations_Is_Hidden_By_The_Second()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82), new HashSet<string>(), []);
        await sync.SyncAsync(new NavigationData(TestClock.New()), new HashSet<string>(), []);

        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82), new HashSet<string> { "r1" }, []);

        await Assert.That(layer.Removed).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task A_Failed_Chart_Call_Of_A_Refetch_Leaves_The_Route_Drawn_While_The_Server_Is_Down()
    {
        var (sync, layer, api, chart, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        chart.Answers["SetCovered"] = () => throw new InvalidOperationException("the chart failed");
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [], force: true))
            .Throws<InvalidOperationException>();
        chart.Answers.Clear();
        api.GeometryHook = () => throw new FormatException("not a route");

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(0);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
        await Assert.That(layer.ActiveRoutes[1].coords).IsSameReferenceAs(PressRoute);
        // The second tick waits for the retry delay.
        await Assert.That(api.GeometryCount).IsEqualTo(2);
    }

    [Test]
    public async Task A_Failed_Draw_Resolves_No_Press_And_The_Next_Tick_Drops_Old_Labels()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        sync.SetWaypointForecast(href, false, [Leg(2, "12 kn", PressRoute)]);
        layer.Failing = nameof(layer.SetActiveRouteWaypointLabels);
        await Assert.That(() => sync.SetWaypointForecast(href, false, []))
            .Throws<InvalidOperationException>();
        layer.Failing = null;
        layer.Failing = nameof(layer.SetActiveRoute);
        var advanced = ActiveRoute(href, 48.02, 7.84, pointIndex: 2);
        await Assert.That(async () => await sync.SyncAsync(advanced, new HashSet<string>(), []))
            .Throws<InvalidOperationException>();
        layer.Failing = null;
        await Assert.That(sync.ResolvePressedWaypoint(advanced, 48.00, 7.80, PressMpp)).IsNull();
        int pushes = layer.Labels.Count;

        await sync.SyncAsync(advanced, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(advanced, 48.00, 7.80, PressMpp)?.Index).IsEqualTo(0);
        await Assert.That(layer.Labels.Count).IsEqualTo(pushes + 1);
        await Assert.That(layer.Labels[^1].All(l => l is null)).IsTrue();
    }

    [Test]
    public async Task A_Failed_Clear_And_Fetch_Of_A_Switch_Do_Not_Leave_The_Former_Route_Drawn()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        layer.Failing = nameof(layer.ClearActiveRoute);
        var data = ActiveRoute("/resources/routes/r2", 48.11, 7.82);
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), []))
            .Throws<InvalidOperationException>();
        layer.Failing = null;

        // The server does not know r2's geometry.
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(2);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Failed_Clear_Of_Edited_Geometry_Is_Repeated_Whether_Or_Not_The_Leg_Is_Known(bool legKnown)
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        api.MetaByHref[href] = [new RoutePointMeta("Buoy A", null), null, null];
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        layer.Failing = nameof(layer.ClearActiveRoute);
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [], force: true))
            .Throws<InvalidOperationException>();
        layer.Failing = null;
        int draws = layer.ActiveRoutes.Count, pushes = layer.Labels.Count;
        var next = data;
        if (!legKnown)
        {
            next = new NavigationData(TestClock.New());
            next.ApplyString("navigation.course.activeRoute.href", href);
        }

        await sync.SyncAsync(next, new HashSet<string>(), []);
        await sync.SyncAsync(next, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(2);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(legKnown ? draws + 1 : draws);
        // The repeated clear took the labels along.
        await Assert.That(layer.Labels.Count).IsEqualTo(legKnown ? pushes + 1 : pushes);
        await Assert.That(sync.ResolvePressedWaypoint(next, 48.00, 7.80, PressMpp) is not null).IsEqualTo(legKnown);
    }

    [Test]
    public async Task A_Failed_Label_Push_Is_Repeated_While_The_Leg_Is_Unknown()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        sync.SetWaypointForecast(href, false, [Leg(2, "12 kn", PressRoute)]);
        layer.Failing = nameof(layer.SetActiveRouteWaypointLabels);
        await Assert.That(() => sync.SetWaypointForecast(href, false, []))
            .Throws<InvalidOperationException>();
        layer.Failing = null;
        var unknown = new NavigationData(TestClock.New());
        unknown.ApplyString("navigation.course.activeRoute.href", href);

        await sync.SyncAsync(unknown, new HashSet<string>(), []);

        await Assert.That(layer.Labels.Count).IsEqualTo(3);
        await Assert.That(layer.Labels[^1].All(l => l is null)).IsTrue();
    }

    [Test]
    public async Task A_Due_Retry_Does_Not_Take_Over_A_Forced_Sync()
    {
        // An edit of the active route ended: its overlay, dropped while
        // hidden, must be drawn again even though the server is down.
        var (sync, layer, api, chart, _, time, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.CoordsByHref[href] = null;
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        time.Advance(TimeSpan.FromMinutes(1));
        int draws = layer.ActiveRoutes.Count;
        var answer = Hold(api);
        var forced = sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await sync.SyncAsync(data, new HashSet<string>(), []);
        answer.SetResult();
        await forced;

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws + 1);
    }

    [Test]
    public async Task The_Leg_Drawn_Is_The_One_At_The_Answer_Not_At_The_Request()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        var gate = Hold(api);
        var fetching = sync.SyncAsync(data, new HashSet<string>(), []);
        data.Apply("navigation.course.activeRoute.pointIndex", 2);

        gate.SetResult();
        await fetching;

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes[0].idx).IsEqualTo(2);
    }

    [Test]
    public async Task An_Answer_After_The_Course_Moved_On_Draws_Only_If_The_Course_Is_Back()
    {
        // The course changed, but no tick has brought it here yet.
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        var gate = Hold(api);
        var fetching = sync.SyncAsync(data, new HashSet<string>(), []);
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r2");
        gate.SetResult();
        await fetching;
        await Assert.That(layer.ActiveRoutes).IsEmpty();

        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Leg_Change_While_The_Next_Route_Is_Fetched_Does_Not_Draw_The_Former_One()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        api.CoordsByHref[next] = [[48.10, 7.80], [48.11, 7.82]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        var answer = Hold(api);
        var data = ActiveRoute(next, 48.10, 7.80);
        var switching = sync.SyncAsync(data, new HashSet<string>(), []);

        data.Apply("navigation.course.activeRoute.pointIndex", 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);
        answer.SetResult();
        await switching;

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
        await Assert.That(layer.ActiveRoutes[1].id).IsEqualTo("r2");
        await Assert.That(layer.ActiveRoutes[1].idx).IsEqualTo(1);
    }

    [Test]
    public async Task A_Switch_Forgets_The_Total_Of_The_Route_Before()
    {
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNotNull();

        // The next route's geometry is not to be had.
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.11, 7.82), new HashSet<string>(), []);

        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
    }

    [Test]
    public async Task Force_Refresh_Fetch_Throws_Keeps_Overlay()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        double[][] original = [[54.5, 11.2], [54.6, 11.3]];
        api.CoordsByHref["/resources/routes/r1"] = original;
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = layer.ActiveRouteClears;
        api.GeometryHook = () => throw new HttpRequestException("down");

        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(clears);
        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(original);
    }

    [Test]
    public async Task Force_Refresh_Succeeds_Replaces_Overlay()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        api.MetaByHref["/resources/routes/r1"] = [null, new RoutePointMeta(null, "old")];
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = layer.ActiveRouteClears;

        double[][] updated = [[54.5, 11.2], [54.6, 11.3]];
        api.CoordsByHref["/resources/routes/r1"] = updated;
        api.MetaByHref["/resources/routes/r1"] = [null, new RoutePointMeta(null, "new")];
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(clears + 1);
        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(updated);
        await Assert.That(layer.Labels[^1][1]!.Point).IsEqualTo("new");
    }

    [Test]
    public async Task Route_Change_Fetch_Fails_Clears_Old_Route_And_Retries()
    {
        // A different route activated: the old drawing is the wrong
        // route, so it goes at once even though the new fetch fails.
        var (sync, layer, api, _, _, time, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        int clears = layer.ActiveRouteClears;
        int draws = layer.ActiveRoutes.Count;

        var r2 = ActiveRoute("/resources/routes/r2", 55.1, 12.1, pointIndex: 1);
        await sync.SyncAsync(r2, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRouteClears).IsEqualTo(clears + 1);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws);

        api.CoordsByHref["/resources/routes/r2"] = [[55.0, 12.0], [55.1, 12.1]];
        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(r2, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws + 1);
        await Assert.That(layer.ActiveRoutes[^1].id).IsEqualTo("r2");
    }

    [Test]
    public async Task Active_Route_Suppresses_Regular_Polyline_When_Enabled()
    {
        // The same id as a saved-route polyline + a brand-new active
        // route: the controller takes the regular polyline off the chart
        // so the active overlay doesn't double-stroke.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        var enabled = new HashSet<string> { "r1" };

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), enabled, []);

        await Assert.That(layer.Removed).IsEquivalentTo(["r1"]);
        await Assert.That(sync.SuppressesSavedRoute("r1")).IsTrue();
        await Assert.That(sync.SuppressesSavedRoute("r2")).IsFalse();
    }

    [Test]
    public async Task Switching_Active_Routes_Restores_Previous_Polyline()
    {
        // Active changes from r1 to r2; r1's regular polyline gets
        // restored via the page callback so the helm sees it again.
        var (sync, layer, api, _, _, _, page) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        api.CoordsByHref["/resources/routes/r2"] = [[55.0, 12.0], [55.1, 12.1]];
        var enabled = new HashSet<string> { "r1", "r2" };
        var available = new List<SignalkRoute>
        {
            new() { Id = "r1", Name = "First" },
            new() { Id = "r2", Name = "Second" },
        };

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), enabled, available);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 55.1, 12.1, pointIndex: 1), enabled, available);

        await Assert.That(page.Restored).IsEquivalentTo(["r1"]);
        await Assert.That(sync.SuppressesSavedRoute("r1")).IsFalse();
        await Assert.That(sync.SuppressesSavedRoute("r2")).IsTrue();
    }

    [Test]
    public async Task Stop_Pending_Redraw_Comes_Up_Dimmed()
    {
        // The leg advances while a stop is pending: the redrawn route
        // carries the dim from StopNavigationFlow.
        var (sync, layer, api, _, stopPending, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes[^1].stopping).IsFalse();

        stopPending.Value = true;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes[^1].idx).IsEqualTo(2);
        await Assert.That(layer.ActiveRoutes[^1].stopping).IsTrue();
    }

    [Test]
    public async Task Route_Name_Falls_Back_To_AvailableRoutes_Name()
    {
        // Active route name from delta is null; controller looks up
        // the human-readable name in availableRoutes so the popup
        // never reads "Route abc-12".
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        var available = new List<SignalkRoute> { new() { Id = "r1", Name = "Friday Sail" } };
        var data = new NavigationData(TestClock.New());
        // Deliberately apply only the href (no name) and the next-point coords.
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        data.ApplyCourseNextPointPosition(54.6, 11.3);
        data.Apply("navigation.course.activeRoute.pointIndex", 1);

        await sync.SyncAsync(data, new HashSet<string>(), available);

        await Assert.That(layer.ActiveRoutes[0].name).IsEqualTo("Friday Sail");

        var (other, unnamed, otherApi, _, _, _, _) = NewSync();
        otherApi.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await other.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(unnamed.ActiveRoutes[0].name).IsEqualTo("");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Geometry_Fetch_That_Throws_Does_Not_Propagate(bool timeout)
    {
        // Pins runtime stability: a slow / unreachable SK
        // server (HttpClient 8 s timeout -> TaskCanceledException;
        // connection refused, DNS failure -> HttpRequestException)
        // must NOT propagate out of SyncAsync, because HandleDataChanged
        // is async-void and an unhandled exception there terminates
        // the WASM runtime ("Assert failed: .NET runtime already exited
        // with 1"). A raw `await _routeApi.GetGeometryAsync(href)`
        // with no try/catch is enough to trigger it.
        var (sync, _, api, _, _, _, _) = NewSync();
        api.GeometryHook = () => throw (timeout
            ? new TaskCanceledException("net_http_request_timedout, 8")
            : (Exception)new HttpRequestException("Connection refused"));
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r-slow");
        data.ApplyCourseNextPointPosition(54.5, 11.2);
        data.Apply("navigation.course.activeRoute.pointIndex", 0);

        // Must complete without throwing - the catch-and-log inside
        // SyncAsync swallows it. A future regression that
        // removes the try/catch would surface here as TUnit reporting
        // an unhandled task exception.
        await sync.SyncAsync(data, new HashSet<string>(), []);

        // The fetch was attempted (so we're testing the right path).
        await Assert.That(api.GeometryCount).IsEqualTo(1);
    }

    // --- a route followed from its end ------------------------------------

    [Test]
    public async Task A_Reversed_Route_Is_Drawn_Labelled_And_Pressed_In_Travel_Order()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = [.. PressRoute, [48.03, 7.86]];
        api.MetaByHref[href] = [new RoutePointMeta("Home", null), null, null, null];
        // On the first leg back: the server's index 1 is the last stored point but one.
        var data = ActiveRoute(href, 48.02, 7.84, pointIndex: 1, reverse: true);

        await sync.SyncAsync(data, new HashSet<string>(), []);

        var drawn = layer.ActiveRoutes.Single();
        await Assert.That(drawn.coords[drawn.idx]).IsEquivalentTo(new[] { 48.02, 7.84 });
        await Assert.That(drawn.coords[^1]).IsEquivalentTo(new[] { 48.00, 7.80 });
        await Assert.That(layer.Labels[^1].Select(l => l is not null)).IsEquivalentTo(new[] { false, false, false, true });
        // The index sent for "Make WP N next" counts the same way.
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.01, 7.82, PressMpp))
            .IsEqualTo(new PressedWaypoint(sync.DrawnPoints(data)!, 2));
        await Assert.That(sync.DrawnPoints(data)?.Reverse).IsTrue();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.03, 7.86, PressMpp)?.Index).IsEqualTo(0);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)?.IsNext).IsTrue();
    }

    [Test]
    public async Task Turning_Round_Redraws_The_Route_The_Other_Way_Without_A_Fetch()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        api.MetaByHref[href] = [new RoutePointMeta("Home", null), null, null];
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        sync.SetWaypointForecast(href, false, [Leg(1, "14:20", PressRoute)]);

        // The middle waypoint is the next one either way.
        var back = ActiveRoute(href, 48.01, 7.82, pointIndex: 1, reverse: true);
        await Assert.That(sync.ResolvePressedWaypoint(back, 48.02, 7.84, PressMpp)).IsNull();
        await sync.SyncAsync(back, new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes[^1].coords.SequenceEqual([PressRoute[2], PressRoute[1], PressRoute[0]])).IsTrue();
        await Assert.That(sync.ResolvePressedWaypoint(back, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(0);
        // The forecast was for the way out; the waypoint's own label moves with it.
        await Assert.That(Fulls(layer.Labels[^1])).IsEquivalentTo(new string?[] { null, null, null });
        await Assert.That(layer.Labels[^1][2]).IsNotNull();
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes[^1].coords.SequenceEqual(PressRoute)).IsTrue();
    }

    // --- a route or saved line that is not to be had -----------------------

    [Test]
    [Arguments(404)]
    [Arguments(200)]
    public async Task A_Route_The_Server_No_Longer_Has_Or_That_Cannot_Be_Read_Is_Taken_Off_And_Told_Once(int status)
    {
        var (sync, layer, api, _, _, time, page) = NewSync();
        api.MissingStatus = status;
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        api.Missing.Add(href);
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        await Assert.That(layer.ActiveRouteClears).IsEqualTo(1);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();

        // Asked again now and then, not on every tick.
        time.Advance(TimeSpan.FromSeconds(10));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.GeometryCount).IsEqualTo(2);
        time.Advance(TimeSpan.FromSeconds(30));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.GeometryCount).IsEqualTo(3);
        await Assert.That(page.Missing).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(1);

        // The server was only starting up.
        api.Missing.Clear();
        time.Advance(TimeSpan.FromSeconds(30));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Saved_Line_That_Failed_To_Come_Back_Is_Tried_Again()
    {
        var (sync, _, api, _, _, time, page) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var enabled = new HashSet<string> { "r1" };
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), enabled, []);
        page.IsRestoreFailing = true;
        var none = new NavigationData(TestClock.New());

        // After a while, not on the next tick.
        for (int i = 0; i < 2; i++) await sync.SyncAsync(none, enabled, []);
        await Assert.That(page.Restored.Count).IsEqualTo(1);
        page.IsRestoreFailing = false;
        time.Advance(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 2; i++) await sync.SyncAsync(none, enabled, []);

        await Assert.That(page.Restored.Count).IsEqualTo(2);
    }

    // --- Waypoint forecast labels ---------------------------------------

    private static readonly double[][] R1 = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];

    private static RouteLegForecast Leg(int index, string label, double[][]? coords = null) =>
        new(index, (coords ?? R1)[index][0], (coords ?? R1)[index][1], null, null, false, label, "short " + label);

    private static string?[] Fulls(RouteWaypointLabel?[] labels) => labels.Select(l => l?.Full).ToArray();

    [Test]
    public async Task ForecastLabels_PushedOnceTheGeometryIsDrawn_IndexedLikeTheCoords()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        // The forecast can land before the route is drawn.
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20"), Leg(2, "15:40")]);
        await Assert.That(layer.Labels.Count).IsEqualTo(0);

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(Fulls(layer.Labels.Single())).IsEquivalentTo(new string?[] { null, "14:20", "15:40" });
        await Assert.That(layer.Labels.Single()[1]!.Short).IsEqualTo("short 14:20");
    }

    [Test]
    public async Task PointLabels_PushedWithoutAForecast()
    {
        // Imported PredictWind route activated with the forecast off:
        // the points' decoded names still reach the chart tooltips.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.MetaByHref["/resources/routes/r1"] =
            [new RoutePointMeta("WP1", "2026-12-15 16:00 · TWS 13.9 kn"), new RoutePointMeta("WP2", null), new RoutePointMeta("Buoy C", null)];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        var pushed = layer.Labels.Single();
        await Assert.That(pushed[0]!.Point).IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn");
        await Assert.That(pushed[0]!.Full).IsNull();
        await Assert.That(pushed[1]).IsNull();
        await Assert.That(pushed[2]!.Point).IsEqualTo("Buoy C");
    }

    [Test]
    public async Task PointLabels_CombineWithTheForecast()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.MetaByHref["/resources/routes/r1"] = [null, new RoutePointMeta(null, "Buoy B"), null];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20"), Leg(2, "15:40")]);

        var last = layer.Labels[^1];
        await Assert.That(last[1]).IsEqualTo(new RouteWaypointLabel("14:20", "short 14:20", "Buoy B"));
        await Assert.That(last[2]).IsEqualTo(new RouteWaypointLabel("15:40", "short 15:40"));
    }

    [Test]
    public async Task PointLabels_GoneAfterSwitchingToARouteWithout()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.MetaByHref["/resources/routes/r1"] = [new RoutePointMeta(null, "a"), null, null];
        api.CoordsByHref["/resources/routes/r2"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        int pushes = layer.Labels.Count;

        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        // The route change cleared the layer's labels; r2 has none to push.
        await Assert.That(layer.Labels.Count).IsEqualTo(pushes);
    }

    [Test]
    public async Task ForecastLabels_UnchangedAreNotPushedAgain()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20")]);
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20")]);
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:30")]);

        await Assert.That(layer.Labels.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ForecastLabels_ForAnotherRoute_AreNotShown()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        sync.SetWaypointForecast("/resources/routes/old", false, [Leg(1, "14:20")]);

        // Nothing drawn, nothing to clear.
        await Assert.That(layer.Labels.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ForecastLabels_AfterAnInPlaceEdit_OnlyWaypointsStillInPlaceKeepTheirs()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "WP2 fc"), Leg(2, "WP3 fc")]);

        // The helm drags WP 2: its forecast no longer applies, WP 3's does.
        double[][] dragged = [[54.5, 11.2], [54.62, 11.33], [54.7, 11.4]];
        api.CoordsByHref["/resources/routes/r1"] = dragged;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.62, 11.33, pointIndex: 1),
            new HashSet<string>(), [], force: true);
        await Assert.That(Fulls(layer.Labels[^1])).IsEquivalentTo(new string?[] { null, null, "WP3 fc" });

        // Then inserts one after WP 1: every index moved, no stale label is pushed
        // (the redraw cleared the layer's labels).
        int pushes = layer.Labels.Count;
        double[][] inserted = [[54.5, 11.2], [54.55, 11.25], [54.62, 11.33], [54.7, 11.4]];
        api.CoordsByHref["/resources/routes/r1"] = inserted;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.55, 11.25, pointIndex: 1),
            new HashSet<string>(), [], force: true);
        await Assert.That(layer.Labels.Count).IsEqualTo(pushes);
    }

    [Test]
    public async Task ForecastLabels_SwitchedOff_ClearsThem_AndARouteChangeStartsClean()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.CoordsByHref["/resources/routes/r2"] = [[55.5, 11.2], [55.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20")]);

        sync.SetWaypointForecast(null, false, []);
        await Assert.That(Fulls(layer.Labels[^1])).IsEquivalentTo(new string?[] { null, null, null });

        // r2 replaces r1: the chart dropped r1's labels with it, and the
        // stale r1 forecast is not re-applied to r2.
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20")]);
        int pushes = layer.Labels.Count;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 55.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(layer.Labels.Count).IsEqualTo(pushes);
    }

    // --- ResolvePressedWaypoint (chart menu "Make WP N next") ---

    // Three WPs ~1.9 km apart; 10 m/px puts the 24 px reach at 240 m.
    private static readonly double[][] PressRoute = [[48.00, 7.80], [48.01, 7.82], [48.02, 7.84]];
    private const double PressMpp = 10;

    [Test]
    public async Task Pressed_Waypoint_Resolves_On_The_Drawn_Route()
    {
        // Typical use: next WP is WP 2, the helm long-presses WP 3.
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp))
            .IsEqualTo(new PressedWaypoint(sync.DrawnPoints(data)!, 2));
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)?.Index).IsEqualTo(0);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.01, 7.82, PressMpp))
            .IsEqualTo(new PressedWaypoint(sync.DrawnPoints(data)!, 1));
    }

    [Test]
    public async Task Pressed_Waypoint_Null_Before_Any_Route_Is_Drawn()
    {
        var (sync, _, _, _, _, _, _) = NewSync();
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Null_While_The_Geometry_Is_Still_The_Previous_Routes()
    {
        // The course switched to r2 (delta landed) but SyncAsync has not
        // refetched yet: r1's geometry must not resolve an index for r2.
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);

        var switched = ActiveRoute("/resources/routes/r2", 48.01, 7.82, pointIndex: 1);

        await Assert.That(sync.ResolvePressedWaypoint(switched, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Null_After_Deactivation()
    {
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var none = new NavigationData(TestClock.New());
        await sync.SyncAsync(none, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(none, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Knows_The_Clamped_Next_Waypoint()
    {
        // A server pointIndex past the end (geometry shortened) draws the
        // marker on the last WP; that one is next for the menu too.
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.02, 7.84, pointIndex: 5);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)?.IsNext).IsTrue();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.01, 7.82, PressMpp)?.Index).IsEqualTo(1);
    }

    [Test]
    public async Task Pressed_Waypoint_Null_While_A_Stop_Is_Pending()
    {
        // Stop tapped, server not yet cleared: re-routing now could revive
        // the course the helm just stopped.
        var (sync, _, api, _, stopPending, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNotNull();

        stopPending.Value = true;

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Null_While_Nothing_Is_Drawn_For_An_Unknown_Leg()
    {
        // Geometry fetched, but neither pointIndex nor the next point has
        // arrived: nothing is drawn, so there is nothing to press on.
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.GeometryCount).IsEqualTo(1);
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(0);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Knows_The_Drawn_Next_Waypoint_Even_If_The_Leg_Is_Unknown_Now()
    {
        // Drawn with WP 2 as next; a later state without pointIndex or next
        // point (same href) still knows the marked waypoint.
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var later = new NavigationData(TestClock.New());
        later.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");

        await Assert.That(sync.ResolvePressedWaypoint(later, 48.01, 7.82, PressMpp)?.IsNext).IsTrue();
        await Assert.That(sync.ResolvePressedWaypoint(later, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(2);
    }

    [Test]
    public async Task Pressed_Waypoint_Null_During_A_Forced_Refetch_After_A_Failed_Fetch()
    {
        // Forced refresh (route edited in place) whose fetch fails: the old
        // overlay stays drawn but is stale, so no press resolves on it.
        var (sync, _, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.GeometryHook = () => throw new HttpRequestException("down");

        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    // --- Redraw -----------------------------------------------------

    private static (ActiveRouteController Sync, ChartCallRecorder Layer, FakeRouteApi Api,
        System.Runtime.CompilerServices.StrongBox<bool> StopPending) NewRecordingSync()
    {
        var layer = new ChartCallRecorder();
        var api = new FakeRouteApi();
        // Stands in for StopNavigationFlow.StopInProgress.
        var stopPending = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var sync = new ActiveRouteController(
            new FakeMapLayers(layer.Around(MapLayers.Silent)),
            api,
            isCourseStopping: () => stopPending.Value,
            onRestoreSavedRoute: _ => { },
            onRouteMissing: () => { },
            time: new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)),
            logger: NullLogger<ActiveRouteController>.Instance);
        return (sync, layer, api, stopPending);
    }

    [Test]
    public async Task Redraw_Draws_The_Active_Route_On_Its_Leg_With_Labels_And_Stopping_Dim()
    {
        // Under way on leg 2 of a saved route with the forecast labels on;
        // the helm edits the route, taps Stop and ends the edit before the
        // server has confirmed: the overlay comes back on leg 2 with its
        // labels and the "stopping" dim. No geometry is fetched.
        var (sync, layer, api, stopPending) = NewRecordingSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        var enabled = new HashSet<string> { "r1" };
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20"), Leg(2, "15:40")]);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), enabled, []);
        stopPending.Value = true;
        string drawnRoute = layer.Calls.Single(c => c.Function == "SetActiveRoute").ToString();
        string drawnLabels = layer.Calls.Single(c => c.Function == "SetActiveRouteWaypointLabels").ToString();

        var redrawn = await layer.CallsOf(async () => sync.Redraw());

        // The stopping dim rides on the redraw itself.
        string stoppingRoute = drawnRoute.Replace(",false]", ",true]", StringComparison.Ordinal);
        await Assert.That(stoppingRoute).IsNotEqualTo(drawnRoute);
        await Assert.That(redrawn).IsEquivalentTo([stoppingRoute, drawnLabels],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(drawnRoute).Contains(",2,\"r1\",\"Test Route\",");
        await Assert.That(api.GeometryCount).IsEqualTo(1);
    }

    /// <summary>Route r1 as the resource store has it, its points in GeoJSON
    /// order.</summary>
    private static SignalkRoute StoredRoute(string points)
    {
        var route = JsonSerializer.Deserialize<SignalkRoute>(
            $$"""{ "feature": { "geometry": { "type": "LineString", "coordinates": {{points}} } } }""", JsonSerializerOptions.Web)!;
        route.Id = "r1";
        return route;
    }

    [Test]
    [Arguments("[[7.80,48.00],[7.95,48.05]]", true)]
    [Arguments("[[7.80,48.00],[null],[7.95,48.05]]", false)]
    public async Task A_Changed_Route_Is_Taken_From_The_Store_When_The_Server_Does_Not_Answer(string points, bool readable)
    {
        var (sync, layer, api, _, _, _, page) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int fetches = api.GeometryCount, clears = layer.ActiveRouteClears;
        api.GeometryHook = () => throw new HttpRequestException("down");
        var changed = StoredRoute(points);

        await sync.SyncAsync(data, new HashSet<string>(), [], changed: changed);
        int draws = layer.ActiveRoutes.Count;
        sync.Redraw();

        await Assert.That((api.GeometryCount, layer.ActiveRouteClears, page.Missing)).IsEqualTo((fetches, clears + 1, readable ? 0 : 1));
        // A redraw sends the new points; those that cannot be read are no
        // plan to steer by.
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(readable ? draws + 1 : draws);
        if (readable) await Assert.That(layer.ActiveRoutes[^1].coords).IsEquivalentTo(new double[][] { [48.00, 7.80], [48.05, 7.95] });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Changed_Route_Outlives_A_Failed_Chart_Call_And_Replaces_A_Fetch_On_Its_Way(bool reverse)
    {
        var (sync, layer, api, chart, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1, reverse: reverse);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var gate = Hold(api);
        var fetching = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        chart.Answers["SetCovered"] = () => throw new InvalidOperationException("the chart failed");
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [],
            changed: StoredRoute("[[7.80,48.00],[7.95,48.05]]"))).Throws<InvalidOperationException>();
        chart.Answers.Clear();
        int fetches = api.GeometryCount;

        await sync.SyncAsync(data, new HashSet<string>(), []);
        gate.SetResult();
        await fetching;

        double[] latitudes = reverse ? [48.05, 48.00] : [48.00, 48.05];
        await Assert.That(api.GeometryCount).IsEqualTo(fetches);
        await Assert.That(layer.ActiveRoutes[^1].coords.Select(c => c[0]).SequenceEqual(latitudes)).IsTrue();
    }

    [Test]
    public async Task A_Changed_Route_Is_Not_Drawn_As_The_Next_One()
    {
        var (sync, layer, api, chart, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = api.CoordsByHref["/resources/routes/r2"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        chart.Answers["SetCovered"] = () => throw new InvalidOperationException("the chart failed");
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [],
            changed: StoredRoute("[[7.80,48.00],[7.95,48.05]]"))).Throws<InvalidOperationException>();
        chart.Answers.Clear();

        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.05, 7.95, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes[^1].coords).IsSameReferenceAs(PressRoute);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Route_The_Store_Dropped_Goes_Off_The_Chart_While_The_Server_Does_Not_Answer(bool force)
    {
        var (sync, layer, api, _, _, time, page) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = layer.ActiveRouteClears, draws = layer.ActiveRoutes.Count;
        api.GeometryHook = () => throw new HttpRequestException("503");

        sync.KeepChanged("r1", null);
        await sync.SyncAsync(data, new HashSet<string>(), [], force);
        await Assert.That((layer.ActiveRouteClears, page.Missing)).IsEqualTo((clears + 1, 1));
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();

        // No answer to the next question does not bring it back either.
        time.Advance(TimeSpan.FromSeconds(30));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        sync.Redraw();
        await Assert.That((layer.ActiveRoutes.Count, page.Missing)).IsEqualTo((draws, 1));

        // The store has it again: another plotter put it back.
        await sync.SyncAsync(data, new HashSet<string>(), [], changed: StoredRoute("[[7.80,48.00],[7.95,48.05]]"));
        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws + 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Route_Changed_While_The_Course_Was_Elsewhere_Is_Drawn_As_Changed(bool whileFetching)
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var gate = Hold(api);
        var fetching = whileFetching ? sync.SyncAsync(data, new HashSet<string>(), [], force: true) : Task.CompletedTask;
        int fetches = api.GeometryCount;

        sync.KeepChanged("r1", StoredRoute("[[7.80,48.00],[7.95,48.05]]"));
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)).IsNull();
        gate.SetResult();
        await fetching;
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.GeometryCount).IsEqualTo(fetches);
        await Assert.That(layer.ActiveRoutes[^1].coords.Length).IsEqualTo(2);
    }

    [Test]
    public async Task A_Route_Gone_While_The_Course_Was_Elsewhere_Is_Not_Drawn_From_A_Kept_Change()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int draws = layer.ActiveRoutes.Count;
        sync.KeepChanged("r1", StoredRoute("[[7.80,48.00],[7.95,48.05]]"));

        sync.KeepChanged("r1", null);
        api.Missing.Add(href);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(layer.ActiveRoutes.Count).IsEqualTo(draws);
    }

    [Test]
    public async Task A_Failed_Redraw_Has_The_Next_Tick_Send_The_Labels_Again()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        sync.SetWaypointForecast(href, false, [Leg(2, "12 kn", PressRoute)]);
        layer.Failing = nameof(layer.SetActiveRoute);
        await Assert.That(sync.Redraw).Throws<InvalidOperationException>();
        layer.Failing = null;
        api.GeometryHook = () => throw new HttpRequestException("down");
        int pushes = layer.Labels.Count;

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(layer.Labels.Count).IsEqualTo(pushes + 1);
        await Assert.That(layer.Labels[^1][2]?.Full).IsEqualTo("12 kn");
    }

    [Test]
    public async Task A_Failed_Redraw_Has_The_Next_Tick_Draw()
    {
        var (sync, layer, api, _, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        layer.Failing = nameof(layer.SetActiveRoute);
        await Assert.That(sync.Redraw).Throws<InvalidOperationException>();
        layer.Failing = null;
        int draws = layer.ActiveRoutes.Count;

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That((layer.ActiveRoutes.Count, api.GeometryCount)).IsEqualTo((draws + 1, 1));
    }

    [Test]
    public async Task Labels_Pushed_Before_The_Overlay_Was_Drawn_Are_Sent_With_The_First_Draw_After_A_Redraw()
    {
        // The forecast landed while no leg was known yet, so the labels went
        // out with no overlay drawn; an edit of the route has made the chart
        // drop them since. The first draw after it sends them again.
        var (sync, layer, api, _) = NewRecordingSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        var noLeg = new NavigationData(TestClock.New());
        noLeg.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        await sync.SyncAsync(noLeg, new HashSet<string>(), []);
        sync.SetWaypointForecast("/resources/routes/r1", false, [Leg(1, "14:20")]);
        await Assert.That(layer.Count("SetActiveRouteWaypointLabels")).IsEqualTo(1);

        sync.Redraw();
        layer.Calls.Clear();
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(layer.Count("SetActiveRouteWaypointLabels")).IsEqualTo(1);
    }
}
