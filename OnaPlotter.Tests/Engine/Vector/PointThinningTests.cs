using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="PointThinning"/> on a tile of 100 units, to a distance
/// of 4.</summary>
public class PointThinningTests
{
    private static string Text(double[] points, int count) =>
        string.Join(" ", points.Take(2 * count).Chunk(2).Select(p => $"{p[0]},{p[1]}"));

    private static string Line(params double[] points) => Text(points, PointThinning.ThinLine(points, points.Length / 2, 4, 100));

    private static string Ring(params double[] points) => Text(points, PointThinning.ThinRing(points, points.Length / 2, 4, 100));

    [Test]
    public async Task Points_Near_The_Last_One_Kept_Go()
    {
        // 13 is near 10; 14 is not, 4 away; 17 is near 14 though not 10.
        await Assert.That(Line(10, 10, 13, 10, 14, 10, 17, 10, 50, 10)).IsEqualTo("10,10 14,10 50,10");
    }

    [Test]
    public async Task The_First_And_The_Last_Point_Stay() =>
        await Assert.That(Line(10, 10, 11, 10, 12, 10)).IsEqualTo("10,10 12,10");

    [Test]
    public async Task A_Point_On_The_Tiles_Edge_Stays() =>
        await Assert.That(Line(1, 1, 0, 1, 0, 0, 1, 0, 2, 1, 50, 50, 99, 99, 100, 99, 100, 100, 99, 100, 98, 99, 50, 50))
            .IsEqualTo("1,1 0,1 0,0 1,0 50,50 99,99 100,99 100,100 99,100 50,50");

    [Test]
    public async Task Short_Lines_Are_Left_Alone()
    {
        await Assert.That(Line()).IsEqualTo("");
        await Assert.That(Line(5, 5)).IsEqualTo("5,5");
        await Assert.That(Line(5, 5, 6, 6)).IsEqualTo("5,5 6,6");
    }

    [Test]
    public async Task A_Ring_Of_Less_Than_Three_Points_Is_None()
    {
        await Assert.That(Ring(10, 10, 12, 10, 12, 12, 10, 12)).IsEqualTo("");
        await Assert.That(Ring(10, 10, 50, 10, 51, 10, 50, 50)).IsEqualTo("10,10 50,10 50,50");
    }

    [Test]
    public async Task A_Distance_Of_None_Keeps_Every_Point() =>
        await Assert.That(PointThinning.ThinLine([5, 5, 5.1, 5, 5.2, 5], 3, 0, 100)).IsEqualTo(3);

    [Test]
    public async Task Half_A_Pixel_Is_Four_Units_Of_A_Common_Tile() =>
        await Assert.That(PointThinning.DistanceFor(0.5, 4096, 512)).IsEqualTo(4);
}
