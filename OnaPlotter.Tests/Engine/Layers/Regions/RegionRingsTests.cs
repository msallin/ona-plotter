using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine.Layers.Regions;

/// <summary><see cref="RegionRings"/> and <see cref="RegionCentroid"/>.</summary>
public class RegionRingsTests
{
    private static (double Lat, double Lon)[] Degrees(RegionRings rings, int i = 0) =>
        [.. rings[i].ToArray().Select(Projection.ToLatLon)];

    private static double WidthDeg(RegionRings rings)
    {
        var (min, max) = Polylines.Bounds(rings[0]);
        return (max.X - min.X) * 360;
    }

    [Test]
    public async Task A_Ring_Is_Closed_Once_Whether_Or_Not_It_Repeats_Its_First_Corner()
    {
        var rings = new RegionRings();
        rings.Read([[[1, 1], [1, 2], [2, 2]], [[1, 1], [1, 2], [2, 2], [1, 1]]]);

        await Assert.That(rings.Count).IsEqualTo(2);
        for (int i = 0; i < 2; i++)
        {
            await Assert.That(rings[i].Length).IsEqualTo(4);
            await Assert.That(rings[i][0]).IsEqualTo(rings[i][3]);
        }
        await Assert.That(rings.First.Length).IsEqualTo(3);
        await Assert.That(Degrees(rings)[1].Lon).IsEqualTo(2).Within(1e-9);
    }

    [Test]
    public async Task Edges_Take_The_Short_Way_Over_The_Antimeridian()
    {
        var rings = new RegionRings();
        foreach (var ring in new double[][][]
        {
            [[0, 179], [0, -179], [1, -179], [1, 179]],
            [[0, 179], [0, 181], [1, 181], [1, 179]],
            [[0, -181], [0, -179], [1, -179], [1, -181], [0, 179]],
        })
        {
            rings.Read([ring]);
            await Assert.That(rings.Count).IsEqualTo(1);
            await Assert.That(WidthDeg(rings)).IsEqualTo(2).Within(1e-6);
            await Assert.That(rings[0][0]).IsEqualTo(rings[0][^1]);
            await Assert.That(rings[0][0].X).IsBetween(0, 1);
        }
    }

    [Test]
    [Arguments(-180, 180)]
    [Arguments(0, 360)]
    public async Task A_Box_Round_The_World_Keeps_Its_Width(double west, double east)
    {
        var rings = new RegionRings();
        rings.Read([[[-5, west], [-5, east], [5, east], [5, west], [-5, west]]]);

        await Assert.That(rings.Count).IsEqualTo(1);
        await Assert.That(WidthDeg(rings)).IsEqualTo(360).Within(1e-6);
        await Assert.That(rings[0][0]).IsEqualTo(rings[0][^1]);
    }

    [Test]
    public async Task A_Ring_Round_A_Pole_Is_Read_As_Given_And_Closed()
    {
        // Eastward round the pole in 60 degree steps: the last corner is
        // 300 degrees from the first on the plane.
        var rings = new RegionRings();
        rings.Read([[[80, -180], [80, -120], [80, -60], [80, 0], [80, 60], [80, 120]]]);

        await Assert.That(rings.Count).IsEqualTo(1);
        await Assert.That(rings[0][0]).IsEqualTo(rings[0][^1]);
        await Assert.That(WidthDeg(rings)).IsEqualTo(300).Within(1e-6);
    }

    [Test]
    public async Task Rings_That_Cannot_Be_Read_Are_Counted_And_The_Rest_Kept()
    {
        double[][] good = [[1, 1], [1, 2], [2, 2]];
        var rings = new RegionRings();
        rings.Read([
            null!, [], [[1, 1]], [[1, 1], [1, 1], [1, 1]], [[1, 1], null!, [2, 2]], [[1, 1], [1], [2, 2]],
            [[1, 1], [double.PositiveInfinity, 2], [2, 2]], [[1, 1], [1, double.NaN], [2, 2]],
            // More than two turns round the world.
            [[1, 0], [1, 170], [1, 340], [1, 510], [1, 680], [2, 850]],
            good, [[1, 1], [2, 2]]]);

        await Assert.That(rings.Count).IsEqualTo(2);
        await Assert.That(rings.Dropped).IsEqualTo(9);
        rings.Read([good]);
        await Assert.That((rings.Count, rings.Dropped, rings.First.Length)).IsEqualTo((1, 0, 3));
    }

    [Test]
    public async Task A_Ring_Left_Out_After_It_Was_Read_Leaves_The_Others_As_They_Are()
    {
        var rings = new RegionRings();
        rings.Read([[[1, 1], [1, 2], [2, 2]], [[5, 5], [5, 5], [5, 5]], [[3, 3], [3, 4], [4, 4]]]);

        await Assert.That((rings.Count, rings.Dropped)).IsEqualTo((2, 1));
        for (int i = 0; i < 2; i++)
        {
            await Assert.That(rings[i].Length).IsEqualTo(4);
            await Assert.That(rings[i][0]).IsEqualTo(rings[i][3]);
            await Assert.That(Degrees(rings, i)[0].Lat).IsEqualTo(1 + 2 * i).Within(1e-9);
        }
    }

