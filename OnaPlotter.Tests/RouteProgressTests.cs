using OnaPlotter.Utilities;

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
    public async Task ResolveLegIndex_ServerPointIndex_Wins_Over_LatLon_Match()
    {
        // Guards against "every reload resets to WP 1": the SK course
        // engine is the source of truth for the active leg. The
        // lat/lon match exists only as a fallback for older servers
        // - if the server tells us pointIndex=2, we use 2 even when
        // the next-point lat/lon would match a different vertex
        // (e.g. boat already crossed past the next-point and the
        // server hasn't caught up yet).
        var idx = RouteProgress.ResolveLegIndex(
            serverPointIndex: 2,
            coords: Route,
            nextLat: Route[0][0],   // would otherwise resolve to 0
            nextLon: Route[0][1]);
        await Assert.That(idx).IsEqualTo(2);
    }

    [Test]
    public async Task ResolveLegIndex_FallsBack_To_LatLon_When_PointIndex_Null()
    {
        // Older SK / non-conforming provider that doesn't ship
        // pointIndex: the lat/lon match is the only signal. Pin so
        // the fallback path keeps working.
        var idx = RouteProgress.ResolveLegIndex(
            serverPointIndex: null,
            coords: Route,
            nextLat: Route[2][0],
            nextLon: Route[2][1]);
        await Assert.That(idx).IsEqualTo(2);
    }

    [Test]
    public async Task ResolveLegIndex_Returns_Null_When_Nothing_Known()
    {
        // No pointIndex AND no next-point lat/lon yet. Must return
        // null rather than defaulting to 0 - the caller skips the
        // JS dispatch in that case so the route doesn't briefly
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
    public async Task ResolveLegIndex_Honours_Index_Zero()
    {
        // Boundary: pointIndex=0 is a legal value (just-activated
        // route, heading to first waypoint). Must not be treated as
        // "missing" by an over-eager null check.
        var idx = RouteProgress.ResolveLegIndex(
            serverPointIndex: 0,
            coords: Route,
            nextLat: Route[3][0],   // would otherwise resolve to 3
            nextLon: Route[3][1]);
        await Assert.That(idx).IsEqualTo(0);
    }

    [Test]
    public async Task ResolveLegIndex_Negative_PointIndex_Falls_Back()
    {
        // Defensive against a malformed server delta (e.g. signed
        // overflow). A negative index would index out of bounds in
        // the JS layer; treat as "unknown" and use lat/lon if we
        // have it.
        var idx = RouteProgress.ResolveLegIndex(
            serverPointIndex: -1,
            coords: Route,
            nextLat: Route[1][0],
            nextLon: Route[1][1]);
        await Assert.That(idx).IsEqualTo(1);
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
}
