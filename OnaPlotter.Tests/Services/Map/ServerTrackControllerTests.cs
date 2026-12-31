using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the server-track contract: fetch + push on enable
/// or duration change, only the new end on a refresh and a later visit, the whole window now and then,
/// no re-fetch on within-bounds toggle, "all" asks for a hundred years,
/// an empty or failed result clears the drawn track and tells the helm which
/// of the two it was, but keeps the toggle ON.
/// </summary>
public class ServerTrackControllerTests
{
    private sealed class FakeTracks : ITrackLayer
    {
        public List<(TrackFix[] fixes, bool within)> ServerSets { get; } = [];
        public int Clears { get; private set; }
        public List<bool> ClipFlags { get; } = [];

        public void SetColoredTrack(TrackFix[] fixes) { }
        public void SetServerTrack(TrackFix[] fixes, bool clipToBounds) => ServerSets.Add((fixes, clipToBounds));
        public void SetServerTrackClipToBounds(bool enabled) => ClipFlags.Add(enabled);
        public void ClearServerTrack() => Clears++;
    }

    private sealed class FakeTrackApi : ITrackApi
    {
        public List<(TimeSpan span, TimeSpan resolution, TrackFetchPathSet pathSet)> Calls { get; } = [];
        /// <summary>The answer; null for a request that fails.</summary>
        public TrackPoint[]? Result { get; set; } =
        [
            new TrackPoint(
                Timestamp: TestClock.FixedUtcNow.AddMinutes(-2),
                Latitude: 54.5, Longitude: 11.2,
                SpeedOverGround: 2.1, CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null, WindSpeedTrue: null),
            new TrackPoint(
                Timestamp: TestClock.FixedUtcNow.AddMinutes(-1),
                Latitude: 54.6, Longitude: 11.3,
                SpeedOverGround: 2.4, CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null, WindSpeedTrue: null),
        ];

        public async Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(
            DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution,
            TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            if (resolution == TimeSpan.FromSeconds(30))
            {
                RecentCalls.Add((window!.Value, resolution));
                return Answer(Recent);
            }
            Calls.Add((window!.Value, resolution, pathSet));
            return Answer(Pending is { } held ? await held.Task : Result);
        }

        private ApiResult<TrackPoint[]> Answer(TrackPoint[]? points) =>
            points is null ? ApiResult<TrackPoint[]>.Fail(Error) : ApiResult<TrackPoint[]>.Ok(points);

        /// <summary>Why a failing request says it failed.</summary>
        public string? Error { get; set; } = "HTTP 501";

        /// <summary>The requests for the recent end of a coarse track, and
        /// their answer.</summary>
        public List<(TimeSpan span, TimeSpan resolution)> RecentCalls { get; } = [];
        public TrackPoint[]? Recent { get; set; } =
            [new(TestClock.FixedUtcNow, 54.7, 11.4, 2, null, null, null, null, null)];

