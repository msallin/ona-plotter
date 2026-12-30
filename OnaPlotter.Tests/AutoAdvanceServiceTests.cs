using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="AutoAdvanceService"/>: edge-triggered advance on
/// perpendicularPassed / arrivalCircleEntered, the 8 s cooldown, the
/// idempotent absolute pointIndex PUT, no move without a known leg to go
/// to, APPROACH banner removal, and the manual Next WP action.
/// </summary>
public class AutoAdvanceServiceTests
{
    private sealed class FakeCourseApi : ICourseApi
    {
        public List<string> Calls { get; } = [];
        public ApiResult Result { get; set; } = ApiResult.Ok;
        public Action? OnSetIndex { get; set; }
        public required NavigationData Data { get; init; }
        /// <summary>Null: the server is where <see cref="Data"/> says.</summary>
        public ApiResult<ActiveRoutePoint?>? Server { get; set; }
        /// <summary>What the server tells of moving routes on by
        /// itself.</summary>
        public ServerAutoAdvance AutoAdvance { get; set; } = ServerAutoAdvance.Absent;
        public int Asked { get; private set; }
        /// <summary>Set to hold the answers back.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public async Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default)
        {
            Asked++;
            var answer = Server ?? ApiResult<ActiveRoutePoint?>.Ok(
                new(Data.ActiveRouteHref ?? "", Data.ActiveRoutePointIndex ?? 0, Data.ActiveRouteReverse ?? false));
            // Waypoint n is where ActiveLeg has it, that of another route
            // elsewhere.
            (double, double)? next = answer.Value is { PointIndex: int index } at
                ? (47.0 + index, at.Href == "/resources/routes/b" ? 9.0 : 8.0) : null;
            if (Gate is { } gate) await gate.Task;
            return answer.Success
                ? ApiResult<ServerCourse>.Ok(new(answer.Value, AutoAdvance, next))
                : ApiResult<ServerCourse>.Fail(answer.Error, answer.StatusCode);
        }

