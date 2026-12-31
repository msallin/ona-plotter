using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>The work <see cref="RiverAreas"/> takes in one step; what it finds
/// is tested with <see cref="NameReader"/>.</summary>
public class RiverAreasTests
{
    // In the unit of the step, which counts a decoded point as one: 8 an area,
    // its points, and an eighth of them for its box and for each river in it.
    [Test]
    public async Task A_Step_Ends_Once_An_Areas_Points_And_Comparisons_Use_It_Up()
    {
        // A square with 800 corners.
        int[] ring = [.. Enumerable.Range(0, 800).SelectMany(i => (i / 200) switch
        {
            0 => new[] { i % 200, 0 },
            1 => [200, i % 200],
            2 => [200 - i % 200, 200],
            _ => [0, 200 - i % 200],
        })];
        byte[] tile = new MvtWriter().Layer("water", l => l.Polygon([ring]).Polygon([ring])).ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        // One in the areas, one far from them.
        var id = new TileId(14, 0, 0);
        TileName River(double x, double y) =>
            new(0, 0, new WorldPoint(x / 4096 / id.Dimension, y / 4096 / id.Dimension), NameClass.River, 0, 1, "");
        TileName[] rivers = [River(100, 100), River(3000, 3000)];
        const int oneArea = 8 + 800 + 2 * 800 / 8;
        bool IsDoneInOneStep(int work)
        {
            var areas = new RiverAreas();
            areas.Start(id, rivers);
            return areas.Continue(tile, index, work);
        }

        await Assert.That(IsDoneInOneStep(oneArea)).IsFalse();
        await Assert.That(IsDoneInOneStep(oneArea + 1)).IsTrue();
    }
}