    // --- The centroid --------------------------------------------------------------------------

    private static (double Lat, double Lon) CentroidOf(params double[][] ring) => RegionCentroid.Of(ring);

    [Test]
    public async Task The_Centroid_Is_The_Areas_Not_The_Corners()
    {
        // An L of three unit squares, one arm's edge cut into pieces: the
        // area centroid is (5/6, 5/6), not the corners' mean.
        var (lat, lon) = CentroidOf([0, 0], [0, 0.5], [0, 1], [0, 1.5], [0, 2], [1, 2], [1, 1], [2, 1], [2, 0]);
        await Assert.That(lat).IsEqualTo(5 / 6d).Within(1e-9);
        await Assert.That(lon).IsEqualTo(5 / 6d).Within(1e-9);
        // The last corner on the first one's latitude counts like any other.
        var square = CentroidOf([0, 0], [1, 0], [1, 1], [0, 1]);
        await Assert.That(square.Lon).IsEqualTo(0.5).Within(1e-9);
        // Neither the winding nor a repeated first corner matters.
        (lat, lon) = CentroidOf([2, 0], [2, 1], [1, 1], [1, 2], [0, 2], [0, 0], [2, 0]);
        await Assert.That(lat).IsEqualTo(5 / 6d).Within(1e-9);
        await Assert.That(lon).IsEqualTo(5 / 6d).Within(1e-9);
    }

    [Test]
    public async Task A_Ring_Without_Area_Or_With_Cancelling_Lobes_Has_Its_Corners_Mean()
    {
        var line = CentroidOf([1, 1], [1, 3], [1, 1]);
        await Assert.That(line.Lat).IsEqualTo(1).Within(1e-9);
        await Assert.That(line.Lon).IsEqualTo(2).Within(1e-9);

        // A bow tie with one lobe a little larger: the signed areas nearly
        // cancel and the area centroid lies far away.
        var (lat, lon) = CentroidOf([0, 0], [1, 1], [0, 1], [1.01, 0]);
        await Assert.That(lat).IsBetween(0, 1.01);
        await Assert.That(lon).IsBetween(0, 1);
        // Its area's centroid is north of the ring: the corners' mean again.
        (lat, lon) = CentroidOf([0, 0], [0, 10], [10, 0], [10, 11]);
        await Assert.That(lat).IsEqualTo(5).Within(1e-9);
        await Assert.That(lon).IsEqualTo(5.25).Within(1e-9);
        // The same tie on its side: far off by its latitude alone.
        (lat, lon) = CentroidOf([0, 0], [1, 1], [1, 0], [0, 1.01]);
        await Assert.That(lat).IsBetween(0, 1);
        await Assert.That(lon).IsBetween(0, 1.01);
    }

    [Test]
    public async Task A_Centroid_Over_The_Antimeridian_Is_In_The_Ring()
    {
        var (lat, lon) = CentroidOf([-1, 179], [-1, -179], [1, -179], [1, 179]);
        await Assert.That(lat).IsEqualTo(0).Within(1e-9);
        await Assert.That(lon).IsEqualTo(180).Within(1e-9);
    }

    [Test]
    public async Task A_Small_Ring_Far_From_The_Zero_Meridian_Keeps_Its_Centroid()
    {
        var (lat, lon) = CentroidOf([-41, 174], [-41, 174.00001], [-40.99999, 174.00001], [-40.99999, 174]);
        await Assert.That(lat).IsEqualTo(-40.999995).Within(1e-9);
        await Assert.That(lon).IsEqualTo(174.000005).Within(1e-9);
    }

    // Rings whose edges cross, so their area centroid lies on a side of the
    // box round them: still taken, and not the corners' mean.
    [Test]
    [Arguments(new double[] { 0, 0, 0, 2, 1, 0, 1, 1 }, 0.0, 1.0)]
    [Arguments(new double[] { 0, 0, 0, 1, 1, 0, 1, 2 }, 1.0, 1.0)]
    [Arguments(new double[] { 0, 0, 1, 1, 0, 1, 2, 0 }, 1.0, 0.0)]
    [Arguments(new double[] { 0, 0, 1, 0, 0, 1, 2, 1 }, 1.0, 1.0)]
    public async Task A_Centroid_On_The_Box_Of_Its_Ring_Is_Taken(double[] corners, double lat, double lon)
        => await Assert.That(RegionCentroid.Of([.. corners.Chunk(2)])).IsEqualTo((lat, lon));
}