        /// <summary>Holds the answers from here on back.</summary>
        public TaskCompletionSource<TrackPoint[]?>? Pending { get; set; }
    }

    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);

    private readonly FakeBaseUrl _server = new();
    private readonly ServerTrackStore _store;

    private readonly FakeSignalkClient _link = new();

    public ServerTrackControllerTests() => _store = new(_server, _link, _time);

    /// <summary>The controller of one visit; all visits share the store.</summary>
    /// <param name="behind">How far the server's clock is behind this
    /// device's.</param>
    private (ServerTrackController ctrl, FakeTracks layer, FakeTrackApi api, FakeToastService toasts)
        New(TimeSpan behind = default)
    {
        var layer = new FakeTracks();
        var api = new FakeTrackApi();
        var toasts = new FakeToastService();
        var ctrl = new ServerTrackController(new FakeMapLayers(MapLayers.Silent with { Track = layer }), api, _store, _time,
            utc => _time.GetUtcNow().UtcDateTime - behind - utc, toasts,
            initialDuration: "1d", initialResolution: "1m", initialWithinBounds: false);
        return (ctrl, layer, api, toasts);
    }

    /// <summary>The next refresh after the longest interval.</summary>
    private Task<bool> RefreshAsync(ServerTrackController ctrl)
    {
        _time.Advance(ServerTrackController.MaxRefreshInterval);
        return ctrl.RefreshIfDueAsync();
    }

    private TrackPoint At(TimeSpan ago, double lat) =>
        new(_time.GetUtcNow().UtcDateTime - ago, lat, 8, 2, null, null, null, null, null);

    [Test]
    public async Task Toggle_On_Fetches_And_Pushes()
    {
        var (ctrl, layer, api, _) = New();

        await ctrl.ToggleAsync(true);

        await Assert.That(api.Calls.Count).IsEqualTo(1);
        await Assert.That(api.Calls[0].span).IsEqualTo(TimeSpan.FromDays(1));
        await Assert.That(api.Calls[0].pathSet).IsEqualTo(TrackFetchPathSet.MapTrack)
            .Because("the chart draws the speed only, a richer set makes the answer bigger for nothing");
        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
        await Assert.That(ctrl.Visible).IsTrue();
    }

    [Test]
    public async Task Toggle_Off_Clears()
    {
        var (ctrl, layer, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.ToggleAsync(false);

        await Assert.That(layer.Clears).IsEqualTo(1);
        await Assert.That(ctrl.Visible).IsFalse();
    }

    [Test]
    public async Task Duration_Change_Refetches_When_Visible()
    {
        var (ctrl, layer, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetDurationAsync("3d");

        await Assert.That(api.Calls.Count).IsEqualTo(2);
        await Assert.That(api.Calls[1].span).IsEqualTo(TimeSpan.FromDays(3));
        await Assert.That(ctrl.Duration).IsEqualTo("3d");
    }

    [Test]
    public async Task Duration_Change_Skipped_When_Hidden()
    {
        var (ctrl, layer, api, _) = New();

        await ctrl.SetDurationAsync("3d");

        await Assert.That(api.Calls.Count).IsEqualTo(0);
        await Assert.That(ctrl.Duration).IsEqualTo("3d");
    }

    [Test]
    public async Task Duration_Change_Same_Value_Is_No_Op()
    {
        // Idempotency: if the helm picks the duration that's already
        // active, we don't re-fetch.
        var (ctrl, layer, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetDurationAsync("1d");

        await Assert.That(api.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task All_Asks_For_A_Hundred_Years()
    {
        // SignalK History API has no "everything" shape; controller
        // substitutes a span larger than any plausible cruise.
        var (ctrl, layer, api, _) = New();

        await ctrl.SetDurationAsync("all");
        await ctrl.ToggleAsync(true);

        await Assert.That(api.Calls[0].span).IsEqualTo(TimeSpan.FromDays(36500));
    }

    /// <summary>The checkbox does not flip back behind the helm's back.</summary>
    [Test]
    [Arguments(true, ToastLevel.Warning, "The ship track could not be read: HTTP 501")]
    [Arguments(false, ToastLevel.Info, "No history points returned for the selected duration.")]
    public async Task A_First_Load_Without_Points_Tells_The_Helm_And_Keeps_The_Toggle_On(bool failed, ToastLevel level, string told)
    {
        var (ctrl, layer, api, toasts) = New();
        api.Result = failed ? null : [];

        await ctrl.ToggleAsync(true);

        await Assert.That(ctrl.Visible).IsTrue();
        await Assert.That(layer.Clears).IsEqualTo(1);
        await Assert.That(toasts.Shown).IsEquivalentTo([(level, told)]);
    }

    [Test]
    public async Task A_Failure_Without_A_Reason_Says_So()
    {
        var (ctrl, _, api, toasts) = New();
        api.Result = null;
        api.Error = null;

        await ctrl.ToggleAsync(true);

        await Assert.That(toasts.Warnings).IsEquivalentTo(["The ship track could not be read: no reason given"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Refresh_Without_Points_Keeps_The_Drawn_Track(bool failed)
    {
        var (ctrl, layer, api, toasts) = New();
        await ctrl.ToggleAsync(true);
        api.Result = failed ? null : [];

        await Assert.That(await RefreshAsync(ctrl)).IsFalse();

        await Assert.That(layer.Clears).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Refresh_Without_Points_Is_Silent_When_Nothing_Is_Drawn()
    {
        var (ctrl, _, api, toasts) = New();
        api.Result = null;
        await ctrl.ToggleAsync(true);

        await RefreshAsync(ctrl);

        await Assert.That(toasts.Shown.Count).IsEqualTo(1).Because("the helm was told at the first load");
    }

    [Test]
    public async Task A_New_Window_Without_Points_Clears_The_Track_And_Says_So()
    {
        var (ctrl, layer, api, toasts) = New();
        await ctrl.ToggleAsync(true);
        api.Result = [];

        await ctrl.SetDurationAsync("1h");
        await ctrl.SetResolutionAsync("4h");

        await Assert.That(layer.Clears).IsEqualTo(2);
        await Assert.That(toasts.Shown.Count).IsEqualTo(2);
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
    public async Task Push_Carries_The_Speed_Bucket_Of_Every_Fix()
    {
        var (ctrl, layer, _, _) = New();

        await ctrl.ToggleAsync(true);

        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
        // 2.1 and 2.4 m/s both land in bucket 2 (2 <= sog < 3).
        await Assert.That(layer.ServerSets[0].fixes.Select(f => f.Bucket)).IsEquivalentTo([2, 2]);
    }

    [Test]
    public async Task Resolution_Change_Refetches_When_Visible()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);

        await ctrl.SetResolutionAsync("5m");

        await Assert.That(api.Calls.Count).IsEqualTo(2);
        await Assert.That(api.Calls[1].resolution).IsEqualTo(TimeSpan.FromMinutes(5));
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

        await Assert.That(await RefreshAsync(ctrl)).IsTrue();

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
        // The chart holds the whole track and clips it itself, so the
        // toggle doesn't need a fresh HTTP.
        var (ctrl, layer, api, _) = New();
        await ctrl.ToggleAsync(true);

        ctrl.SetWithinBounds(true);

        await Assert.That(api.Calls.Count).IsEqualTo(1);     // initial only
        await Assert.That(layer.ClipFlags).IsEquivalentTo([true]);
        await Assert.That(ctrl.WithinBounds).IsTrue();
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
    [Arguments(60, 1)]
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
        var (ctrl, layer, api, _) = New();
        api.Result = [At(TimeSpan.FromHours(9), 1), At(TimeSpan.FromHours(5), 2), At(TimeSpan.FromHours(1), 3)];
        api.Recent = [At(TimeSpan.FromHours(2), 2.5), At(TimeSpan.FromMinutes(30), 4), At(TimeSpan.Zero, 5)];
        await ctrl.SetDurationAsync("all");
        await ctrl.SetResolutionAsync("4h");

        await ctrl.ToggleAsync(true);

        await Assert.That(api.RecentCalls).IsEquivalentTo([(TimeSpan.FromHours(8), TimeSpan.FromSeconds(30))]);
        await Assert.That(layer.ServerSets.Single().fixes.Select(f => f.Lat)).IsEquivalentTo(
            [1, 2, 2.5, 4, 5], CollectionOrdering.Matching);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(5);
    }

    private static readonly TimeSpan FineJoin = TimeSpan.FromMinutes(1) + OnaPlotter.Services.Signalk.OwnTrackRecorder.MaxTrailGap;

    /// <summary>A 4 h track whose coarse part ends 3 h ago.</summary>
    private async Task<(ServerTrackController ctrl, FakeTracks layer, FakeTrackApi api, FakeToastService toasts)> NewCoarseAsync(bool fineEnd)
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
        var (ctrl, layer, api, toasts) = await NewCoarseAsync(fineEnd: true);
        var end = ctrl.DrawnEnd;
        api.Recent = failed ? null : [];

        await Assert.That(await RefreshAsync(ctrl)).IsFalse();

        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
        await Assert.That(layer.Clears).IsEqualTo(0);
        await Assert.That(ctrl.DrawnEnd).IsEqualTo(end);
        await Assert.That(toasts.Shown).IsEmpty();
        _time.Advance(ServerTrackController.MinRefreshInterval);
        await ctrl.RefreshIfDueAsync();
        await Assert.That(api.Calls.Count).IsEqualTo(3);
    }

    [Test]
    public async Task A_Load_The_Helm_Asked_For_Draws_The_Coarse_Track_Alone_And_Soon_Tries_Again()
    {
        var (ctrl, layer, api, toasts) = await NewCoarseAsync(fineEnd: false);
        await Assert.That(layer.ServerSets.Single().fixes.Select(f => f.Lat)).IsEquivalentTo([1.0, 2.0]);
        await Assert.That(toasts.Shown).IsEmpty();
        api.Recent = [At(TimeSpan.Zero, 3)];

        _time.Advance(ServerTrackController.MinRefreshInterval);

        await Assert.That(await ctrl.RefreshIfDueAsync()).IsTrue();
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(3);
    }

    [Test]
    public async Task A_Coarse_Track_Alone_Is_Replaced_By_A_Newer_One()
    {
        // Otherwise its end falls ever further behind the live trail.
        var (ctrl, layer, api, _) = await NewCoarseAsync(fineEnd: false);
        api.Result = [At(TimeSpan.FromHours(3), 2), At(TimeSpan.Zero, 4)];

        await Assert.That(await RefreshAsync(ctrl)).IsTrue();

        await Assert.That(layer.ServerSets.Count).IsEqualTo(2);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(4);
    }

    [Test]
    public async Task A_Clock_Set_Back_Does_Not_Hold_Up_The_Refresh()
    {
        var (ctrl, _, api, _) = New();
        await ctrl.ToggleAsync(true);

        _time.AdjustTime(_time.GetUtcNow() - TimeSpan.FromHours(2));

        await Assert.That(await ctrl.RefreshIfDueAsync()).IsTrue();
        await Assert.That(api.Calls[1].span).IsEqualTo(TimeSpan.FromDays(1)).Because("the drawn track ends in the future");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Refresh_Draws_The_Coarse_Track_When_Nothing_Is_Drawn(bool fineEnd)
    {
        var (ctrl, layer, api, _) = New();
        api.Result = null;
        if (!fineEnd) api.Recent = null;
        await ctrl.SetResolutionAsync("4h");
        await ctrl.ToggleAsync(true);
        api.Result = [At(TimeSpan.FromHours(7), 1), At(TimeSpan.FromHours(3), 2)];

        await Assert.That(await RefreshAsync(ctrl)).IsTrue();

        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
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
    public async Task A_Track_With_Its_Fine_End_Stays_Over_A_Coarse_One_A_Refresh_Brings()
    {
        // Drawn at 1 m, then 4 h chosen over a slow link: the drawn track is
        // still there when a hole brings a refresh forward.
        var (ctrl, layer, api, _) = New();
        await ctrl.ToggleAsync(true);
        api.Pending = new();
        _ = ctrl.SetResolutionAsync("4h");
        api.Pending = null;
        api.Recent = null;

        ctrl.CatchUp(ServerTrackController.CatchUpInterval);
        _time.Advance(ServerTrackController.CatchUpInterval);

        await Assert.That(await ctrl.RefreshIfDueAsync()).IsFalse();
        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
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

        await Assert.That(api.RecentCalls).IsEquivalentTo([(TimeSpan.FromHours(1), TimeSpan.FromSeconds(30))]);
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
        var (ctrl, layer, api, _) = New();
        await ctrl.ToggleAsync(true);
        var slow = api.Pending = new();
        var refresh = RefreshAsync(ctrl);
        api.Pending = null;
        api.Result = [At(TimeSpan.FromMinutes(1), 7), At(TimeSpan.Zero, 8)];
        await ctrl.SetDurationAsync("1h");

        slow.SetResult([At(TimeSpan.FromMinutes(1), 1), At(TimeSpan.Zero, 2)]);

        await Assert.That(await refresh).IsFalse();
        await Assert.That(layer.ServerSets[^1].fixes[0].Lat).IsEqualTo(7);
    }

    [Test]
    public async Task An_Answer_After_The_Layer_Went_Off_Draws_Nothing()
    {
        var (ctrl, layer, api, _) = New();
        api.Pending = new();
        var load = ctrl.ToggleAsync(true);
        await ctrl.ToggleAsync(false);

        api.Pending.SetResult(api.Result);
        await load;

        await Assert.That(layer.ServerSets).IsEmpty();
        await Assert.That(ctrl.DrawnEnd).IsNull();
    }

    [Test]
    public async Task An_Answer_Asked_For_Before_The_Layer_Went_Off_And_On_Again_Draws_Nothing()
    {
        var (ctrl, layer, api, _) = New();
        var slow = api.Pending = new();
        var first = ctrl.ToggleAsync(true);
        await ctrl.ToggleAsync(false);
        var later = api.Pending = new();
        var second = ctrl.ToggleAsync(true);

        slow.SetResult(api.Result);
        await first;
        await Assert.That(layer.ServerSets).IsEmpty();

        later.SetResult(api.Result);
        await second;
        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
    }

    // --- Only the new end --------------------------------------------------

    private static IEnumerable<double> Latitudes(FakeTracks layer) => layer.ServerSets[^1].fixes.Select(f => f.Lat);

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>A visit that drew the points 1, 2, 3 and 4, a minute apart
    /// and the last one half a minute old.</summary>
    private async Task<(ServerTrackController ctrl, FakeTracks layer, FakeTrackApi api, FakeToastService toasts)> NewShownAsync(TimeSpan behind = default)
    {
        var made = New(behind);
        made.api.Result = [.. Enumerable.Range(1, 4).Select(i => At((4.5 - i) * Minute + behind, i))];
        await made.ctrl.ToggleAsync(true);
        return made;
    }

    [Test]
    [Arguments(0)]
    [Arguments(10)]
    public async Task A_Refresh_Asks_For_The_End_And_Joins_It_Without_A_Double_Or_A_Missing_Point(int serverBehindMinutes)
    {
        var behind = serverBehindMinutes * Minute;
        var (ctrl, layer, api, _) = await NewShownAsync(behind);
        // The server restates the last points: the newest was not over.
        api.Result = [At(1.5 * Minute + behind, 3), At(0.5 * Minute + behind, 4.5), At(-0.5 * Minute + behind, 5)];

        _time.Advance(ServerTrackController.MinRefreshInterval + TimeSpan.FromMilliseconds(100));
        await Assert.That(await ctrl.RefreshIfDueAsync()).IsTrue();

        // Two steps before the last point, in whole seconds.
        await Assert.That(api.Calls[1].span).IsEqualTo(7.5 * Minute + TimeSpan.FromSeconds(1));
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1, 2, 3, 4.5, 5], CollectionOrdering.Matching);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(5);
    }

    // A kept end a step ahead is what a server's clock set back a little
    // leaves; further ahead the time between belongs to both.
    [Test]
    [Arguments(60, 1)]
    [Arguments(61, 1440)]
    public async Task A_Kept_End_Up_To_A_Step_Ahead_Is_Asked_From(int aheadSeconds, int askedMinutes)
    {
        var (first, _, api, _) = New();
        api.Result = [At(2 * Minute, 1), At(TimeSpan.FromSeconds(-aheadSeconds), 2)];
        await first.ToggleAsync(true);
        var (ctrl, _, later, _) = New();

        await ctrl.StartAsync();

        await Assert.That(later.Calls[0].span).IsEqualTo(askedMinutes * Minute);
    }

    [Test]
    public async Task A_Refresh_Drops_What_Left_The_Window()
    {
        var (ctrl, layer, api, _) = New();
        await ctrl.SetDurationAsync("1h");
        api.Result = [At(60 * Minute, 1), At(56 * Minute, 2), At(55 * Minute, 3), At(Minute, 4)];
        await ctrl.ToggleAsync(true);
        api.Result = [At(Minute, 4), At(-4 * Minute, 5)];

        _time.Advance(ServerTrackController.MinRefreshInterval);
        await ctrl.RefreshIfDueAsync();

        await Assert.That(Latitudes(layer)).IsEquivalentTo([3.0, 4, 5], CollectionOrdering.Matching);
    }

    [Test]
    public async Task After_A_Failed_Refresh_The_Next_One_Asks_From_The_Same_Point()
    {
        var (ctrl, layer, api, _) = await NewShownAsync();
        var shown = api.Result;
        api.Result = null;
        _time.Advance(ServerTrackController.MinRefreshInterval);
        await ctrl.RefreshIfDueAsync();
        api.Result = shown;

        _time.Advance(ServerTrackController.MinRefreshInterval);
        await ctrl.RefreshIfDueAsync();

        await Assert.That(api.Calls.Skip(1).Select(c => c.span)).IsEquivalentTo([7.5 * Minute, 12.5 * Minute], CollectionOrdering.Matching);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Whole_Window_Is_Loaded_When_The_End_Does_Not_Reach_Back_To_The_Kept_Points()
    {
        // The server's clock was set forward, or its history lost.
        var (ctrl, layer, api, _) = await NewShownAsync();
        api.Result = [At(-Minute, 8), At(-2 * Minute, 9)];

        await RefreshAsync(ctrl);

        await Assert.That(api.Calls.Count).IsEqualTo(3);
        await Assert.That(api.Calls[2].span).IsEqualTo(TimeSpan.FromDays(1));
        await Assert.That(Latitudes(layer)).IsEquivalentTo([8.0, 9], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Drawn_Track_Stays_When_The_Whole_Window_Then_Fails()
    {
        var (ctrl, layer, api, _) = await NewShownAsync();
        var end = api.Pending = new();
        var refresh = RefreshAsync(ctrl);
        (api.Pending, api.Result) = (null, null);

        end.SetResult([At(Minute, 8), At(TimeSpan.Zero, 9)]);

        await Assert.That(await refresh).IsFalse();
        await Assert.That(api.Calls.Count).IsEqualTo(3);
        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
        await Assert.That(layer.Clears).IsEqualTo(0);
    }

    [Test]
    public async Task The_Next_Visit_Draws_The_Kept_Points_At_Once_And_Asks_For_The_End()
    {
        await NewShownAsync();
        _time.Advance(10 * Minute);
        var (ctrl, layer, api, _) = New();
        var answer = api.Pending = new();

        var visit = ctrl.StartAsync();
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(4);

        answer.SetResult([At(10.5 * Minute, 4), At(Minute, 5)]);
        await visit;
        await Assert.That(api.Calls.Single().span).IsEqualTo(12.5 * Minute);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4, 5], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Visit_Without_An_Answer_Keeps_The_Kept_Points(bool failed)
    {
        await NewShownAsync();
        var (ctrl, layer, api, toasts) = New();
        api.Result = failed ? null : [];

        await ctrl.StartAsync();

        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
        await Assert.That(layer.Clears).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Visit_After_More_Than_The_Window_Starts_Empty()
    {
        await NewShownAsync();
        _time.Advance(TimeSpan.FromDays(1));
        var (ctrl, layer, api, _) = New();
        api.Result = [At(Minute, 7), At(TimeSpan.Zero, 8)];

        await ctrl.StartAsync();

        await Assert.That(api.Calls.Single().span).IsEqualTo(TimeSpan.FromDays(1));
        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([7.0, 8], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Visit_After_All_Kept_Points_Left_The_Window_Reads_It_Whole()
    {
        var (first, _, served, _) = New();
        await first.SetDurationAsync("1h");
        served.Result = [At(Minute, 1), At(TimeSpan.Zero, 2)];
        await first.StartAsync();
        _time.Advance(TimeSpan.FromHours(2));
        var (ctrl, layer, api, _) = New();
        await ctrl.SetDurationAsync("1h");
        api.Result = api.Recent = [At(Minute, 7), At(TimeSpan.Zero, 8)];

        await ctrl.StartAsync();

        await Assert.That(api.Calls.Single().span).IsEqualTo(TimeSpan.FromHours(1));
        await Assert.That(Latitudes(layer)).IsEquivalentTo([7.0, 8], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("http://other.local", "1d", "1m")]
    [Arguments("http://test.local", "3d", "1m")]
    [Arguments("http://test.local", "1d", "30s")]
    public async Task Another_Server_Window_Or_Resolution_Starts_Empty(string server, string duration, string resolution)
    {
        await NewShownAsync();
        _server.BaseUrl = server;
        var (ctrl, layer, api, _) = New();
        await ctrl.SetDurationAsync(duration);
        await ctrl.SetResolutionAsync(resolution);
        api.Result = api.Recent = [At(Minute, 7), At(TimeSpan.Zero, 8)];

        await ctrl.StartAsync();

        await Assert.That(layer.ServerSets.Count).IsEqualTo(1);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([7.0, 8], CollectionOrdering.Matching);
        await Assert.That(api.Calls.Select(c => c.span).Concat(api.RecentCalls.Select(c => c.span)))
            .IsEquivalentTo([TrackChoices.SpanOf(duration, TimeSpan.Zero)]);
    }

    [Test]
    public async Task A_Late_Answer_Of_Another_Server_Is_Not_Kept()
    {
        var (left, _, api, _) = New();
        var answer = api.Pending = new();
        var load = left.ToggleAsync(true);
        _server.BaseUrl = "http://other.local";
        var (ctrl, layer, other, _) = New();
        other.Result = null;
        await ctrl.ToggleAsync(true);

        answer.SetResult(api.Result);
        await load;
        await ctrl.ToggleAsync(true);

        await Assert.That(layer.ServerSets).IsEmpty();
        await Assert.That(other.Calls[1].span).IsEqualTo(TimeSpan.FromDays(1));
    }

    // --- A track that began short ------------------------------------------

    /// <summary>A visit that drew the points 2, 3 and 4 of a server whose
    /// archive had not started yet. It has since, with a point 1 from 23 hours
    /// ago.</summary>
    private async Task<(ServerTrackController ctrl, FakeTracks layer, FakeTrackApi api, FakeToastService toasts)> NewShortAsync()
    {
        var made = New();
        made.api.Result = [.. Enumerable.Range(2, 3).Select(i => At((4.5 - i) * Minute, i))];
        await made.ctrl.StartAsync();
        made.api.Result = [At(TimeSpan.FromHours(23), 1), .. made.api.Result];
        return made;
    }

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    [Test]
    public async Task Switched_Off_And_On_A_Short_Track_Is_Completed_And_Drawn_Meanwhile()
    {
        var (ctrl, layer, api, _) = await NewShortAsync();
        await ctrl.ToggleAsync(false);
        var answer = api.Pending = new();

        var switched = ctrl.ToggleAsync(true);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([2.0, 3, 4], CollectionOrdering.Matching);

        answer.SetResult(api.Result);
        await switched;
        await Assert.That(api.Calls[^1].span).IsEqualTo(Day);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_First_Load_After_A_New_Link_Completes_The_Track_And_The_Next_Asks_For_The_End()
    {
        var (ctrl, layer, api, _) = await NewShortAsync();
        _link.Disconnect();
        _link.Connect();

        await RefreshAsync(ctrl);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
        await RefreshAsync(ctrl);

        await Assert.That(api.Calls.Skip(1).Select(c => c.span == Day)).IsEquivalentTo([true, false], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    public async Task The_Whole_Window_Is_Read_Again_After_A_Day(int seconds, bool whole)
    {
        // A window longer than the day, or nothing would be left of the points.
        var (ctrl, _, api, _) = New();
        await ctrl.SetDurationAsync("7d");
        api.Result = [At(2 * Minute, 2), At(Minute, 3)];
        await ctrl.StartAsync();
        api.Result = [At(TimeSpan.FromDays(5), 1), .. api.Result];

        _time.Advance(Day + TimeSpan.FromSeconds(seconds));
        await ctrl.RefreshIfDueAsync();

        await Assert.That(api.Calls[^1].span == TimeSpan.FromDays(7)).IsEqualTo(whole);
        await Assert.That(ctrl.DrawnEnd!.Latitude).IsEqualTo(3);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Whole_Read_Without_Points_Keeps_The_Track_And_Is_Tried_Again(bool failed)
    {
        var (ctrl, layer, api, toasts) = await NewShortAsync();
        var complete = api.Result;
        api.Result = failed ? null : [];
        await ctrl.ToggleAsync(true);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([2.0, 3, 4], CollectionOrdering.Matching);
        await Assert.That((layer.Clears, toasts.Shown.Count)).IsEqualTo((0, 0));

        api.Result = complete;
        await RefreshAsync(ctrl);

        await Assert.That(api.Calls[^1].span).IsEqualTo(Day);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
    }

    /// <summary>After a restart the server answers from another history again
    /// until its archive has started.</summary>
    [Test]
    public async Task A_Whole_Answer_That_Is_Shorter_Takes_Nothing_From_The_Track()
    {
        var (ctrl, layer, api, _) = await NewShownAsync();
        api.Result = [At(1.5 * Minute, 3), At(0.5 * Minute, 4.5)];

        await ctrl.ToggleAsync(true);

        await Assert.That(api.Calls[^1].span).IsEqualTo(Day);
        await Assert.That(Latitudes(layer)).IsEquivalentTo([1, 2, 3, 4.5], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_Overtaken_Refresh_Does_Not_Undo_The_Whole_Read(bool ofAnEarlierVisit)
    {
        var (ctrl, _, api, _) = await NewShortAsync();
        var complete = api.Result!;
        var slow = api.Pending = new();
        var refresh = RefreshAsync(ctrl);
        api.Pending = null;
        if (ofAnEarlierVisit)
        {
            (ctrl, _, api, _) = New();
            api.Result = complete;
        }
        await ctrl.ToggleAsync(true);

        slow.SetResult(complete[^2..]);
        await refresh;

        var (next, drawn, later, _) = New();
        later.Result = null;
        await next.StartAsync();
        await Assert.That(Latitudes(drawn)).IsEquivalentTo([1.0, 2, 3, 4], CollectionOrdering.Matching);
    }
}
