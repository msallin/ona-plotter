using Microsoft.Extensions.Time.Testing;
using System.Net.Http;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the diff-and-watchdog logic of <see cref="ActiveRouteController"/>.
/// The href / next-WP / pointIndex precedence is the highest-value
/// surface to lock in: a regression silently leaves the helm with a
/// bearing line pointing at the wrong leg.
/// </summary>
public class ActiveRouteControllerTests
{
    private sealed class FakeRouteJs : IMapRouteJs
    {
        public List<(double[][] coords, int idx, string id, string name, double totalNm, bool stopping)> ActiveRoutes { get; } = [];
        public int ActiveRouteClears { get; private set; }
        public int CourseLineClears { get; private set; }
        public List<bool> StoppingFlags { get; } = [];
        public List<string> Removed { get; } = [];

        // The controller draws no saved routes: the page does.
        public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null) => Task.CompletedTask;

        public Task RemoveRouteAsync(string id)
        {
            Removed.Add(id);
            return RemoveGate?.Task ?? Task.CompletedTask;
        }

        /// <summary>When non-null, RemoveRouteAsync waits for this.</summary>
        public TaskCompletionSource? RemoveGate { get; set; }

        /// <summary>When non-null, SetActiveRouteAsync waits for this.</summary>
        public TaskCompletionSource? DrawGate { get; set; }

