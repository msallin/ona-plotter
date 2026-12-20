using Microsoft.Extensions.Time.Testing;
using System.Net.Http;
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
        public List<(string id, double[][] coords)> Added { get; } = [];

        public Task AddRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null)
        {
            Added.Add((id, coords));
            return Task.CompletedTask;
        }

        public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null)
        {
            // ActiveRouteController doesn't drive saved-route updates today
            // (that's the page's HandleRouteChangedFromStore path); the
            // fake just records the call for completeness.
            Added.Add((id, coords));
            return Task.CompletedTask;
        }

        public Task RemoveRouteAsync(string id)
        {
            Removed.Add(id);
            return Task.CompletedTask;
        }

        public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm,
            bool stopping)
        {
            ActiveRoutes.Add((coords, wpIndex, routeId, routeName, totalNm, stopping));
            return Task.CompletedTask;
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
        public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels)
        {
            Labels.Add(labels);
            return Task.CompletedTask;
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

        public Task<double[][]?> GetCoordinatesAsync(string href, CancellationToken ct = default)
        {
            FetchCount++;
            if (ThrowOnFetch is { } make) throw make();
            return Task.FromResult(CoordsByHref.TryGetValue(href, out var c) ? c : null);
        }

        /// <summary>When non-null, the geometry fetch waits for this
        /// before answering (a slow server), so a test can run another
        /// tick while it is out.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public async Task<RouteGeometry?> GetGeometryAsync(string href, CancellationToken ct = default)
        {
            FetchCount++;
            if (Gate is { } gate) await gate.Task;
            if (ThrowOnFetch is { } make) throw make();
            return CoordsByHref.TryGetValue(href, out var c) && c is not null
                ? new RouteGeometry(c, MetaByHref.GetValueOrDefault(href))
                : null;
        }

        public Task<ApiResult<string>> SaveAsync(string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, CancellationToken ct = default) =>
            Task.FromResult(ApiResult<string>.Ok(string.Empty));

        public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(ApiResult.Ok);

        public Task<ApiResult> UpdateAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, CancellationToken ct = default) =>
            Task.FromResult(ApiResult.Ok);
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
        public Task SetRangeScaleHiddenAsync(bool hidden)
        {
            RangeScaleHidden.Add(hidden);
            return Task.CompletedTask;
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
        public Task SetGuardZoneAsync(double radiusNm, double lookaheadMin, double outerRingMultiplier) => Task.CompletedTask;
        public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) => Task.CompletedTask;
        public Task PanToAsync(double lat, double lon) => Task.CompletedTask;
        public Task ZoomToTrackAsync() => Task.CompletedTask;
        public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon) => Task.CompletedTask;
        public Task EnableKeyboardShortcutsAsync<T>(Microsoft.JSInterop.DotNetObjectReference<T> dotNetRef, string[] keys) where T : class => Task.CompletedTask;
        public Task ApplyFrameAsync(object frame) => Task.CompletedTask;
        public Task<double[]?> GetMapCenterAsync() => Task.FromResult<double[]?>(null);
    }

    private static (
        ActiveRouteController sync,
        FakeRouteJs js,
        FakeRouteApi api,
        FakeControlsJs controls,
        List<string> warnings,
        FakeTimeProvider time)
    NewSync(bool connected = true)
    {
        var js = new FakeRouteJs();
        var api = new FakeRouteApi();
        var controls = new FakeControlsJs();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var warnings = new List<string>();
        var sync = new ActiveRouteController(
            js, controls, api,
            isSignalKConnected: () => connected,
            stopTimeoutWarning: msg => warnings.Add(msg),
            time: time);
        return (sync, js, api, controls, warnings, time);
    }

    private static NavigationData ActiveRoute(string href, double nextLat, double nextLon, int? pointIndex = 0)
    {
        var data = new NavigationData();
        data.ApplyString("navigation.course.activeRoute.href", href);
        data.ApplyString("navigation.course.activeRoute.name", "Test Route");
        data.ApplyCourseNextPointPosition(nextLat, nextLon);
        if (pointIndex is int idx) data.Apply("navigation.course.activeRoute.pointIndex", idx);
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
    public async Task Press_Null_While_A_Fetched_Geometry_Is_Being_Applied()
    {
        // The refetch has answered, but the old overlay is still being
        // cleared when the next point moves: the concurrent redraw draws
        // the old geometry, and no press may resolve against it.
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

        var moved = ActiveRoute(href, 48.02, 7.84, pointIndex: 2);
        js.ClearGate = null;   // the concurrent tick's own calls don't block
        int draws = js.ActiveRoutes.Count;
        await sync.SyncAsync(moved, new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes.Count).IsEqualTo(draws + 1);
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(PressRoute);
        await Assert.That(sync.ResolvePressedWaypoint(moved, 48.00, 7.80, PressMpp)).IsNull();

        // Clear done, edited geometry in place and drawn: presses work on it.
        clearGate.SetResult();
        await forced;
        await Assert.That(js.ActiveRoutes[^1].coords).IsSameReferenceAs(edited);
        await Assert.That(sync.ResolvePressedWaypoint(data, 48.02, 7.84, PressMpp)?.Index).IsEqualTo(3);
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
    public async Task Stop_Watchdog_Fires_After_Timeout()
    {
        // Stop tapped; SK delta hasn't cleared href within 5 s; warn +
        // un-dim the polyline.
        var (sync, js, api, _, warnings, time) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.MarkCourseStopPendingAsync();

        time.Advance(TimeSpan.FromSeconds(6));
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0]).Contains("Stop navigation");
        await Assert.That(js.StoppingFlags).IsEquivalentTo([true, false]);
        await Assert.That(sync.CourseStopPending).IsFalse();
    }

    [Test]
    public async Task Stop_Watchdog_Suppressed_While_Disconnected()
    {
        // Same as anchor watchdog: re-arm each tick while WS is down.
        var (sync, js, api, _, warnings, time) = NewSync(connected: false);
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.MarkCourseStopPendingAsync();

        time.Advance(TimeSpan.FromSeconds(20));
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_Pending_Cleared_When_Server_Confirms()
    {
        // Helm tapped Stop; SK delta clears href; pending flag follows
        // truth and the watchdog stays quiet.
        var (sync, js, api, _, warnings, time) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.MarkCourseStopPendingAsync();
        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);

        time.Advance(TimeSpan.FromSeconds(20));
        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);

        await Assert.That(warnings).IsEmpty();
        await Assert.That(sync.CourseStopPending).IsFalse();
        // Dimmed on the tap, lifted once the server cleared the route.
        await Assert.That(js.StoppingFlags).IsEquivalentTo([true, false]);
    }

    private static NavigationData NavigateHere(double lat, double lon)
    {
        var data = new NavigationData();
        data.ApplyCourseNextPointPosition(lat, lon);
        return data;
    }

    [Test]
    public async Task Stop_Pending_Holds_For_A_Navigate_Here_Course_Until_Cleared()
    {
        // A waypoint-only course has no route href: the dim must hold
        // until the server clears the destination, not lift on the next
        // tick.
        var (sync, js, _, _, warnings, _) = NewSync();
        await sync.MarkCourseStopPendingAsync();

        await sync.SyncAsync(NavigateHere(54.6, 11.3), new HashSet<string>(), []);
        await Assert.That(sync.CourseStopPending).IsTrue();
        await Assert.That(js.StoppingFlags).IsEquivalentTo([true]);

        await sync.SyncAsync(new NavigationData(), new HashSet<string>(), []);
        await Assert.That(sync.CourseStopPending).IsFalse();
        await Assert.That(js.StoppingFlags).IsEquivalentTo([true, false]);
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_Watchdog_Fires_For_A_Navigate_Here_Course()
    {
        var (sync, _, _, _, warnings, time) = NewSync();
        await sync.MarkCourseStopPendingAsync();

        time.Advance(TimeSpan.FromSeconds(6));
        await sync.SyncAsync(NavigateHere(54.6, 11.3), new HashSet<string>(), []);

        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(sync.CourseStopPending).IsFalse();
    }

    [Test]
    public async Task Stop_Watchdog_Expiry_Undims_The_Course_Line_In_The_Same_Tick()
    {
        // The page settles the pending stop before it builds the frame,
        // so the frame of the tick the watchdog gives up is not dimmed.
        var (sync, _, _, _, _, time) = NewSync();
        var data = NavigateHere(54.6, 11.3);
        data.ApplyPosition(54.5, 11.2);
        var frames = new OnaPlotter.Utilities.MapFrameBuilder();
        await sync.MarkCourseStopPendingAsync();
        await sync.ResolveStopPendingAsync(data);
        frames.CourseStopping = sync.CourseStopPending;
        await Assert.That(frames.Build(data).Course!.Value.Stopping).IsTrue();

        time.Advance(TimeSpan.FromSeconds(6));
        await sync.ResolveStopPendingAsync(data);
        frames.CourseStopping = sync.CourseStopPending;

        await Assert.That(frames.Build(data).Course!.Value.Stopping).IsFalse();
    }

    [Test]
    public async Task Stop_Pending_Redraw_Comes_Up_Dimmed()
    {
        // The leg advances while the stop is pending: the redrawn route
        // carries the dim, and the dim is pushed once.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3], [54.7, 11.4]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await Assert.That(js.ActiveRoutes[^1].stopping).IsFalse();

        await sync.MarkCourseStopPendingAsync();
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.7, 11.4, pointIndex: 2), new HashSet<string>(), []);

        await Assert.That(js.ActiveRoutes[^1].idx).IsEqualTo(2);
        await Assert.That(js.ActiveRoutes[^1].stopping).IsTrue();
        await Assert.That(js.StoppingFlags).IsEquivalentTo([true]);
    }

    [Test]
    public async Task Invalidate_Href_Forces_Refetch_On_Next_Sync()
    {
        // Page-side "force redraw NOW" hook: invalidate cached href,
        // next sync refetches even though the SK href is unchanged.
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = [[54.5, 11.2], [54.6, 11.3]];
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        sync.InvalidateActiveRouteHref();
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await Assert.That(api.FetchCount).IsEqualTo(2);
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
        // with 1"). A raw `await _routeApi.GetCoordinatesAsync(currentHref)`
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
        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:20"), Leg(2, "15:40")]);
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

        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:20"), Leg(2, "15:40")]);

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

        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:20")]);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:20")]);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:30")]);

        await Assert.That(js.Labels.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ForecastLabels_ForAnotherRoute_AreNotShown()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);

        await sync.SetWaypointForecastAsync("/resources/routes/old", [Leg(1, "14:20")]);

        // Nothing drawn, nothing to clear.
        await Assert.That(js.Labels.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ForecastLabels_AfterAnInPlaceEdit_OnlyWaypointsStillInPlaceKeepTheirs()
    {
        var (sync, js, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = R1;
        await sync.SyncAsync(ActiveRoute("/resources/routes/r1", 54.6, 11.3, pointIndex: 1), new HashSet<string>(), []);
        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "WP2 fc"), Leg(2, "WP3 fc")]);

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
        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:20")]);

        await sync.SetWaypointForecastAsync(null, []);
        await Assert.That(Fulls(js.Labels[^1])).IsEquivalentTo(new string?[] { null, null, null });

        // r2 replaces r1: the JS layer dropped r1's labels with it, and the
        // stale r1 forecast is not re-applied to r2.
        await sync.SetWaypointForecastAsync("/resources/routes/r1", [Leg(1, "14:20")]);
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
            .IsEqualTo(new PressedWaypoint(2, "r1"));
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
        var (sync, _, api, _, _, _) = NewSync();
        api.CoordsByHref["/resources/routes/r1"] = PressRoute;
        var data = ActiveRoute("/resources/routes/r1", 48.01, 7.82, pointIndex: 1);
        await sync.SyncAsync(data, new HashSet<string>(), []);

        await sync.MarkCourseStopPendingAsync();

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
}
