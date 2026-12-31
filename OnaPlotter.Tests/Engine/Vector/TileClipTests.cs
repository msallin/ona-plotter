using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="TileClip"/> on a tile of 100 units.</summary>
public class TileClipTests
{
    private const int Extent = 100;
    private const int Far = int.MaxValue;

    // The clipped ring as "x,y x,y".
    private static string Clip(params int[] ring)
    {
        var into = new double[2 * TileClip.MaxRingPoints(ring.Length / 2)];
        int count = TileClip.ClipRing(ring, Extent, into);
        return string.Join(" ", into.Take(2 * count).Chunk(2).Select(p => $"{p[0]},{p[1]}"));
    }

    private static string? Segment(double x0, double y0, double x1, double y1) =>
        TileClip.ClipSegment(ref x0, ref y0, ref x1, ref y1, Extent) ? $"{x0},{y0} {x1},{y1}" : null;

    [Test]
    public async Task A_Ring_In_The_Tile_Stays_As_It_Is() =>
        await Assert.That(Clip(0, 0, 100, 0, 50, 100)).IsEqualTo("0,0 100,0 50,100");

    [Test]
    public async Task A_Ring_Over_One_Edge_Is_Cut_There()
    {
        await Assert.That(Clip(-50, 20, 50, 20, 50, 60, -50, 60)).IsEqualTo("0,20 50,20 50,60 0,60");
        await Assert.That(Clip(50, 20, 150, 20, 150, 60, 50, 60)).IsEqualTo("50,20 100,20 100,60 50,60");
        await Assert.That(Clip(20, -50, 60, -50, 60, 50, 20, 50)).IsEqualTo("60,0 60,50 20,50 20,0");
        await Assert.That(Clip(20, 50, 60, 50, 60, 150, 20, 150)).IsEqualTo("20,50 60,50 60,100 20,100");
    }

    // The cut that closes the ring lands on its first point.
    [Test]
    public async Task A_Cut_Ring_Does_Not_End_With_The_Point_It_Starts_With() =>
        await Assert.That(Clip(0, 20, 50, 20, 50, 60, -50, 60, -50, 20)).IsEqualTo("0,20 50,20 50,60 0,60");

    [Test]
    public async Task A_Ring_Around_The_Tile_Becomes_The_Tile() =>
        await Assert.That(Clip(-9, -9, 109, -9, 109, 109, -9, 109)).IsEqualTo("100,0 100,100 0,100 0,0");

    [Test]
    public async Task A_Ring_Beside_The_Tile_Leaves_Nothing_To_Fill()
    {
        // One on each side, one past a corner that only its box touches, and
        // one that shares a point.
        int[][] beside =
        [
            [-20, 10, -10, 10, -10, 20], [110, 10, 120, 10, 120, 20], [10, -20, 20, -20, 20, -10], [10, 110, 20, 110, 20, 120],
            [-60, 40, 40, -60, -60, -60], [100, 50, 150, 40, 150, 60], [],
        ];
        foreach (int[] ring in beside)
        {
            int count = TileClip.ClipRing(ring, Extent, new double[2 * TileClip.MaxRingPoints(ring.Length / 2)]);
            await Assert.That(count).IsLessThan(3).Because(string.Join(",", ring));
        }
    }

    [Test]
    public async Task A_Ring_That_Leaves_Twice_Stays_One_Ring_Along_The_Edge()
    {
        // A U whose two legs reach over the south edge.
        await Assert.That(Clip(10, 50, 90, 50, 90, 150, 70, 150, 70, 70, 30, 70, 30, 150, 10, 150))
            .IsEqualTo("10,50 90,50 90,100 70,100 70,70 30,70 30,100 10,100");
    }

    [Test]
    public async Task The_Farthest_Rings_Are_Cut_To_The_Tile()
    {
        await Assert.That(Clip(-Far, -Far, Far, -Far, Far, Far, -Far, Far)).IsEqualTo("100,0 100,100 0,100 0,0");
        // Slanted ones: every point in the tile, those cut in on an edge
        // exactly.
        int[][] rings =
        [
            [-Far, -Far, Far, -Far + 1, 50, Far], [Far, 7, -Far, 9, -Far, 93, Far, 90], [int.MinValue, 50, 50, int.MinValue, Far, 50, 50, Far],
        ];
        foreach (int[] ring in rings)
        {
            var into = new double[2 * TileClip.MaxRingPoints(ring.Length / 2)];
            int count = TileClip.ClipRing(ring, Extent, into);
            await Assert.That(count).IsGreaterThanOrEqualTo(3);
            for (int i = 0; i < count; i++)
            {
                double x = into[2 * i], y = into[2 * i + 1];
                await Assert.That(x is >= 0 and <= Extent && y is >= 0 and <= Extent).IsTrue();
                await Assert.That(x is 0 or Extent || y is 0 or Extent).IsTrue().Because($"{x},{y}");
            }
        }
    }

    [Test]
    public async Task A_Ring_That_Zigzags_Over_The_Tile_Fits_The_Room_Asked_For()
    {
        // No point is in the tile and every edge leaves two.
        int[] ring = [.. Enumerable.Range(0, 90).SelectMany(i => new[] { i % 2 == 0 ? -10 : 110, 5 + i })];
        var into = new double[2 * TileClip.MaxRingPoints(90)];
        await Assert.That(TileClip.ClipRing(ring, Extent, into)).IsEqualTo(180);
    }

    [Test]
    [Arguments(10, 10, 90, 20, "10,10 90,20")]
    [Arguments(-50, 0, 50, 100, "0,50 50,100")]
    [Arguments(50, 50, 150, 50, "50,50 100,50")]
    [Arguments(50, 50, 50, -50, "50,50 50,0")]
    [Arguments(50, 150, 50, 50, "50,100 50,50")]
    [Arguments(-100, -100, 200, 200, "0,0 100,100")]
    [Arguments(0, -5, 0, 105, "0,0 0,100")]
    [Arguments(100, -5, 100, 105, "100,0 100,100")]
    [Arguments(-5, 100, 105, 100, "0,100 100,100")]
    [Arguments(-10, 10, -10, 90, null)]
    [Arguments(110, 10, 120, 90, null)]
    [Arguments(10, -10, 90, -1, null)]
    [Arguments(10, 101, 90, 110, null)]
    [Arguments(-60, 50, 50, -60, null)]
    [Arguments(-2147483648d, 50, 2147483647d, 50, "0,50 100,50")]
    public async Task A_Segment_Is_Cut_To_The_Tile(double x0, double y0, double x1, double y1, string? expected) =>
        await Assert.That(Segment(x0, y0, x1, y1)).IsEqualTo(expected);
}
