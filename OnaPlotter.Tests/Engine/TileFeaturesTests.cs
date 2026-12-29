using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine;

/// <summary>Where a tile has an area, by <see cref="TileFeatures"/>: its places
/// are shares of its side, its gaps are told at 64 x 64 points.</summary>
public class TileFeaturesTests
{
    private const double Point = 1.0 / TileCoverage.Side;

    // Gaps at column 3 of rows 10 and 11, and in the last point of all.
    private static TileFeatures WithGaps()
    {
        var gaps = new ulong[TileCoverage.Side];
        gaps[10] = gaps[11] = 1UL << 3;
        gaps[63] = 1UL << 63;
        return new TileFeatures { Gaps = gaps };
    }

    [Test]
    // Down to the gap, in it, right after it, and beside it.
    [Arguments(3.5, 0.5, true, 10)]
    [Arguments(3.5, 10.0, false, 10.0)]
    [Arguments(3.5, 11.9, false, 11.9)]
    [Arguments(3.5, 12.0, true, 64)]
    [Arguments(2.9, 10.5, true, 64)]
    [Arguments(4.0, 10.5, true, 64)]
    // The last column and row, also for a place on the tile's far edge.
    [Arguments(63.5, 62.5, true, 63)]
    [Arguments(63.5, 63.5, false, 63.5)]
    [Arguments(64.0, 64.0, false, 64.0)]
    [Arguments(62.5, 64.0, true, 64)]
    public async Task A_Gap_Is_Where_Its_Points_Are(double column, double row, bool hasArea, double areaTo)
    {
        var tile = WithGaps();
        await Assert.That(tile.HasAreaAt(column * Point, row * Point)).IsEqualTo(hasArea);
        await Assert.That(tile.AreaTo(column * Point, row * Point)).IsEqualTo(areaTo * Point);
    }

    [Test]
    public async Task A_Tile_Without_Gaps_Has_An_Area_Everywhere()
    {
        var tile = new TileFeatures();
        await Assert.That(tile.HasAreaAt(0.5, 0.5)).IsTrue();
        await Assert.That(tile.AreaTo(0.5, 0.5)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Tile_That_Is_Not_Here_Has_No_Area_And_No_Known_Gap()
    {
        await Assert.That(TileFeatures.None.HasAreaAt(0.5, 0.5)).IsFalse();
        await Assert.That(TileFeatures.None.AreaTo(0.5, 0.5)).IsEqualTo(1);
    }
}
