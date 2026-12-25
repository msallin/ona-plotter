using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>Which step of a route that the server moves on by itself is an
/// arrival at the waypoint left (<see cref="NavigationData.LastArrival"/>).</summary>
public class RouteStepWatchTests
{
    private const string Course = "navigation.course.";
    private const double Lat = 47.0, NextLat = 47.1, Lon = 8.0;

    /// <summary>A course on waypoint 2 of a route, at 47.0.</summary>
    private sealed class Boat
    {
        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public NavigationData Nav { get; }

        public Boat(string autoAdvance = "either", bool reverse = false)
        {
            Nav = new NavigationData(Time);
            if (autoAdvance.Length > 0) Nav.ApplyString(Course + "autoAdvance", autoAdvance);
            Nav.ApplyString(Course + "activeRoute.href", "/resources/routes/a");
            Nav.ApplyBool(Course + "activeRoute.reverse", reverse);
            Index(1);
            Point(Lat);
            Nav.Apply(Course + "arrivalCircle", 50);
        }

        public void Index(double index) => Nav.Apply(Course + "activeRoute.pointIndex", index);
        public void Point(double lat) => Nav.ApplyCourseNextPointPosition(lat, Lon);
        public void Distance(double metres) => Nav.Apply(Course + "calcValues.distance", metres);
        public void After(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));
        public bool HasArrived => Nav.LastArrival is { Latitude: Lat, Longitude: Lon };
    }

    [Test]
    // In the circle, and at its edge with the margin for a figure that is a
    // fix old: 50 m more than the circle, or half of it.
    [Arguments(30.0, 0.0, 50.0, true)]
    [Arguments(100.0, 0.0, 50.0, true)]
    [Arguments(101.0, 0.0, 50.0, false)]
    [Arguments(1500.0, 0.0, 1000.0, true)]
    // Abeam, however far beside the leg, to either side.
    [Arguments(402.0, 400.0, 50.0, true)]
    [Arguments(402.0, -400.0, 50.0, true)]
    [Arguments(500.0, 400.0, 50.0, false)]
    // The two figures of different fixes.
    [Arguments(400.0, 402.0, 50.0, true)]
    // No circle, and none known.
    [Arguments(50.0, null, 0.0, true)]
    [Arguments(51.0, null, null, false)]
    [Arguments(null, 0.0, 50.0, false)]
    public async Task IsAtWaypoint(double? distance, double? crossTrack, double? circle, bool expected)
    {
        await Assert.That(RouteStepWatch.IsAtWaypoint(distance, crossTrack, circle)).IsEqualTo(expected);
    }

    /// <summary>The server sends each path on its own, up to a second apart,
    /// the distance to the next waypoint before or after either half of the
    /// step.</summary>
    [Test]
    [Arguments("index point distance")]
    [Arguments("point index distance")]
    [Arguments("distance index point")]
    [Arguments("distance point index")]
    [Arguments("index distance point")]
    [Arguments("point distance index")]
    public async Task AStepAtTheWaypoint_IsAnArrival_InWhateverOrderItComes(string order)
    {
        var b = new Boat();
        b.Distance(45);
        foreach (string part in order.Split(' '))
        {
            b.After(0.9);
            if (part == "index") b.Index(2);
            else if (part == "point") b.Point(NextLat);
            else b.Distance(5_000);
        }

        await Assert.That(b.HasArrived).IsTrue();
    }

    /// <summary>A route started at its first waypoint: the server moves on with
    /// the next fix.</summary>
    [Test]
    public async Task AStepRightAfterTheStart_IsAnArrival()
    {
        var b = new Boat();
        b.Distance(20);
        b.After(1);
        b.Point(NextLat);
        b.Index(2);

        await Assert.That(b.HasArrived).IsTrue();
    }

    /// <summary>"Make WP 3 next" on another plotter.</summary>
    [Test]
    public async Task AStepFarFromTheWaypoint_IsNone()
    {
        var b = new Boat();
        b.Distance(900);
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    [Test]
    [Arguments("")]
    [Arguments("off")]
    public async Task WhereTheServerDoesNotMoveRoutesOn_AStepIsNoArrival(string autoAdvance)
    {
        var b = new Boat(autoAdvance);
        b.Distance(20);
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    [Test]
    [Arguments(3, "/resources/routes/a", false)] // over a waypoint
    [Arguments(0, "/resources/routes/a", false)] // back
    [Arguments(double.NaN, "/resources/routes/a", false)] // not told
    [Arguments(2, "/resources/routes/b", false)]
    [Arguments(2, "/resources/routes/a", true)]
    public async Task AnyOtherChangeOfTheCourse_IsNoArrival(double index, string href, bool reverse)
    {
        var b = new Boat();
        b.Distance(20);
        b.Nav.ApplyString(Course + "activeRoute.href", href);
        b.Nav.ApplyBool(Course + "activeRoute.reverse", reverse);
        b.Index(index);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    [Test]
    public async Task ARouteStoppedAtAWaypoint_AndStartedFromTheNext_IsNoArrival()
    {
        var b = new Boat();
        b.Distance(20);
        b.Nav.ClearCourse();
        b.Nav.ApplyString(Course + "activeRoute.href", "/resources/routes/a");
        b.Nav.ApplyBool(Course + "activeRoute.reverse", false);
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    /// <summary>The link was down while the server moved the route on.</summary>
    [Test]
    public async Task AStepLongAfterTheBoatWasSeenAtTheWaypoint_IsNoNews()
    {
        var b = new Boat();
        b.Distance(20);
        b.After(60);
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    [Test]
    public async Task AWaypointMovedOnTheChart_IsNoStep_AndDoesNotHideTheNext()
    {
        var b = new Boat();
        b.Distance(900);
        b.Point(Lat + 0.01);
        await Assert.That(b.Nav.LastArrival).IsNull();

        b.After(60);
        b.Distance(20);
        b.Index(2);
        b.Point(NextLat);
        await Assert.That(b.Nav.LastArrival?.Latitude).IsEqualTo(Lat + 0.01);
    }

    [Test]
    public async Task EachStepOfARoute_IsAnArrivalOfItsOwn_OnlyWhereTheBoatWas()
    {
        var b = new Boat();
        b.Distance(20);
        b.Index(2);
        b.Point(NextLat);
        await Assert.That(b.HasArrived).IsTrue();
        await Assert.That(b.Nav.LastArrival!.AtUtc).IsEqualTo(TestClock.FixedUtcNow);
        var first = b.Nav.LastArrival;

        // The helm moves on at once: the boat was never at the second.
        b.After(5);
        b.Index(3);
        b.Point(47.2);
        await Assert.That(b.Nav.LastArrival).IsSameReferenceAs(first);

        b.Distance(20);
        b.Index(4);
        b.Point(47.3);
        await Assert.That(b.Nav.LastArrival?.Latitude).IsEqualTo(47.2);
    }

    /// <summary>The index counts in the direction of travel.</summary>
    [Test]
    public async Task OnAReversedRoute_AStepIsAnArrivalAsWell()
    {
        var b = new Boat(reverse: true);
        b.Distance(20);
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.HasArrived).IsTrue();
    }

    /// <summary>The setting was off when the boat arrived; the helm switches
    /// it on there, or moves the route on by hand after sailing on across the
    /// leg, which stays abeam of the waypoint.</summary>
    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task AnArrivalToldByAFlag_IsNotToldAgainByTheStep(bool sailedOn, bool indexFirst)
    {
        var b = new Boat("off");
        b.Distance(20);
        b.Nav.ApplyBool("notifications.navigation.course.arrivalCircleEntered", true);
        var told = b.Nav.LastArrival;
        await Assert.That(told).IsNotNull();

        b.After(1);
        b.Nav.ApplyString(Course + "autoAdvance", "either");
        if (sailedOn)
        {
            b.Nav.Apply(Course + "calcValues.crossTrackError", 400);
            b.Distance(402);
        }
        if (indexFirst) b.Index(2);
        b.Point(NextLat);
        if (!indexFirst) b.Index(2);
        await Assert.That(b.Nav.LastArrival).IsSameReferenceAs(told);
    }

    /// <summary>The same first waypoint as on an earlier trip, whose arrival was
    /// the last one told.</summary>
    [Test]
    public async Task ARouteStartedAgain_TellsItsFirstWaypointAgain()
    {
        var b = new Boat("off");
        b.Distance(20);
        b.Nav.ApplyBool("notifications.navigation.course.arrivalCircleEntered", true);
        var earlier = b.Nav.LastArrival;
        b.Nav.ClearCourse();
        b.After(3600);

        b.Nav.ApplyString(Course + "autoAdvance", "either");
        b.Nav.ApplyString(Course + "activeRoute.href", "/resources/routes/a");
        b.Nav.ApplyBool(Course + "activeRoute.reverse", false);
        b.Index(1);
        b.Point(Lat);
        b.Distance(20);
        b.Index(2);
        b.Point(NextLat);
        await Assert.That(b.HasArrived).IsTrue();
        await Assert.That(b.Nav.LastArrival).IsNotSameReferenceAs(earlier);
    }
}