        public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm,
            bool stopping)
        {
            ActiveRoutes.Add((coords, wpIndex, routeId, routeName, totalNm, stopping));
            return DrawGate?.Task ?? Task.CompletedTask;
        }

        /// <summary>When non-null, ClearActiveRouteAsync waits for this
        /// (a slow interop call), so a test can run a tick inside the
        /// clear-then-replace window of a refetch.</summary>
        public TaskCompletionSource? ClearGate { get; set; }

        public async Task ClearActiveRouteAsync()
        {
            ActiveRouteClears++;
            if (ClearGate is { } gate) await gate.Task;
        }

        public List<RouteWaypointLabel?[]> Labels { get; } = [];
        /// <summary>When non-null, SetActiveRouteWaypointLabelsAsync waits for this.</summary>
        public TaskCompletionSource? LabelGate { get; set; }
        public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels)
        {
            Labels.Add(labels);
            return LabelGate?.Task ?? Task.CompletedTask;
        }

        public Task SetActiveOverlayHiddenAsync(bool hidden) => Task.CompletedTask;

        public Task SetActiveRouteStoppingAsync(bool stopping)
        {
            StoppingFlags.Add(stopping);
            return Task.CompletedTask;
        }

        public Task ClearCourseLineAsync()
        {
            CourseLineClears++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRouteApi : IRouteApi
    {
        public Dictionary<string, double[][]?> CoordsByHref { get; } = [];
        public Dictionary<string, RoutePointMeta?[]?> MetaByHref { get; } = [];
        public int FetchCount { get; private set; }
        /// <summary>When non-null, the geometry fetch throws this
        /// exception instead of returning. Used to drive the timeout /
        /// transport-failure path in SyncAsync.</summary>
        public Func<Exception>? ThrowOnFetch { get; set; }

        public Task<List<SignalkRoute>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<SignalkRoute>());

        /// <summary>Hrefs the server says it does not have.</summary>
        public HashSet<string> Missing { get; } = [];
        public int MissingStatus { get; set; } = 404;

        /// <summary>When non-null, the geometry fetch waits for this
        /// before answering (a slow server), so a test can run another
        /// tick while it is out.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public async Task<ApiResult<RouteGeometry>> GetGeometryAsync(string href, CancellationToken ct = default)
        {
            FetchCount++;
            if (Gate is { } gate) await gate.Task;
            if (ThrowOnFetch is { } make) throw make();
            if (Missing.Contains(href)) return ApiResult<RouteGeometry>.Fail("gone", MissingStatus);
            return CoordsByHref.GetValueOrDefault(href) is { } c
                ? ApiResult<RouteGeometry>.Ok(new(c, MetaByHref.GetValueOrDefault(href)))
                : ApiResult<RouteGeometry>.Fail("down", 503);
        }

        public Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, SignalkRoute? copyOf = null, CancellationToken ct = default) =>
            Task.FromResult(ResourceWriteResult<SignalkRoute>.Stored(new SignalkRoute { Id = "new-1", Name = name }));

        public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(ApiResult.Ok);

        public Task<ApiResult<SignalkRoute>> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(ApiResult<SignalkRoute>.Fail("not supported by this fake"));

        public Task<ResourceWriteResult<SignalkRoute>> UpdateAsync(SignalkRoute stored, RouteChanges changes, CancellationToken ct = default) =>
            Task.FromResult(ResourceWriteResult<SignalkRoute>.Stored(stored));
    }

    /// <summary>
    /// Stub IMapControlsJs that records SetRangeScaleHiddenAsync
    /// calls. ActiveRouteController uses it to toggle the bottom-centre
    /// range-scale chip when a route activates / deactivates; the
    /// recording lets the test pin that the calls fire at the right
    /// transitions. Other IMapControlsJs methods stay as no-ops -
    /// the sync only touches this one.
    /// </summary>
    private sealed class FakeControlsJs : IMapControlsJs
    {
        public List<bool> RangeScaleHidden { get; } = [];
        /// <summary>When non-null, SetRangeScaleHiddenAsync waits for this.</summary>
        public TaskCompletionSource? Gate { get; set; }
        public Task SetRangeScaleHiddenAsync(bool hidden)
        {
            RangeScaleHidden.Add(hidden);
            return Gate?.Task ?? Task.CompletedTask;
        }
        public Task SetSignalKBaseUrlAsync(string url) => Task.CompletedTask;
        public Task SetMapOrientationAsync(string mode) => Task.CompletedTask;
        public Task SetFollowAsync(bool follow) => Task.CompletedTask;
        public Task ClearLaylinesAsync() => Task.CompletedTask;
        public Task SetShipLinesVisibleAsync(bool enabled) => Task.CompletedTask;
        public Task SetRadarRangeRingsAsync(bool enabled, int count) => Task.CompletedTask;
        public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count) => Task.CompletedTask;
        public Task SetRadarUseWireBearingAsync(bool value) => Task.CompletedTask;
        public Task SetRadarClutterFilterAsync(bool enabled) => Task.CompletedTask;
        public Task SetRadarBearingCorrectionAsync(double degrees) => Task.CompletedTask;
        public Task SetNightModeAsync(bool enabled) => Task.CompletedTask;
        public Task SetBigTypeAsync(bool enabled) => Task.CompletedTask;
        public Task SetGuardZoneAsync(double radiusNm, double lookaheadMin, double outerRingMultiplier) => Task.CompletedTask;
        public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) => Task.CompletedTask;
        public Task PanToAsync(double lat, double lon) => Task.CompletedTask;
        public Task ShowFirstFixAsync(double lat, double lon, double zoom) => Task.CompletedTask;
        public Task ZoomToTrackAsync(OnaPlotter.Engine.FitInsets insets) => Task.CompletedTask;
        public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, OnaPlotter.Engine.FitInsets insets) => Task.CompletedTask;
        public Task ZoomByStepAsync(bool zoomIn) => Task.CompletedTask;
        public Task ZoomByLevelsAsync(bool zoomIn, double levels) => Task.CompletedTask;
        public Task FlyToSearchResultAsync(double lat, double lon, double? zoom) => Task.CompletedTask;
        public Task ClearSearchPinAsync() => Task.CompletedTask;
        public Task RefreshPaletteAsync() => Task.CompletedTask;
        public Task EnableKeyboardShortcutsAsync<T>(Microsoft.JSInterop.DotNetObjectReference<T> dotNetRef, string[] keys) where T : class => Task.CompletedTask;
        public Task ApplyFrameAsync(object frame) => Task.CompletedTask;
        public Task<double[]?> GetMapCenterAsync() => Task.FromResult<double[]?>(null);
    }

    private static (
        ActiveRouteController sync,
        FakeRouteJs js,
        FakeRouteApi api,
        FakeControlsJs controls,
        System.Runtime.CompilerServices.StrongBox<bool> stopPending,
        FakeTimeProvider time)
    NewSync()
    {
        var js = new FakeRouteJs();
        var api = new FakeRouteApi();
        var controls = new FakeControlsJs();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        // Stands in for StopNavigationFlow.StopInProgress.
        var stopPending = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var sync = new ActiveRouteController(
            js, controls, api,
            isCourseStopping: () => stopPending.Value,
            time: time);
        return (sync, js, api, controls, stopPending, time);
    }

    private static NavigationData ActiveRoute(string href, double nextLat, double nextLon, int? pointIndex = 0,
        bool reverse = false)
    {
        var data = new NavigationData();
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
        // resolves the leg index, and pushes to JS.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes[0].id).IsEqualTo("r1");
        await Assert.That(js.ActiveRoutes[0].idx).IsEqualTo(1);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNotNull();
        // Popup length is the C#-computed total in nautical miles.
        await Assert.That(js.ActiveRoutes[0].totalNm)
            .IsEqualTo(sync.ActiveRouteDistanceTotal!.Value / 1852.0).Within(1e-9);
        await Assert.That(js.ActiveRoutes[0].totalNm).IsGreaterThan(13.0).And.IsLessThan(15.0);
    }

    [Test]
    public async Task Repeat_Sync_Same_Href_And_Wp_No_Refetch_No_Redraw()
    {
        // Diff state: once drawn, an unchanged tick is a full no-op.
        // The diff gate matches the byte-equivalent behaviour of the
        // pre-extraction Map.razor SyncActiveRouteAsync.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Next_Wp_Change_Redraws_Without_Refetch()
    {
        // Leg advance: same href, different next-WP coords. Reuses
        // cached coords (no second HTTP) but redraws with the new idx.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(1);     // cached
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes[1].idx).IsEqualTo(2);
    }

    [Test]
    public async Task Point_Index_Change_Alone_Triggers_Redraw()
    {
        // pointIndex landing before nextPoint.position on page reload:
        // the redraw mustn't wait for nextPoint.position. A pointIndex
        // delta with the same next-WP coords should still fire.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Deactivation_Clears_Active_Overlay()
    {
        // Route deactivated (StopNavigation, server clears href);
        // controller clears the polyline + course line.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        // Now no active route.
        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(1);
        await Assert.That(js.CourseLineClears).IsEqualTo(1);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
    }

    [Test]
    public async Task Force_Refresh_Refetches_Geometry()
    {
        // In-place edit of the active route: href hasn't changed but
        // geometry has. force=true bypasses the gate.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), [], force: true);

        await Assert.That(api.FetchCount).IsEqualTo(2);
    }

    [Test]
    public async Task Force_Refresh_Fetch_Fails_Keeps_Overlay_And_Retries_Later()
    {
        // Another client changed only the point descriptions, so the page
        // forces a refresh; the server answers 503 (API returns null).
        // The route the helm is following must stay on the chart, and a
        // later ordinary tick (nothing in the course moved) fetches again.
        var (sync, js, api, _, _, time) = NewSync();
        const string href = "/resources/routes/r1";
        double[][] original = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        api.CoordsByHref[href] = original;
        var data = ActiveRoute(href, 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = js.ActiveRouteClears;

        api.CoordsByHref[href] = null;
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(clears);
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(original);
        // Stale until refetched: no "make WP n next" on it.
        await Assert.That(sync.ResolvePressedWaypoint(data, 54.7, 11.4, 50)).IsNull();

        // Same tick state, before the retry delay: no fetch storm.
        int fetches = api.FetchCount;
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.FetchCount).IsEqualTo(fetches);

        // Server back; after the delay an ordinary tick refetches and redraws.
        double[][] updated = [[54.5, 11.2], [54.6, 11.3], [54.8, 11.5]];
        api.CoordsByHref[href] = updated;
        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(fetches + 1);
        await Assert.That(js.ActiveRouteClears).IsEqualTo(clears + 1);
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(updated);
        await Assert.That(sync.ResolvePressedWaypoint(data, 54.8, 11.5, 50)?.Index).IsEqualTo(2);

        // Settled: the next ordinary tick doesn't fetch again.
        time.Advance(TimeSpan.FromSeconds(10));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.FetchCount).IsEqualTo(fetches + 1);
    }

    [Test]
    public async Task Failed_Retry_Does_Not_Redraw()
    {
        // Server down for a while: each retry that fails again must not
        // push the same geometry, or the route blinks every 5 s.
        var (sync, js, api, _, _, time) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = [[54.5, 11.2], [54.6, 11.3]];
        var data = ActiveRoute(href, 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.CoordsByHref[href] = null;
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        int draws = js.ActiveRoutes.Count;
        int fetches = api.FetchCount;

        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(fetches + 2);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws);

        // A real leg change during the outage still redraws (on the kept geometry).
        var advanced = ActiveRoute(href, 54.6, 11.3, pointIndex: 0);
        await sync.SyncAsync(advanced, new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);
    }

    [Test]
    public async Task Press_Null_While_A_Refetch_Is_In_Flight_Even_After_A_Concurrent_Redraw()
    {
        // The route is edited in place (forced sync, slow fetch). Meanwhile
        // the next point moves and a second tick redraws the old geometry.
        // A "make WP n next" press must not resolve against that geometry:
        // its indices may no longer match the route the server holds.
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        api.Gate = new TaskCompletionSource();
        var forced = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        await Assert.That(forced.IsCompleted).IsFalse();

        var moved = ActiveRoute(href, 48.02, 7.84, pointIndex: 2);
        int draws = js.ActiveRoutes.Count;
        await sync.SyncAsync(moved, new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);   // the concurrent redraw happened
        await Assert.That(sync.ResolvePressedWaypoint(moved, 48.00, 7.80, PressMpp)).IsNull();

        api.Gate.SetResult();
        await forced;

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)?.Index).IsEqualTo(0);
    }

    [Test]
    public async Task Presses_Resolve_Against_The_Edited_Geometry_While_The_Old_One_Is_Cleared()
    {
        // The refetch has answered, but the old overlay is still being
        // cleared when the next point moves: the edited geometry is drawn,
        // and presses resolve only against that.
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        double[][] edited = [[48.00, 7.80], [48.015, 7.83], [48.01, 7.82], [48.02, 7.84]];
        api.CoordsByHref[href] = edited;
        var clearGate = new TaskCompletionSource();
        js.ClearGate = clearGate;
        var forced = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        await Assert.That(api.FetchCount).IsEqualTo(2);
        await Assert.That(forced.IsCompleted).IsFalse();

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();

        var moved = ActiveRoute(href, 48.01, 7.82, pointIndex: 2);
        js.ClearGate = null;   // the concurrent tick's own calls don't block
        await sync.SyncAsync(moved, new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(edited);
        await Assert.That(sync.ResolvePressedWaypoint(moved, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(3);

        clearGate.SetResult();
        await forced;
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(edited);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(3);
    }

    [Test]
    public async Task A_Route_Stopped_During_Its_Fetch_Is_Not_Drawn()
    {
        var (sync, js, api, controls, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var gate = api.Gate = new TaskCompletionSource();
        var fetching = sync.SyncAsync(ActiveRoute(href, 48.01, 7.82), new HashSet<string>(), []);

        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);
        gate.SetResult();
        await fetching;

        await Assert.That(js.ActiveRoutes).IsEmpty();
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
        await Assert.That(controls.RangeScaleHidden[^1]).IsFalse();
    }

    [Test]
    public async Task A_Former_Routes_Late_Failure_Leaves_The_Next_One_Alone()
    {
        var (sync, _, api, _, _, time) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref[next] = PressRoute;
        var gate = api.Gate = new TaskCompletionSource();
        var fetching = sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        api.Gate = null;
        var data = ActiveRoute(next, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        gate.SetResult();
        await fetching;

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)?.RouteId).IsEqualTo("r2");
        time.Advance(TimeSpan.FromMinutes(1));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.FetchCount).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Route_Switched_During_Its_Fetch_Draws_Only_The_Next_One(bool nextAnswersFirst)
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string first = "/resources/routes/r1";
        const string next = "/resources/routes/r2";
        double[][] nextCoords = [[48.10, 7.80], [48.11, 7.82]];
        api.CoordsByHref[first] = PressRoute;
        api.CoordsByHref[next] = nextCoords;
        var firstGate = api.Gate = new TaskCompletionSource();
        var firstSync = sync.SyncAsync(ActiveRoute(first, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var nextGate = api.Gate = new TaskCompletionSource();
        var data = ActiveRoute(next, 48.11, 7.82, pointIndex: 1);
        var nextSync = sync.SyncAsync(data, new HashSet<string>(), []);

        if (nextAnswersFirst)
        {
            nextGate.SetResult();
            await nextSync;
            // The first one's answer, still out, holds up no press.
            await Assert.That(sync.ResolvePressedWaypoint(data, 48.10, 7.80, PressMpp)?.RouteId).IsEqualTo("r2");
            firstGate.SetResult();
            await firstSync;
        }
        else
        {
            firstGate.SetResult();
            await firstSync;
            await Assert.That(js.ActiveRoutes).IsEmpty();
            nextGate.SetResult();
            await nextSync;
        }

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes[0].id).IsEqualTo("r2");
        await Assert.That(js.ActiveRoutes[0].coords).IsSameReferenceAs(nextCoords);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.10, 7.80, PressMpp)?.Index).IsEqualTo(0);
    }

    [Test]
    public async Task A_Route_Switched_While_It_Is_Being_Drawn_Leaves_The_Next_One_Pressable()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref["/resources/routes/r1"] = [[48.10, 7.80], [48.11, 7.82]];
        api.CoordsByHref[next] = PressRoute;
        var gate = js.DrawGate = new TaskCompletionSource();
        var drawing = sync.SyncAsync(
            ActiveRoute("/resources/routes/r1", 48.10, 7.80), new HashSet<string>(), []);
        js.DrawGate = null;
        var data = ActiveRoute(next, 48.02, 7.84, pointIndex: 2);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        gate.SetResult();
        await drawing;

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp))
            .IsEqualTo(new PressedWaypoint(0, "r2", Reverse: false));
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    [Arguments("clear")]
    [Arguments("chip")]
    [Arguments("saved line")]
    [Arguments("draw")]
    public async Task A_Failed_Chart_Call_Of_A_Switch_Is_Made_Up_For_By_The_Next_Tick(string failing)
    {
        var (sync, js, api, controls, _, _) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        api.CoordsByHref[next] = [[48.10, 7.80], [48.11, 7.82]];
        var enabled = new HashSet<string> { "r2" };
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), enabled, []);
        var failure = FailedCall();
        switch (failing)
        {
            case "clear": js.ClearGate = failure; break;
            case "chip": controls.Gate = failure; break;
            case "saved line": js.RemoveGate = failure; break;
            default: js.DrawGate = failure; break;
        }
        var data = ActiveRoute(next, 48.11, 7.82, pointIndex: 1);
        await Assert.That(async () => await sync.SyncAsync(data, enabled, [])).Throws<InvalidOperationException>();
        js.ClearGate = js.RemoveGate = js.DrawGate = controls.Gate = null;
        int clears = js.ActiveRouteClears, removals = js.Removed.Count, draws = js.ActiveRoutes.Count;

        await sync.SyncAsync(data, enabled, []);

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);
        await Assert.That(js.ActiveRoutes[^1].id).IsEqualTo("r2");
        bool applied = failing == "draw";
        await Assert.That(js.ActiveRouteClears).IsEqualTo(failing == "clear" ? clears + 1 : clears);
        await Assert.That(js.Removed.Count).IsEqualTo(applied ? removals : removals + 1);
    }

    [Test]
    public async Task A_Failed_Clear_Of_A_Stopped_Route_Is_Repeated()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        js.ClearGate = FailedCall();
        var stopped = new NavigationData();
        await Assert.That(async () => await sync.SyncAsync(stopped, new HashSet<string>(), []))
            .Throws<InvalidOperationException>();
        js.ClearGate = null;

        await sync.SyncAsync(stopped, new HashSet<string>(), []);
        await sync.SyncAsync(stopped, new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(2);
    }

    [Test]
    public async Task A_Switch_Found_By_A_Forced_Sync_Clears_The_Former_Route_Even_If_The_Fetch_Fails()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);

        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.11, 7.82), new HashSet<string>(), [], force: true);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.12, 7.83, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Saved_Line_Shown_Between_Two_Activations_Is_Hidden_By_The_Second()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82), new HashSet<string>(), []);
        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);

        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82), new HashSet<string> { "r1" }, []);

        await Assert.That(js.Removed).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task A_Failed_Chart_Call_Of_A_Refetch_Leaves_The_Route_Drawn_While_The_Server_Is_Down()
    {
        var (sync, js, api, controls, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        controls.Gate = FailedCall();
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [], force: true))
            .Throws<InvalidOperationException>();
        controls.Gate = null;
        api.ThrowOnFetch = () => new FormatException("not a route");

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(0);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes[1].coords).IsSameReferenceAs(PressRoute);
        // The second tick waits for the retry delay.
        await Assert.That(api.FetchCount).IsEqualTo(2);
    }

    [Test]
    public async Task A_Failed_Draw_Resolves_No_Press_And_The_Next_Tick_Drops_Old_Labels()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync(href, false, [Leg(2, "12 kn", PressRoute)]);
        js.LabelGate = FailedCall();
        await Assert.That(async () => await sync.SetWaypointForecastAsync(href, false, []))
            .Throws<InvalidOperationException>();
        js.LabelGate = null;
        js.DrawGate = FailedCall();
        var advanced = ActiveRoute(href, 48.02, 7.84, pointIndex: 2);
        await Assert.That(async () => await sync.SyncAsync(advanced, new HashSet<string>(), []))
            .Throws<InvalidOperationException>();
        js.DrawGate = null;
        await Assert.That(sync.ResolvePressedWaypoint(advanced, 48.00, 7.80, PressMpp)).IsNull();
        int pushes = js.Labels.Count;

        await sync.SyncAsync(advanced, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(advanced, 48.00, 7.80, PressMpp)?.Index).IsEqualTo(0);
        await Assert.That(js.Labels.Count).IsEqualTo(pushes + 1);
        await Assert.That(js.Labels[^1].All(l => l is null)).IsTrue();
    }

    private static TaskCompletionSource FailedCall()
    {
        var call = new TaskCompletionSource();
        call.SetException(new InvalidOperationException("the chart failed"));
        return call;
    }

    [Test]
    public async Task A_Failed_Clear_And_Fetch_Of_A_Switch_Do_Not_Leave_The_Former_Route_Drawn()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        js.ClearGate = FailedCall();
        var data = ActiveRoute("/resources/routes/r2", 48.11, 7.82);
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), []))
            .Throws<InvalidOperationException>();
        js.ClearGate = null;

        // The server does not know r2's geometry.
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Saved_Line_Whose_Removal_Fails_After_A_Later_Sync_Is_Removed_By_The_Next_Tick()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var enabled = new HashSet<string> { "r1" };
        var data = ActiveRoute(href, 48.01, 7.82);
        var removal = js.RemoveGate = new TaskCompletionSource();
        var activation = sync.SyncAsync(data, enabled, []);
        js.RemoveGate = null;
        await sync.SyncAsync(data, enabled, [], force: true);
        removal.SetException(new InvalidOperationException("the chart failed"));
        await Assert.That(async () => await activation).Throws<InvalidOperationException>();
        int removals = js.Removed.Count;

        await sync.SyncAsync(data, enabled, []);
        await sync.SyncAsync(data, enabled, []);

        await Assert.That(js.Removed.Count).IsEqualTo(removals + 1);
    }

    [Test]
    public async Task A_Saved_Line_Shown_While_A_Stop_Is_Applied_Is_Hidden_By_The_Next_Activation()
    {
        // The activation itself is taken over by a forced sync before it
        // gets to the saved line.
        var (sync, js, api, controls, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var enabled = new HashSet<string> { "r1" };
        var data = ActiveRoute(href, 48.01, 7.82);
        await sync.SyncAsync(data, enabled, []);
        var clear = js.ClearGate = new TaskCompletionSource();
        var stop = sync.SyncAsync(new NavigationData(), enabled, []);
        await Assert.That(sync.SuppressesSavedRoute("r1")).IsFalse();
        js.ClearGate = null;
        var chip = controls.Gate = new TaskCompletionSource();
        var activation = sync.SyncAsync(data, enabled, []);
        controls.Gate = null;
        await sync.SyncAsync(data, enabled, [], force: true);
        clear.SetResult();
        chip.SetResult();
        await stop;
        await activation;

        await Assert.That(js.Removed.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Failed_Clear_Of_Edited_Geometry_Is_Repeated_Whether_Or_Not_The_Leg_Is_Known(bool legKnown)
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        api.MetaByHref[href] = [new RoutePointMeta("Buoy A", null), null, null];
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var clear = js.ClearGate = new TaskCompletionSource();
        var edit = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        js.ClearGate = null;
        // A tick meanwhile draws the new geometry; the layer keeps its
        // old labels if the clear fails.
        await sync.SyncAsync(data, new HashSet<string>(), []);
        clear.SetException(new InvalidOperationException("the chart failed"));
        await Assert.That(async () => await edit).Throws<InvalidOperationException>();
        int draws = js.ActiveRoutes.Count, pushes = js.Labels.Count;
        var next = data;
        if (!legKnown)
        {
            next = new NavigationData();
            next.ApplyString("navigation.course.activeRoute.href", href);
        }

        await sync.SyncAsync(next, new HashSet<string>(), []);
        await sync.SyncAsync(next, new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(legKnown ? draws + 1 : draws);
        // The repeated clear took the labels along.
        await Assert.That(js.Labels.Count).IsEqualTo(legKnown ? pushes + 1 : pushes);
        await Assert.That(sync.ResolvePressedWaypoint(next, 48.00, 7.80, PressMpp) is not null).IsEqualTo(legKnown);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Repeated_Clear_Is_Not_Followed_By_A_Draw_Of_What_The_Course_Or_The_Route_Was(bool routeChanged)
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        js.ClearGate = FailedCall();
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [], force: true))
            .Throws<InvalidOperationException>();
        var clear = js.ClearGate = new TaskCompletionSource();
        var tick = sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(js.ActiveRouteClears).IsEqualTo(2);
        int draws = js.ActiveRoutes.Count;

        if (routeChanged) sync.KeepChanged("r1", StoredRoute("[[7.80,48.00],[7.95,48.05]]"));
        else data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r2");
        clear.SetResult();
        await tick;

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws);
    }

    [Test]
    public async Task A_Failed_Label_Push_Is_Repeated_While_The_Leg_Is_Unknown()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync(href, false, [Leg(2, "12 kn", PressRoute)]);
        js.LabelGate = FailedCall();
        await Assert.That(async () => await sync.SetWaypointForecastAsync(href, false, []))
            .Throws<InvalidOperationException>();
        js.LabelGate = null;
        var unknown = new NavigationData();
        unknown.ApplyString("navigation.course.activeRoute.href", href);

        await sync.SyncAsync(unknown, new HashSet<string>(), []);

        await Assert.That(js.Labels.Count).IsEqualTo(3);
        await Assert.That(js.Labels[^1].All(l => l is null)).IsTrue();
    }

    [Test]
    public async Task A_Failed_Label_Push_Is_Repeated_By_The_Next_Tick_Even_If_An_Earlier_One_Ends_Later()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var earlier = js.LabelGate = new TaskCompletionSource();
        var pushing = sync.SetWaypointForecastAsync(href, false, [Leg(2, "12 kn", PressRoute)]);
        js.LabelGate = FailedCall();
        await Assert.That(async () => await sync.SetWaypointForecastAsync(href, false, []))
            .Throws<InvalidOperationException>();
        js.LabelGate = null;
        earlier.SetResult();
        await pushing;

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(js.Labels.Count).IsEqualTo(3);
        await Assert.That(js.Labels[^1].All(l => l is null)).IsTrue();
    }

    [Test]
    public async Task A_Due_Retry_Does_Not_Take_Over_A_Forced_Sync()
    {
        // An edit of the active route ended: its overlay, dropped while
        // hidden, must be drawn again even though the server is down.
        var (sync, js, api, controls, _, time) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.CoordsByHref[href] = null;
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        time.Advance(TimeSpan.FromMinutes(1));
        int draws = js.ActiveRoutes.Count;
        var chip = controls.Gate = new TaskCompletionSource();
        var forced = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        controls.Gate = null;

        await sync.SyncAsync(data, new HashSet<string>(), []);
        chip.SetResult();
        await forced;

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);
    }

    [Test]
    public async Task Fetched_Geometry_Survives_A_Later_Refetch_That_Fails()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        double[][] edited = [[48.00, 7.80], [48.015, 7.83], [48.02, 7.84]];
        api.CoordsByHref[href] = edited;
        var clear = js.ClearGate = new TaskCompletionSource();
        var first = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        js.ClearGate = null;
        api.CoordsByHref[href] = null;

        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        clear.SetResult();
        await first;

        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(edited);
    }

    [Test]
    public async Task The_Leg_Drawn_Is_The_One_At_The_Answer_Not_At_The_Request()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        var gate = api.Gate = new TaskCompletionSource();
        var fetching = sync.SyncAsync(data, new HashSet<string>(), []);
        data.Apply("navigation.course.activeRoute.pointIndex", 2);

        gate.SetResult();
        await fetching;

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes[0].idx).IsEqualTo(2);
    }

    [Test]
    public async Task An_Answer_After_The_Course_Moved_On_Draws_Only_If_The_Course_Is_Back()
    {
        // The course changed, but no tick has brought it here yet.
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        var gate = api.Gate = new TaskCompletionSource();
        var fetching = sync.SyncAsync(data, new HashSet<string>(), []);
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r2");
        gate.SetResult();
        await fetching;
        await Assert.That(js.ActiveRoutes).IsEmpty();

        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Leg_Change_While_The_Former_Route_Is_Cleared_Does_Not_Draw_It()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string next = "/resources/routes/r2";
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        api.CoordsByHref[next] = [[48.10, 7.80], [48.11, 7.82]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), new HashSet<string>(), []);
        var clear = js.ClearGate = new TaskCompletionSource();
        var data = ActiveRoute(next, 48.10, 7.80);
        var switching = sync.SyncAsync(data, new HashSet<string>(), []);

        data.Apply("navigation.course.activeRoute.pointIndex", 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);
        clear.SetResult();
        await switching;

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes[1].id).IsEqualTo("r2");
        await Assert.That(js.ActiveRoutes[1].idx).IsEqualTo(1);
    }

    [Test]
    public async Task A_Switch_Back_While_The_Saved_Line_Is_Restored_Hides_It_Again()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string first = "/resources/routes/r1";
        const string next = "/resources/routes/r2";
        api.CoordsByHref[first] = PressRoute;
        api.CoordsByHref[next] = [[48.10, 7.80], [48.11, 7.82]];
        var enabled = new HashSet<string> { "r1", "r2" };
        await sync.SyncAsync(ActiveRoute(first, 48.01, 7.82), enabled, []);
        var restoring = new TaskCompletionSource();
        sync.OnRestoreSuppressedRoute = _ => restoring.Task;
        var switching = sync.SyncAsync(ActiveRoute(next, 48.11, 7.82), enabled, []);

        await sync.SyncAsync(ActiveRoute(first, 48.01, 7.82), enabled, []);
        restoring.SetResult();
        await switching;

        await Assert.That(js.Removed).IsEquivalentTo(new[] { "r1", "r1" });
        await Assert.That(sync.ActiveRouteRegularSuppressed).IsEqualTo("r1");
        await Assert.That(js.ActiveRoutes[^1].id).IsEqualTo("r1");
    }

    [Test]
    public async Task A_Switch_Forgets_The_Total_Of_The_Route_Before()
    {
        var (sync, _, api, _, _, _) = NewSync();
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
        var (sync, js, api, _, _, _) = NewSync();
        double[][] original = [[54.5, 11.2], [54.6, 11.3]];
        api.CoordsByHref["/resources/routes/r1"] = original;
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = js.ActiveRouteClears;
        api.ThrowOnFetch = () => new HttpRequestException("down");

        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(clears);
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(original);
    }

    [Test]
    public async Task Force_Refresh_Succeeds_Replaces_Overlay()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        api.MetaByHref["/resources/routes/r1"] = [null, new RoutePointMeta(null, "old")];
        var data = ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = js.ActiveRouteClears;

        double[][] updated = [[54.5, 11.2], [54.6, 11.3]];
        api.CoordsByHref["/resources/routes/r1"] = updated;
        api.MetaByHref["/resources/routes/r1"] = [null, new RoutePointMeta(null, "new")];
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(clears + 1);
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(updated);
        await Assert.That(js.Labels[^1][1]!.Point).IsEqualTo("new");
    }

    [Test]
    public async Task Route_Change_Fetch_Fails_Clears_Old_Route_And_Retries()
    {
        // A different route activated: the old drawing is the wrong
        // route, so it goes at once even though the new fetch fails.
        var (sync, js, api, _, _, time) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        int clears = js.ActiveRouteClears;
        int draws = js.ActiveRoutes.Count;

        var r2 = ActiveRoute("/resources/routes/r2", 55.1, 12.1, pointIndex: 1);
        await sync.SyncAsync(r2, new HashSet<string>(), []);

        await Assert.That(js.ActiveRouteClears).IsEqualTo(clears + 1);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws);

        api.CoordsByHref["/resources/routes/r2"] = [[55.0, 12.0], [55.1, 12.1]];
        time.Advance(TimeSpan.FromSeconds(5));
        await sync.SyncAsync(r2, new HashSet<string>(), []);

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);
        await Assert.That(js.ActiveRoutes[^1].id).IsEqualTo("r2");
    }

    [Test]
    public async Task Active_Route_Suppresses_Regular_Polyline_When_Enabled()
    {
        // The same id as a saved-route polyline + a brand-new active
        // route: controller calls removeRoute on the regular polyline
        // so the active overlay doesn't double-stroke.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        var enabled = new HashSet<string> { "r1" };

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), enabled, []);

        await Assert.That(js.Removed).IsEquivalentTo(["r1"]);
        await Assert.That(sync.ActiveRouteRegularSuppressed).IsEqualTo("r1");
        await Assert.That(sync.SuppressesSavedRoute("r1")).IsTrue();
        await Assert.That(sync.SuppressesSavedRoute("r2")).IsFalse();
    }

    [Test]
    public async Task Switching_Active_Routes_Restores_Previous_Polyline()
    {
        // Active changes from r1 to r2; r1's regular polyline gets
        // restored via the page callback so the helm sees it again.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        api.CoordsByHref["/resources/routes/r2"] = [[55.0, 12.0], [55.1, 12.1]];
        var enabled = new HashSet<string> { "r1", "r2" };
        var available = new List<SignalkRoute>
        {
            new() { Id = "r1", Name = "First" },
            new() { Id = "r2", Name = "Second" },
        };
        var restored = new List<string>();
        sync.OnRestoreSuppressedRoute = id => { restored.Add(id); return Task.CompletedTask; };

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), enabled, available);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 55.1, 12.1, pointIndex: 1), enabled, available);

        await Assert.That(restored).IsEquivalentTo(["r1"]);
        await Assert.That(sync.ActiveRouteRegularSuppressed).IsEqualTo("r2");
    }

    [Test]
    public async Task Stop_Pending_Redraw_Comes_Up_Dimmed()
    {
        // The leg advances while a stop is pending: the redrawn route
        // carries the dim from StopNavigationFlow. The controller never
        // pushes the dim itself (CourseStopDim does), so a redraw does not
        // repeat it.
        var (sync, js, api, _, stopPending, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes[^1].stopping).IsFalse();

        stopPending.Value = true;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(js.ActiveRoutes[^1].idx).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes[^1].stopping).IsTrue();
        await Assert.That(js.StoppingFlags).IsEmpty();
    }

    [Test]
    public async Task On_Active_Overlay_Cleared_Callback_Fires()
    {
        // Page wires this to the frame builder's CourseLineDrawn flag
        // so the next frame draws a fresh course line. Verify the hook.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        bool called = false;
        sync.OnActiveOverlayCleared = () => called = true;

        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);

        await Assert.That(called).IsTrue();
    }

    [Test]
    public async Task Route_Name_Falls_Back_To_AvailableRoutes_Name()
    {
        // Active route name from delta is null; controller looks up
        // the human-readable name in availableRoutes so the popup
        // never reads "Route abc-12".
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        var available = new List<SignalkRoute> { new() { Id = "r1", Name = "Friday Sail" } };
        var data = new NavigationData();
        // Deliberately apply only the href (no name) and the next-point coords.
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        data.ApplyCourseNextPointPosition(54.6, 11.3);
        data.Apply("navigation.course.activeRoute.pointIndex", 1);

        await sync.SyncAsync(data, new HashSet<string>(), available);

        await Assert.That(js.ActiveRoutes[0].name).IsEqualTo("Friday Sail");
    }

    [Test]
    public async Task GeometryFetch_Timeout_Does_Not_Propagate()
    {
        // Pins runtime stability: a slow / unreachable SK
        // server (HttpClient 8 s timeout -> TaskCanceledException)
        // must NOT propagate out of SyncAsync, because HandleDataChanged
        // is async-void and an unhandled exception there terminates
        // the WASM runtime ("Assert failed: .NET runtime already exited
        // with 1"). A raw `await _routeApi.GetGeometryAsync(href)`
        // with no try/catch is enough to trigger it.
        var (sync, _, api, _, _, _) = NewSync();
        api.ThrowOnFetch = () => new TaskCanceledException("net_http_request_timedout, 8");
        var data = new NavigationData();
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r-slow");
        data.ApplyCourseNextPointPosition(54.5, 11.2);
        data.Apply("navigation.course.activeRoute.pointIndex", 0);

        // Must complete without throwing - the catch-and-log inside
        // SyncAsync swallows the timeout. A future regression that
        // removes the try/catch would surface here as TUnit reporting
        // an unhandled task exception.
        await sync.SyncAsync(data, new HashSet<string>(), []);

        // The fetch was attempted (so we're testing the right path).
        await Assert.That(api.FetchCount).IsEqualTo(1);
    }

    [Test]
    public async Task GeometryFetch_HttpRequestException_Does_Not_Propagate()
    {
        // Sibling case: connection refused / DNS failure raises
        // HttpRequestException rather than TaskCanceledException.
        // Same swallow-and-recover policy.
        var (sync, _, api, _, _, _) = NewSync();
        api.ThrowOnFetch = () => new HttpRequestException("Connection refused");
        var data = new NavigationData();
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r-down");
        data.ApplyCourseNextPointPosition(54.5, 11.2);
        data.Apply("navigation.course.activeRoute.pointIndex", 0);

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(1);
    }

    // --- a route followed from its end ------------------------------------

    [Test]
    public async Task A_Reversed_Route_Is_Drawn_Labelled_And_Pressed_In_Travel_Order()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = [.. PressRoute, [48.03, 7.86]];
        api.MetaByHref[href] = [new RoutePointMeta("Home", null), null, null, null];
        // On the first leg back: the server's index 1 is the last stored point but one.
        var data = ActiveRoute(href, 48.02, 7.84, pointIndex: 1, reverse: true);

        await sync.SyncAsync(data, new HashSet<string>(), []);

        var drawn = js.ActiveRoutes.Single();
        await Assert.That(drawn.coords[drawn.idx]).IsEquivalentTo(new[] { 48.02, 7.84 });
        await Assert.That(drawn.coords[^1]).IsEquivalentTo(new[] { 48.00, 7.80 });
        await Assert.That(js.Labels[^1].Select(l => l is not null)).IsEquivalentTo(new[] { false, false, false, true });
        // The index sent for "Make WP N next" counts the same way.
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.01, 7.82, PressMpp))
            .IsEqualTo(new PressedWaypoint(2, "r1", Reverse: true));
        await Assert.That(sync.DrawnReverse).IsTrue();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.03, 7.86, PressMpp)?.Index).IsEqualTo(0);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Turning_Round_Redraws_The_Route_The_Other_Way_Without_A_Fetch()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        api.MetaByHref[href] = [new RoutePointMeta("Home", null), null, null];
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync(href, false, [Leg(1, "14:20", PressRoute)]);

        // The middle waypoint is the next one either way.
        var back = ActiveRoute(href, 48.01, 7.82, pointIndex: 1, reverse: true);
        await Assert.That(sync.ResolvePressedWaypoint(back, 48.02, 7.84, PressMpp)).IsNull();
        await sync.SyncAsync(back, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes[^1].coords.SequenceEqual([PressRoute[2], PressRoute[1], PressRoute[0]])).IsTrue();
        await Assert.That(sync.ResolvePressedWaypoint(back, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(0);
        // The forecast was for the way out; the waypoint's own label moves with it.
        await Assert.That(Fulls(js.Labels[^1])).IsEquivalentTo(new string?[] { null, null, null });
        await Assert.That(js.Labels[^1][2]).IsNotNull();
        await sync.SyncAsync(ActiveRoute(href, 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes[^1].coords.SequenceEqual(PressRoute)).IsTrue();
    }

    // --- a route or saved line that is not to be had -----------------------

    [Test]
    [Arguments(404)]
    [Arguments(200)]
    public async Task A_Route_The_Server_No_Longer_Has_Or_That_Cannot_Be_Read_Is_Taken_Off_And_Told_Once(int status)
    {
        var (sync, js, api, _, _, time) = NewSync();
        api.MissingStatus = status;
        const string href = "/resources/routes/r1";
        int told = 0;
        sync.OnRouteMissing = () => told++;
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        api.Missing.Add(href);
        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        await Assert.That(js.ActiveRouteClears).IsEqualTo(1);
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();

        // Asked again now and then, not on every tick.
        time.Advance(TimeSpan.FromSeconds(10));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.FetchCount).IsEqualTo(2);
        time.Advance(TimeSpan.FromSeconds(30));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.FetchCount).IsEqualTo(3);
        await Assert.That(told).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(1);

        // The server was only starting up.
        api.Missing.Clear();
        time.Advance(TimeSpan.FromSeconds(30));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Saved_Line_That_Failed_To_Come_Back_Is_Tried_Again()
    {
        var (sync, _, api, _, _, time) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var enabled = new HashSet<string> { "r1" };
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82), enabled, []);
        int calls = 0;
        sync.OnRestoreSuppressedRoute = _ => ++calls == 1
            ? Task.FromException(new InvalidOperationException("interop"))
            : Task.CompletedTask;
        var none = new NavigationData();

        // After a while, not on the next tick.
        for (int i = 0; i < 2; i++) await sync.SyncAsync(none, enabled, []);
        await Assert.That(calls).IsEqualTo(1);
        time.Advance(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 2; i++) await sync.SyncAsync(none, enabled, []);

        await Assert.That(calls).IsEqualTo(2);
    }

    // --- Waypoint forecast labels ---------------------------------------

    private static readonly double[][] R1 = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];

    private static RouteLegForecast Leg(int index, string label, double[][]? coords = null) =>
        new(index, (coords ?? R1)[index][0], (coords ?? R1)[index][1], null, null, false, false, label, "short " + label);

    private static string?[] Fulls(RouteWaypointLabel?[] labels) => labels.Select(l => l?.Full).ToArray();

    [Test]
    public async Task ForecastLabels_PushedOnceTheGeometryIsDrawn_IndexedLikeTheCoords()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        // The forecast can land before the route is drawn.
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20"), Leg(2, "15:40")]);
        await Assert.That(js.Labels.Count).IsEqualTo(0);

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(Fulls(js.Labels.Single())).IsEquivalentTo(new string?[] { null, "14:20", "15:40" });
        await Assert.That(js.Labels.Single()[1]!.Short).IsEqualTo("short 14:20");
    }

    [Test]
    public async Task PointLabels_PushedWithoutAForecast()
    {
        // Imported PredictWind route activated with the forecast off:
        // the points' decoded names still reach the chart tooltips.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.MetaByHref["/resources/routes/r1"] =
            [new RoutePointMeta("WP1", "2026-12-15 16:00 · TWS 13.9 kn"), new RoutePointMeta("WP2", null), new RoutePointMeta("Buoy C", null)];

        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        var pushed = js.Labels.Single();
        await Assert.That(pushed[0]!.Point).IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn");
        await Assert.That(pushed[0]!.Full).IsNull();
        await Assert.That(pushed[1]).IsNull();
        await Assert.That(pushed[2]!.Point).IsEqualTo("Buoy C");
    }

    [Test]
    public async Task PointLabels_CombineWithTheForecast()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.MetaByHref["/resources/routes/r1"] = [null, new RoutePointMeta(null, "Buoy B"), null];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20"), Leg(2, "15:40")]);

        var last = js.Labels[^1];
        await Assert.That(last[1]).IsEqualTo(new RouteWaypointLabel("14:20", "short 14:20", "Buoy B"));
        await Assert.That(last[2]).IsEqualTo(new RouteWaypointLabel("15:40", "short 15:40"));
    }

    [Test]
    public async Task PointLabels_GoneAfterSwitchingToARouteWithout()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.MetaByHref["/resources/routes/r1"] = [new RoutePointMeta(null, "a"), null, null];
        api.CoordsByHref["/resources/routes/r2"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        int pushes = js.Labels.Count;

        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        // The route change cleared the layer's labels; r2 has none to push.
        await Assert.That(js.Labels.Count).IsEqualTo(pushes);
    }

    [Test]
    public async Task ForecastLabels_UnchangedAreNotPushedAgain()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20")]);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20")]);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:30")]);

        await Assert.That(js.Labels.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ForecastLabels_ForAnotherRoute_AreNotShown()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await sync.SetWaypointForecastAsync("/resources/routes/old", false, [Leg(1, "14:20")]);

        // Nothing drawn, nothing to clear.
        await Assert.That(js.Labels.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ForecastLabels_AfterAnInPlaceEdit_OnlyWaypointsStillInPlaceKeepTheirs()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "WP2 fc"), Leg(2, "WP3 fc")]);

        // The helm drags WP 2: its forecast no longer applies, WP 3's does.
        double[][] dragged = [[54.5, 11.2], [54.62, 11.33], [54.7, 11.4]];
        api.CoordsByHref["/resources/routes/r1"] = dragged;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.62, 11.33, pointIndex: 1),
            new HashSet<string>(), [], force: true);
        await Assert.That(Fulls(js.Labels[^1])).IsEquivalentTo(new string?[] { null, null, "WP3 fc" });

        // Then inserts one after WP 1: every index moved, no stale label is pushed
        // (the redraw cleared the layer's labels).
        int pushes = js.Labels.Count;
        double[][] inserted = [[54.5, 11.2], [54.55, 11.25], [54.62, 11.33], [54.7, 11.4]];
        api.CoordsByHref["/resources/routes/r1"] = inserted;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.55, 11.25, pointIndex: 1),
            new HashSet<string>(), [], force: true);
        await Assert.That(js.Labels.Count).IsEqualTo(pushes);
    }

    [Test]
    public async Task ForecastLabels_SwitchedOff_ClearsThem_AndARouteChangeStartsClean()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.CoordsByHref["/resources/routes/r2"] = [[55.5, 11.2], [55.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20")]);

        await sync.SetWaypointForecastAsync(null, false, []);
        await Assert.That(Fulls(js.Labels[^1])).IsEquivalentTo(new string?[] { null, null, null });

        // r2 replaces r1: the JS layer dropped r1's labels with it, and the
        // stale r1 forecast is not re-applied to r2.
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20")]);
        int pushes = js.Labels.Count;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 55.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(js.Labels.Count).IsEqualTo(pushes);
    }

    // --- ResolvePressedWaypoint (chart menu "Make WP N next") ---

    // Three WPs ~1.9 km apart; 10 m/px puts the 24 px reach at 240 m.
    private static readonly double[][] PressRoute = [[48.00, 7.80], [48.01, 7.82], [48.02, 7.84]];
    private const double PressMpp = 10;

    [Test]
    public async Task Pressed_Waypoint_Resolves_On_The_Drawn_Route()
    {
        // Typical use: next WP is WP 2, the helm long-presses WP 3.
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp))
            .IsEqualTo(new PressedWaypoint(2, "r1", Reverse: false));
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)?.Index).IsEqualTo(0);
        // The pulse (next WP) is never offered.
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.01, 7.82, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Null_Before_Any_Route_Is_Drawn()
    {
        var (sync, _, _, _, _, _) = NewSync();
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Null_While_The_Geometry_Is_Still_The_Previous_Routes()
    {
        // The course switched to r2 (delta landed) but SyncAsync has not
        // refetched yet: r1's geometry must not resolve an index for r2.
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);

        var switched = ActiveRoute("/resources/routes/r2", 48.01, 7.82, pointIndex: 1);

        await Assert.That(sync.ResolvePressedWaypoint(switched, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Null_After_Deactivation()
    {
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var none = new NavigationData();
        await sync.SyncAsync(none, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(none, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Excludes_The_Clamped_Next_Waypoint()
    {
        // A server pointIndex past the end (geometry shortened) draws the
        // pulse on the last WP; the menu must exclude that one too.
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.02, 7.84, pointIndex: 5);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.01, 7.82, PressMpp)?.Index).IsEqualTo(1);
    }

    [Test]
    public async Task Pressed_Waypoint_Null_While_A_Stop_Is_Pending()
    {
        // Stop tapped, server not yet cleared: re-routing now could revive
        // the course the helm just stopped.
        var (sync, _, api, _, stopPending, _) = NewSync();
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
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = new NavigationData();
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await Assert.That(api.FetchCount).IsEqualTo(1);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(0);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    [Test]
    public async Task Pressed_Waypoint_Excludes_The_Drawn_Next_Waypoint_Even_If_The_Leg_Is_Unknown_Now()
    {
        // Drawn with WP 2 as next; a later state without pointIndex or next
        // point (same href) must still not offer the drawn pulse.
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1), new HashSet<string>(), []);
        var later = new NavigationData();
        later.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");

        await Assert.That(sync.ResolvePressedWaypoint(later, 48.01, 7.82, PressMpp)).IsNull();
        await Assert.That(sync.ResolvePressedWaypoint(later, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(2);
    }

    [Test]
    public async Task Pressed_Waypoint_Null_During_A_Forced_Refetch_After_A_Failed_Fetch()
    {
        // Forced refresh (route edited in place) whose fetch fails: the old
        // overlay stays drawn but is stale, so no press resolves on it.
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        api.ThrowOnFetch = () => new HttpRequestException("down");

        await sync.SyncAsync(data, new HashSet<string>(), [], force: true);

        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)).IsNull();
    }

    // --- ResetAsync ------------------------------------------------------

    private static (ActiveRouteController Sync, RecordingJsRef Js, FakeRouteApi Api,
        System.Runtime.CompilerServices.StrongBox<bool> StopPending) NewRecordingSync()
    {
        var js = new RecordingJsRef();
        var api = new FakeRouteApi();
        // Stands in for StopNavigationFlow.StopInProgress.
        var stopPending = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var sync = new ActiveRouteController(
            new MapRouteJs(js),
            new MapControlsJs(js, new RecordingLogger<ActiveRouteControllerTests>()),
            api,
            isCourseStopping: () => stopPending.Value,
            time: new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)));
        return (sync, js, api, stopPending);
    }

    [Test]
    public async Task Reset_Re_Draws_The_Active_Route_On_Its_Leg_With_Labels_And_Stopping_Dim()
    {
        // Under way on leg 2 of a saved route with the forecast labels on;
        // the helm just tapped Stop and the server hasn't confirmed. After
        // the reset the chart shows the same: range chip hidden, the saved
        // polyline still not doubled, the overlay on leg 2, the labels and
        // the "stopping" dim. No geometry is fetched.
        var (sync, js, api, stopPending) = NewRecordingSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        var enabled = new HashSet<string> { "r1" };
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20"), Leg(2, "15:40")]);
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), enabled, []);
        stopPending.Value = true;
        string drawnRoute = js.Wire().Single(w => w.StartsWith("setActiveRoute["));
        string drawnLabels = js.Wire().Single(w => w.StartsWith("setActiveRouteWaypointLabels["));

        var first = await js.WireOf(sync.ResetAsync);
        var second = await js.WireOf(sync.ResetAsync);

        // The stopping dim rides on the redraw itself.
        string stoppingRoute = drawnRoute.Replace(",false]", ",true]", StringComparison.Ordinal);
        await Assert.That(stoppingRoute).IsNotEqualTo(drawnRoute);
        await Assert.That(first).IsEquivalentTo(
            ["setRangeScaleHidden[true]", "removeRoute[\"r1\"]", stoppingRoute, drawnLabels],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(drawnRoute).Contains(",2,\"r1\",\"Test Route\",");
        await Assert.That(second).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(api.FetchCount).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failed_Reset_Has_The_Next_Tick_Remove_The_Saved_Line_Again()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82);
        var enabled = new HashSet<string> { "r1" };
        await sync.SyncAsync(data, enabled, []);
        js.RemoveGate = FailedCall();
        await Assert.That(sync.ResetAsync).Throws<InvalidOperationException>();
        js.RemoveGate = null;
        int removals = js.Removed.Count, draws = js.ActiveRoutes.Count;

        await sync.SyncAsync(data, enabled, []);
        await sync.SyncAsync(data, enabled, []);

        await Assert.That((js.Removed.Count, js.ActiveRoutes.Count)).IsEqualTo((removals + 1, draws + 1));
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
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int fetches = api.FetchCount, clears = js.ActiveRouteClears, missing = 0;
        sync.OnRouteMissing = () => missing++;
        api.ThrowOnFetch = () => new HttpRequestException("down");
        var changed = StoredRoute(points);

        await sync.SyncAsync(data, new HashSet<string>(), [], changed: changed);
        int draws = js.ActiveRoutes.Count;
        await sync.ResetAsync();

        await Assert.That((api.FetchCount, js.ActiveRouteClears, missing)).IsEqualTo((fetches, clears + 1, readable ? 0 : 1));
        // The renderer that dropped the first draw gets the new points; those
        // that cannot be read are no plan to steer by.
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(readable ? draws + 1 : draws);
        if (readable) await Assert.That(js.ActiveRoutes[^1].coords).IsEquivalentTo(new double[][] { [48.00, 7.80], [48.05, 7.95] });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Changed_Route_Outlives_A_Failed_Chart_Call_And_Replaces_A_Fetch_On_Its_Way(bool reverse)
    {
        var (sync, js, api, controls, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1, reverse: reverse);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var gate = api.Gate = new TaskCompletionSource();
        var fetching = sync.SyncAsync(data, new HashSet<string>(), [], force: true);
        controls.Gate = FailedCall();
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [],
            changed: StoredRoute("[[7.80,48.00],[7.95,48.05]]"))).Throws<InvalidOperationException>();
        controls.Gate = null;
        int fetches = api.FetchCount;

        await sync.SyncAsync(data, new HashSet<string>(), []);
        gate.SetResult();
        await fetching;

        double[] latitudes = reverse ? [48.05, 48.00] : [48.00, 48.05];
        await Assert.That(api.FetchCount).IsEqualTo(fetches);
        await Assert.That(js.ActiveRoutes[^1].coords.Select(c => c[0]).SequenceEqual(latitudes)).IsTrue();
    }

    [Test]
    public async Task A_Changed_Route_Is_Not_Drawn_As_The_Next_One()
    {
        var (sync, js, api, controls, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = api.CoordsByHref["/resources/routes/r2"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        controls.Gate = FailedCall();
        await Assert.That(async () => await sync.SyncAsync(data, new HashSet<string>(), [],
            changed: StoredRoute("[[7.80,48.00],[7.95,48.05]]"))).Throws<InvalidOperationException>();
        controls.Gate = null;

        await sync.SyncAsync(ActiveRoute("/resources/routes/r2", 48.05, 7.95, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(PressRoute);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Route_The_Store_Dropped_Goes_Off_The_Chart_While_The_Server_Does_Not_Answer(bool force)
    {
        var (sync, js, api, _, _, time) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int clears = js.ActiveRouteClears, draws = js.ActiveRoutes.Count, told = 0;
        sync.OnRouteMissing = () => told++;
        api.ThrowOnFetch = () => new HttpRequestException("503");

        sync.KeepChanged("r1", null);
        await sync.SyncAsync(data, new HashSet<string>(), [], force);
        await Assert.That((js.ActiveRouteClears, told)).IsEqualTo((clears + 1, 1));
        await Assert.That(sync.ActiveRouteDistanceTotal).IsNull();

        // No answer to the next question does not bring it back either.
        time.Advance(TimeSpan.FromSeconds(30));
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.ResetAsync();
        await Assert.That((js.ActiveRoutes.Count, told)).IsEqualTo((draws, 1));

        // The store has it again: another plotter put it back.
        await sync.SyncAsync(data, new HashSet<string>(), [], changed: StoredRoute("[[7.80,48.00],[7.95,48.05]]"));
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Route_Changed_While_The_Course_Was_Elsewhere_Is_Drawn_As_Changed(bool whileFetching)
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        var gate = api.Gate = new TaskCompletionSource();
        var fetching = whileFetching ? sync.SyncAsync(data, new HashSet<string>(), [], force: true) : Task.CompletedTask;
        int fetches = api.FetchCount;

        sync.KeepChanged("r1", StoredRoute("[[7.80,48.00],[7.95,48.05]]"));
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.00, 7.80, PressMpp)).IsNull();
        gate.SetResult();
        await fetching;
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(fetches);
        await Assert.That(js.ActiveRoutes[^1].coords.Length).IsEqualTo(2);
    }

    [Test]
    public async Task A_Route_Gone_While_The_Course_Was_Elsewhere_Is_Not_Drawn_From_A_Kept_Change()
    {
        var (sync, js, api, _, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.05, 7.95, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        int draws = js.ActiveRoutes.Count;
        sync.KeepChanged("r1", StoredRoute("[[7.80,48.00],[7.95,48.05]]"));

        sync.KeepChanged("r1", null);
        api.Missing.Add(href);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws);
    }

    [Test]
    [Arguments("chip")]
    [Arguments("draw")]
    public async Task A_Failed_Reset_Has_The_Next_Tick_Send_The_Labels_Again(string failing)
    {
        var (sync, js, api, controls, _, _) = NewSync();
        const string href = "/resources/routes/r1";
        api.CoordsByHref[href] = PressRoute;
        var data = ActiveRoute(href, 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync(href, false, [Leg(2, "12 kn", PressRoute)]);
        if (failing == "chip") controls.Gate = FailedCall(); else js.DrawGate = FailedCall();
        await Assert.That(sync.ResetAsync).Throws<InvalidOperationException>();
        controls.Gate = js.DrawGate = null;
        api.ThrowOnFetch = () => new HttpRequestException("down");
        int pushes = js.Labels.Count;

        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That(js.Labels.Count).IsEqualTo(pushes + 1);
        await Assert.That(js.Labels[^1][2]?.Full).IsEqualTo("12 kn");
    }

    [Test]
    public async Task A_Failed_Reset_Has_The_Next_Tick_Draw()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82);
        await sync.SyncAsync(data, new HashSet<string>(), []);
        js.DrawGate = FailedCall();
        await Assert.That(sync.ResetAsync).Throws<InvalidOperationException>();
        js.DrawGate = null;
        int draws = js.ActiveRoutes.Count;

        await sync.SyncAsync(data, new HashSet<string>(), []);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await Assert.That((js.ActiveRoutes.Count, api.FetchCount)).IsEqualTo((draws + 1, 1));
    }

    [Test]
    public async Task Reset_Without_A_Route_Only_Restores_The_Range_Chip()
    {
        var (sync, js, api, _) = NewRecordingSync();
        await Assert.That(await js.WireOf(sync.ResetAsync)).IsEmpty();

        // Activated while not shown in Layers, then deactivated: the overlay
        // is gone and the chip back. The reset must not remove the saved
        // polyline the helm may have switched on since.
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);

        await Assert.That(await js.WireOf(sync.ResetAsync)).IsEquivalentTo(["setRangeScaleHidden[false]"]);
        // The page's rule for drawing the saved polyline agrees.
        await Assert.That(sync.ActiveRouteRegularSuppressed).IsNull();
        await Assert.That(sync.SuppressesSavedRoute("r1")).IsFalse();
    }

    [Test]
    public async Task Reset_While_The_Geometry_Is_Being_Fetched_Still_Keeps_The_Saved_Polyline_Off()
    {
        // Context lost right after the helm activated a route shown in
        // Layers, its geometry still on the way: the page re-adds its saved
        // routes, so the reset removes this one again; once the geometry
        // lands, only the active overlay strokes the route.
        var (sync, js, api, _) = NewRecordingSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        api.Gate = new TaskCompletionSource();
        var enabled = new HashSet<string> { "r1" };
        var activating = sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), enabled, []);

        var wire = await js.WireOf(sync.ResetAsync);
        api.Gate.SetResult();
        await activating;

        await Assert.That(wire).IsEquivalentTo(["setRangeScaleHidden[true]", "removeRoute[\"r1\"]"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.Wire().Count(w => w.StartsWith("setActiveRoute["))).IsEqualTo(1);
    }

    [Test]
    public async Task Labels_Pushed_Before_The_Overlay_Was_Drawn_Reach_The_New_Renderer()
    {
        // The forecast landed while no leg was known yet, so the labels went
        // out with no overlay drawn. The renderer that held them is gone:
        // the first draw after the reset must send them again.
        var (sync, js, api, _) = NewRecordingSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        var noLeg = new NavigationData();
        noLeg.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        await sync.SyncAsync(noLeg, new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", false, [Leg(1, "14:20")]);
        await Assert.That(js.Wire().Count(w => w.StartsWith("setActiveRouteWaypointLabels["))).IsEqualTo(1);

        await sync.ResetAsync();
        js.Calls.Clear();
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(js.Wire().Count(w => w.StartsWith("setActiveRouteWaypointLabels["))).IsEqualTo(1);
    }
}
