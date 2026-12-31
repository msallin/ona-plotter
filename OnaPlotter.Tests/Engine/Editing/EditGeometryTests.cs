using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// <see cref="EditGeometry"/>: the nearest-leg pick the sessions insert
/// by (the point-to-segment rule under it is pinned in
/// <c>SegmentMathTests</c>), and the finite-coordinate guard.
/// </summary>
public class EditGeometryTests
{
    private readonly record struct V(double Lat, double Lon) : IGeoVertex;

    [Test]
    public async Task NearestLeg_PicksTheCloserOfTwo()
    {
        // The documented example: a tap north of the second leg.
        V[] route = [new(0, 0), new(0, 1), new(0, 2)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, 0.1, 1.6)).IsEqualTo(1);
        await Assert.That(EditGeometry.NearestLeg<V>(route, -0.1, 0.4)).IsEqualTo(0);
    }

    [Test]
    public async Task NearestLeg_TapNearestASharedVertexPicksTheLegArrivingAtIt()
    {
        // A peak at B; the tap is north of B, so the nearest point of both
        // legs is B itself. The distances tie exactly and the lower leg wins.
        V[] route = [new(60.0, 24.0), new(60.3, 24.7), new(60.0, 25.4)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, 60.5, 24.7)).IsEqualTo(0);
        WorldPoint a = Projection.ToWorld(60.0, 24.0), b = Projection.ToWorld(60.3, 24.7);
        WorldPoint c = Projection.ToWorld(60.0, 25.4), p = Projection.ToWorld(60.5, 24.7);
        await Assert.That(SegmentMath.DistanceSquaredToSegment(p, a, b))
            .IsEqualTo(SegmentMath.DistanceSquaredToSegment(p, b, c));
    }

    // From the date line up to 80 N: a tap on the equator lies past the leg's
    // far side, nearer to where it starts in the next world.
    [Test]
    public async Task NearestLeg_CountsALongLegInTheWorldCopyItIsNearestIn()
    {
        V[] route = [new(0, -180), new(80.8, -36), new(80.8, 0)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, 0, 36)).IsEqualTo(0);
    }

    [Test]
    public async Task NearestLeg_TwoVerticesIsLegZero()
    {
        V[] route = [new(60, 24), new(60, 25)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, 0, 0)).IsEqualTo(0);
    }

    [Test]
    [Arguments(179.97)]
    [Arguments(-179.97)]
    public async Task NearestLeg_TakesALegOverTheDateLineTheShortWayRound(double tapLon)
    {
        // The second leg crosses the date line under the tap; the first is
        // nearer only to a leg drawn the long way round.
        V[] route = [new(-17.5, 179.9), new(-17.0, 179.9), new(-17.0, -179.9)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, -17.02, tapLon)).IsEqualTo(1);
    }

    [Test]
    [Arguments(1.6 + 720, 1)]
    [Arguments(0.4 + 720, 0)]
    [Arguments(0.4 - 720, 0)]
    public async Task NearestLeg_FindsTheSameLegForATapGivenWorldsAway(double lon, int leg)
    {
        // Longitudes are not wrapped: two turns of the globe on, the same place.
        V[] route = [new(0, 0), new(0, 1), new(0, 2)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, 0.1, lon)).IsEqualTo(leg);
    }

    [Test]
    public async Task NearestLeg_FindsALongSlantedLegWhoseNearEndLiesInTheNextCopy()
    {
        // Across most of an ocean, from far north to far south; the tap is
        // nearer its southern end going on east than any part of it going back.
        V[] route = [new(84, 90), new(-84, -92), new(-84, -100)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, -84, 17)).IsEqualTo(0);
    }

    [Test]
    public async Task NearestLeg_JudgesInMercatorNotDegrees()
    {
        // At 60 N a degree of longitude is half a degree of latitude on the
        // chart. The tap is 0.3 deg east of the meridian leg and 0.2 deg
        // north of the parallel leg: nearer the meridian on screen.
        V[] route = [new(61, 24), new(60, 24), new(60, 26)];
        await Assert.That(EditGeometry.NearestLeg<V>(route, 60.2, 24.3)).IsEqualTo(0);
    }

    [Test]
    public async Task RequireFinite_RefusesNaNAndInfinity()
    {
        await Assert.That(() => EditGeometry.RequireFinite(double.NaN, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => EditGeometry.RequireFinite(0, double.PositiveInfinity)).Throws<ArgumentOutOfRangeException>();
        EditGeometry.RequireFinite(-90, 180);
    }
}
