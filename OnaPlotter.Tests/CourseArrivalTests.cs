using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>What <see cref="NavigationData.LastArrival"/> takes for an
/// arrival, and at which waypoint.</summary>
public class CourseArrivalTests
{
    private const string Arrival = "navigation.course.calcValues.arrivalCircleEntered";
    private const string Perpendicular = "navigation.course.calcValues.perpendicularPassed";
    private const string Distance = "navigation.course.calcValues.distance";

    private static NavigationData To(double lat, FakeTimeProvider? time = null)
    {
        var nav = new NavigationData(time ?? new FakeTimeProvider(TestClock.FixedUtcNow));
        nav.ApplyCourseNextPointPosition(lat, 8.5);
        nav.Apply("navigation.course.arrivalCircle", 50);
        return nav;
    }

    private static NavigationData ArrivedAt(double lat)
    {
        var nav = To(lat);
        nav.ApplyBool(Arrival, true);
        return nav;
    }

    [Test]
    [Arguments(0, 0, true)]
    [Arguments(0.9e-6, 0.9e-6, true)]
    [Arguments(1e-6, 0, false)]
    [Arguments(0, 1e-6, false)]
    public async Task TwoPositionsAreOneWaypoint_WithinAMillionthOfADegree(double lat, double lon, bool same)
    {
        await Assert.That(CourseState.IsSameWaypoint((0, 0), (lat, lon))).IsEqualTo(same);
    }

    [Test]
    public async Task AFlag_IsAnArrivalAtTheNextPoint()
    {
        var nav = To(47.4);
        nav.ApplyBool(Arrival, false);
        await Assert.That(nav.LastArrival).IsNull();
        nav.ApplyBool(Arrival, true);

        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
        await Assert.That(nav.LastArrival?.Longitude).IsEqualTo(8.5);
        await Assert.That(nav.LastArrival?.AtUtc).IsEqualTo(TestClock.FixedUtcNow);
    }

    private static void ComeBack(NavigationData nav)
    {
        nav.ApplyBool(Arrival, false);
        nav.ApplyBool(Perpendicular, false);
        nav.ApplyBool(Arrival, true);
    }

