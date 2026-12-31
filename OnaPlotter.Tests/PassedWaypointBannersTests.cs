using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using static OnaPlotter.Tests.AutoAdvanceFixture;

namespace OnaPlotter.Tests;

/// <summary>Pins <see cref="PassedWaypointBanners"/>: which APPROACH banner goes
/// once the course has moved on, when, and which one stays.</summary>
public class PassedWaypointBannersTests
{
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
    public async Task AnArrivalAutoAdvanceMovesOnFrom_IsStillAnnounced_AndItsBannerGoesByItself()
    {
        var f = await OnLeg3WithTheRealRule();
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);

        Evaluate(f, 1);
        await Assert.That(f.Alarms.AllActiveAlarms.Select(a => a.TargetKey!))
            .IsEquivalentTo([WaypointApproachAlarmRule.TargetKeyOf(50.0, 8.0)]);
        // "Next WP" would skip the waypoint ahead.
        await Assert.That(f.Offers.CanMoveOn(f.Alarms.ActiveAlarm!)).IsFalse();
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
        await Assert.That(f.Offers.CanMoveOn(f.Alarms.ActiveAlarm!)).IsFalse();
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active).IsEmpty();
        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task ABannerHeldOverAReconnect_StillGoes_AndTheNextWaypointsStays()
    {
        var f = await OnLeg3WithTheRealRule();
        await Flag(f, Arrival, true);
        Evaluate(f, 1);
        // The boat is at the next waypoint as well.
        f.Settings.AutoAdvanceWaypoints = false;
        f.Data.ApplyBool(Arrival, true);
        Evaluate(f, 7);
        await Assert.That(f.Alarms.AllActiveAlarms.Count()).IsEqualTo(2);
        // The course is gone for a moment just when the hold is over.
        f.Signalk.RaiseConnectionChanged();
        f.Data.ClearCourse();
        await Tick(f);
        f.Time.Advance(TimeSpan.FromSeconds(2.5));
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        f.Time.Advance(TimeSpan.FromSeconds(4));

        await Assert.That(f.Alarms.AllActiveAlarms.Select(a => a.TargetKey!))
            .IsEquivalentTo([WaypointApproachAlarmRule.TargetKeyOf(51.0, 8.0)]);
    }

    [Test]
    public async Task ABannerThatCannotBeTakenAwayAfterTheHold_IsToasted()
    {
        var f = await OnLeg3(notifications => new WaypointApproachAlarmRule(notifications), m => new UnclearableAlarms(m));
        f.Data.ApplyString("navigation.course.autoAdvance", "either");
        f.Data.Apply("navigation.course.calcValues.distance", 20);
        await Tick(f);
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        Evaluate(f, 1);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
        await Assert.That(f.Toasts.Active).IsEmpty();

        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);

        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("Auto-advance failed");
    }

    [Test]
    public async Task NextWaypointByHand_TakesTheBannerAwayAtOnce()
    {
        var f = await OnLeg3WithTheRealRule(autoAdvance: false);
        await Flag(f, Arrival, true);
        Evaluate(f, 1);
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();

        await f.Offers.NextWaypointAsync(f.Alarms.ActiveAlarm!);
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

    private sealed class DepthRule : SingleAlarmRule
    {
        public override AlarmRuleId Id => AlarmRuleId.Shallow;
        public override int Priority => 1;
        public override bool AutoClear => false;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx) =>
            new(Id, "SHALLOW", "1 m", AlarmSeverity.Warn, TargetKey: "depth");
    }

    [Test]
    public async Task OnlyApproachBannersGoWithAPassedWaypoint()
    {
        var f = await OnLeg3();
        var alarms = AlarmManagerFactory.Create([new ApproachRule(), new DepthRule()], f.Time, f.Settings);
        using var banners = new PassedWaypointBanners(f.Signalk, alarms, f.Time);
        alarms.Evaluate(f.Data, []);

        await banners.ClearAfterMoveAsync(passed: null, heldKey: null);
        ActiveLeg(f.Data, index: 4, total: 9);
        await banners.ClearAfterMoveAsync(passed: null, heldKey: null);

        await Assert.That(alarms.AllActiveAlarms.Select(a => a.RuleId)).IsEquivalentTo([AlarmRuleId.Shallow]);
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

    /// <summary>The banners on a course to a point, looked after without
    /// auto-advance, so that each look is one the test makes.</summary>
    private sealed class Looks
    {
        public Looks()
        {
            Data = new NavigationData(Time);
            Rule = new ApproachRule();
            Alarms = AlarmManagerFactory.Create([Rule], Time);
            Banners = new PassedWaypointBanners(new FakeSignalkClient { Data = Data }, Alarms, Time);
        }

        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public NavigationData Data { get; }
        public ApproachRule Rule { get; }
        public AlarmManager Alarms { get; }
        public PassedWaypointBanners Banners { get; }

        public void HeadFor(double lat) => Data.ApplyCourseNextPointPosition(lat, 8.0);

        /// <summary>One look, the data live for long.</summary>
        public bool Look() => Banners.ClearPassedWaypoints(Time.GetUtcNow() - TimeSpan.FromHours(1));
    }

    [Test]
    public async Task ALookWhileTheCourseMayComeBack_AsksToLookAgain_AnyOtherDoesNot()
    {
        var f = new Looks();

        await Assert.That(f.Banners.ClearPassedWaypoints(f.Time.GetUtcNow())).IsTrue();
        f.HeadFor(50);
        await Assert.That(f.Look()).IsTrue();
        f.Data.ClearCourse();
        await Assert.That(f.Banners.ClearPassedWaypoints(f.Time.GetUtcNow())).IsFalse();
        await Assert.That(f.Look()).IsTrue();
    }

    [Test]
    public async Task AnArrivalToldAfterTheCourseMovedOn_HoldsItsBanner_AtThatOneLook()
    {
        var f = new Looks();
        f.HeadFor(51);
        f.Look();
        // Told between two looks: the arrival at 50, and the course is at 51 again.
        f.HeadFor(50);
        f.Data.ApplyBool(Arrival, true);
        f.HeadFor(51);
        int over = 0;
        f.Banners.OnHoldOver += () => over++;

        f.Look();

        await Assert.That(f.Banners.HeldKey()).IsEqualTo(WaypointApproachAlarmRule.TargetKeyOf(50.0, 8.0));
        f.Time.Advance(WaypointApproachAlarmRule.PassedHold);
        await Assert.That(over).IsEqualTo(1);
        await Assert.That(f.Banners.HeldKey()).IsNull();
    }

    // Both courses as at the look before: none, though one with an arrival
    // came and went between the two, and one whose passed waypoint that look
    // already knew.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ALookAtACourseThatDidNotChange_LeavesEveryBanner(bool courseEnded)
    {
        var f = new Looks();
        f.HeadFor(50);
        f.Data.ApplyBool(Arrival, true);
        if (courseEnded) f.Data.ClearCourse();
        else
        {
            f.HeadFor(51);
            f.Look();
        }
        f.Rule.Key = WaypointApproachAlarmRule.TargetKeyOf(49.0, 8.0);
        f.Alarms.Evaluate(f.Data, []);

        f.Look();

        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
    }
}
