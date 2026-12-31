using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the contract of the RDP polyline simplifier used by the
/// "save trip as route" path. Behaviour invariants checked:
/// endpoints always survive, collinear runs collapse, sharp turns
/// are preserved, tolerance scales the aggression. The realistic-
/// track test guards against a regression where a future refactor
/// silently halves the reduction ratio.
/// </summary>
public class RouteSimplifyTests
{
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Rdp_FewerThanThreePoints_AreReturned(int count)
    {
        double[][] points = [.. new[] { new[] { 47.4, 8.5 }, [47.5, 8.6] }.Take(count)];

        await Assert.That(RouteSimplify.Rdp(points, 10)).IsEquivalentTo(points);
    }

    [Test]
    public async Task Rdp_StraightLine_CollapsesToEndpoints()
    {
        // 11 collinear points along a north-east diagonal. Any non-
        // zero tolerance should drop every intermediate point because
        // the perpendicular distance is mathematically zero.
        var input = new List<double[]>();
        for (int i = 0; i <= 10; i++)
        {
            input.Add([47.4 + 0.001 * i, 8.5 + 0.001 * i]);
        }

        var result = RouteSimplify.Rdp(input, 1.0);

        await Assert.That(result.Count).IsEqualTo(2);
        await Assert.That(result[0][0]).IsEqualTo(47.4);
        await Assert.That(result[^1][0]).IsEqualTo(47.41);
    }

