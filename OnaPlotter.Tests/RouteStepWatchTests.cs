using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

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

        /// <summary>Of one fix, in the order the course provider sends
        /// them.</summary>
        public void Figures(double metres, double beside)
        {
            Nav.Apply(Course + "calcValues.crossTrackError", beside);
            Distance(metres);
        }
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

    // What the server sends, a message per path:
    //   d  the cross-track error and the distance to the waypoint left
    //   D  those to the next waypoint
    //   I  the index, P the position of the next point
    // Live, a step is d I P D, whoever makes it, and an edit P alone: the
    // Course API sends the index and then the point, and the course provider
    // calculates once per fix. The replay on subscribe and the course read are
    // I P D. While the send buffer to this client is full, the server keeps the
    // newest value of each path and then sends them by source, in the order the
    // paths first came. With a step in that time:
    //   after a fix                        d I P, or D I P with d lost
    //   after an edit and a fix            I P d
    //   after a change of the setting      P I d
    // The other orders are not known of any server; they must do no harm.
    private static readonly string[] StepOrders = [.. Permutations("dIPD")];

    private static IEnumerable<string> Permutations(string parts) => parts.Length <= 1
        ? [parts]
        : parts.SelectMany((c, i) => Permutations(parts.Remove(i, 1)).Select(rest => c + rest));

    /// <summary>The two waypoints 800 m apart, the boat somewhere near
    /// them.</summary>
    private sealed record Place(double FromLeft, double FromNext, double BesideLeft, double BesideNext, double BoatLat, double BoatLon);

    private const double NearLat = Lat + 800 * DegreesPerMetre, DegreesPerMetre = 1 / 111_194.93;

    private static Place At(double northOfLeft, double eastOfLeft, double besideLeft, double besideNext)
    {
        var (lat, lon) = (Lat + northOfLeft * DegreesPerMetre, Lon + eastOfLeft * DegreesPerMetre / Math.Cos(Lat * Math.PI / 180));
        return new(GeoMath.HaversineMeters(lat, lon, Lat, Lon), GeoMath.HaversineMeters(lat, lon, NearLat, Lon),
            besideLeft, besideNext, lat, lon);
    }

    /// <summary>Sends the parts 0.5 s apart.</summary>
    private static void Send(Boat b, string order, Place at)
    {
        foreach (char part in order)
        {
            b.After(0.5);
            switch (part)
            {
                case 'd': b.Figures(at.FromLeft, at.BesideLeft); break;
                case 'D': b.Figures(at.FromNext, at.BesideNext); break;
                case 'I': b.Index(2); break;
                case 'P': b.Point(NearLat); break;
            }
        }
    }

    /// <summary>In the circle; and abeam of the waypoint, 400 m beside the leg,
    /// which only the server's figures tell.</summary>
    [Test]
    [Arguments(-40, 0, 0)]
    [Arguments(10, 400, 400)]
    public async Task ARealArrival_IsToldOnce_InEveryOrder(double north, double east, double beside)
    {
        using var all = Assert.Multiple();
        foreach (string order in StepOrders)
        {
            var b = new Boat();
            var at = At(north, east, beside, besideNext: east);
            b.Nav.ApplyPosition(at.BoatLat, at.BoatLon);
            Send(b, order, at);
            await Assert.That(b.HasArrived).IsTrue().Because(order);
            await Assert.That(b.Nav.LastArrival?.PointIndex).IsEqualTo(1).Because(order);

            var told = b.Nav.LastArrival;
            Send(b, "D", at);
            await Assert.That(b.Nav.LastArrival).IsSameReferenceAs(told).Because(order);
        }
    }

    /// <summary>Of the figures to the waypoint left none came: the link was too
    /// slow for them. The own position tells it.</summary>
    [Test]
    [Arguments("IPD")]
    [Arguments("DIP")]
    public async Task ARealArrival_IsToldWithoutTheLastDistance(string order)
    {
        var b = new Boat();
        var at = At(-40, 0, 0, 0);
        b.Nav.ApplyPosition(at.BoatLat, at.BoatLon);
        Send(b, order, at);

        await Assert.That(b.HasArrived).IsTrue();
    }

    /// <summary>"Make WP 3 next" here or on another plotter, which the server
    /// tells alike. The boat is between the two waypoints, and beside the leg
    /// of the one left; the distance to the next is less than what it is beside
    /// that leg.</summary>
    [Test]
    [Arguments(500, 0, 400)]
    [Arguments(300, 0, 0)]
    [Arguments(400, 0, 0)] // as far from the one as from the other
    [Arguments(780, 0, 0)] // at the next one
    public async Task AStepByHand_IsNoArrival_InAnyOrder(double north, double east, double beside)
    {
        using var all = Assert.Multiple();
        foreach (string order in StepOrders)
        {
            var b = new Boat();
            var at = At(north, east, beside, besideNext: 0);
            b.Nav.ApplyPosition(at.BoatLat, at.BoatLon);
            b.Figures(at.FromLeft, 0);
            Send(b, order, at);
            await Assert.That(b.Nav.LastArrival).IsNull().Because(order);
        }
    }

    /// <summary>The waypoint is dragged to the boat, and the server steps on with
    /// the next fix; or away from it, and the helm steps on.</summary>
    [Test]
    public async Task AStepRightAfterAnEdit_CountsFromTheWaypointAsEdited()
    {
        const double edited = Lat + 0.01;
        using var all = Assert.Multiple();
        // The edited waypoint's distance and the next one's, as d and D above.
        foreach (string order in (string[])["dIPD", "IPD", "DIP", "IPdD", "IdPD"])
        {
            foreach (bool toTheBoat in (bool[])[true, false])
            {
                var b = new Boat();
                b.Nav.ApplyPosition(toTheBoat ? edited : Lat + 0.02, Lon);
                b.Distance(900);
                b.After(0.5);
                b.Point(edited);
                foreach (char part in order)
                {
                    b.After(0.4);
                    if (part == 'd') b.Figures(toTheBoat ? 5 : 1112, 0);
                    else if (part == 'D') b.Figures(5_000, 0);
                    else if (part == 'I') b.Index(2);
                    else b.Point(NextLat);
                }
                await Assert.That(b.Nav.LastArrival?.Latitude).IsEqualTo(toTheBoat ? edited : null)
                    .Because($"{order}, to the boat: {toTheBoat}");
            }
        }
    }

    /// <summary>Without a position of its own the plotter can't tell whose
    /// distance comes within a step: rather one arrival too many than one missed.
    /// After the index and then the point it is the next waypoint's.</summary>
    [Test]
    [Arguments("dIP", true)]
    [Arguments("IdP", true)]
    [Arguments("PdI", true)]
    [Arguments("IPd", false)]
    // Out of the server's order: the point may have been an edit.
    [Arguments("PId", true)]
    public async Task WithoutAnOwnPosition_ADistanceWithinTheStep_CountsForTheWaypointLeft(string order, bool told)
    {
        var b = new Boat();
        Send(b, order, At(-40, 0, 0, 0));

        await Assert.That(b.HasArrived).IsEqualTo(told);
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

    [Test]
    [Arguments("")]
    [Arguments("off")]
    public async Task WhereTheServerDoesNotMoveRoutesOn_AStepIsNoArrival(string autoAdvance)
    {
        var b = new Boat(autoAdvance);
        b.Nav.ApplyPosition(Lat, Lon);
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

    /// <summary>The paths below activeRoute can come on their own.</summary>
    [Test]
    [Arguments("/resources/routes/b", false)]
    [Arguments("/resources/routes/a", true)]
    public async Task AnotherRouteOrDirectionWithinTheStep_IsNoArrival(string href, bool reverse)
    {
        var b = new Boat();
        b.Distance(20);
        b.Index(2);
        b.Nav.ApplyString(Course + "activeRoute.href", href);
        b.Nav.ApplyBool(Course + "activeRoute.reverse", reverse);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    [Test]
    [Arguments(false)]
    // The server turned to a single waypoint instead.
    [Arguments(true)]
    public async Task ARouteStoppedAtAWaypoint_AndStartedFromTheNext_IsNoArrival(bool toAWaypoint)
    {
        var b = new Boat();
        b.Distance(20);
        if (toAWaypoint) b.Nav.ClearActiveRoute();
        else b.Nav.ClearCourse();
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

        // And the next one, one step after the other.
        b.Distance(20);
        b.Index(5);
        b.Point(47.4);
        await Assert.That(b.Nav.LastArrival?.Latitude).IsEqualTo(47.3);
    }

    // What the server calculated counts until it is this long ago.
    [Test]
    [Arguments(9.9, true)]
    [Arguments(10, false)]
    public async Task AStepCountsWhileTheBoatWasAtTheWaypointJustNow(double secondsAgo, bool told)
    {
        var b = new Boat();
        b.Distance(20);
        b.After(secondsAgo);
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.HasArrived).IsEqualTo(told);
    }

    // An own position that stopped coming says nothing of where the boat is.
    [Test]
    public async Task AStaleOwnPositionAtTheWaypoint_MakesNoArrival()
    {
        var b = new Boat();
        b.Nav.ApplyPosition(Lat, Lon);
        b.After(60);
        b.Nav.RefreshFreshness();
        b.Index(2);
        b.Point(NextLat);

        await Assert.That(b.Nav.LastArrival).IsNull();
    }

    // Stepped back to it: what is told there now is another arrival.
    [Test]
    [Arguments("calcValues.arrivalCircleEntered")]
    [Arguments("calcValues.perpendicularPassed")]
    public async Task TheWaypointTheRouteMovedOnFrom_CanBeArrivedAtAgain(string flag)
    {
        var b = new Boat();
        b.Distance(20);
        b.Index(2);
        b.Point(NextLat);
        var first = b.Nav.LastArrival;
        await Assert.That(first).IsNotNull();

        b.After(20);
        b.Index(1);
        b.Point(Lat);
        b.Nav.ApplyBool(Course + flag, true);

        await Assert.That(b.Nav.LastArrival).IsNotSameReferenceAs(first);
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
        if (sailedOn) b.Figures(402, 400);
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

    [Test]
    public async Task ADistanceBeforeTheWaypointIsKnown_TellsNoArrival()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var nav = new NavigationData(time);
        nav.ApplyString(Course + "autoAdvance", "either");
        nav.ApplyString(Course + "activeRoute.href", "/resources/routes/a");
        nav.Apply(Course + "activeRoute.pointIndex", 1);

        nav.Apply(Course + "calcValues.distance", 5);
        nav.Apply(Course + "activeRoute.pointIndex", 2);
        nav.ApplyCourseNextPointPosition(NextLat, Lon);

        await Assert.That(nav.LastArrival).IsNull();
    }
}
