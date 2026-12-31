using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using static OnaPlotter.Tests.AutoAdvanceFixture;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="AutoAdvanceService"/>: edge-triggered advance on
/// perpendicularPassed / arrivalCircleEntered, the 8 s cooldown, the
/// idempotent absolute pointIndex PUT, and no move without a known leg to
/// go to.
/// </summary>
public class AutoAdvanceServiceTests
{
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

    /// <summary>The data is live again; past the wait that follows a
    /// pause.</summary>
    private static async Task Settled(Fixture f)
    {
        await Tick(f);
        f.Time.Advance(AutoAdvanceService.LiveSettle);
        await Tick(f);
    }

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
        Quiet(f, AutoAdvanceService.LiveSettle);
        await Assert.That(f.Course.Asked).IsEqualTo(0);
        // The new link may send nothing.
        f.Signalk.MarkConnectionOpened();
        f.Signalk.RaiseConnectionChanged();
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)] // also with a flag still true that was acted on
    public async Task AnArrivalAfterASilenceInTheData_IsNotActedOnAtOnce(bool flagHeld)
    {
        var f = await OnLeg3();
        if (flagHeld) await Flag(f, Arrival, true);
        Quiet(f, AutoAdvanceService.Cooldown);
        int before = f.Course.Calls.Count;
        // Nothing is waited for, so nothing looks at the data either.
        Quiet(f, AutoAdvanceService.SleepGap + Step);
        await Flag(f, Arrival, false);
        await Flag(f, Arrival, true);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(before);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls.Count).IsEqualTo(before + 1);
    }

    [Test]
    [Arguments(Arrival, Perpendicular)]
    [Arguments(Perpendicular, Arrival)]
    public async Task TheSecondFlagOfAnArrival_IsNoSecondArrival(string first, string second)
    {
        // The held course is still on the leg advanced from.
        var f = await OnLeg3();
        await Flag(f, first, true);
        Quiet(f, AutoAdvanceService.Cooldown);
        await Flag(f, second, true);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task ArrivingAgainAtAWaypointTheHelmWentBackTo_MovesOnAgain()
    {
        var f = await OnLeg3();
        await Flag(f, Arrival, true);
        await Flag(f, Arrival, false);
        Quiet(f, AutoAdvanceService.Cooldown);
        await Flag(f, Arrival, true);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=4"]);
    }

    [Test]
    public async Task APassedPerpendicular_IsNamedAsTheReasonToMoveOn()
    {
        var f = await OnLeg3();
        await Flag(f, Perpendicular, true);

        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Next waypoint (perpendicular passed)"]);
    }

    [Test]
    public async Task AFlagLeftFromARoute_IsNothingToTellOnAGoTo()
    {
        var f = await OnLeg3();
        await Flag(f, Perpendicular, true);
        f.Data.ApplyString("navigation.course.activeRoute.href", null!);
        f.Data.ApplyCourseNextPointPosition(10.0, 10.0);
        await Tick(f);
        Quiet(f, AutoAdvanceService.Cooldown);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(Warned(f)).IsFalse();
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    [Arguments(3)]
    [Arguments(4)] // another plotter was quicker
    public async Task AFlagThatComesBackWhileTheServerIsAsked_IsNoSecondArrival(int serverIndex)
    {
        var (f, advance) = await Asking(ApiResult<ActiveRoutePoint?>.Ok(new(RouteA, serverIndex, false)));
        await Flag(f, Arrival, false);
        await Flag(f, Arrival, true);
        await Answered(f, advance);
        Quiet(f, AutoAdvanceService.Cooldown);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Asked).IsEqualTo(1);
        await Assert.That(f.Course.Calls.Contains("pointIndex=4")).IsEqualTo(serverIndex == 3);
    }

    [Test]
    public async Task ADoubtfulArrivalAtTheFinalWaypoint_IsNotReportedWhenTheServerDoesNotAnswer()
    {
        var f = NewFixture();
        ActiveLeg(f.Data, index: 4, total: 5);
        await Tick(f);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Fail("offline");
        // Just after a new link the flag may be of the leg just left.
        f.Signalk.RaiseConnectionChanged();
        await Flag(f, Arrival, true);
        await Settled(f);

        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Auto-advance failed: offline"]);
    }

    [Test]
    public async Task AnArrivalCarriedToTheShortenedRoute_IsDroppedWhenTheFlagsAreReset()
    {
        var (f, advance) = await Asking(ApiResult<ActiveRoutePoint?>.Ok(new(EarlyEnd, 3, false)));
        await EndEarly(f, index: 3, total: 7);
        // The answer is so late that nothing else makes the arrival wait.
        Quiet(f, AutoAdvanceService.Cooldown);
        await Answered(f, advance);
        f.Course.Server = null;
        f.Course.Gate = new TaskCompletionSource();
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Asked).IsEqualTo(2);
        await Flag(f, Arrival, false);
        f.Course.Gate.SetResult();
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEmpty();
    }

    [Test]
    public async Task ARetry_IsDroppedWhenTheFlagsAreResetWhileItAsks()
    {
        var f = await OnLeg3();
        f.Course.Result = ApiResult.Fail("409");
        // The request fails so late that the retry is due at once.
        f.Course.OnSetIndex = () => f.Time.Advance(AutoAdvanceService.Cooldown);
        await Flag(f, Arrival, true);
        f.Course.Gate = new TaskCompletionSource();
        Quiet(f, TimeSpan.FromSeconds(1));
        await Assert.That(f.Course.Asked).IsEqualTo(2);
        await Flag(f, Arrival, false);
        f.Course.Gate.SetResult();
        await Tick(f);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
    }

    [Test]
    public async Task AFailureThatTakesItsTime_IsStillTriedAgain_OnASilentServer()
    {
        var f = await OnLeg3();
        f.Course.Result = ApiResult.Fail("409");
        f.Course.OnSetIndex = () =>
        {
            f.Course.OnSetIndex = null;
            f.Time.Advance(TimeSpan.FromSeconds(5));
        };
        await Flag(f, Arrival, true);
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=4"]);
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
    public async Task AStopWhileTheServerIsAsked_MovesNothing_AndIsNoFailure()
    {
        var (f, advance) = await Asking();
        await f.Queue.StopAsync();
        await Answered(f, advance);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["clear"]);
        await Assert.That(f.Toasts.Active).IsEmpty();
    }

    [Test]
    public async Task AWaypointAddedAtTheEndWhileTheServerIsAsked_IsNoReasonToStay()
    {
        var (f, advance) = await Asking();
        f.Data.Apply("navigation.course.activeRoute.pointTotal", 10);
        await Answered(f, advance);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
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
        await Assert.That(f.Offers.CanMoveOn(banner)).IsTrue();

        f.Data.ApplyString("navigation.course.activeRoute.href", href);
        f.Data.Apply("navigation.course.activeRoute.pointIndex", index);
        f.Data.Apply("navigation.course.activeRoute.pointTotal", 9);
        f.Data.ApplyCourseNextPointPosition(50.0, 8.0);
        await Tick(f);
        await Assert.That(f.Offers.CanMoveOn(banner)).IsFalse();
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
    public async Task TheFinalWaypoint_IsNotReportedOnceTheHeldCourseHasLeftIt_WhenTheServerDoesNotAnswer()
    {
        var f = await OnLeg3();
        ActiveLeg(f.Data, index: 8, total: 9);
        await Tick(f);
        Quiet(f, AutoAdvanceService.LiveSettle);
        f.Course.Server = ApiResult<ActiveRoutePoint?>.Fail("offline");
        f.Course.Gate = new TaskCompletionSource();
        f.Data.ApplyBool(Arrival, true);
        var advance = f.Service.OnDataChanged();
        await Assert.That(f.Course.Asked).IsEqualTo(1);
        ActiveLeg(f.Data, index: 2, total: 9);
        await Answered(f, advance);

        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active).IsEmpty();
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
    public async Task UnknownNumberOfPoints_TellsTheHelm()
    {
        var f = NewFixture();
        f.Data.ApplyString("navigation.course.activeRoute.href", RouteA);
        f.Data.ApplyCourseNextPointPosition(50.0, 8.0);
        f.Data.Apply("navigation.course.activeRoute.pointIndex", 3);
        await Tick(f);
        Quiet(f, AutoAdvanceService.LiveSettle);
        await Flag(f, Perpendicular, true);

        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active.Select(t => t.Message).Single()).Contains("does not tell which one comes next");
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
        // Told once: a toast the helm has closed does not come back.
        f.Toasts.Active.ToList().ForEach(t => f.Toasts.Dismiss(t.Id));
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Toasts.Active).IsEmpty();
        f.Course.Result = ApiResult.Ok;
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(4);
        await Assert.That(f.Alarms.ActiveAlarm).IsNull();

        // Done: the flag that is still true starts nothing more.
        Quiet(f, AutoAdvanceService.Cooldown);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments(true, "Auto-advance failed: course unknown")]
    [Arguments(false, "Auto-advance failed: server rejected")]
    public async Task AFailureWithoutAReason_IsStillToasted(bool question, string toast)
    {
        var f = await OnLeg3();
        if (question) f.Course.Server = ApiResult<ActiveRoutePoint?>.Fail(null);
        else f.Course.Result = ApiResult.Fail(null);

        await Flag(f, Arrival, true);

        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo([toast]);
    }

    [Test]
    public async Task AnAdvanceThatThrows_ToastsOnce_AndIsTriedAgain()
    {
        var f = await OnLeg3();
        f.Course.OnSetIndex = () => throw new InvalidOperationException("boom");
        await Flag(f, Arrival, true);
        await Assert.That(f.Toasts.Active.Count(t => t.Message.StartsWith("Auto-advance failed"))).IsEqualTo(1);
        f.Toasts.Active.ToList().ForEach(t => f.Toasts.Dismiss(t.Id));
        Quiet(f, AutoAdvanceService.Cooldown);

        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4", "pointIndex=4"]);
        await Assert.That(f.Toasts.Active).IsEmpty();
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
}