        public Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0, bool reverse = false, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);

        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default)
        {
            Calls.Add($"pointIndex={pointIndex}");
            OnSetIndex?.Invoke();
            return Task.FromResult(Result);
        }
    }

    private sealed class ApproachRule : SingleAlarmRule
    {
        public override AlarmRuleId Id => AlarmRuleId.Approach;
        public string Title => "APPROACH";
        public override int Priority => 250;
        public override bool AutoClear => false;
        public bool Fire { get; set; } = true;
        public string? Key { get; set; }
        public override AlarmInfo? Check(AlarmEvaluationContext ctx) =>
            Fire ? new AlarmInfo(Id, Title, "100 m to WP", AlarmSeverity.Warn, TargetKey: Key
                ?? WaypointApproachAlarmRule.TargetKeyOf(ctx.Data.CourseNextPointLatitude ?? 0, ctx.Data.CourseNextPointLongitude ?? 0)) : null;
    }

    private sealed record Fixture(
        AutoAdvanceService Service, SignalkClient Signalk, FakeCourseApi Course,
        ApproachRule Rule, AlarmManager Alarms, ToastService Toasts, FakeTimeProvider Time, FakeSettings Settings,
        ServerNotificationStore Notifications, CourseQueue Queue)
    {
        public NavigationData Data => Signalk.Data;
    }

    /// <param name="alarmRule">In place of <see cref="ApproachRule"/>.</param>
    /// <param name="alarmsOf">What the service gets in place of the manager.</param>
    private static Fixture NewFixture(Func<ServerNotificationStore, IAlarmRule>? alarmRule = null,
        Func<AlarmManager, IAlarmManager>? alarmsOf = null)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings { AutoAdvanceWaypoints = true };
        var notifications = new ServerNotificationStore(time);
        var signalk = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(time),
            track: new TrackBuffer(TimeProvider.System),
            ais: TestAis.Store(time),
            http: new HttpClient(),
            settings: settings,
            serverNotifs: notifications,
            atons: TestAis.Atons(time),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(time, new FakeBaseUrl()),
            time: time);
        var course = new FakeCourseApi { Data = signalk.Data };
        var rule = new ApproachRule();
        var alarms = AlarmManagerFactory.Create([alarmRule?.Invoke(notifications) ?? rule], time, settings);
        var toasts = new ToastService();
        var queue = new CourseQueue(course, signalk);
        var routes = OnaPlotter.Tests.Services.Resources.ResourceStoreTests.NewStore();
        // One route of its own, and one that was ended early.
        routes.HandleResourceDelta("routes", "b", Route());
        routes.HandleResourceDelta("routes", "early-end", Route(copyOf: "a"));
        var svc = new AutoAdvanceService(signalk, settings, queue, alarmsOf?.Invoke(alarms) ?? alarms, notifications, toasts, routes, time);
        signalk.MarkConnectionOpened();
        signalk.RaiseConnectionChanged();
        _ = svc.OnDataChanged();
        time.Advance(AutoAdvanceService.LiveSettle);
        return new Fixture(svc, signalk, course, rule, alarms, toasts, time, settings, notifications, queue);
    }

    private static System.Text.Json.JsonElement Route(string? copyOf = null)
    {
        var route = System.Text.Json.Nodes.JsonNode.Parse("""
            {"name":"Day sail","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8,47],[8,48],[8,49],[8,50],[8,51],[8,52],[8,53]]}}}
            """)!.AsObject();
        if (copyOf is not null) TemporaryRoute.Set(route, "Day sail", copyOf);
        return System.Text.Json.JsonSerializer.SerializeToElement(route);
    }

    private static void ActiveLeg(NavigationData d, int index = 1, int total = 5)
    {
        d.ApplyCourseNextPointPosition(47.0 + index, 8.0);
        d.Apply("navigation.course.activeRoute.pointIndex", index);
        d.Apply("navigation.course.activeRoute.pointTotal", total);
    }

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(400);

    /// <summary>Runs the detector and moves the clock on a little.</summary>
    private static async Task Tick(Fixture f)
    {
        var t = f.Service.OnDataChanged();
        f.Time.Advance(Step);
        await t;
    }

    [Test]
    public async Task ALateCircleFlagOfTheWaypointBefore_MovesNothing_UntilTheBoatIsAtTheNext()
    {
        var f = await OnLeg3();
        f.Data.Apply("navigation.course.arrivalCircle", 100);
        f.Data.ApplyPosition(49.0, 8.0);
        // Moved on by hand just before the circle of the waypoint left.
        ActiveLeg(f.Data, index: 3, total: 9);
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Calls).IsEmpty();

        // The next waypoint, with a flag that was never reset.
        f.Data.ApplyPosition(50.0, 8.0);
        await Tick(f);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task APerpendicularRightAfterAMoveByHand_CountsOnlyIfItStays(bool stays)
    {
        var f = await OnLeg3();
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 4, false));
        await Flag(f, Perpendicular, true);
        await Assert.That(f.Course.Calls).IsEmpty();
        if (!stays) await Flag(f, Perpendicular, false);

        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls.Contains("pointIndex=5")).IsEqualTo(stays);
    }

    [Test]
    public async Task APerpendicularOfAGoToRightAfterARouteWasStarted_SkipsNoWaypoint()
    {
        var f = NewFixture();
        f.Data.ApplyCourseNextPointPosition(46.0, 8.0);
        await Tick(f);
        f.Data.ApplyString("navigation.course.activeRoute.href", RouteA);
        ActiveLeg(f.Data, index: 0, total: 9);
        await Flag(f, Perpendicular, true);
        await Flag(f, Perpendicular, false);

        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task AMoveByTheHelmThatTheDataDoesNotTellYet_IsNotUndone()
    {
        // An advance before it, so that no connect is what makes it ask.
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        Quiet(f, AutoAdvanceService.Cooldown);

        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 7, false));
        await Flag(f, Arrival, true);
        f.Data.ApplyBool(Arrival, false);
        ActiveLeg(f.Data, index: 7, total: 9);
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(f.Toasts.Active.Any(t => t.Level == ToastLevel.Error)).IsFalse();
    }

    [Test]
    public async Task FlagStayingTrue_IsNotANewEdge()
    {
        var f = NewFixture();
        ActiveLeg(f.Data);
        f.Data.ApplyBool("navigation.course.calcValues.perpendicularPassed", true);
        await Tick(f);
        f.Time.Advance(TimeSpan.FromSeconds(30));
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=2"]);
    }

    [Test]
    [Arguments(4, true)]
    [Arguments(5, false)]
    public async Task ASecondArrivalInsideTheCooldown_WaitsForItsEnd_AndAsksTheServer(int serverIndex, bool moves)
    {
        // Two waypoints close together, or a late flag of the one just left:
        // the server tells which.
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, serverIndex, false));
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);

        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Asked).IsEqualTo(2);
        await Assert.That(f.Course.Calls.Contains("pointIndex=5")).IsEqualTo(moves);
    }

    /// <summary>Time passes and the server sends nothing.</summary>
    private static void Quiet(Fixture f, TimeSpan span)
    {
        for (var t = TimeSpan.Zero; t < span; t += TimeSpan.FromSeconds(1)) f.Time.Advance(TimeSpan.FromSeconds(1));
    }

    private const string Arrival = "navigation.course.calcValues.arrivalCircleEntered";
    private const string Perpendicular = "navigation.course.calcValues.perpendicularPassed";
    private const string RouteA = "/resources/routes/a";
    private const string ServerArrival = "notifications.navigation.arrivalCircleEntered";

    /// <summary>On leg 3 of route a, as is the server.</summary>
    private static async Task<Fixture> OnLeg3(Func<ServerNotificationStore, IAlarmRule>? rule = null,
        Func<AlarmManager, IAlarmManager>? alarmsOf = null)
    {
        var f = NewFixture(rule, alarmsOf);
        f.Data.ApplyString("navigation.course.activeRoute.href", RouteA);
        ActiveLeg(f.Data, index: 3, total: 9);
        await Tick(f);
        return f;
    }

    /// <summary>The data is live again; past the wait that follows a
    /// pause.</summary>
    private static async Task Settled(Fixture f)
    {
        await Tick(f);
        f.Time.Advance(AutoAdvanceService.LiveSettle);
        await Tick(f);
    }

    private static async Task Flag(Fixture f, string path, bool value)
    {
        f.Data.ApplyBool(path, value);
        await Tick(f);
    }

    private static bool Warned(Fixture f) =>
        f.Toasts.Active.Any(t => t.Message.StartsWith("Waypoint reached, but it is not certain which one"));

    [Test]
    public async Task AnArrivalQueuedDuringASleep_WaitsForTheBacklog_AndAdvancesFromTheServersLeg()
    {
        var f = await OnLeg3();
        f.Data.BeginBacklog();
        await Flag(f, Arrival, true);
        f.Data.EndBacklog(linkLives: true);
        await Tick(f);
        await Assert.That(f.Course.Asked).IsEqualTo(0);
        await Settled(f);
        await Tick(f);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task AnArrivalQueuedOnALinkThatDied_WaitsForTheNextLink()
    {
        var f = await OnLeg3();
        f.Data.BeginBacklog();
        await Flag(f, Arrival, true);
        f.Data.EndBacklog(linkLives: false);
        f.Signalk.MarkConnectionClosed();
        f.Signalk.RaiseConnectionChanged();
        await Settled(f);
        await Assert.That(f.Course.Asked).IsEqualTo(0);
        f.Signalk.MarkConnectionOpened();
        f.Signalk.RaiseConnectionChanged();
        await Settled(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(RouteA, 5, false)]
    [Arguments(RouteA, 3, true)]
    [Arguments("/resources/routes/b", 3, false)]
    [Arguments(null, 0, false)]
    public async Task AnArrivalAfterASleep_OnACourseTheServerHasLeft_MovesNothingAndSaysSo(string? href, int index, bool reverse)
    {
        // The flag of now overtakes the course of now.
        var f = await OnLeg3();
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(href is null ? null : new(href, index, reverse));
        f.Data.BeginBacklog();
        await Tick(f);
        f.Data.EndBacklog(linkLives: true);
        await Flag(f, Arrival, true);
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(Warned(f)).IsFalse();
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);
        await Assert.That(Warned(f)).IsTrue();
        // Both flags of one arrival, the held course still the old one.
        await Flag(f, Perpendicular, true);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task AfterAReconnect_AnotherPlotterWasQuicker_TheBannerGoesWithTheCourse()
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 4, false));
        await Flag(f, Arrival, true);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        // The flags can come before the course.
        await Flag(f, Arrival, false);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEmpty();
        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
        await Tick(f);
        await Assert.That(Warned(f)).IsFalse();
    }

    [Test]
    public async Task EachArrivalMovesTheRouteOn_ButNotAfterASleepInWhichTheServerDid()
    {
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Time.Advance(AutoAdvanceService.Cooldown / 2);
        await Tick(f);
        f.Time.Advance(AutoAdvanceService.Cooldown / 2);
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=5"]);

        // A sleep that the page has not heard of yet.
        await Flag(f, Arrival, false);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 7, false));
        f.Time.Advance(TimeSpan.FromMinutes(10));
        await Flag(f, Arrival, true);
        await Settled(f);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task AWaitingArrival_IsNotTakenForOneOfTheNextLeg()
    {
        // Another plotter advanced; the flag's reset comes later.
        var f = await OnLeg3();
        f.Data.BeginBacklog();
        await Flag(f, Arrival, true);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Data.EndBacklog(linkLives: true);
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task AfterASleepWithinTheCooldown_TheArrivalWaitsForItsEnd()
    {
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Data.BeginBacklog();
        await Flag(f, Arrival, true);
        f.Data.EndBacklog(linkLives: true);
        await Settled(f);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(1);
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=5"]);
    }

    [Test]
    public async Task AFlagOfTheLegBefore_ResetSoonAfterTheConnect_IsNoArrival()
    {
        // Another plotter advanced to leg 3 just before the connect.
        var f = await OnLeg3();
        f.Signalk.RaiseConnectionChanged();
        await Flag(f, Arrival, true);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await Flag(f, Arrival, false);
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(0);
    }

    [Test]
    public async Task AWaitingArrival_NeedsNoFurtherDelta()
    {
        var f = await OnLeg3();
        f.Signalk.RaiseConnectionChanged();
        await Flag(f, Arrival, true);
        for (int i = 0; i < 4; i++) f.Time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task ASecondArrivalAfterAMissedAdvance_AdvancesWithoutAWarning()
    {
        // The held course follows the server's to leg 4, and so does the boat.
        var f = await OnLeg3();
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 4, false));
        await Flag(f, Arrival, true);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Flag(f, Perpendicular, true);
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=5"]);
        await Assert.That(Warned(f)).IsFalse();
    }

    [Test]
    public async Task TheWarning_WaitsForWhatAPauseHeldBack()
    {
        var f = await OnLeg3();
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 4, false));
        await Flag(f, Arrival, true);
        f.Data.BeginBacklog();
        f.Time.Advance(TimeSpan.FromHours(1));
        await Tick(f);
        await Assert.That(Warned(f)).IsFalse();
        await Flag(f, Arrival, false);
        f.Data.EndBacklog(linkLives: true);
        await Settled(f);

        await Assert.That(Warned(f)).IsFalse();
    }

    [Test]
    public async Task AnotherPlotterEndedTheRoute_TheBannerGoesWithTheCourse()
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(null);
        await Flag(f, Arrival, true);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        f.Data.ClearCourse();
        await Tick(f);

        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    [Test]
    [Arguments(4, true)]
    [Arguments(3, false)]
    public async Task AFlagStillTrueAfterAReconnect_TellsTheHelm_OnlyOnAnotherLeg(int index, bool warned)
    {
        // The link was down while the flag was reset and set again.
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        f.Signalk.RaiseConnectionChanged();
        ActiveLeg(f.Data, index: index, total: 9);
        await Tick(f);
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(Warned(f)).IsEqualTo(warned);
    }

    [Test]
    public async Task AClockSetBack_DoesNotStopTheAdvance()
    {
        var f = await OnLeg3();
        f.Time.AdjustTime(f.Time.GetUtcNow() + TimeSpan.FromHours(1));
        await Flag(f, Arrival, true);
        await Settled(f);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Time.AdjustTime(f.Time.GetUtcNow() - TimeSpan.FromHours(1));
        await Flag(f, Arrival, true);
        await Settled(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=5"]);
    }

    [Test]
    public async Task AQueuedArrivalResetWithinTheBacklog_IsForgotten()
    {
        var f = await OnLeg3();
        f.Data.BeginBacklog();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        f.Data.EndBacklog(linkLives: true);
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(0);
    }

    /// <summary>An arrival on leg 3; the server's answer to it waits at
    /// the gate.</summary>
    private static async Task<(Fixture F, Task Advance)> Asking(ApiResult<ActiveRoutePoint?>? answer = null,
        Func<AlarmManager, IAlarmManager>? alarmsOf = null)
    {
        var f = await OnLeg3(alarmsOf: alarmsOf);
        f.Course.Server = answer;
        f.Course.Gate = new TaskCompletionSource();
        f.Data.ApplyBool(Arrival, true);
        return (f, f.Service.OnDataChanged());
    }

    private static async Task Answered(Fixture f, Task advance)
    {
        f.Course.Gate!.SetResult();
        f.Course.Gate = null;
        f.Time.Advance(Step);
        await advance;
    }

    [Test]
    public async Task ACircleCrossedWhileTheServerIsAsked_StillCounts()
    {
        var (f, advance) = await Asking();
        await Flag(f, Arrival, false);
        await Answered(f, advance);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(3, true)]
    public async Task AFlagOfAConnectResetWhileTheServerIsAsked_MovesNothing_AndKeepsTheBannerOfAWaypointAhead(int index, bool banner)
    {
        var f = await OnLeg3();
        f.Signalk.RaiseConnectionChanged();
        await Flag(f, Arrival, true);
        f.Course.Gate = new TaskCompletionSource();
        f.Time.Advance(AutoAdvanceService.LiveSettle);
        var advance = f.Service.OnDataChanged();
        await Assert.That(f.Course.Asked).IsEqualTo(1);
        f.Alarms.Evaluate(f.Data, []);
        ActiveLeg(f.Data, index: index, total: 9);
        await Flag(f, Arrival, false);
        await Answered(f, advance);
        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);

        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Alarms.ActiveAlarm is not null).IsEqualTo(banner);
    }

    private sealed class UnclearableAlarms(AlarmManager inner) : ForwardingAlarmManager(inner)
    {
        public override void Clear(AlarmInfo alarm) => throw new InvalidOperationException("boom");
    }

    [Test]
    public async Task AFailureWhileTheDataIsLookedAt_IsToasted()
    {
        var (f, _) = await Asking(alarmsOf: m => new UnclearableAlarms(m));
        f.Alarms.Evaluate(f.Data, []);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Data.ApplyBool(Arrival, false);
        f.Signalk.RaiseConnectionChanged();
        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);

        await Assert.That(f.Toasts.Active.Any(t => t.Message.StartsWith("Auto-advance failed"))).IsTrue();
    }

    [Test]
    public async Task SwitchedOffWhileTheServerIsAsked_MovesNothing()
    {
        var (f, advance) = await Asking();
        f.Settings.AutoAdvanceWaypoints = false;
        await Answered(f, advance);
        await Assert.That(f.Course.Calls).IsEmpty();

        // On again before the data was looked at.
        f.Settings.AutoAdvanceWaypoints = true;
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    /// <summary>The server had not told on connect; the answer to the course
    /// question does.</summary>
    [Test]
    [Arguments("either")]
    [Arguments("off")]
    [Arguments("a mode of a later server")]
    public async Task AServerThatHasTheSetting_IsLeftToMoveTheRouteOn(string setting)
    {
        var f = await OnLeg3();
        await Assert.That(f.Data.ServerAutoAdvance).IsNull();
        f.Course.AutoAdvance = ServerAutoAdvance.Parse(setting);
        await Flag(f, Arrival, true);
        await Assert.That(f.Data.ServerAutoAdvance?.Raw).IsEqualTo(setting);

        // Known now, it is not asked again: neither while the flag stays nor
        // at the next arrival.
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);
        await Flag(f, Arrival, false);
        await Flag(f, Perpendicular, true);
        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active).IsEmpty();
    }

    /// <summary>The server is updated, or replaced by an older one, while the
    /// app runs.</summary>
    [Test]
    public async Task AServerThatNoLongerHasTheSetting_LeavesTheRouteToThisPlotterAgain()
    {
        var f = await OnLeg3();
        f.Data.ApplyString("navigation.course.autoAdvance", "either");
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Asked).IsEqualTo(0);

        f.Data.SeedServerAutoAdvance(ServerAutoAdvance.Absent, f.Data.ServerAutoAdvanceRevision);
        await Tick(f);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task AServerThatStartsToMoveRoutesOnWhileItIsAsked_IsLeftToIt()
    {
        var (f, advance) = await Asking();
        f.Data.ApplyString("navigation.course.autoAdvance", "either");
        // The answer is older: it still says that there is no such setting.
        f.Course.Gate!.SetResult();
        await advance;

        await Assert.That(f.Data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task TheSecondFlagWhileTheServerIsAsked_DelaysNoWarning()
    {
        var (f, advance) = await Asking(ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 4, false)));
        await Flag(f, Perpendicular, true);
        await Answered(f, advance);
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(Warned(f)).IsTrue();
    }

    [Test]
    public async Task ALegChangedWhileTheServerIsAsked_IsNotOverridden()
    {
        // The helm jumped ahead after the server had answered.
        var (f, advance) = await Asking();
        ActiveLeg(f.Data, index: 7, total: 9);
        await Tick(f);
        await Answered(f, advance);

        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task TheSecondFlagAfterASlowAnswer_IsNoSecondArrival()
    {
        var (f, advance) = await Asking();
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Flag(f, Perpendicular, true);
        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Answered(f, advance);
        await Tick(f);
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Data.ApplyBool(Perpendicular, false);
        await Tick(f);
        await Flag(f, Perpendicular, true);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ASleepWhileTheServerIsAsked_AsksAgainAfterwards(bool answered)
    {
        var (f, advance) = await Asking(answered ? null : ApiResult<ActiveRoutePoint?>.Fail("timeout"));
        f.Course.Server = null;
        f.Data.BeginBacklog();
        await Tick(f);
        f.Data.EndBacklog(linkLives: true);
        await Tick(f);
        await Answered(f, advance);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active).IsEmpty();
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(2);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task AnAnswerHandedOverFirstAfterASleep_IsNotTrusted()
    {
        // The server has moved to leg 7 since it answered.
        var (f, advance) = await Asking();
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 7, false));
        f.Time.Advance(TimeSpan.FromHours(1));
        await Answered(f, advance);
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(2);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task ANewLinkWhileTheServerIsAsked_AsksAgain()
    {
        var (f, advance) = await Asking();
        f.Signalk.RaiseConnectionChanged();
        await Answered(f, advance);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Settled(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task ANewerArrivalDuringAnInterruptedQuestion_IsTheOneAskedAbout()
    {
        var (f, advance) = await Asking();
        f.Data.BeginBacklog();
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Flag(f, Arrival, true);
        f.Data.EndBacklog(linkLives: true);
        await Answered(f, advance);
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=5"]);
    }

    [Test]
    public async Task ACourseTheServerDoesNotTell_MovesNothing_ToastsOnce_AndIsAskedForAgain()
    {
        var f = await OnLeg3();
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Fail("timeout");
        await Flag(f, Arrival, true);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Asked).IsEqualTo(2);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Auto-advance failed: timeout"]);
        f.Course.Server = null;
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FlagsThatStayTrueOnTheLegAdvancedTo_AreToldToTheHelm(bool reset)
    {
        // The next waypoint's circle may be entered before the flags were
        // reset, which the server then never does.
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        ActiveLeg(f.Data, index: 4, total: 9);
        Quiet(f, AutoAdvanceService.LiveSettle);
        if (reset) await Flag(f, Arrival, false);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(Warned(f)).IsEqualTo(!reset);
    }

    private const string EarlyEnd = "/resources/routes/early-end";

    /// <summary>The route is replaced by one that ends earlier, on the way to
    /// the same waypoint; the stream tells the route first.</summary>
    private static async Task EndEarly(Fixture f, int index, int total)
    {
        f.Data.ApplyString("navigation.course.activeRoute.href", EarlyEnd);
        await Tick(f);
        ActiveLeg(f.Data, index, total);
        await Tick(f);
    }

    [Test]
    public async Task AnArrivalAlreadyTold_IsNotToldAgain_WhenTheRouteIsEndedEarly()
    {
        // The flags stay true on the leg advanced to, and the helm was told.
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        ActiveLeg(f.Data, index: 4, total: 9);
        Quiet(f, AutoAdvanceService.LiveSettle);
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(Warned(f)).IsTrue();
        f.Toasts.Active.ToList().ForEach(t => f.Toasts.Dismiss(t.Id));

        await EndEarly(f, index: 4, total: 7);
        Quiet(f, AutoAdvanceService.Cooldown);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Toasts.Active).IsEmpty();
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    /// <summary>The boat reaches the next waypoint just after an advance: the
    /// arrival waits for the cooldown, and the route is ended early
    /// meanwhile.</summary>
    [Test]
    [Arguments(7, "pointIndex=5", "Next waypoint (arrival circle)")]
    [Arguments(5, null, "Arrived at final waypoint")]
    public async Task AWaitingArrival_CountsForTheRouteThatEndsEarly(int total, string? move, string told)
    {
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        await Flag(f, Arrival, true);
        await EndEarly(f, index: 4, total);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        f.Toasts.Active.ToList().ForEach(t => f.Toasts.Dismiss(t.Id));

        Quiet(f, AutoAdvanceService.Cooldown);
        await Flag(f, Arrival, false);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(move is null ? ["pointIndex=4"] : new[] { "pointIndex=4", move });
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo([told]);
    }

    /// <summary>The answer is of the route that ends early, before or after the
    /// data tells of it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnArrivalWhileTheRouteIsEndedEarly_IsActedOnThere(bool dataFirst)
    {
        var (f, advance) = await Asking(ApiResult<ActiveRoutePoint?>.Ok(new(EarlyEnd, 3, false)));
        if (dataFirst) await EndEarly(f, index: 3, total: 7);
        await Answered(f, advance);
        if (!dataFirst) await EndEarly(f, index: 3, total: 7);
        await Assert.That(f.Course.Calls).IsEmpty();

        Quiet(f, AutoAdvanceService.Cooldown);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(Warned(f)).IsFalse();
    }

    [Test]
    public async Task AFlagOfTheRouteBefore_IsNoArrivalOnARouteToAnotherWaypoint()
    {
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        await Flag(f, Arrival, true);
        await EndEarly(f, index: 2, total: 7);
        await Flag(f, Arrival, false);

        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    /// <summary>A route of its own to the same place is another leg: the arrival
    /// was not at its end.</summary>
    [Test]
    [Arguments("/resources/routes/b", 3)]
    [Arguments(EarlyEnd, 4)]
    public async Task ABannerAndAnArrival_AreNotOfAnotherLegToTheSamePlace(string href, int index)
    {
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        ActiveLeg(f.Data, index: 3, total: 9);
        await Flag(f, Arrival, true);
        var banner = ServerBanner(f);
        await Assert.That(f.Service.CanMoveOn(banner)).IsTrue();

        f.Data.ApplyString("navigation.course.activeRoute.href", href);
        f.Data.Apply("navigation.course.activeRoute.pointIndex", index);
        f.Data.Apply("navigation.course.activeRoute.pointTotal", 9);
        f.Data.ApplyCourseNextPointPosition(50.0, 8.0);
        await Tick(f);
        await Assert.That(f.Service.CanMoveOn(banner)).IsFalse();
        await Flag(f, Arrival, false);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    /// <summary>The copy's route is told while the server is asked, its next point
    /// after the answer, which is still of the route before.</summary>
    [Test]
    public async Task AnArrivalAskedAbout_WhileTheShortenedRouteIsToldInHalves_IsNotLost()
    {
        var (f, advance) = await Asking(ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 3, false)));
        f.Data.ApplyString("navigation.course.activeRoute.href", EarlyEnd);
        f.Data.Apply("navigation.course.activeRoute.pointIndex", 3);
        f.Data.Apply("navigation.course.activeRoute.pointTotal", 7);
        await Tick(f);
        await Answered(f, advance);
        f.Data.ApplyCourseNextPointPosition(50.0, 8.0);
        f.Course.Server = null;

        Quiet(f, AutoAdvanceService.Cooldown);
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(Warned(f)).IsFalse();
    }

    /// <summary>The client's own banner goes by the point held, which is the one
    /// of the route before for a moment.</summary>
    [Test]
    public async Task NextWaypointByHand_DoesNotSkipTheWaypointOfAnotherRoute()
    {
        var f = await OnLeg3();
        f.Settings.AutoAdvanceWaypoints = false;
        f.Alarms.Evaluate(f.Data, []);
        f.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/b");
        f.Data.Apply("navigation.course.activeRoute.pointIndex", 3);
        f.Data.Apply("navigation.course.activeRoute.pointTotal", 9);

        await f.Service.NextWaypointAsync(f.Alarms.ActiveAlarm!);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    /// <summary>Another plotter puts a waypoint in before the one the boat is at:
    /// it has that one's number now.</summary>
    [Test]
    public async Task AnArrivalOnARouteThatWasChanged_SkipsNoWaypoint()
    {
        var f = await OnLeg3();
        f.Data.ApplyCourseNextPointPosition(50.5, 8.0);
        await Tick(f);

        await Flag(f, Arrival, true);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task TheServersBanner_MovesOnTheRouteThatEndsEarly()
    {
        var f = await OnLeg3();
        f.Settings.AutoAdvanceWaypoints = false;
        var banner = ServerBanner(f);

        await EndEarly(f, index: 3, total: 7);

        await Assert.That(f.Service.CanMoveOn(banner)).IsTrue();
    }

    /// <summary>The helm skips to another waypoint at the moment the boat arrives:
    /// what the helm asked for stays, whichever was first.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnArrivalAndATapOfTheHelm_DoNotCross(bool helmFirst)
    {
        var f = await OnLeg3();
        var answered = new TaskCompletionSource();
        Task<bool> Tap() => f.Queue.RunAsync(async _ =>
        {
            await answered.Task;
            f.Course.Calls.Add("helm: pointIndex=7");
            ActiveLeg(f.Data, index: 7, total: 9);
            return true;
        });
        Task advance, tap;
        if (helmFirst)
        {
            tap = Tap();
            f.Data.ApplyBool(Arrival, true);
            advance = f.Service.OnDataChanged();
        }
        else
        {
            var gate = f.Course.Gate = new TaskCompletionSource();
            f.Data.ApplyBool(Arrival, true);
            advance = f.Service.OnDataChanged();
            tap = Tap();
            gate.SetResult();
            f.Course.Gate = null;
        }
        answered.SetResult();
        await tap;
        await advance;
        await Flag(f, Arrival, false);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["helm: pointIndex=7"]);
    }

    /// <summary>What the helm asked for left the course alone: the arrival is
    /// acted on afterwards.</summary>
    [Test]
    public async Task AnArrivalDuringARequestOfTheHelm_IsActedOnOnceItIsDone()
    {
        var f = await OnLeg3();
        var answered = new TaskCompletionSource();
        var tap = f.Queue.RunAsync(async _ => { await answered.Task; return true; });
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Asked).IsEqualTo(0);
        answered.SetResult();
        await tap;

        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task LoadedAtTheFinalWaypoint_ReportsTheArrival_AndMovesNothing()
    {
        var f = NewFixture();
        ActiveLeg(f.Data, index: 4, total: 5);
        f.Data.ApplyBool(Perpendicular, true);
        await Flag(f, Arrival, true);
        await Settled(f);

        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Arrived at final waypoint"]);
    }

    [Test]
    public async Task TheFinalWaypoint_IsReportedAlsoWhenTheServerDoesNotAnswer()
    {
        var f = NewFixture();
        ActiveLeg(f.Data, index: 4, total: 5);
        await Tick(f);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Fail("offline");
        await Flag(f, Arrival, true);

        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Arrived at final waypoint"]);
    }

    [Test]
    public async Task TheFinalWaypoint_IsNotReportedOnceTheServerHasLeftIt()
    {
        // The helm went back to an earlier waypoint and the data does not
        // tell yet.
        var f = NewFixture();
        ActiveLeg(f.Data, index: 4, total: 5);
        await Tick(f);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, 2, false));
        await Flag(f, Arrival, true);

        await Assert.That(f.Toasts.Active).IsEmpty();
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task LastLeg_ReportsTheArrival_AndMovesNothing()
    {
        var f = NewFixture();
        ActiveLeg(f.Data, index: 3, total: 5);
        await Flag(f, Perpendicular, true);
        await Flag(f, Perpendicular, false);
        ActiveLeg(f.Data, index: 4, total: 5);
        f.Time.Advance(AutoAdvanceService.Cooldown);
        await Flag(f, Perpendicular, true);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(f.Toasts.Active.Count(t => t.Message == "Arrived at final waypoint")).IsEqualTo(1);
    }

    [Test]
    public async Task AnIndexThatComesSoonAfterTheConnect_CountsForTheArrival()
    {
        var f = NewFixture();
        f.Signalk.RaiseConnectionChanged();
        f.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        await Flag(f, Perpendicular, true);
        ActiveLeg(f.Data, index: 1, total: 5);
        await Settled(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=2"]);
        await Assert.That(f.Toasts.Active.Any(t => t.Message.Contains("does not tell"))).IsFalse();
    }

    [Test]
    public async Task AnIndexThatComesLate_GivesTheOldFlagTimeToBeReset()
    {
        // Another plotter activates a route; the flag is of the course before.
        var f = NewFixture();
        f.Signalk.RaiseConnectionChanged();
        f.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        await Flag(f, Arrival, true);
        f.Time.Advance(AutoAdvanceService.LiveSettle - TimeSpan.FromSeconds(0.6));
        ActiveLeg(f.Data, index: 0, total: 5);
        await Tick(f);
        await Tick(f);
        await Flag(f, Arrival, false);
        await Settled(f);

        await Assert.That(f.Course.Asked).IsEqualTo(0);
        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    [Arguments(RouteA, true)]
    [Arguments(null, false)]
    public async Task UnknownPointIndex_TellsTheHelmOfARoute_AndIsNothingToAGoTo(string? href, bool told)
    {
        var f = NewFixture();
        if (href is not null) f.Data.ApplyString("navigation.course.activeRoute.href", href);
        f.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        await Flag(f, Perpendicular, true);

        await Assert.That(f.Course.Asked).IsEqualTo(0);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active.Count).IsEqualTo(told ? 1 : 0);
    }

    [Test]
    public async Task Disabled_OrNoCourse_DoesNothing()
    {
        var f = NewFixture();
        f.Settings.AutoAdvanceWaypoints = false;
        ActiveLeg(f.Data);
        f.Data.ApplyBool("navigation.course.calcValues.perpendicularPassed", true);
        await Tick(f);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(0);

        // Re-enabling with the flag already true counts as an edge: the
        // detector reset while disabled.
        f.Settings.AutoAdvanceWaypoints = true;
        await Tick(f);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(1);
    }

    /// <summary>The alarms as the app has them, evaluated once a second; the
    /// server moves the course as soon as it is asked to.</summary>
    private static async Task<Fixture> OnLeg3WithTheRealRule(bool autoAdvance = true)
    {
        var f = await OnLeg3(notifications => new WaypointApproachAlarmRule(notifications));
        f.Settings.AutoAdvanceWaypoints = autoAdvance;
        f.Course.OnSetIndex = () =>
        {
            ActiveLeg(f.Data, index: 4, total: 9);
            f.Data.ApplyBool(Arrival, false);
        };
        f.Alarms.Evaluate(f.Data, []);
        return f;
    }

    private static void Evaluate(Fixture f, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            f.Time.Advance(TimeSpan.FromMilliseconds(AlarmManager.EvaluationIntervalMs));
            f.Alarms.Evaluate(f.Data, []);
        }
    }

    [Test]
    public async Task AnArrivalAutoAdvanceMovesOnFrom_IsStillAnnounced_AndItsBannerGoesByItself()
    {
        var f = await OnLeg3WithTheRealRule();
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);

        Evaluate(f, 1);
        await Assert.That(f.Alarms.AllActiveAlarms.Select(a => a.TargetKey!))
            .IsEquivalentTo([WaypointApproachAlarmRule.TargetKeyOf(50.0, 8.0)]);
        // "Next WP" would skip the waypoint ahead.
        await Assert.That(f.Service.CanMoveOn(f.Alarms.ActiveAlarm!)).IsFalse();
        Evaluate(f, 7);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        // No further delta is needed.
        f.Time.Advance(TimeSpan.FromSeconds(3));
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
        Evaluate(f, 5);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    /// <summary>The step comes in two halves, which the page may look between.
    /// The banner goes by itself in either order, and never offers a
    /// move.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AWaypointTheServerMovesOnFrom_IsAnnounced_AndItsBannerGoesByItself(bool pointFirst)
    {
        var f = await OnLeg3WithTheRealRule();
        f.Data.ApplyString("navigation.course.autoAdvance", "either");
        f.Data.Apply("navigation.course.calcValues.distance", 20);
        await Tick(f);

        if (pointFirst) f.Data.ApplyCourseNextPointPosition(51.0, 8.0);
        else f.Data.Apply("navigation.course.activeRoute.pointIndex", 4);
        await Tick(f);
        Evaluate(f, 1);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
        if (pointFirst) f.Data.Apply("navigation.course.activeRoute.pointIndex", 4);
        else f.Data.ApplyCourseNextPointPosition(51.0, 8.0);
        await Tick(f);
        Evaluate(f, 1);

        await Assert.That(f.Alarms.AllActiveAlarms.Select(a => a.TargetKey!))
            .IsEquivalentTo([WaypointApproachAlarmRule.TargetKeyOf(50.0, 8.0)]);
        await Assert.That(f.Service.CanMoveOn(f.Alarms.ActiveAlarm!)).IsFalse();
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active).IsEmpty();
        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    /// <summary>The server has the setting, and it is off: the helm moves on by
    /// hand, whatever this plotter's own switch says.</summary>
    [Test]
    public async Task WithTheServersSettingOff_TheHelmMovesOnFromTheBanner()
    {
        var f = await OnLeg3WithTheRealRule();
        f.Data.ApplyString("navigation.course.autoAdvance", "off");
        await Flag(f, Arrival, true);
        Evaluate(f, 1);
        await Assert.That(f.Course.Calls).IsEmpty();
        var banner = f.Alarms.ActiveAlarm!;
        await Assert.That(f.Service.CanMoveOn(banner)).IsTrue();

        await f.Service.NextWaypointAsync(banner);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task ABannerHeldOverAReconnect_StillGoes_AndTheNextWaypointsStays()
    {
        var f = await OnLeg3WithTheRealRule();
        await Flag(f, Arrival, true);
        Evaluate(f, 8);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        // The course is gone for a moment just when the hold is over.
        f.Signalk.RaiseConnectionChanged();
        f.Data.ClearCourse();
        await Tick(f);
        f.Time.Advance(TimeSpan.FromSeconds(2.5));
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Data.ApplyBool(Arrival, true);
        f.Alarms.Evaluate(f.Data, []);
        await Tick(f);
        f.Time.Advance(TimeSpan.FromSeconds(4));

        await Assert.That(f.Alarms.AllActiveAlarms.Select(a => a.TargetKey!))
            .IsEquivalentTo([WaypointApproachAlarmRule.TargetKeyOf(51.0, 8.0)]);
    }

    [Test]
    public async Task NextWaypointByHand_TakesTheBannerAwayAtOnce()
    {
        var f = await OnLeg3WithTheRealRule(autoAdvance: false);
        await Flag(f, Arrival, true);
        Evaluate(f, 1);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();

        await f.Service.NextWaypointAsync(f.Alarms.ActiveAlarm!);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
        Evaluate(f, 5);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task TheBannerOfAWaypointTheCourseStaysAt_StaysUntilDismissed()
    {
        var f = await OnLeg3WithTheRealRule(autoAdvance: false);
        await Flag(f, Arrival, true);
        Evaluate(f, 60);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();

        await f.Alarms.DismissAsync(f.Alarms.ActiveAlarm!);
        Evaluate(f, 600);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task ACourseEndedRightAfterTheArrival_TakesTheBannerAway()
    {
        var f = await OnLeg3WithTheRealRule(autoAdvance: false);
        await Flag(f, Arrival, true);
        Evaluate(f, 1);
        f.Data.ClearCourse();
        await Tick(f);

        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    [Test]
    [Arguments(null)]
    [Arguments(ServerArrival)]
    public async Task ACourseChange_KeepsTheBannerOfTheNewWaypoint_AndTheServersOwn(string? key)
    {
        // The alarms may be evaluated before the banners are looked at.
        var f = await OnLeg3();
        f.Rule.Key = key;
        ActiveLeg(f.Data, index: 4, total: 9);
        f.Alarms.Evaluate(f.Data, []);
        await Tick(f);

        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
    }

    [Test]
    public async Task AutoAdvanceOff_ACourseChangeStillTakesThePassedWaypointsBannerAway()
    {
        var f = await OnLeg3();
        f.Settings.AutoAdvanceWaypoints = false;
        f.Alarms.Evaluate(f.Data, []);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);

        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AfterAReconnect_AClearedCourse_TakesTheBannerOnlyIfItStaysCleared(bool resent)
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Signalk.RaiseConnectionChanged();
        f.Data.ClearCourse();
        await Tick(f);
        if (resent) ActiveLeg(f.Data, index: 3, total: 9);
        await Tick(f);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        // Nothing more comes from the server.
        for (int i = 0; i < 4; i++) f.Time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(f.Alarms.ActiveAlarm is not null).IsEqualTo(resent);
    }

    [Test]
    public async Task AWaypointThatOnlyJitters_KeepsItsBanner()
    {
        // The two round to different banner keys.
        var f = await OnLeg3();
        f.Data.ApplyCourseNextPointPosition(47.0000049, 8.0);
        await Tick(f);
        f.Alarms.Evaluate(f.Data, []);
        f.Data.ApplyCourseNextPointPosition(47.0000051, 8.0);
        await Tick(f);

        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
    }

    [Test]
    public async Task ANewWaypointHeldBeforeTheAdvanceIsAnswered_KeepsItsBanner()
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Course.OnSetIndex = () =>
        {
            ActiveLeg(f.Data, index: 4, total: 9);
            f.Time.Advance(TimeSpan.FromMilliseconds(AlarmManager.EvaluationIntervalMs));
            f.Alarms.Evaluate(f.Data, []);
        };
        await Flag(f, Arrival, true);

        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(f.Alarms.AllActiveAlarms.Select(a => a.TargetKey!))
            .IsEquivalentTo([WaypointApproachAlarmRule.TargetKeyOf(51.0, 8.0)]);
    }

    [Test]
    public async Task FailedAdvance_KeepsBanner_ToastsOnce_AndIsTriedAgain()
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Course.Result = ApiResult.Fail("409");
        await Flag(f, Arrival, true);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=4"]);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Auto-advance failed: 409"]);
        f.Course.Result = ApiResult.Ok;
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(3);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();

        // Done: the flag that is still true starts nothing more.
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(3);
    }

    [Test]
    public async Task AFailedAdvance_IsNotTriedAgain_OnceTheFlagIsReset()
    {
        var f = await OnLeg3();
        f.Course.Result = ApiResult.Fail("409");
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ACourseMovedBackToAPassedWaypoint_BringsItsBannerBack()
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();

        ActiveLeg(f.Data, index: 3, total: 9);
        await Tick(f);
        f.Time.Advance(TimeSpan.FromMilliseconds(AlarmManager.EvaluationIntervalMs));
        f.Alarms.Evaluate(f.Data, []);

        await Assert.That(f.Alarms.ActiveAlarm?.TargetKey).IsEqualTo(WaypointApproachAlarmRule.TargetKeyOf(50.0, 8.0));
    }

    [Test]
    [Arguments(3, true)]
    [Arguments(5, false)]
    public async Task ManualNextWaypoint_MovesOneLeg_OnlyFromTheLegTheHelmSaw(int serverIndex, bool moves)
    {
        // Resumed: the course held may be of before the sleep.
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, serverIndex, false));

        await f.Service.NextWaypointAsync(f.Alarms.ActiveAlarm!);

        await Assert.That(f.Course.Calls).IsEquivalentTo(moves ? ["pointIndex=4"] : Array.Empty<string>());
        await Assert.That(f.Alarms.ActiveAlarm is null).IsEqualTo(moves);
        await Assert.That(f.Toasts.Active.Any(t => t.Message.StartsWith("Next waypoint failed"))).IsEqualTo(!moves);
    }

    [Test]
    [Arguments(RouteA, 3, null, true)]
    [Arguments(RouteA, 3, ServerArrival, true)]
    [Arguments(RouteA, 3, "another waypoint", false)]
    [Arguments(RouteA, 8, null, false)]
    [Arguments(RouteA, null, null, false)]
    [Arguments(null, null, null, false)]
    public async Task ManualNextWaypoint_IsOfferedOnlyWhereTheRouteGoesOn(string? href, int? index, string? key, bool offered)
    {
        var f = NewFixture();
        f.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        if (href is not null) f.Data.ApplyString("navigation.course.activeRoute.href", href);
        if (index is int i) ActiveLeg(f.Data, i, total: 9);
        f.Rule.Key = key;
        if (key == ServerArrival) f.Notifications.Apply(key, "alert", "arrived");
        f.Alarms.Evaluate(f.Data, []);
        var approach = f.Alarms.ActiveAlarm!;

        await Assert.That(f.Service.CanMoveOn(approach)).IsEqualTo(offered);
        await f.Service.NextWaypointAsync(approach);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(offered ? 1 : 0);
    }

    /// <summary>The banner of the server's arrival notification.</summary>
    private static AlarmInfo ServerBanner(Fixture f)
    {
        f.Rule.Key = ServerArrival;
        f.Notifications.Apply(ServerArrival, "alert", "arrived");
        f.Alarms.Evaluate(f.Data, []);
        return f.Alarms.ActiveAlarm!;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ManualNextWaypoint_OnAServerBanner_CountsOnlyForTheLegItWasRaisedOn(bool autoAdvance)
    {
        var f = await OnLeg3();
        f.Settings.AutoAdvanceWaypoints = autoAdvance;
        var banner = ServerBanner(f);
        await Assert.That(f.Service.CanMoveOn(banner)).IsTrue();
        int changes = 0;
        f.Service.OnOffersChanged += () => changes++;

        // Another plotter moved the route on. The server resets its
        // notification only with the next position; until then somebody may
        // silence it.
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        f.Notifications.Apply(ServerArrival, "alert", "arrived", status: new NotificationStatus(true, false, true, true));
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(f.Service.CanMoveOn(banner)).IsFalse();
        await f.Service.NextWaypointAsync(banner);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active.Any(t => t.Message.StartsWith("Next waypoint failed"))).IsTrue();

        // The boat arrives at the next one as well.
        f.Notifications.Clear(ServerArrival);
        f.Notifications.Apply(ServerArrival, "alert", "arrived");
        await Assert.That(changes).IsEqualTo(2);
        await Assert.That(f.Service.CanMoveOn(banner)).IsTrue();
        await f.Service.NextWaypointAsync(banner);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=5"]);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task ACourseThatComesAfterTheServerBanner_IsItsLeg_OnlySoonAfterAConnect(bool late, bool offered)
    {
        // The page loads at a waypoint and the course comes over REST; or a
        // route is started while the banner of a go-to stands.
        var f = NewFixture();
        f.Signalk.RaiseConnectionChanged();
        if (late) Quiet(f, AutoAdvanceService.LiveSettle);
        var banner = ServerBanner(f);
        f.Data.ApplyString("navigation.course.activeRoute.href", RouteA);
        ActiveLeg(f.Data, index: 3, total: 9);
        await Tick(f);

        await Assert.That(f.Service.CanMoveOn(banner)).IsEqualTo(offered);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AServerBannerReplayedOnANewLink_CountsForTheLegHeldThen(bool courseFirst)
    {
        var f = await OnLeg3();
        var banner = ServerBanner(f);
        f.Notifications.Reset();
        f.Signalk.RaiseConnectionChanged();
        await Assert.That(f.Service.CanMoveOn(banner)).IsFalse();

        // After the notification the course may be a move of another plotter.
        if (!courseFirst) f.Notifications.Apply(ServerArrival, "alert", "arrived");
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        if (courseFirst) f.Notifications.Apply(ServerArrival, "alert", "arrived");

        await Assert.That(f.Service.CanMoveOn(banner)).IsEqualTo(courseFirst);
    }
}