    [Test]
    public async Task TheOtherFlag_IsTheSameArrival()
    {
        var nav = ArrivedAt(47.4);
        var first = nav.LastArrival;
        nav.ApplyBool(Perpendicular, true);
        nav.ApplyBool(Arrival, false);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    [Arguments(Arrival, null, null, false)]
    [Arguments(Arrival, 50, 100, false)]
    [Arguments(Arrival, 50, 101, true)]
    // A distance of the leg before does not widen the circle.
    [Arguments(Arrival, 300, 101, true)]
    // Passed inside the circle, and well outside it.
    [Arguments(Perpendicular, 10, 100, false)]
    [Arguments(Perpendicular, 10, 101, true)]
    [Arguments(Perpendicular, 300, 450, false)]
    [Arguments(Perpendicular, 300, 451, true)]
    public async Task ComingBack_IsNewOnlyAfterTheBoatHasClearlyLeft(string flag, double? arrivedAt, double? farthest, bool isNew)
    {
        var nav = To(47.4);
        if (arrivedAt is { } near) nav.Apply(Distance, near);
        nav.ApplyBool(flag, true);
        var first = nav.LastArrival;
        nav.ApplyBool(flag, false);
        if (farthest is { } far) nav.Apply(Distance, far);
        nav.ApplyBool(flag, true);
        await Assert.That(nav.LastArrival != first).IsEqualTo(isNew);

        // Once more at the edge.
        var last = nav.LastArrival;
        nav.ApplyBool(flag, false);
        nav.ApplyBool(flag, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(last);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task TheReplayFarPastAWaypoint_IsTheSameArrival(bool circleFirst, bool flagsFirst)
    {
        var nav = To(47.4);
        nav.Apply(Distance, 30);
        nav.ApplyBool(Perpendicular, true);
        var first = nav.LastArrival;
        nav.Apply(Distance, 2000);
        nav.ClearCourse();
        if (flagsFirst) nav.ApplyBool(Perpendicular, true);
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        if (circleFirst) nav.ApplyBool(Arrival, false);
        nav.Apply(Distance, 2000);
        nav.ApplyBool(Perpendicular, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ComingBackFromBeyondTheWaypoint_IsNew(bool stillPassed)
    {
        var nav = To(47.4);
        nav.Apply(Distance, 30);
        nav.ApplyBool(Perpendicular, true);
        var first = nav.LastArrival;
        nav.Apply(Distance, 2000);
        nav.Apply(Distance, 80);
        if (!stillPassed) nav.ApplyBool(Perpendicular, false);
        nav.ApplyBool(Arrival, true);
        var second = nav.LastArrival;
        await Assert.That(second).IsNotSameReferenceAs(first);

        nav.Apply(Distance, 40);
        nav.ApplyBool(Perpendicular, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(second);
    }

    [Test]
    public async Task ADistanceBeforeTheCircle_IsNoLeaving()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(Arrival, true);
        var first = nav.LastArrival;
        nav.Apply(Distance, 80);
        nav.Apply("navigation.course.arrivalCircle", 100);
        nav.Apply(Distance, 80);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    public async Task ADistanceBeforeTheCircle_AfterThePerpendicular_IsNoLeaving()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(Perpendicular, true);
        var first = nav.LastArrival;
        nav.Apply(Distance, 80);
        nav.Apply("navigation.course.arrivalCircle", 100);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    public async Task ThePerpendicularPassedWhileTheLinkWasDown_IsTheSameArrival()
    {
        var nav = ArrivedAt(47.4);
        var first = nav.LastArrival;
        nav.ApplyBool(Perpendicular, false);
        nav.ClearCourse();
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.Apply("navigation.course.arrivalCircle", 50);
        nav.Apply(Distance, 2000);
        nav.ApplyBool(Perpendicular, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    public async Task ThePerpendicularAfterTwoClears_IsTheSameArrival()
    {
        var nav = To(47.4);
        nav.ApplyBool(Perpendicular, true);
        var first = nav.LastArrival;
        nav.Apply(Distance, 2000);
        nav.ClearCourse();
        nav.ClearCourse();
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(Perpendicular, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    public async Task ADistanceOfTheLegBefore_IsNoLeaving()
    {
        var nav = ArrivedAt(47.4);
        var first = nav.LastArrival;
        nav.Apply(Distance, 300);
        nav.Apply(Distance, 30);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    public async Task PassingAWaypointLeftThroughItsCircle_IsNewAlsoAfterAConnect()
    {
        var nav = ArrivedAt(47.4);
        var first = nav.LastArrival;
        nav.ApplyBool(Arrival, false);
        nav.Apply(Distance, 2000);
        nav.ClearCourse();
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(Arrival, false);
        nav.Apply(Distance, 300);
        nav.ApplyBool(Perpendicular, true);
        await Assert.That(nav.LastArrival).IsNotSameReferenceAs(first);
    }

    /// <summary>After a sleep the flag can come before the position.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnArrivalBeforeThePositionOfIt_IsNewOnceTheDistanceTells(bool wasThereBefore)
    {
        var nav = To(47.4);
        if (wasThereBefore)
        {
            nav.ApplyBool(Arrival, true);
            nav.ApplyBool(Arrival, false);
        }
        var before = nav.LastArrival;
        nav.ApplyPosition(47.5, 8.5);
        nav.Apply(Distance, 11_000);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(before);

        nav.ApplyPosition(47.4, 8.5);
        nav.Apply(Distance, 30);
        await Assert.That(nav.LastArrival).IsNotSameReferenceAs(before);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
    }

    [Test]
    [Arguments(500, true, true)]
    [Arguments(500, false, true)]
    [Arguments(60, true, false)]
    public async Task TheCircleAfterThePerpendicular_IsNewOnlyIfThatWasPassedFarOutside(
        double passedAt, bool stillPassed, bool isNew)
    {
        var nav = To(47.4);
        nav.Apply(Distance, passedAt);
        nav.ApplyBool(Perpendicular, true);
        var passed = nav.LastArrival;
        if (!stillPassed) nav.ApplyBool(Perpendicular, false);
        nav.Apply(Distance, 45);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival != passed).IsEqualTo(isNew);

        var entered = nav.LastArrival;
        ComeBack(nav);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(entered);
    }

    [Test]
    [Arguments(Arrival, 2, false)]
    [Arguments(Arrival, 3, true)]
    [Arguments(Perpendicular, 2, false)]
    [Arguments(Perpendicular, 3, true)]
    public async Task TheSameWaypointAgain_IsNewOnceTheCourseWasEnded(string flag, int secondsWithout, bool isNew)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var nav = To(47.4, time);
        nav.ApplyBool(flag, true);
        var first = nav.LastArrival;
        nav.ClearCourse();
        time.Advance(TimeSpan.FromSeconds(secondsWithout));
        // The server can say more than once that there is no course.
        nav.ClearCourse();
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(flag, true);
        await Assert.That(nav.LastArrival != first).IsEqualTo(isNew);
    }

    [Test]
    [Arguments(Arrival, false)]
    // It can be passed at any distance.
    [Arguments(Perpendicular, true)]
    public async Task ACircleFlagFarFromTheNextPoint_IsNoArrival(string flag, bool isArrival)
    {
        var nav = To(47.5);
        nav.ApplyPosition(47.4, 8.5);
        nav.ApplyBool(flag, true);
        await Assert.That(nav.LastArrival is not null).IsEqualTo(isArrival);
    }

    [Test]
    public async Task ComingBack_IsNewAfterTheCourseWentToAnotherWaypoint()
    {
        var nav = ArrivedAt(47.4);
        var first = nav.LastArrival;
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        nav.ApplyBool(Arrival, false);
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival).IsNotSameReferenceAs(first);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
    }

    [Test]
    [Arguments(47.4, 47.4)]
    [Arguments(47.5, 47.5)]
    public async Task ALateDistanceToTheWaypointBefore_IsNoArrivalAtTheNext(double boatLat, double arrivedAt)
    {
        var nav = ArrivedAt(47.4);
        nav.ApplyPosition(boatLat, 8.5);
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        nav.Apply(Distance, 20);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(arrivedAt);
    }

    /// <summary>A known limit: nothing tells the flag from the one of the leg
    /// before.</summary>
    [Test]
    public async Task AFlagNeverReset_WithoutACircle_HidesTheNextArrival()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.ApplyBool(Arrival, true);
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        nav.Apply(Distance, 5);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
    }

    [Test]
    [Arguments(51, 47.4)]
    [Arguments(50, 47.5)]
    public async Task AFlagStillTrueOnTheNextLeg_CountsOnlyInsideItsCircle(double metres, double arrivedAt)
    {
        var nav = ArrivedAt(47.4);
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
        nav.Apply(Distance, metres);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(arrivedAt);

        var known = nav.LastArrival;
        nav.Apply(Distance, metres + 0.5);
        nav.Apply(Distance, metres);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(known);
    }

    [Test]
    public async Task ADistanceWithdrawn_IsNeitherAnArrivalNorALeaving()
    {
        var nav = ArrivedAt(47.4);
        var first = nav.LastArrival;
        nav.Apply(Distance, 20);
        nav.Apply(Distance, DeltaValue.Null);
        ComeBack(nav);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);

        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        nav.Apply(Distance, 500);
        nav.Apply(Distance, DeltaValue.Null);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(first);
    }

    [Test]
    public async Task AnArrivalBeforeItsWaypoint_IsKeptUntilThatComes()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival).IsNull();
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
    }

    // One flag that is still true holds it.
    [Test]
    [Arguments(null, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task AnArrivalResetBeforeItsWaypointCame_IsForgotten(bool? other, bool kept)
    {
        var nav = new NavigationData(TestClock.New());
        if (other is { } value) nav.ApplyBool(Perpendicular, value);
        nav.ApplyBool(Arrival, true);
        nav.ApplyBool(Arrival, false);
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        await Assert.That(nav.LastArrival is not null).IsEqualTo(kept);
    }

    [Test]
    public async Task ACircleFlagBeforeItsWaypoint_FarFromIt_IsNoArrival()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(47.4, 8.5);
        nav.Apply("navigation.course.arrivalCircle", 50);
        nav.ApplyBool(Arrival, true);
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        await Assert.That(nav.LastArrival).IsNull();
    }

    // The perpendicular of the leg before is still passed: at the new waypoint
    // the circle flag alone does not tell which of the two it is in.
    [Test]
    public async Task TheCircleWithThePerpendicularStillPassed_IsNoArrivalAtAnotherWaypoint()
    {
        var nav = To(47.4);
        nav.ApplyBool(Perpendicular, true);
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        nav.ApplyBool(Arrival, true);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
    }

    [Test]
    public async Task WithoutACircle_AWaypointPassedIsLeftByTheDistanceItWasPassedAt()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(47.4, 8.5);
        nav.Apply(Distance, 100);
        nav.ApplyBool(Perpendicular, true);
        var first = nav.LastArrival;
        nav.Apply(Distance, 1000);
        nav.ApplyBool(Perpendicular, false);
        nav.ApplyBool(Perpendicular, true);
        await Assert.That(nav.LastArrival).IsNotSameReferenceAs(first);
    }

    [Test]
    public async Task ADistanceInsideTheCircle_WithNoFlagPassed_IsNoArrival()
    {
        var nav = To(47.4);
        nav.ApplyBool(Perpendicular, false);
        nav.ApplyBool(Arrival, false);
        nav.Apply(Distance, 10);
        await Assert.That(nav.LastArrival).IsNull();
    }

    [Test]
    public async Task ACircleOfNoRadius_HasNothingInsideIt()
    {
        var nav = ArrivedAt(47.4);
        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        nav.Apply("navigation.course.arrivalCircle", 0);
        nav.Apply(Distance, 0);
        await Assert.That(nav.LastArrival?.Latitude).IsEqualTo(47.4);
    }

    [Test]
    public async Task TheDistanceInsideTheCircle_AfterThePerpendicularFarOutside_IsAnArrival()
    {
        var nav = To(47.4);
        nav.Apply(Distance, 500);
        nav.ApplyBool(Perpendicular, true);
        var passed = nav.LastArrival;
        nav.Apply(Distance, 45);
        await Assert.That(nav.LastArrival).IsNotSameReferenceAs(passed);
    }

    [Test]
    public async Task ACourseEnded_TakesWhatWasCalculatedToItsWaypointAlong()
    {
        var nav = To(47.4);
        foreach (var path in new[] { "distance", "bearingTrue", "timeToGo", "velocityMadeGood", "crossTrackError" })
            nav.Apply($"navigation.course.calcValues.{path}", 5);
        await Assert.That(new[] { nav.CourseNextPointDistance, nav.CourseNextPointBearing, nav.CourseNextPointTimeToGo,
            nav.CourseNextPointVmg, nav.CrossTrackError }).DoesNotContain((double?)null);

        nav.ClearCourse();

        await Assert.That(new[] { nav.CourseNextPointDistance, nav.CourseNextPointBearing, nav.CourseNextPointTimeToGo,
            nav.CourseNextPointVmg, nav.CrossTrackError }).IsEquivalentTo(new double?[5]);
    }

    [Test]
    [Arguments(true, 47.4, false)]
    [Arguments(false, 47.4, false)]
    [Arguments(true, 47.5, true)]
    [Arguments(false, 47.5, true)]
    public async Task TheReplayAfterAConnect_IsNewOnlyAtAnotherWaypoint(bool flagFirst, double lat, bool isNew)
    {
        var nav = ArrivedAt(47.4);
        var known = nav.LastArrival;
        nav.ClearCourse();
        await Assert.That(nav.LastArrival).IsSameReferenceAs(known);
        if (flagFirst) nav.ApplyBool(Arrival, true);
        nav.ApplyCourseNextPointPosition(lat, 8.5);
        if (!flagFirst) nav.ApplyBool(Arrival, true);

        await Assert.That(nav.LastArrival != known).IsEqualTo(isNew);

        // What is known by now asks for no arrival at the waypoint after.
        var after = nav.LastArrival;
        nav.ApplyCourseNextPointPosition(47.6, 8.5);
        await Assert.That(nav.LastArrival).IsSameReferenceAs(after);
    }
}
