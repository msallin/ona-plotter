using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins which active-route waypoint a long-press / right-click resolves to
/// for the chart menu's "Make WP N next" row.
/// </summary>
public class ActiveRouteWaypointHitTests
{
    // Four waypoints around 48 N, roughly 1.5 km apart.
    //   WP 1 - WP 2 - WP 3 - WP 4
    private static readonly double[][] Route =
    [
        [48.00, 7.80],
        [48.01, 7.82],
        [48.02, 7.84],
        [48.03, 7.86],
    ];

    // Zoom 13 at 48 N: ~19.1 m per pixel at the equator scaled by cos(48)
    // gives ~12.8 m; ~9.5 m sits between zoom 13 and 14. The default
    // 24 px reach is then ~228 m.
    private const double Mpp = 9.5;
    private const double Reach = ActiveRouteWaypointHit.HitRadiusPx * Mpp;

    // Metres per degree of latitude on the GeoMath sphere, so offsets
    // northwards are exact distances.
    private static double MetersPerDegLat =>
        GeoMath.HaversineMeters(48.0, 7.8, 49.0, 7.8);

    private static (double Lat, double Lon) NorthOf(double[] wp, double meters) =>
        (wp[0] + meters / MetersPerDegLat, wp[1]);

    [Test]
    public async Task PressExactlyOnWaypoint_ReturnsIt()
    {
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, Route[2][0], Route[2][1], Mpp);
        await Assert.That(got).IsEqualTo(2);
    }

    [Test]
    public async Task PressNearWaypoint_WithinReach_ReturnsIt()
    {
        // A finger landing 100 m (about 10 px) beside the dot.
        var (lat, lon) = NorthOf(Route[2], 100);
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, Mpp);
        await Assert.That(got).IsEqualTo(2);
    }

    [Test]
    public async Task PressFarFromEveryWaypoint_ReturnsNull()
    {
        // 300 m north of WP 3, and the neighbours are further away still.
        var (lat, lon) = NorthOf(Route[2], 300);
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task PressBetweenTwoWaypoints_NearerTheSecond_PicksTheNearer()
    {
        // At low zoom both discs overlap the press; the nearer one wins.
        double lat = Route[1][0] + (Route[2][0] - Route[1][0]) * 0.7;
        double lon = Route[1][1] + (Route[2][1] - Route[1][1]) * 0.7;
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, metersPerPixel: 100);
        await Assert.That(got).IsEqualTo(2);
    }

    [Test]
    public async Task PressOnTheNextWaypoint_ReturnsNull()
    {
        // It is already the target; offering "Make WP 3 next" would be a no-op.
        int? got = ActiveRouteWaypointHit.Resolve(Route, 2, Route[2][0], Route[2][1], Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task PressOnAPassedWaypoint_ReturnsIt()
    {
        // Going back is allowed (e.g. the helm missed a mark and wants to round it).
        int? got = ActiveRouteWaypointHit.Resolve(Route, 3, Route[1][0], Route[1][1], Mpp);
        await Assert.That(got).IsEqualTo(1);
    }

    [Test]
    public async Task UnknownLeg_ReturnsNearestWaypoint()
    {
        int? got = ActiveRouteWaypointHit.Resolve(Route, null, Route[0][0], Route[0][1], Mpp);
        await Assert.That(got).IsEqualTo(0);
    }

    [Test]
    public async Task NullCoords_ReturnsNull()
    {
        int? got = ActiveRouteWaypointHit.Resolve(null, 0, 48.0, 7.8, Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task EmptyCoords_ReturnsNull()
    {
        int? got = ActiveRouteWaypointHit.Resolve([], 0, 48.0, 7.8, Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task SingleCoordinate_ReturnsNull()
    {
        // The renderer draws nothing for a one-point "route".
        int? got = ActiveRouteWaypointHit.Resolve([[48.0, 7.8]], null, 48.0, 7.8, Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task UnusableScale_ReturnsNull(double metersPerPixel)
    {
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, Route[2][0], Route[2][1], metersPerPixel);
        await Assert.That(got).IsNull();
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-24.0)]
    [Arguments(double.NaN)]
    public async Task UnusableRadius_ReturnsNull(double hitRadiusPx)
    {
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, Route[2][0], Route[2][1], Mpp, hitRadiusPx);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task MalformedEntries_AreSkipped_NotThrown()
    {
        double[][] coords = [[48.00, 7.80], null!, [48.01], [48.02, 7.84]];
        int? got = ActiveRouteWaypointHit.Resolve(coords, 0, 48.02, 7.84, Mpp);
        await Assert.That(got).IsEqualTo(3);
    }

    [Test]
    public async Task OnlyMalformedEntries_ReturnsNull()
    {
        double[][] coords = [null!, [48.01]];
        int? got = ActiveRouteWaypointHit.Resolve(coords, null, 48.01, 7.82, Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task DistanceEqualToReach_IsAHit()
    {
        // Pick the scale from the measured distance so the boundary is exact.
        var (lat, lon) = NorthOf(Route[2], 200);
        double d = GeoMath.HaversineMeters(lat, lon, Route[2][0], Route[2][1]);
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, d / ActiveRouteWaypointHit.HitRadiusPx);
        await Assert.That(got).IsEqualTo(2);
    }

    [Test]
    public async Task OneMetreBeyondReach_IsNotAHit()
    {
        var (lat, lon) = NorthOf(Route[2], Reach + 1);
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, Mpp);
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task OneMetreInsideReach_IsAHit()
    {
        var (lat, lon) = NorthOf(Route[2], Reach - 1);
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, Mpp);
        await Assert.That(got).IsEqualTo(2);
    }

    [Test]
    public async Task CustomRadius_WidensTheReach()
    {
        // 300 m is out of the default 24 px reach but inside 40 px (380 m).
        var (lat, lon) = NorthOf(Route[2], 300);
        int? got = ActiveRouteWaypointHit.Resolve(Route, 0, lat, lon, Mpp, hitRadiusPx: 40);
        await Assert.That(got).IsEqualTo(2);
    }
}
