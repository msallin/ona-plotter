using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the server-track interop contract: fetch + push on enable
/// or duration change, no re-fetch on within-bounds toggle, "all"
/// maps to a 100-year ISO duration, empty / null result clears the
/// JS polyline + surfaces the "no history" hint but keeps the
/// helm's toggle ON.
/// </summary>
public class ServerTrackControllerTests
{
    private sealed class FakeOverlaysJs : IMapOverlaysJs
    {
        public List<(double[][] coords, bool within)> ServerSets { get; } = [];
        public int Clears { get; private set; }
        public List<bool> ClipFlags { get; } = [];

        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds, int upscaleLevels, string attribution, bool overlay) => Task.CompletedTask;
        public Task RemoveChartLayerAsync(string id) => Task.CompletedTask;
        public Task SetChartLayerOrderAsync(string[] orderedIds) => Task.CompletedTask;
        public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => Task.CompletedTask;
        public Task SetWeatherOverlayOpacityAsync(double opacity) => Task.CompletedTask;
        public Task ClearWeatherOverlayAsync() => Task.CompletedTask;
        public Task SetColoredTrackAsync(OnaPlotter.Utilities.TrackPolylineRun[] runs) => Task.CompletedTask;

        public Task SetServerTrackAsync(double[][] coords, bool clipToBounds)
        {
            ServerSets.Add((coords, clipToBounds));
            return Task.CompletedTask;
        }

        public Task SetServerTrackClipToBoundsAsync(bool enabled)
        {
            ClipFlags.Add(enabled);
            return Task.CompletedTask;
        }

