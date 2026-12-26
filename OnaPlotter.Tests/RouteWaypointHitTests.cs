using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins which waypoint of a route a long-press / right-click resolves to for
/// the rows of the chart's menu.
/// </summary>
public class RouteWaypointHitTests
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
    private const double Reach = RouteWaypointHit.RadiusPx * Mpp;

    // Metres per degree of latitude on the GeoMath sphere, so offsets
    // northwards are exact distances.
    private static double MetersPerDegLat =>
        GeoMath.HaversineMeters(48.0, 7.8, 49.0, 7.8);

    private static (double Lat, double Lon) NorthOf(double[] wp, double meters) =>
        (wp[0] + meters / MetersPerDegLat, wp[1]);

    [Test]
    [Arguments(0, 2)]
    [Arguments(3, 1)] // going back is allowed, to round a missed mark
    [Arguments(null, 0)] // no active leg known
    public async Task PressExactlyOnWaypoint_ReturnsIt_WhateverTheLeg(int? leg, int waypoint)
    {
        int? got = RouteWaypointHit.Resolve(Route, leg, Route[waypoint][0], Route[waypoint][1], Mpp)?.Index;
        await Assert.That(got).IsEqualTo(waypoint);
    }

    [Test]
    [Arguments(100.0, 2)] // a finger about 10 px beside the dot
    [Arguments(Reach - 1, 2)]
    [Arguments(Reach + 1, null)]
    [Arguments(300.0, null)] // the neighbours are further away still
    public async Task PressBesideAWaypoint_HitsWithinTheReach(double metresNorth, int? expected)
    {
        var (lat, lon) = NorthOf(Route[2], metresNorth);
        int? got = RouteWaypointHit.Resolve(Route, 0, lat, lon, Mpp)?.Index;
        await Assert.That(got).IsEqualTo(expected);
    }

    [Test]
    public async Task PressBetweenTwoWaypoints_NearerTheSecond_PicksTheNearer()
    {
        // At low zoom both discs overlap the press; the nearer one wins.
        double lat = Route[1][0] + (Route[2][0] - Route[1][0]) * 0.7;
        double lon = Route[1][1] + (Route[2][1] - Route[1][1]) * 0.7;
        int? got = RouteWaypointHit.Resolve(Route, 0, lat, lon, metersPerPixel: 100)?.Index;
        await Assert.That(got).IsEqualTo(2);
    }

    /// <summary>A day sail out of the harbour and back, by the same buoy both
    /// ways, the second time two decimetres off.</summary>
    [Test]
    [Arguments(null, 0, 1)]
    [Arguments(0, 0, 1)]
    [Arguments(1, 4, 1)]
    [Arguments(2, 4, 3)]
    [Arguments(4, 4, 1)]
    public async Task OnASpotTheRoutePassesTwice_TheOneStillAheadIsMeant(int? next, int harbour, int buoy)
    {
        double[][] dayTrip = [[48.00, 7.80], [48.01, 7.82], [48.02, 7.84], [48.010002, 7.82], [48.00, 7.80]];

        await Assert.That(RouteWaypointHit.Resolve(dayTrip, next, 48.00, 7.80, Mpp)?.Index).IsEqualTo(harbour);
        await Assert.That(RouteWaypointHit.Resolve(dayTrip, next, 48.01, 7.82, Mpp)?.Index).IsEqualTo(buoy);
    }

    /// <summary>Two waypoints about as far from the finger, one just out of its
    /// reach.</summary>
    [Test]
    public async Task AWaypointOutOfReach_DoesNotHideOneInReach()
    {
        const double mpp = 0.01;   // a reach of 0.24 m, less than what is one spot
        double[] north = [48.0 + 0.245 / MetersPerDegLat, 7.8], south = [48.0 - 0.238 / MetersPerDegLat, 7.8];

        await Assert.That(RouteWaypointHit.Resolve([north, south], null, 48.0, 7.8, mpp)?.Index).IsEqualTo(1);
    }

    [Test]
    public async Task WithoutAUsableRoute_ReturnsNull()
    {
        // The renderer draws nothing for a route of one point either.
        (string Case, double[][]? Route)[] routes =
        [
            ("no route", null),
            ("empty", []),
            ("one point", [[48.0, 7.8]]),
            ("malformed points only", [null!, [48.0]]),
        ];
        foreach (var (name, route) in routes)
            await Assert.That(RouteWaypointHit.Resolve(route, null, 48.0, 7.8, Mpp)).IsNull().Because(name);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task UnusableScale_ReturnsNull(double metersPerPixel)
    {
        int? got = RouteWaypointHit.Resolve(Route, 0, Route[2][0], Route[2][1], metersPerPixel)?.Index;
        await Assert.That(got).IsNull();
    }

    [Test]
    public async Task MalformedEntries_AreSkipped_NotThrown()
    {
        double[][] coords = [[48.00, 7.80], null!, [48.01], [48.02, 7.84]];
        int? got = RouteWaypointHit.Resolve(coords, 0, 48.02, 7.84, Mpp)?.Index;
        await Assert.That(got).IsEqualTo(3);
    }

    [Test]
    public async Task DistanceEqualToReach_IsAHit()
    {
        // Pick the scale from the measured distance so the boundary is exact.
        var (lat, lon) = NorthOf(Route[2], 200);
        double d = GeoMath.HaversineMeters(lat, lon, Route[2][0], Route[2][1]);
        int? got = RouteWaypointHit.Resolve(Route, 0, lat, lon, d / RouteWaypointHit.RadiusPx)?.Index;
        await Assert.That(got).IsEqualTo(2);
    }
}
