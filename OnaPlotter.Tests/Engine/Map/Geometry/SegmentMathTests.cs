using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="SegmentMath.DistanceSquaredToSegment"/>, case for case the
/// oracle in <c>wwwroot/js/geomPixels.test.js</c> (squared here): the
/// route editor and the hit tester pick "the segment nearest the tap"
/// with it, so a flipped clamp would insert a vertex on the wrong leg or
/// open the wrong route.
/// </summary>
public class SegmentMathTests
{
    private const double Eps = 1e-9;

    private static double D2(double px, double py, double ax, double ay, double bx, double by) =>
        SegmentMath.DistanceSquaredToSegment(new WorldPoint(px, py), new WorldPoint(ax, ay), new WorldPoint(bx, by));

    [Test]
    [Arguments(5.0, 3.0, 0.0, 0.0, 10.0, 0.0, 9.0)]        // foot inside, horizontal
    [Arguments(4.0, 5.0, 0.0, 0.0, 0.0, 10.0, 16.0)]       // foot inside, vertical
    [Arguments(10.0, 0.0, 0.0, 0.0, 10.0, 10.0, 50.0)]     // foot inside, 45 degrees
    [Arguments(5.0, 0.0, 0.0, 0.0, 10.0, 0.0, 0.0)]        // on the segment
    [Arguments(-3.0, 4.0, 0.0, 0.0, 10.0, 0.0, 25.0)]      // past a
    [Arguments(13.0, 4.0, 0.0, 0.0, 10.0, 0.0, 25.0)]      // past b
    [Arguments(0.0, 0.0, 0.0, 0.0, 10.0, 0.0, 0.0)]        // at a
    [Arguments(10.0, 0.0, 0.0, 0.0, 10.0, 0.0, 0.0)]       // at b
    [Arguments(8.0, 9.0, 5.0, 5.0, 5.0, 5.0, 25.0)]        // zero-length segment
    [Arguments(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0)]         // zero-length at the probe
    public async Task MatchesThePixelOracle(double px, double py, double ax, double ay, double bx, double by, double expected)
    {
        double d2 = D2(px, py, ax, ay, bx, by);
        await Assert.That(double.IsNaN(d2)).IsFalse();
        await Assert.That(Math.Abs(d2 - expected)).IsLessThan(Eps);
    }

    [Test]
    public async Task PicksTheNearerOfTwoSegments()
    {
        // The oracle's use case: a tap at (5, 3) between legs at y 0
        // (3 away) and y 7 (4 away).
        double toA = D2(5, 3, 0, 0, 10, 0);
        double toB = D2(5, 3, 0, 7, 10, 7);
        await Assert.That(toA).IsLessThan(toB);
        await Assert.That(Math.Abs(toA - 9)).IsLessThan(Eps);
        await Assert.That(Math.Abs(toB - 16)).IsLessThan(Eps);
    }

    [Test]
    public async Task PastAnEnd_IsExactlyThatEnd_NotAPlusOneTimesTheLeg()
    {
        // 0.2 + (0.9 - 0.2) rounds to 0.8999999999999999: a foot clamped
        // through t would sit off b. Past b the distance is to b, exactly.
        var a = new WorldPoint(0.2, 0.2);
        var b = new WorldPoint(0.9, 0.9);
        var p = new WorldPoint(1.5, 0.9);
        await Assert.That(SegmentMath.DistanceSquaredToSegment(p, a, b)).IsEqualTo((1.5 - 0.9) * (1.5 - 0.9));
    }

    [Test]
    public async Task PastAnEnd_IsExactlyThatEnd_SoSharedVertexTiesAreExact()
    {
        // Legs a-b and b-c meet at b; a probe whose foot lies past b on
        // both is exactly as far from each.
        var a = new WorldPoint(0.1, 0.3);
        var b = new WorldPoint(0.1 + 1e-5, 0.3 - 3e-6);
        var c = new WorldPoint(0.1 + 2e-5, 0.3);
        var p = new WorldPoint(b.X, b.Y - 1e-5);
        await Assert.That(SegmentMath.DistanceSquaredToSegment(p, a, b)).IsEqualTo(SegmentMath.DistanceSquaredToSegment(p, b, c));
    }
}
