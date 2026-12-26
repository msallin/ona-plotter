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
    public async Task ResolveLegIndex_Returns_Null_When_Coords_Empty()
    {
        // Route geometry not loaded yet (HTTP fetch in flight). Even
        // a known pointIndex isn't actionable without coords - but
        // we still return the index so the caller can decide. (Caller
        // also guards on coords.Length > 0.) Pin the no-coords +
        // pointIndex case explicitly: returns the pointIndex.
        await Assert.That(RouteProgress.ResolveLegIndex(2, null, null, null)).IsEqualTo(2);
        await Assert.That(RouteProgress.ResolveLegIndex(null, [], 47.0, 8.0)).IsNull();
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

    // --- TotalDistanceMeters: route total drives the "passed / total NM" chip ---

    [Test]
    public async Task TotalDistanceMeters_EmptyRoute_ReturnsZero()
    {
        // Boundary: caller fetches before the route loads. Return 0
        // so the HUD's "passed / total NM" formula doesn't divide by
        // a phantom value.
        await Assert.That(RouteProgress.TotalDistanceMeters(Array.Empty<double[]>())).IsEqualTo(0);
    }

    [Test]
    public async Task TotalDistanceMeters_NullRoute_ReturnsZero()
    {
        // Defensive: same as the index lookup, this must not throw on
        // a null fetch.
        await Assert.That(RouteProgress.TotalDistanceMeters(null!)).IsEqualTo(0);
    }

    [Test]
    public async Task TotalDistanceMeters_SingleWaypoint_ReturnsZero()
    {
        // A one-WP route has no legs, hence no length. Pin so an
        // off-by-one (loop starting at 0 instead of 1) wouldn't try
        // to read a non-existent prior point.
        await Assert.That(RouteProgress.TotalDistanceMeters([[47.0, 8.0]])).IsEqualTo(0);
    }

    [Test]
    public async Task TotalDistanceMeters_TwoWaypoints_MatchesHaversineLeg()
    {
        // Equivalence: with exactly two WPs, the total length must
        // equal the single-leg haversine, byte-for-byte (same R, same
        // formula). Catches a refactor that drops to a fast equirect
        // approximation here while leaving HaversineMeters alone.
        var coords = new double[][] { [47.00, 8.00], [47.10, 8.10] };
        var total = RouteProgress.TotalDistanceMeters(coords);
        var leg = GeoMath.HaversineMeters(47.00, 8.00, 47.10, 8.10);
        await Assert.That(total).IsEqualTo(leg);
    }

    [Test]
    public async Task TotalDistanceMeters_FourWaypoints_SumsConsecutiveLegs()
    {
        // Realistic four-WP route: the sum must equal the three legs.
        // This is what the HUD actually uses to draw "passed / total NM".
        double[][] route =
        [
            [47.00, 8.00],
            [47.10, 8.10],
            [47.20, 8.20],
            [47.30, 8.30],
        ];
        double expected =
            GeoMath.HaversineMeters(47.00, 8.00, 47.10, 8.10)
          + GeoMath.HaversineMeters(47.10, 8.10, 47.20, 8.20)
          + GeoMath.HaversineMeters(47.20, 8.20, 47.30, 8.30);
        var total = RouteProgress.TotalDistanceMeters(route);

        // Allow a tiny tolerance for floating-point drift across the
        // intermediate Haversine calls - equality between the sum-
        // of-three and the in-loop sum is exact today, but a refactor
        // to a Kahan-summation form would shift the LSBs.
        await Assert.That(Math.Abs(total - expected)).IsLessThan(1e-9);
    }

    [Test]
    public async Task TotalDistanceMeters_MalformedRows_AreSkipped()
    {
        // Defensive: null rows / sparse arrays must be skipped without crashing
        // a flaky-wifi route fetch. A sparse row should NOT contribute
        // to the total (current contract: the leg using the bad row is
        // dropped entirely, not stitched across).
        double[][] route =
        [
            [47.00, 8.00],
            null!,
            [47.20, 8.20],
            [],                  // empty inner array
            [47.30, 8.30],
        ];
        var total = RouteProgress.TotalDistanceMeters(route);
        // Surviving legs: 47.00 -> null skipped, null -> 47.20 skipped,
        // 47.20 -> [] skipped, [] -> 47.30 skipped. Only one viable leg
        // remains: 47.00 -> 47.20 is also skipped because the row in
        // between is null. The current implementation skips legs whose
        // EITHER endpoint is null/sparse; net total is 0 in this
        // pathological case. Pin so a refactor that "stitches" across
        // bad rows shows up as a deliberate behaviour change.
        await Assert.That(total).IsEqualTo(0);
    }

    [Test]
    public async Task TotalDistanceMeters_TypicalRouteHasReasonableMagnitude()
    {
        // Sanity: a 0.1 deg lat step at mid-latitudes is roughly
        // 11.1 km. Three of those plus diagonal lon steps -> tens
        // of kilometres. Pin a band rather than an exact value so
        // the test stays meaningful even if Earth radius constants
        // get nudged by 0.01%.
        double[][] route =
        [
            [47.00, 8.00],
            [47.10, 8.10],
            [47.20, 8.20],
            [47.30, 8.30],
        ];
        var total = RouteProgress.TotalDistanceMeters(route);
        await Assert.That(total).IsGreaterThan(40_000);   // > 40 km
        await Assert.That(total).IsLessThan(60_000);      // < 60 km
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
