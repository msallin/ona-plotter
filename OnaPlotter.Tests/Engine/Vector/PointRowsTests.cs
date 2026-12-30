using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>The points of a square by <see cref="PointRows"/>: what a coarser
/// tile takes of them, and how they lie together.</summary>
public class PointRowsTests
{
    private const int Side = TileCoverage.Side;

    private static ulong[] Rows(ulong all) => [.. Enumerable.Repeat(all, Side)];

    // Bits from one on, so many.
    private static ulong Bits(int from, int count) => (count == Side ? ulong.MaxValue : (1UL << count) - 1) << from;

    // A tile with one gap of a point, and what is left open in the square at a
    // place of it.
    private static (ulong[] Open, ulong[] Taken, bool IsAll) Take(int gapColumn, int gapRow, int levels, int x, int y)
    {
        var gaps = Rows(0);
        gaps[gapRow] = 1UL << gapColumn;
        ulong[] open = Rows(ulong.MaxValue), taken = Rows(0);
        return (open, taken, PointRows.Take(gaps, levels, x, y, open, taken));
    }

    [Test]
    [Arguments(0, 0, 0, 5, 1)]
    // In a quarter of the tile, a sixteenth, and one point of it.
    [Arguments(1, 1, 1, 10, 2)]
    [Arguments(2, 2, 3, 20, 4)]
    [Arguments(6, 37, 37, 0, 64)]
    public async Task A_Gap_Of_A_Coarser_Tile_Is_Stretched(int levels, int x, int y, int from, int size)
    {
        // The gap lies in the square, so many of its own points from the corner.
        int column = (x * Side + from) >> levels, row = (y * Side + from) >> levels;
        var (open, taken, isAll) = Take(column, row, levels, x, y);

        await Assert.That(isAll).IsFalse();
        var expected = Rows(0);
        for (int i = from; i < from + size; i++) expected[i] = Bits(from, size);
        await Assert.That(open.SequenceEqual(expected)).IsTrue();
        await Assert.That(taken.SequenceEqual(expected.Select(r => ~r))).IsTrue();
    }

    [Test]
    [Arguments(1, 1, 0)]
    // The square is one point of the tile, in the gap's row.
    [Arguments(6, 10, 3)]
    public async Task A_Gap_Outside_The_Square_Leaves_Nothing_Open(int levels, int x, int y)
    {
        var (open, taken, isAll) = Take(gapColumn: 3, gapRow: 3, levels, x, y);
        await Assert.That(isAll).IsTrue();
        await Assert.That(open.All(r => r == 0) && taken.All(r => r == ulong.MaxValue)).IsTrue();
    }

    [Test]
    public async Task A_Tile_Without_Gaps_Takes_Only_What_Was_Open()
    {
        ulong[] open = Rows(Bits(8, 4)), taken = Rows(ulong.MaxValue);
        await Assert.That(PointRows.Take([], 2, 1, 1, open, taken)).IsTrue();
        await Assert.That(taken.SequenceEqual(Rows(Bits(8, 4)))).IsTrue();
    }

    private static List<PointRun> Runs(ulong bits)
    {
        var runs = new List<PointRun>();
        foreach (var run in PointRows.RunsOf(bits)) runs.Add(run);
        return runs;
    }

    [Test]
    public async Task Runs_Go_From_The_Lowest_Bit_To_The_Last()
    {
        await Assert.That(Runs(0)).IsEmpty();
        await Assert.That(Runs(ulong.MaxValue)).IsEquivalentTo([new PointRun(0, 64)]);
        await Assert.That(Runs(Bits(63, 1))).IsEquivalentTo([new PointRun(63, 1)]);
        await Assert.That(Runs(Bits(0, 1) | Bits(5, 3) | Bits(60, 4))).IsEquivalentTo([new PointRun(0, 1), new(5, 3), new(60, 4)]);
    }

    private static List<PointBlock> Blocks(ulong[] rows)
    {
        var blocks = new List<PointBlock>();
        foreach (var block in PointRows.BlocksOf(rows)) blocks.Add(block);
        return blocks;
    }

    [Test]
    public async Task Rows_That_Are_The_Same_Are_One_Block_For_Each_Run()
    {
        await Assert.That(Blocks(Rows(0))).IsEmpty();
        await Assert.That(Blocks(Rows(ulong.MaxValue))).IsEquivalentTo([new PointBlock(0, 0, 64, 64)]);

        var rows = Rows(0);
        rows[2] = rows[3] = Bits(1, 2) | Bits(10, 5);
        rows[4] = Bits(1, 2);
        rows[63] = Bits(63, 1);
        await Assert.That(Blocks(rows)).IsEquivalentTo(
            [new PointBlock(1, 2, 2, 2), new(10, 2, 5, 2), new(1, 4, 2, 1), new(63, 63, 1, 1)]);
    }

    [Test]
    public async Task A_Column_Has_The_Northernmost_Point_Lowest()
    {
        var rows = Rows(0);
        rows[0] = rows[62] = Bits(7, 1);
        rows[1] = Bits(8, 1);
        await Assert.That(PointRows.Column(rows, 7)).IsEqualTo(1UL | 1UL << 62);
    }
}
