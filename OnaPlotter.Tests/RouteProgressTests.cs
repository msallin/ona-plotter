using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

public class RouteProgressTests
{
    private static readonly double[][] Route =
    [
        [47.00, 8.00],
        [47.10, 8.10],
        [47.20, 8.20],
        [47.30, 8.30],
    ];

    // --- ResolveLegIndex precedence (server pointIndex > lat/lon > null) ---

    [Test]
    [Arguments(2, 0, 2)] // the server is the source of truth: no reset to WP 1 on a reload
    [Arguments(null, 2, 2)] // an older server without pointIndex
    [Arguments(0, 3, 0)] // 0 is a legal value, not a missing one
    [Arguments(-1, 1, 1)] // a malformed delta must not index out of bounds
    public async Task ResolveLegIndex_TheServersIndexWins_TheLatLonMatchIsTheFallback(
        int? serverIndex, int nextPoint, int expected)
    {
        var idx = RouteProgress.ResolveLegIndex(
            serverPointIndex: serverIndex,
            coords: Route,
            nextLat: Route[nextPoint][0],
            nextLon: Route[nextPoint][1]);
        await Assert.That(idx).IsEqualTo(expected);
    }

    [Test]
    public async Task ResolveLegIndex_Returns_Null_When_Nothing_Known()
    {
        // No pointIndex AND no next-point lat/lon yet. Must return
        // null rather than defaulting to 0 - the caller skips the
        // push in that case so the route doesn't briefly
        // render as entirely undriven.
        var idx = RouteProgress.ResolveLegIndex(
            serverPointIndex: null,
            coords: Route,
            nextLat: null,
            nextLon: null);
        await Assert.That(idx).IsNull();
    }

    [Test]
    [Arguments(2, 2)]
    [Arguments(null, null)]
    [Arguments(-5, null)]
    public async Task ResolveLegIndex_WithoutPoints_OnlyAUsableIndexCounts(int? serverIndex, int? expected)
    {
        await Assert.That(RouteProgress.ResolveLegIndex(serverIndex, [], 47.0, 8.0)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(46.95, 8.05)]     // Off the route: a go-to while no index is known.
    [Arguments(47.10, 8.10)]     // The route passes here on the way out and back.
    public async Task ResolveLegIndex_APointThatNamesNoLeg_IsNoGuess(double lat, double lon)
    {
        double[][] outAndBack = [Route[0], Route[1], Route[2], Route[1]];

        await Assert.That(RouteProgress.ResolveLegIndex(null, outAndBack, lat, lon)).IsNull();
    }

    // --- InTravelOrder ---

    [Test]
    public async Task InTravelOrder_Reversed_CountsFromTheLastStoredPoint_AndLeavesTheStoredOrder()
    {
        double[][] stored = [.. Route];

        var turned = RouteProgress.InTravelOrder(stored, reverse: true);

        await Assert.That(turned.SequenceEqual([Route[3], Route[2], Route[1], Route[0]])).IsTrue();
        await Assert.That(stored.SequenceEqual(Route)).IsTrue();
        await Assert.That(RouteProgress.InTravelOrder(stored, reverse: false).SequenceEqual(Route)).IsTrue();
    }

    // --- TotalDistanceMeters ---

    [Test]
    public async Task TotalDistanceMeters_IsTheSumOfTheLegs_AndNothingWithoutOne()
    {
        double leg = GeoMath.HaversineMeters(0, 0, 0, 1);

        await Assert.That(RouteProgress.TotalDistanceMeters([[0, 0], [0, 1], [0, 0]])).IsEqualTo(2 * leg);
        await Assert.That(RouteProgress.TotalDistanceMeters([[0, 0]])).IsEqualTo(0);
        await Assert.That(RouteProgress.TotalDistanceMeters([])).IsEqualTo(0);
    }

    // --- JoinIndex ---

    // Along the equator, a degree (60 nm) a leg.
    private static readonly double[][] East = [[0, 0], [0, 1], [0, 2], [0, 3]];

    [Test]
    [Arguments(0.1, -0.5, 0)]   // before the start
    [Arguments(0.0, 0.0, 0)]    // on it
    [Arguments(0.1, 0.5, 1)]
    [Arguments(-0.1, 1.6, 2)]
    [Arguments(0.0, 2.0, 2)]    // on a waypoint
    [Arguments(0.2, 3.5, 3)]    // past the end
    public async Task JoinIndex_IsTheEndOfTheNearestLeg(double lat, double lon, int expected) =>
        await Assert.That(RouteProgress.JoinIndex(East, lat, lon)).IsEqualTo(expected);

    [Test]
    public async Task JoinIndex_AcrossTheAntimeridian()
    {
        double[][] route = [[0, 178], [0, 179.5], [0, -179.5], [0, -178]];
        await Assert.That(RouteProgress.JoinIndex(route, 0.1, 179.9)).IsEqualTo(2);
        await Assert.That(RouteProgress.JoinIndex(route, 0.1, -179)).IsEqualTo(3);
    }

    [Test]
    public async Task JoinIndex_OnTheWayOutAndBack_IsOnTheWayOut()
    {
        // The way back lies 5 m north of the way out.
        double[][] route = [[54.0, 10.0], [54.0, 10.1], [54.1, 10.1], [54.000045, 10.1], [54.000045, 10.0]];
        await Assert.That(RouteProgress.JoinIndex(route, 54.000045, 10.05)).IsEqualTo(1);
    }

    /// <summary>A day sail round an island from a harbour, which it ends in
    /// 100 m from where it began: it does not start with its last
    /// waypoint.</summary>
    [Test]
    [Arguments(54.0005, 10.0, 0)]
    [Arguments(54.02, 10.0, 4)]   // well up the last leg
    public async Task JoinIndex_InTheHarbourOfARoundTrip_IsItsStart(double lat, double lon, int expected)
    {
        double[][] route = [[54.0, 10.0], [54.0, 10.1], [54.1, 10.1], [54.1, 10.0], [54.0009, 10.0]];
        await Assert.That(RouteProgress.JoinIndex(route, lat, lon)).IsEqualTo(expected);
    }

    [Test]
    public async Task JoinIndex_OnALegPastTheHarbourOfARoundTrip_IsThatLegsEnd()
    {
        double[][] route = [[47, 8], [47, 8.02], [47.02, 8.02], [47.001, 7.99], [47.001, 8.01], [46.99, 8.01], [47, 8]];
        await Assert.That(RouteProgress.JoinIndex(route, 47.0011, 8.0)).IsEqualTo(4);
    }

    [Test]
    public async Task JoinIndex_WithTwoWaypointsOnOneSpot()
    {
        double[][] route = [[0, 0], [0, 1], [0, 1], [0, 2]];
        await Assert.That(RouteProgress.JoinIndex(route, 0.1, 1.5)).IsEqualTo(3);
        await Assert.That(RouteProgress.JoinIndex([[0, 0], [0, 0]], 1, 1)).IsEqualTo(1);
    }

    [Test]
    public async Task AlongMeters_AddsUpTheLegs()
    {
        double[][] route = [[47, 8], [47.1, 8], [47.1, 8], [47, 8]];
        double leg = GeoMath.HaversineMeters(47, 8, 47.1, 8);

        await Assert.That(RouteProgress.AlongMeters(route)).IsEquivalentTo([0, leg, leg, 2 * leg], CollectionOrdering.Matching);
        await Assert.That(RouteProgress.AlongMeters([])).IsEmpty();
    }
}