    [Test]
    [Arguments(47.4, 8.5, 47.5, 8.7, 47.6, 8.5, 0.0)] // 22 km off the chord, zero tolerance
    [Arguments(-17.00, 179.99, -17.00, -179.99, -17.02, -179.99, 10.0)] // a corner across the antimeridian
    // Out ~760 m east and back to ~76 m on one parallel: the turnaround lies on
    // the line through the chord, but far from the chord itself.
    [Arguments(47.0, 8.000, 47.0, 8.010, 47.0, 8.001, 10.0)]
    public async Task Rdp_APointOffTheChord_IsKept(
        double lat1, double lon1, double lat2, double lon2, double lat3, double lon3, double toleranceM)
    {
        var result = RouteSimplify.Rdp([[lat1, lon1], [lat2, lon2], [lat3, lon3]], toleranceM);

        await Assert.That(result.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Rdp_TenMeterToleranceOnGpsNoiseTrack_ReducesAtLeast70Percent()
    {
        // Realistic motoring scenario: a near-straight 1 nm leg sampled
        // every ~10 m with ~3 m of zero-mean Gaussian-ish noise (modelled
        // here as a deterministic sinusoid for reproducibility). At 10 m
        // tolerance the helm expects the noise to collapse aggressively
        // - a small handful of waypoints should suffice.
        var input = new List<double[]>();
        const int n = 200;
        // 1 nm east of 47.4 / 8.5 ~= +0.027 deg lon at that latitude.
        for (int i = 0; i < n; i++)
        {
            double frac = i / (double)(n - 1);
            double lon = 8.5 + 0.027 * frac;
            // Add a 3 m perpendicular wiggle (~ +/-0.00003 deg lat).
            double wiggle = 0.000027 * Math.Sin(i * 0.7);
            input.Add([47.4 + wiggle, lon]);
        }

        var result = RouteSimplify.Rdp(input, 10.0);

        // 70 % is the floor we want to guarantee; in practice this
        // scenario reduces to under 10 points (>95 %).
        double ratio = 1.0 - (result.Count / (double)n);
        await Assert.That(ratio).IsGreaterThan(0.70);
        // Endpoints must survive untouched.
        await Assert.That(result[0]).IsEquivalentTo(input[0]);
        await Assert.That(result[^1]).IsEquivalentTo(input[^1]);
    }

    [Test]
    [Arguments(-1d)]
    [Arguments(double.NaN)]
    public async Task Rdp_UnusableTolerance_Throws(double tolerance)
    {
        await Assert.That(() => RouteSimplify.Rdp([[0, 0], [1, 1]], tolerance))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Rdp_DoesNotMutateInput()
    {
        List<double[]> input =
        [
            [47.4, 8.5],
            [47.5, 8.6],
            [47.6, 8.7],
        ];

        _ = RouteSimplify.Rdp(input, 10);

        await Assert.That(input.Count).IsEqualTo(3);
    }
    [Test]
    public async Task Rdp_StraightLineAcrossAntimeridian_CollapsesToEndpoints()
    {
        // Diagonal line whose longitudes wrap from +179.x to -179.x
        // mid-line (unwrapped lon 179.990 .. 180.010, lat rising in
        // step). Without unwrapping, the projection sees a ~360 degree
        // jump, the chord swings far off the true line, and the middle
        // points survive.
        List<double[]> input =
        [
            [-17.000, 179.990],
            [-16.995, 179.995],
            [-16.985, -179.995],
            [-16.980, -179.990],
        ];

        var result = RouteSimplify.Rdp(input, 10);

        await Assert.That(result.Count).IsEqualTo(2);
        await Assert.That(result[0]).IsSameReferenceAs(input[0]);
        await Assert.That(result[1]).IsSameReferenceAs(input[3]);
    }

    [Test]
    public async Task Rdp_LargeTrack_CompletesWithoutRecursionLimits()
    {
        // A zigzag with a 1 km tooth tip every 10 points: every split is at
        // the next tip, 2000 deep. Every tip must survive; everything
        // between collapses.
        const int n = 20_000;
        var input = new List<double[]>(n);
        for (int i = 0; i < n; i++)
        {
            int phase = i % 20;
            double off = (phase <= 10 ? phase : 20 - phase) * 0.001;
            input.Add([10.0 + off, 20.0 + i * 0.0001]);
        }

        var result = RouteSimplify.Rdp(input, 10);

        // Endpoints plus one tip per 10-point half-tooth.
        await Assert.That(result.Count).IsEqualTo(n / 10 + 1);
    }

    /// <summary>At 60 degrees north a degree of longitude is half as long: the
    /// point is 9.5 m off the line, not 19.</summary>
    [Test]
    public async Task Rdp_MeasuresEastAndWestAtTheLatitudeOfTheTrack()
    {
        var result = RouteSimplify.Rdp([[60.0, 8.0], [60.005, 8.00017], [60.01, 8.0]], 10);

        await Assert.That(result.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Rdp_ACornerBeforeTheFarthestPoint_IsKeptToo()
    {
        double[][] track = [[47.0, 8.0], [47.0, 8.005], [47.01, 8.005], [47.01, 8.02]];

        var result = RouteSimplify.Rdp(track, 10);

        await Assert.That(result).IsEquivalentTo(track);
    }

    [Test]
    [Arguments(47.00005, 8.0, 2)]
    [Arguments(47.0, 8.00005, 2)]
    [Arguments(47.001, 8.0, 3)]
    [Arguments(47.0, 8.001, 3)]
    public async Task Rdp_WhatATrackEndingWhereItBeganWentAwayBy_IsMeasuredFromThatPoint(double lat, double lon, int points)
    {
        var result = RouteSimplify.Rdp([[47.0, 8.0], [lat, lon], [47.0, 8.0]], 10);

        await Assert.That(result.Count).IsEqualTo(points);
    }

    [Test]
    public async Task Rdp_APointRepeated_IsDroppedAlsoWithoutAnyTolerance()
    {
        var result = RouteSimplify.Rdp([[47.0, 8.0], [47.0, 8.0], [47.01, 8.0]], 0);

        await Assert.That(result.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Rdp_ATrackThatEndsWhereItBegan_KeepsWhatLiesOffThatPoint()
    {
        double[][] track = [[47.0, 8.0], [47.00001, 8.0], [47.01, 8.0], [47.0, 8.0]];

        var result = RouteSimplify.Rdp(track, 10);

        await Assert.That(result).IsEquivalentTo(new[] { track[0], track[2], track[3] });
    }
}