        public Task ClearServerTrackAsync()
        {
            Clears++;
            return Task.CompletedTask;
        }
        public Task SetChartFilterAsync(string cssFilter) => Task.CompletedTask;
    }

    private sealed class FakeTrackApi : ITrackApi
    {
        public List<(string span, string resolution, TrackFetchPathSet pathSet)> Calls { get; } = [];
        public TrackPoint[]? Result { get; set; } =
        [
            new TrackPoint(
                Timestamp: DateTime.UtcNow.AddMinutes(-2),
                Latitude: 54.5, Longitude: 11.2,
                SpeedOverGround: 2.1, CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null,
                WindAngleTrue: null, WindSpeedTrue: null),
            new TrackPoint(
                Timestamp: DateTime.UtcNow.AddMinutes(-1),
                Latitude: 54.6, Longitude: 11.3,
                SpeedOverGround: 2.4, CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null,
                WindAngleTrue: null, WindSpeedTrue: null),
        ];

        // The light position-only fetch isn't exercised by
        // ServerTrackController (it uses the multi-path fetch so the
        // map polyline can be SOG-coloured like the local trail).
        // Unused but required by the interface.
        public Task<double[][]?> GetServerTrackAsync(string timespan = "1d", string resolution = "1m", CancellationToken ct = default)
            => Task.FromResult<double[][]?>(null);

        public Task<TrackPoint[]?> GetServerTrackPointsAsync(
            DateTimeOffset? from, DateTimeOffset? to, string? timespan,
            string resolution = "30s", OnaPlotter.Models.TrackBbox? bbox = null,
            TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            if (timespan!.StartsWith("PT"))
            {
                RecentCalls.Add((timespan, resolution));
                return Task.FromResult(Recent);
            }
            Calls.Add((timespan, resolution, pathSet));
            return Pending?.Task ?? Task.FromResult(Result);
        }

        /// <summary>The requests for the recent end of a coarse track, and
        /// their answer.</summary>
        public List<(string span, string resolution)> RecentCalls { get; } = [];
        public TrackPoint[]? Recent { get; set; } =
            [new(DateTime.UtcNow, 54.7, 11.4, 2, null, null, null, null, null, null)];

        /// <summary>Holds the answers from here on back.</summary>
        public TaskCompletionSource<TrackPoint[]?>? Pending { get; set; }
    }

    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);

    private (ServerTrackController ctrl, FakeOverlaysJs js, FakeTrackApi api, List<string> infos)
        New()
    {
        var js = new FakeOverlaysJs();
        var api = new FakeTrackApi();
        var infos = new List<string>();
        var ctrl = new ServerTrackController(js, api, _time, msg => infos.Add(msg));
        return (ctrl, js, api, infos);
    }

    /// <summary>The next refresh after the longest interval.</summary>
    private Task<bool> RefreshAsync(ServerTrackController ctrl)
    {
        _time.Advance(ServerTrackController.MaxRefreshInterval);
        return ctrl.RefreshIfDueAsync();
    }

    private TrackPoint At(TimeSpan ago, double lat) =>
        new(_time.GetUtcNow().UtcDateTime - ago, lat, 8, 2, null, null, null, null, null, null);

    [Test]
    public async Task Toggle_On_Fetches_And_Pushes()
    {
        var (ctrl, js, api, _) = New();

        await ctrl.ToggleAsync(true);

        await Assert.That(api.Calls.Count).IsEqualTo(1);
        await Assert.That(api.Calls[0].span).IsEqualTo("1d");
        await Assert.That(js.ServerSets.Count).IsEqualTo(1);
        await Assert.That(ctrl.Visible).IsTrue();
    }

    [Test]
    public async Task ServerTrack_RequestsOnly_MapTrack_PathSet()
    {
        // Map's server-track overlay colours by speed bucket and
        // ignores COG / heading / wind / depth. Pin that the
        // controller asks for the trimmed shape so a future
        // regression that swaps in TrackFetchPathSet.Rich for "let's
        // be safe" fattens the request URL + parser cost for no
        // benefit.
        var (ctrl, _, api, _) = New();

        await ctrl.ToggleAsync(true);

        await Assert.That(api.Calls.Count).IsEqualTo(1);
        await Assert.That(api.Calls[0].pathSet).IsEqualTo(TrackFetchPathSet.MapTrack);
    }

    [Test]
    public async Task Toggle_Off_Clears()
    {
        var (ctrl, js, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.ToggleAsync(false);

        await Assert.That(js.Clears).IsEqualTo(1);
        await Assert.That(ctrl.Visible).IsFalse();
    }

    [Test]
    public async Task Duration_Change_Refetches_When_Visible()
    {
        var (ctrl, js, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetDurationAsync("3d");

        await Assert.That(api.Calls.Count).IsEqualTo(2);
        await Assert.That(api.Calls[1].span).IsEqualTo("3d");
        await Assert.That(ctrl.Duration).IsEqualTo("3d");
    }

    [Test]
    public async Task Duration_Change_Skipped_When_Hidden()
    {
        var (ctrl, js, api, _) = New();

        await ctrl.SetDurationAsync("3d");

        await Assert.That(api.Calls.Count).IsEqualTo(0);
        await Assert.That(ctrl.Duration).IsEqualTo("3d");
    }

    [Test]
    public async Task Duration_Change_Same_Value_Is_No_Op()
    {
        // Idempotency: if the helm picks the duration that's already
        // active, we don't re-fetch.
        var (ctrl, js, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetDurationAsync("1d");

        await Assert.That(api.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task All_Duration_Maps_To_100_Year_Iso_Span()
    {
        // SignalK History API has no "everything" shape; controller
        // substitutes a span larger than any plausible cruise.
        var (ctrl, js, api, _) = New();

        await ctrl.SetDurationAsync("all");
        await ctrl.ToggleAsync(true);

        await Assert.That(api.Calls[0].span).IsEqualTo("P36500D");
    }

    [Test]
    public async Task Empty_Result_Surfaces_Info_And_Keeps_Toggle_On()
    {
        // Helm enabled the layer for a span with no history. The
        // controller clears the JS polyline (no points to draw) and
        // surfaces the "no history" hint, but Visible STAYS TRUE so
        // the Layers-panel checkbox doesn't flip back off behind the
        // helm's back. Auto-disabling reads as "the app decided I
        // didn't want this layer" and forces a re-check just to try
        // a different duration / resolution.
        var (ctrl, js, api, infos) = New();
        api.Result = [];

        await ctrl.ToggleAsync(true);

        await Assert.That(ctrl.Visible).IsTrue()
            .Because("empty result must NOT flip the toggle off");
        await Assert.That(js.Clears).IsEqualTo(1);
        await Assert.That(infos.Count).IsEqualTo(1);
        await Assert.That(infos[0]).Contains("No history points");
    }

    [Test]
    public async Task Null_Result_From_Transport_Failure_Keeps_Toggle_On()
    {
        // TrackApi returns null on HttpRequestException / non-2xx /
        // parse failure. Same treatment as the empty case: surface
        // the hint, clear the polyline, but keep Visible = true so
        // the helm's intent is preserved.
        var (ctrl, js, api, infos) = New();
        api.Result = null;

        await ctrl.ToggleAsync(true);

        await Assert.That(ctrl.Visible).IsTrue()
            .Because("transport failure must NOT flip the toggle off");
        await Assert.That(js.Clears).IsEqualTo(1);
        await Assert.That(infos.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ToggleAsync_True_Returns_True_When_Server_Has_Points()
    {
        var (ctrl, _, _, _) = New();
        bool got = await ctrl.ToggleAsync(true);
        await Assert.That(got).IsTrue();
    }

    [Test]
    public async Task ToggleAsync_True_Returns_False_When_Server_Empty()
    {
        var (ctrl, _, api, _) = New();
        api.Result = [];
        bool got = await ctrl.ToggleAsync(true);
        await Assert.That(got).IsFalse();
    }

    [Test]
    public async Task ToggleAsync_True_Returns_False_When_Server_Transport_Failed()
    {
        var (ctrl, _, api, _) = New();
        api.Result = null;
        bool got = await ctrl.ToggleAsync(true);
        await Assert.That(got).IsFalse();
    }

    [Test]
    public async Task ToggleAsync_False_Returns_True()
    {
        var (ctrl, _, _, _) = New();
        bool got = await ctrl.ToggleAsync(false);
        await Assert.That(got).IsTrue();
    }

    [Test]
    public async Task RefreshAsync_Returns_True_When_Visible_And_Points_Land()
    {
        var (ctrl, _, _, _) = New();
        await ctrl.ToggleAsync(true);
        bool got = await RefreshAsync(ctrl);
        await Assert.That(got).IsTrue();
    }

    [Test]
    public async Task RefreshAsync_Returns_False_When_Visible_But_Empty()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);
        api.Result = [];
        bool got = await RefreshAsync(ctrl);
        await Assert.That(got).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Refresh_Without_Points_Keeps_The_Drawn_Track(bool failed)
    {
        var (ctrl, js, api, infos) = New();
        await ctrl.ToggleAsync(true);
        api.Result = failed ? null : [];

        await RefreshAsync(ctrl);

        await Assert.That(js.Clears).IsEqualTo(0);
        await Assert.That(infos).IsEmpty();
        await ctrl.ResetAsync();
        await Assert.That(js.ServerSets.Count).IsEqualTo(2)
            .Because("the kept track is still there for an engine reset");
    }

    [Test]
    public async Task A_Refresh_Without_Points_Is_Silent_When_Nothing_Is_Drawn()
    {
        var (ctrl, _, api, infos) = New();
        api.Result = null;
        await ctrl.ToggleAsync(true);

        await RefreshAsync(ctrl);

        await Assert.That(infos.Count).IsEqualTo(1).Because("the helm was told at the first load");
    }

    [Test]
    public async Task A_New_Window_Without_Points_Clears_The_Track_And_Says_So()
    {
        var (ctrl, js, api, infos) = New();
        await ctrl.ToggleAsync(true);
        api.Result = [];

        await ctrl.SetDurationAsync("1h");
        await ctrl.SetResolutionAsync("4h");

        await Assert.That(js.Clears).IsEqualTo(2);
        await Assert.That(infos.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SetDurationAsync_Returns_Bool_From_Reload()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);
        api.Result = [];
        bool got = await ctrl.SetDurationAsync("7d");
        await Assert.That(got).IsFalse();
    }

    [Test]
    public async Task SetDurationAsync_NoChange_Returns_True_Without_Refetch()
    {
        // Helm picks the same duration again: the controller short-
        // circuits without firing the HTTP round-trip. The bool result
        // is true because no failure happened (and no fetch happened).
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);
        int callsBefore = api.Calls.Count;
        bool got = await ctrl.SetDurationAsync(ctrl.Duration);
        await Assert.That(got).IsTrue();
        await Assert.That(api.Calls.Count).IsEqualTo(callsBefore)
            .Because("unchanged duration must not re-fetch");
    }

    [Test]
    public async Task Subsequent_Duration_Change_After_Empty_Refetches()
    {
        // Empty result on first toggle keeps Visible=true. When the
        // helm then picks a different duration the controller MUST
        // re-fetch (if the layer auto-disabled, the duration change
        // at `if (_visible) await ReloadAsync();` would be a no-op
        // and the helm would have to re-check the box manually).
        var (ctrl, _, api, _) = New();
        api.Result = [];
        await ctrl.ToggleAsync(true);
        await Assert.That(api.Calls.Count).IsEqualTo(1);

        await ctrl.SetDurationAsync("7d");

        await Assert.That(api.Calls.Count).IsEqualTo(2)
            .Because("Visible stayed true, so the duration change must re-fetch");
    }

    [Test]
    public async Task Push_Carries_SpeedBucket_Triples_Not_Pairs()
    {
        // Server-track parity with the local trail requires the JS
        // layer to receive [lat, lon, speedBucket] triples so it can
        // colour runs from the C# palette. Pin the shape so a
        // regression back to [lat, lon] pairs (and the grey single-
        // line render) breaks this test.
        var (ctrl, js, _, _) = New();

        await ctrl.ToggleAsync(true);

        await Assert.That(js.ServerSets.Count).IsEqualTo(1);
        var pushed = js.ServerSets[0].coords;
        await Assert.That(pushed.Length).IsEqualTo(2);
        await Assert.That(pushed[0].Length).IsEqualTo(3);
        // 2.1 and 2.4 m/s both land in bucket 2 (2 <= sog < 3).
        await Assert.That(pushed[0][2]).IsEqualTo(2.0);
        await Assert.That(pushed[1][2]).IsEqualTo(2.0);
    }

    [Test]
    public async Task Resolution_Change_Refetches_When_Visible()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetResolutionAsync("5m");

        await Assert.That(api.Calls.Count).IsEqualTo(2);
        await Assert.That(api.Calls[1].resolution).IsEqualTo("5m");
        await Assert.That(ctrl.Resolution).IsEqualTo("5m");
    }

    [Test]
    public async Task Resolution_Change_Skipped_When_Hidden()
    {
        var (ctrl, _, api, _) = New();

        await ctrl.SetResolutionAsync("5m");

        await Assert.That(api.Calls.Count).IsEqualTo(0);
        await Assert.That(ctrl.Resolution).IsEqualTo("5m");
    }

    [Test]
    public async Task Resolution_Change_Same_Value_Is_No_Op()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetResolutionAsync("1m");

        await Assert.That(api.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Refresh_Refetches_When_Visible()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);

        await RefreshAsync(ctrl);

        await Assert.That(api.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Refresh_NoOp_When_Hidden()
    {
        var (ctrl, _, api, _) = New();

        await RefreshAsync(ctrl);

        await Assert.That(api.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Within_Bounds_Toggle_Skips_Refetch()
    {
        // The JS module owns the cached coord array; clip-to-bounds
        // is a JS-side decision that doesn't need a fresh HTTP.
        var (ctrl, js, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetWithinBoundsAsync(true);

        await Assert.That(api.Calls.Count).IsEqualTo(1);     // initial only
        await Assert.That(js.ClipFlags).IsEquivalentTo([true]);
        await Assert.That(ctrl.WithinBounds).IsTrue();
    }

    [Test]
    public async Task Reset_Re_Pushes_The_Drawn_Track_Without_A_Fetch()
    {
        // Offline when the context is lost: a re-fetch would fail and clear
        // the track, so the reset re-pushes the same coordinates, with the
        // clip flag the helm set since.
        var js = new ChartCallRecorder();
        var api = new FakeTrackApi();
        var ctrl = new ServerTrackController(js.Surface<IMapOverlaysJs>(), api, _time, _ => { });
        await ctrl.ToggleAsync(true);
        var drawn = (double[][])js.Calls.Single(c => c.Function == "SetServerTrack").Arguments[0]!;
        await ctrl.SetWithinBoundsAsync(true);
        api.Result = null;

        var first = await js.CallsOf(ctrl.ResetAsync);
        var second = await js.CallsOf(ctrl.ResetAsync);

        await Assert.That(api.Calls.Count).IsEqualTo(1);
        await Assert.That(first).IsEquivalentTo(
            [$"SetServerTrack{System.Text.Json.JsonSerializer.Serialize(new object?[] { drawn, true })}"]);
        await Assert.That(second).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reset_Sends_Nothing_When_No_Track_Is_Drawn()
    {
        // Hidden, never shown, or shown with an empty / failed fetch.
        var js = new ChartCallRecorder();
        var api = new FakeTrackApi();
        var ctrl = new ServerTrackController(js.Surface<IMapOverlaysJs>(), api, _time, _ => { });
        await Assert.That(await js.CallsOf(ctrl.ResetAsync)).IsEmpty();

        await ctrl.ToggleAsync(true);
        await ctrl.ToggleAsync(false);
        await Assert.That(await js.CallsOf(ctrl.ResetAsync)).IsEmpty();

        api.Result = [];
        await ctrl.ToggleAsync(true);
        await Assert.That(await js.CallsOf(ctrl.ResetAsync)).IsEmpty();
    }

    [Test]
    // No more often than the resolution brings a new point, but never so
    // rarely that the live trail (about 83 min) can't reach back.
    [Arguments("1s", 5)]
    [Arguments("5m", 5)]
    [Arguments("15m", 15)]
    [Arguments("1h", 60)]
    [Arguments("4h", 60)]
    public async Task A_Track_Is_Fetched_Again_After_One_Step_Of_Its_Resolution(string resolution, int minutes)
    {
        var (ctrl, _, api, _) = New();
        await ctrl.SetResolutionAsync(resolution);
        await ctrl.ToggleAsync(true);

        _time.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
        await ctrl.RefreshIfDueAsync();
        await Assert.That(api.Calls.Count).IsEqualTo(1);

        _time.Advance(TimeSpan.FromSeconds(1));
        await ctrl.RefreshIfDueAsync();
        await ctrl.RefreshIfDueAsync();
        await Assert.That(api.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Failed_Refresh_Is_Tried_Again_After_Five_Minutes()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.SetResolutionAsync("4h");
        await ctrl.ToggleAsync(true);
        api.Result = null;
        await RefreshAsync(ctrl);

        _time.Advance(ServerTrackController.MinRefreshInterval);
        await ctrl.RefreshIfDueAsync();

        await Assert.That(api.Calls.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(25, 5)]
    [Arguments(600, 1)]
    public async Task A_Hole_In_The_Live_Trail_Brings_The_Refresh_Forward(int missedSeconds, int minutes)
    {
        var (ctrl, _, api, _) = New();
        await ctrl.SetResolutionAsync("4h");
        await ctrl.ToggleAsync(true);

        ctrl.CatchUp(TimeSpan.FromSeconds(missedSeconds));
        _time.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
        await ctrl.RefreshIfDueAsync();
        await Assert.That(api.Calls.Count).IsEqualTo(1);

        _time.Advance(TimeSpan.FromSeconds(1));
        await ctrl.RefreshIfDueAsync();
        await Assert.That(api.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task The_End_Of_A_Coarse_Track_Is_Drawn_Fine()
    {
        var (ctrl, js, api, _) = New();
        api.Result = [At(TimeSpan.FromHours(9), 1), At(TimeSpan.FromHours(5), 2), At(TimeSpan.FromHours(1), 3)];
        api.Recent = [At(TimeSpan.FromHours(2), 2.5), At(TimeSpan.FromMinutes(30), 4), At(TimeSpan.Zero, 5)];
        await ctrl.SetDurationAsync("all");
        await ctrl.SetResolutionAsync("4h");

        await ctrl.ToggleAsync(true);

        await Assert.That(api.RecentCalls).IsEquivalentTo([("PT8H", "30s")]);
        await Assert.That(js.ServerSets.Single().coords.Select(c => c[0])).IsEquivalentTo(
            [1, 2, 2.5, 4, 5], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(5);
    }

    private static readonly TimeSpan FineJoin = TimeSpan.FromMinutes(1) + OnaPlotter.Services.Signalk.OwnTrackRecorder.MaxTrailGap;

    /// <summary>A 4 h track whose coarse part ends 3 h ago.</summary>
    private async Task<(ServerTrackController ctrl, FakeOverlaysJs js, FakeTrackApi api, List<string> infos)> NewCoarseAsync(bool fineEnd)
    {
        var made = New();
        made.api.Result = [At(TimeSpan.FromHours(7), 1), At(TimeSpan.FromHours(3), 2)];
        made.api.Recent = fineEnd ? [At(TimeSpan.FromHours(6), 1.5), At(TimeSpan.Zero, 3)] : null;
        await made.ctrl.SetResolutionAsync("4h");
        await made.ctrl.ToggleAsync(true);
        return made;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Refresh_Without_The_Fine_End_Is_A_Failed_One(bool failed)
    {
        var (ctrl, js, api, infos) = await NewCoarseAsync(fineEnd: true);
        var end = ctrl.DrawnEnd;
        api.Recent = failed ? null : [];

        await Assert.That(await RefreshAsync(ctrl)).IsFalse();

        await Assert.That(js.ServerSets.Count).IsEqualTo(1);
        await Assert.That(js.Clears).IsEqualTo(0);
        await Assert.That(ctrl.DrawnEnd).IsEqualTo(end);
        await Assert.That(infos).IsEmpty();
        _time.Advance(ServerTrackController.MinRefreshInterval);
        await ctrl.RefreshIfDueAsync();
        await Assert.That(api.Calls.Count).IsEqualTo(3);
    }

    [Test]
    public async Task A_Load_The_Helm_Asked_For_Draws_The_Coarse_Track_Alone_And_Soon_Tries_Again()
    {
        var (ctrl, js, api, infos) = await NewCoarseAsync(fineEnd: false);
        await Assert.That(js.ServerSets.Single().coords.Select(c => c[0])).IsEquivalentTo([1.0, 2.0]);
        await Assert.That(infos).IsEmpty();
        api.Recent = [At(TimeSpan.Zero, 3)];

        _time.Advance(ServerTrackController.MinRefreshInterval);

        await Assert.That(await ctrl.RefreshIfDueAsync()).IsTrue();
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(3);
    }

    [Test]
    public async Task A_Coarse_Track_Alone_Is_Replaced_By_A_Newer_One()
    {
        // Otherwise its end falls ever further behind the live trail.
        var (ctrl, js, api, _) = await NewCoarseAsync(fineEnd: false);
        api.Result = [At(TimeSpan.FromHours(3), 2), At(TimeSpan.Zero, 4)];

        await Assert.That(await RefreshAsync(ctrl)).IsTrue();

        await Assert.That(js.ServerSets.Count).IsEqualTo(2);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(4);
    }

    [Test]
    public async Task A_Clock_Set_Back_Does_Not_Hold_Up_The_Refresh()
    {
        var (ctrl, _, _, _) = New();
        await ctrl.ToggleAsync(true);

        _time.AdjustTime(_time.GetUtcNow() - TimeSpan.FromHours(2));

        await Assert.That(await ctrl.RefreshIfDueAsync()).IsTrue();
    }

    [Test]
    public async Task A_Refresh_Draws_The_Coarse_Track_When_Nothing_Is_Drawn()
    {
        var (ctrl, js, api, _) = New();
        api.Result = null;
        await ctrl.SetResolutionAsync("4h");
        await ctrl.ToggleAsync(true);
        api.Result = [At(TimeSpan.FromHours(7), 1), At(TimeSpan.FromHours(3), 2)];

        await Assert.That(await RefreshAsync(ctrl)).IsTrue();

        await Assert.That(js.ServerSets.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Straight_Join_Is_No_Longer_Than_A_Step_Of_The_Part_That_Ends_The_Track()
    {
        var (fine, _, _, _) = await NewCoarseAsync(fineEnd: true);
        await Assert.That(fine.MaxJoin).IsEqualTo(FineJoin);

        var (coarse, _, _, _) = await NewCoarseAsync(fineEnd: false);
        await Assert.That(coarse.MaxJoin).IsEqualTo(TimeSpan.FromHours(4) + OnaPlotter.Services.Signalk.OwnTrackRecorder.MaxTrailGap);

        var (minute, _, _, _) = New();
        await minute.ToggleAsync(true);
        await Assert.That(minute.MaxJoin).IsEqualTo(FineJoin);
    }

    [Test]
    public async Task A_Hole_Noticed_While_A_Load_Runs_Is_Filled_After_It()
    {
        var (ctrl, _, api, _) = await NewCoarseAsync(fineEnd: true);
        api.Pending = new();
        var refresh = RefreshAsync(ctrl);

        ctrl.CatchUp(TimeSpan.FromMinutes(10));
        api.Pending.SetResult(api.Result);
        api.Pending = null;
        await Assert.That(await refresh).IsTrue();
        _time.Advance(ServerTrackController.CatchUpInterval);
        await Assert.That(await ctrl.RefreshIfDueAsync()).IsTrue();

        _time.Advance(ServerTrackController.CatchUpInterval);
        await Assert.That(await ctrl.RefreshIfDueAsync()).IsFalse().Because("the hole was asked for once");
    }

    [Test]
    public async Task The_Fine_End_Stays_Within_The_Chosen_Duration()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.SetDurationAsync("1h");
        await ctrl.SetResolutionAsync("4h");

        await ctrl.ToggleAsync(true);

        await Assert.That(api.RecentCalls).IsEquivalentTo([("PT1H", "30s")]);
    }

    [Test]
    public async Task A_Kept_Track_Keeps_Its_End_And_A_Cleared_One_Has_None()
    {
        // The live trail starts at this point: after a failed refresh it has
        // to go on covering the time since the track still drawn.
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);
        var end = ctrl.DrawnEnd;
        api.Result = null;

        await RefreshAsync(ctrl);
        await Assert.That(ctrl.DrawnEnd).IsEqualTo(end);

        await ctrl.SetDurationAsync("7d");
        await Assert.That(ctrl.DrawnEnd).IsNull();
    }

    [Test]
    public async Task An_Answer_For_A_Window_The_Helm_Left_Is_Dropped()
    {
        var (ctrl, js, api, _) = New();
        await ctrl.ToggleAsync(true);
        var slow = api.Pending = new();
        var refresh = RefreshAsync(ctrl);
        api.Pending = null;
        api.Result = [At(TimeSpan.FromMinutes(1), 7), At(TimeSpan.Zero, 8)];
        await ctrl.SetDurationAsync("1h");

        slow.SetResult([At(TimeSpan.FromMinutes(1), 1), At(TimeSpan.Zero, 2)]);
        await refresh;

        await Assert.That(js.ServerSets[^1].coords[0][0]).IsEqualTo(7);
    }

    [Test]
    public async Task An_Answer_After_The_Layer_Went_Off_Draws_Nothing()
    {
        var (ctrl, js, api, _) = New();
        api.Pending = new();
        var load = ctrl.ToggleAsync(true);
        await ctrl.ToggleAsync(false);

        api.Pending.SetResult(api.Result);
        await load;

        await Assert.That(js.ServerSets).IsEmpty();
        await Assert.That(ctrl.DrawnEnd).IsNull();
    }
}
