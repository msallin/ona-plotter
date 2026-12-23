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
        public OnaPlotter.Models.TrackPoint[]? Result { get; set; } =
        [
            new OnaPlotter.Models.TrackPoint(
                Timestamp: DateTime.UtcNow.AddMinutes(-2),
                Latitude: 54.5, Longitude: 11.2,
                SpeedOverGround: 2.1, CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null,
                WindAngleTrue: null, WindSpeedTrue: null),
            new OnaPlotter.Models.TrackPoint(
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

        public Task<OnaPlotter.Models.TrackPoint[]?> GetServerTrackPointsAsync(
            DateTimeOffset? from, DateTimeOffset? to, string? timespan,
            string resolution = "30s", OnaPlotter.Models.TrackBbox? bbox = null,
            TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            Calls.Add((timespan ?? "1d", resolution, pathSet));
            return Task.FromResult(Result);
        }
    }

    private static (ServerTrackController ctrl, FakeOverlaysJs js, FakeTrackApi api, List<string> infos)
        New()
    {
        var js = new FakeOverlaysJs();
        var api = new FakeTrackApi();
        var infos = new List<string>();
        var ctrl = new ServerTrackController(js, api, msg => infos.Add(msg));
        return (ctrl, js, api, infos);
    }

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

    // -----------------------------------------------------------------
    // Bool-result contract: ToggleAsync / RefreshAsync / Set*Async
    // return true iff the resulting polyline has actual server data.
    // The Map page uses this signal to drive its consecutive-failure
    // counter (expands the local in-memory trail render window when
    // the server has been quiet for several refreshes in a row).
    // -----------------------------------------------------------------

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
        await Assert.That(got).IsFalse()
            .Because("empty server response counts as a failure for the local-trail expand counter");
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
        // Disable is always a clean state-change. The Map page treats
        // this as "no failure" (UpdateServerTrackFailureCount only
        // runs on the enable path), but the bool surface should still
        // reflect "this call succeeded".
        var (ctrl, _, _, _) = New();
        bool got = await ctrl.ToggleAsync(false);
        await Assert.That(got).IsTrue();
    }

    [Test]
    public async Task RefreshAsync_Returns_True_When_Visible_And_Points_Land()
    {
        var (ctrl, _, _, _) = New();
        await ctrl.ToggleAsync(true);
        bool got = await ctrl.RefreshAsync();
        await Assert.That(got).IsTrue();
    }

    [Test]
    public async Task RefreshAsync_Returns_False_When_Visible_But_Empty()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);
        api.Result = [];
        bool got = await ctrl.RefreshAsync();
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

        await ctrl.RefreshAsync();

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

        await ctrl.RefreshAsync();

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
    public async Task RefreshAsync_Returns_True_When_Hidden()
    {
        // No-op path: a refresh on an invisible polyline is not a
        // failure, just a skipped HTTP round-trip. Returning true
        // keeps the failure counter from incrementing for state the
        // helm has explicitly switched off.
        var (ctrl, _, _, _) = New();
        bool got = await ctrl.RefreshAsync();
        await Assert.That(got).IsTrue();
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
        // The route-active 60 s refresher kicks RefreshAsync; pin
        // that it actually re-fetches with the current duration /
        // resolution rather than no-opping.
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.RefreshAsync();

        await Assert.That(api.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Refresh_NoOp_When_Hidden()
    {
        // Helm has the layer off; a refresh tick from the route-active
        // refresher should not burn an HTTP round-trip on a polyline
        // that isn't being rendered.
        var (ctrl, _, api, _) = New();

        await ctrl.RefreshAsync();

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
        var js = new RecordingJsRef();
        var api = new FakeTrackApi();
        var ctrl = new ServerTrackController(new MapOverlaysJs(js), api, _ => { });
        await ctrl.ToggleAsync(true);
        var drawn = (double[][])js.Calls.Single(c => c.id == "setServerTrack").args[0]!;
        await ctrl.SetWithinBoundsAsync(true);
        api.Result = null;

        var first = await js.WireOf(ctrl.ResetAsync);
        var second = await js.WireOf(ctrl.ResetAsync);

        await Assert.That(api.Calls.Count).IsEqualTo(1);
        await Assert.That(first).IsEquivalentTo(
            [$"setServerTrack{System.Text.Json.JsonSerializer.Serialize(new object?[] { drawn, true })}"]);
        await Assert.That(second).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reset_Sends_Nothing_When_No_Track_Is_Drawn()
    {
        // Hidden, never shown, or shown with an empty / failed fetch.
        var js = new RecordingJsRef();
        var api = new FakeTrackApi();
        var ctrl = new ServerTrackController(new MapOverlaysJs(js), api, _ => { });
        await Assert.That(await js.WireOf(ctrl.ResetAsync)).IsEmpty();

        await ctrl.ToggleAsync(true);
        await ctrl.ToggleAsync(false);
        await Assert.That(await js.WireOf(ctrl.ResetAsync)).IsEmpty();

        api.Result = [];
        await ctrl.ToggleAsync(true);
        await Assert.That(await js.WireOf(ctrl.ResetAsync)).IsEmpty();
    }
}
