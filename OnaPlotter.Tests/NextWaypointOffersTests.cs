using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using static OnaPlotter.Tests.AutoAdvanceFixture;

namespace OnaPlotter.Tests;

/// <summary>Pins <see cref="NextWaypointOffers"/>: which arrival banner offers the
/// next waypoint, and what "Next WP" then sends.</summary>
public class NextWaypointOffersTests
{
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

        await f.Offers.NextWaypointAsync(f.Alarms.ActiveAlarm!);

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

        await Assert.That(f.Offers.CanMoveOn(banner)).IsTrue();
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
        await Assert.That(f.Offers.CanMoveOn(banner)).IsTrue();

        await f.Offers.NextWaypointAsync(banner);
        await Assert.That(f.Course.Calls).IsEquivalentTo(["pointIndex=4"]);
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

        await f.Offers.NextWaypointAsync(f.Alarms.ActiveAlarm!);

        await Assert.That(f.Course.Calls).IsEquivalentTo(moves ? ["pointIndex=4"] : Array.Empty<string>());
        await Assert.That(f.Alarms.ActiveAlarm is null).IsEqualTo(moves);
        await Assert.That(f.Toasts.Active.Any(t => t.Message.StartsWith("Next waypoint failed"))).IsEqualTo(!moves);
    }

    /// <summary>The server refuses without a reason, or the request
    /// throws.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualNextWaypoint_ThatFails_IsToasted_AndKeepsTheBanner(bool throws)
    {
        var f = await OnLeg3();
        f.Alarms.Evaluate(f.Data, []);
        f.Course.Result = ApiResult.Fail();
        if (throws) f.Course.OnSetIndex = () => throw new InvalidOperationException("boom");

        await f.Offers.NextWaypointAsync(f.Alarms.ActiveAlarm!);

        if (throws) await Assert.That(f.Toasts.Active.Single().Message).StartsWith("Next waypoint failed");
        else await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Next waypoint failed: server rejected");
        await Assert.That(f.Alarms.ActiveAlarm).IsNotNull();
    }

    [Test]
    public async Task ANotificationThatIsNoArrival_ChangesNoOffer()
    {
        var f = await OnLeg3();
        int changes = 0;
        f.Offers.OnOffersChanged += () => changes++;
        f.Notifications.Apply("notifications.electrical.batteries.house.voltage", "alarm", "low");
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);

        await Assert.That(changes).IsEqualTo(0);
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

        await Assert.That(f.Offers.CanMoveOn(approach)).IsEqualTo(offered);
        await f.Offers.NextWaypointAsync(approach);
        await Assert.That(f.Course.Calls.Count).IsEqualTo(offered ? 1 : 0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ManualNextWaypoint_OnAServerBanner_CountsOnlyForTheLegItWasRaisedOn(bool autoAdvance)
    {
        var f = await OnLeg3();
        f.Settings.AutoAdvanceWaypoints = autoAdvance;
        var banner = ServerBanner(f);
        await Assert.That(f.Offers.CanMoveOn(banner)).IsTrue();
        int changes = 0;
        f.Offers.OnOffersChanged += () => changes++;

        // Another plotter moved the route on. The server resets its
        // notification only with the next position; until then somebody may
        // silence it.
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        f.Notifications.Apply(ServerArrival, "alert", "arrived", status: new NotificationStatus(true, false, true, true));
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(f.Offers.CanMoveOn(banner)).IsFalse();
        await f.Offers.NextWaypointAsync(banner);
        await Assert.That(f.Course.Calls).IsEmpty();
        await Assert.That(f.Toasts.Active.Any(t => t.Message.StartsWith("Next waypoint failed"))).IsTrue();

        // The boat arrives at the next one as well.
        f.Notifications.Clear(ServerArrival);
        f.Notifications.Apply(ServerArrival, "alert", "arrived");
        await Assert.That(changes).IsEqualTo(2);
        await Assert.That(f.Offers.CanMoveOn(banner)).IsTrue();
        await f.Offers.NextWaypointAsync(banner);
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

        await Assert.That(f.Offers.CanMoveOn(banner)).IsEqualTo(offered);
    }

    /// <summary>A second notification can come between the course and the data
    /// change that tells of it: the first one still takes that leg.</summary>
    [Test]
    public async Task ASecondNotification_LeavesTheFirstTheCourseThatCameBefore()
    {
        var f = NewFixture();
        f.Signalk.RaiseConnectionChanged();
        var banner = ServerBanner(f);
        f.Data.ApplyString("navigation.course.activeRoute.href", RouteA);
        ActiveLeg(f.Data, index: 3, total: 9);

        f.Notifications.Apply("notifications.navigation.perpendicularPassed", "alert", "passed");
        await Tick(f);

        await Assert.That(f.Offers.CanMoveOn(banner)).IsTrue();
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
        await Assert.That(f.Offers.CanMoveOn(banner)).IsFalse();

        // After the notification the course may be a move of another plotter.
        if (!courseFirst) f.Notifications.Apply(ServerArrival, "alert", "arrived");
        ActiveLeg(f.Data, index: 4, total: 9);
        await Tick(f);
        if (courseFirst) f.Notifications.Apply(ServerArrival, "alert", "arrived");

        await Assert.That(f.Offers.CanMoveOn(banner)).IsEqualTo(courseFirst);
    }
}
