using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="LabelGrid"/>: the overlap rule (touching is not overlapping),
/// queries across cells and off the viewport, the owner exclusion, leaders
/// as thin segments, the column query the Danger search sweeps, and reset.
/// </summary>
public class LabelGridTests
{
    private static LabelGrid Grid(params LabelBox[] boxes)
    {
        var grid = new LabelGrid();
        grid.Reset(1366, 1024);
        foreach (var b in boxes) grid.Add(b);
        return grid;
    }

    private static BlockedInterval[] Column(LabelGrid grid, double left, double right, double top, double bottom)
    {
        BlockedInterval[] into = [];
        int count = grid.AddBlockedInColumn(left, right, top, bottom, ref into, 0);
        return into[..count];
    }

    [Test]
    [Arguments(0.0, 0.0, 10.0, 10.0, true)]       // the same box
    [Arguments(9.99, 0.0, 20.0, 10.0, true)]
    [Arguments(10.0, 0.0, 20.0, 10.0, false)]     // shares the right edge
    [Arguments(0.0, 10.0, 10.0, 20.0, false)]     // shares the bottom edge
    [Arguments(10.0, 10.0, 20.0, 20.0, false)]    // shares a corner
    [Arguments(2.0, 2.0, 3.0, 3.0, true)]         // inside
    [Arguments(-5.0, -5.0, 15.0, 15.0, true)]     // around
    public async Task Overlaps_SharedInterior_NotSharedEdges(double l, double t, double r, double b, bool expected)
    {
        var a = new LabelBox(0, 0, 10, 10, 0);
        var other = new LabelBox(l, t, r, b, 1);
        await Assert.That(a.Overlaps(other)).IsEqualTo(expected);
        await Assert.That(other.Overlaps(a)).IsEqualTo(expected);
        await Assert.That(Grid(a).Overlaps(other, ignoreOwner: -1)).IsEqualTo(expected);
    }

    [Test]
    public async Task Query_FindsABoxSpanningManyCells_FromAnyOfThem()
    {
        var grid = Grid(new LabelBox(10, 10, 600, 300, 0));
        await Assert.That(grid.Overlaps(new LabelBox(500, 250, 510, 260, 1), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(11, 11, 12, 12, 1), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(601, 10, 700, 300, 1), -1)).IsFalse();
    }

    [Test]
    public async Task OffViewportBoxes_ClampToTheEdgeCells_AndStillCollide()
    {
        // Far below and far left (an off-screen Danger stack); also values
        // that would overflow an int cell index.
        var grid = Grid(new LabelBox(-1e12, 5000, -1e12 + 50, 5014, 0), new LabelBox(1e300, -1e300, double.MaxValue, 0, 1));
        await Assert.That(grid.Overlaps(new LabelBox(-1e12 + 40, 5010, -1e12 + 90, 5020, 2), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(-1e12 + 51, 5000, -1e12 + 90, 5014, 2), -1)).IsFalse();
        await Assert.That(grid.Overlaps(new LabelBox(1e301, -1e299, 1e302, -1, 2), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(10, 10, 20, 20, 2), -1)).IsFalse();
    }

    [Test]
    public async Task IgnoreOwner_LeavesOutOnlyThatOwnersBoxes()
    {
        var grid = Grid(new LabelBox(0, 0, 10, 10, 7), new LabelBox(100, 0, 110, 10, 8));
        await Assert.That(grid.Overlaps(new LabelBox(5, 5, 6, 6, 7), ignoreOwner: 7)).IsFalse();
        await Assert.That(grid.Overlaps(new LabelBox(5, 5, 105, 6, 7), ignoreOwner: 7)).IsTrue();
    }

    [Test]
    public async Task AddBlockedInColumn_BoxesThatOverlapTheColumn()
    {
        // Column x 10..60: boxes at x 0..50 and 40..90 overlap it, one at
        // x 60..80 only touches its edge, one far right does not.
        var grid = Grid(
            new LabelBox(40, 90, 90, 130, 1),
            new LabelBox(0, 100, 50, 114, 0),
            new LabelBox(60, 0, 80, 500, 2),
            new LabelBox(200, 0, 250, 500, 3));
        await Assert.That(Column(grid, 10, 60, 0, 1024)).IsEquivalentTo(
            [new BlockedInterval(90, 130), new BlockedInterval(100, 114)]);
    }

    [Test]
    public async Task AddBlockedInColumn_SegmentBlocksItsStretchInsideTheColumn_PlusClearance()
    {
        // A leader from (0, 0) to (100, 100); the column x 40..60 sees the
        // part between x 39 and 61 (the clearance either side): y 39..61,
        // widened by the clearance to 38..62.
        var grid = Grid(LabelBox.Segment(0, 0, 100, 100, 0), LabelBox.Segment(100, 0, 100, 40, 1));
        var blocked = Column(grid, 40, 60, 0, 1024);
        double c = LabelGrid.SegmentClearancePx;
        await Assert.That(blocked.Length).IsEqualTo(1);
        await Assert.That(blocked[0].Start).IsEqualTo(40 - 2 * c).Within(1e-9);
        await Assert.That(blocked[0].End).IsEqualTo(60 + 2 * c).Within(1e-9);
        // A vertical segment blocks a column it lies in, by its length.
        var vertical = Column(grid, 90, 110, -10, 1024);
        await Assert.That(vertical.Any(b => b.Start == 0 - c && b.End == 40 + c)).IsTrue();
    }

    [Test]
    public async Task AddBlockedInColumn_AppendsFromTheCount_ThroughGrowth()
    {
        // One array filled from several grids: what is in it stays, an empty
        // grid adds nothing, and 40 stretches outgrow it.
        var into = new[] { new BlockedInterval(1, 2) };
        var full = new LabelGrid();
        full.Reset(1366, 1024);
        for (int i = 0; i < 40; i++) full.Add(new LabelBox(0, 20 * i, 10, 20 * i + 10, i));

        int count = Grid().AddBlockedInColumn(0, 10, 0, 1024, ref into, 1);
        await Assert.That(count).IsEqualTo(1);
        count = full.AddBlockedInColumn(0, 10, 0, 1024, ref into, count);

        await Assert.That(count).IsEqualTo(41);
        await Assert.That(into[0]).IsEqualTo(new BlockedInterval(1, 2));
        await Assert.That(into[1..count].Select(b => b.Start).Order()).IsEquivalentTo(
            Enumerable.Range(0, 40).Select(i => 20.0 * i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0.0, 5.0, 10.0, 5.0, true)]       // straight through
    [Arguments(0.0, 0.0, 10.0, 0.0, false)]      // along the top edge only
    [Arguments(0.0, -5.0, 10.0, -1.0, false)]    // above
    [Arguments(3.0, 3.0, 3.0, 3.0, true)]        // a point inside
    [Arguments(2.0, 3.0, 2.0, 3.0, false)]       // a point on the left edge
    [Arguments(-10.0, 20.0, 20.0, -10.0, true)]  // diagonal through the corner region
    [Arguments(-10.0, 12.0, 12.0, -10.0, false)] // diagonal missing the rectangle
    [Arguments(3.0, -5.0, 3.0, 20.0, true)]      // upright, from above to below
    [Arguments(4.0, 3.0, 4.0, 3.0, false)]       // a point on the right edge
    [Arguments(3.0, 0.0, 3.0, 0.0, false)]       // a point on the top edge
    [Arguments(3.0, 10.0, 3.0, 10.0, false)]     // a point on the bottom edge
    public async Task SegmentCrossesRect_OpenRectangle(double x0, double y0, double x1, double y1, bool crosses)
    {
        await Assert.That(LabelGrid.SegmentCrossesRect(x0, y0, x1, y1, 2, 0, 4, 10)).IsEqualTo(crosses);
        await Assert.That(LabelGrid.SegmentCrossesRect(x1, y1, x0, y0, 2, 0, 4, 10)).IsEqualTo(crosses);
    }

    [Test]
    public async Task Overlaps_LeaderIsAThinSegment_NotItsBoundingBox()
    {
        // A diagonal leader from (0, 0) to (100, 100): a box in the empty
        // corner of its bounding box is clear; one on the line is not.
        var grid = Grid(LabelBox.Segment(0, 0, 100, 100, 0));
        await Assert.That(grid.Overlaps(new LabelBox(60, 5, 90, 20, 1), -1)).IsFalse();
        await Assert.That(grid.Overlaps(new LabelBox(45, 45, 55, 55, 1), -1)).IsTrue();
        // The clearance: a box a pixel off the line still collides.
        await Assert.That(grid.Overlaps(new LabelBox(51, 40, 70, 49.5, 1), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(45, 45, 55, 55, 0), ignoreOwner: 0)).IsFalse();
    }

    [Test]
    public async Task Segment_Direction_KeepsItsEnds()
    {
        var down = LabelBox.Segment(10, 10, 0, 0, 0);
        var up = LabelBox.Segment(0, 10, 10, 0, 0);
        await Assert.That(down.Shape).IsEqualTo(ObstacleShape.SegmentDown);
        await Assert.That(up.Shape).IsEqualTo(ObstacleShape.SegmentUp);
        // The up segment misses the top-left corner its bounding box covers.
        var grid = Grid(up);
        await Assert.That(grid.Overlaps(new LabelBox(0, 0, 3, 3, 1), -1)).IsFalse();
        await Assert.That(grid.Overlaps(new LabelBox(7, 0, 10, 3, 1), -1)).IsTrue();
    }

    [Test]
    public async Task Reset_EmptiesTheGrid_AndResizesIt()
    {
        var grid = Grid(new LabelBox(0, 0, 10, 10, 0));
        await Assert.That(grid.Count).IsEqualTo(1);
        grid.Reset(4000, 3000);
        await Assert.That(grid.Count).IsEqualTo(0);
        await Assert.That(grid.Overlaps(new LabelBox(0, 0, 10, 10, 1), -1)).IsFalse();
        grid.Add(new LabelBox(3900, 2900, 3990, 2990, 0));
        await Assert.That(grid.Overlaps(new LabelBox(3950, 2950, 3960, 2960, 1), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(10, 2950, 20, 2960, 1), -1)).IsFalse();
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(-5.0, 10.0)]
    public async Task Reset_DegenerateViewport_StillOneCell(double w, double h)
    {
        var grid = new LabelGrid();
        grid.Reset(w, h);
        grid.Add(new LabelBox(0, 0, 10, 10, 0));
        await Assert.That(grid.Overlaps(new LabelBox(5, 5, 6, 6, 1), -1)).IsTrue();
    }

    [Test]
    public async Task ManyBoxes_GrowsAndKeepsFindingThem()
    {
        var grid = new LabelGrid();
        grid.Reset(1366, 1024);
        for (int i = 0; i < 2000; i++) grid.Add(new LabelBox(i % 50 * 20, i / 50 * 20, i % 50 * 20 + 10, i / 50 * 20 + 10, i));
        await Assert.That(grid.Count).IsEqualTo(2000);
        await Assert.That(grid.Overlaps(new LabelBox(985, 785, 995, 795, -1), -1)).IsTrue();
        await Assert.That(Column(grid, 985, 995, 0, 1024).Select(b => b.Start)).Contains(780.0);
        await Assert.That(grid.Overlaps(new LabelBox(11, 11, 19, 19, -1), -1)).IsFalse();
    }

    [Test]
    public async Task AddBlockedInColumn_A_Leader_Beside_The_Column_Blocks_Nothing_Of_It()
    {
        // Within the same cell: one slanting down to x 20, one straight down
        // at x 10 and one at x 50, the column between them.
        var grid = Grid(LabelBox.Segment(5, 5, 20, 40, 0), LabelBox.Segment(10, 5, 10, 40, 1), LabelBox.Segment(50, 5, 50, 40, 2));
        await Assert.That(Column(grid, 25, 45, 0, 60).Length).IsEqualTo(0);
        await Assert.That(Column(grid, 15, 45, 0, 60).Length).IsEqualTo(1);
    }

    [Test]
    public async Task AddBlockedInColumn_Leaves_Out_What_Does_Not_Reach_Into_The_Column_Or_The_Window()
    {
        // Column 40..60, window -10..100, the clearance 1 either side: boxes
        // above, below and at the window's edges; upright leaders on the
        // widened column's edges and beside it; a slanted one that starts at
        // its edge and one that ends short of it.
        var grid = Grid(
            new LabelBox(40, -30, 60, -10, 0), new LabelBox(40, 100, 60, 120, 1), new LabelBox(40, 200, 60, 220, 2),
            LabelBox.Segment(39, 0, 39, 50, 3), LabelBox.Segment(61, 0, 61, 50, 4), LabelBox.Segment(10, 0, 10, 50, 5),
            LabelBox.Segment(61, 0, 90, 50, 6), LabelBox.Segment(0, 0, 30, 50, 7));

        await Assert.That(Column(grid, 40, 60, -10, 100).Length).IsEqualTo(0);
    }

    [Test]
    public async Task AddBlockedInColumn_A_Slanted_Leader_Blocks_Where_It_Passes_The_Column()
    {
        // From (20, 120) down to the right: the column 60..80 sees x 59..81.
        var blocked = Column(Grid(LabelBox.Segment(20, 120, 120, 220, 0)), 60, 80, 0, 1024);

        await Assert.That(blocked).IsEquivalentTo([new BlockedInterval(158, 182)]);
    }

    [Test]
    public async Task Overlaps_A_Box_Just_Under_A_Leader_Is_Within_Its_Clearance()
    {
        var grid = Grid(LabelBox.Segment(10, 10, 100, 10, 0));

        await Assert.That(grid.Overlaps(new LabelBox(20, 10.5, 30, 20, 1), -1)).IsTrue();
        await Assert.That(grid.Overlaps(new LabelBox(20, 11.5, 30, 20, 1), -1)).IsFalse();
    }

    // Across a cell's edge from the leader, within its clearance of it.
    [Test]
    [Arguments(10.0, 63.5, 100.0, 63.5, 20.0, 64.2, 30.0, 74.0)]
    [Arguments(10.0, 64.5, 100.0, 64.5, 20.0, 54.0, 30.0, 63.8)]
    [Arguments(63.5, 10.0, 63.5, 100.0, 64.2, 20.0, 74.0, 30.0)]
    [Arguments(64.5, 10.0, 64.5, 100.0, 54.0, 20.0, 63.8, 30.0)]
    public async Task Overlaps_A_Box_In_The_Next_Cell_Is_Within_A_Leaders_Clearance(
        double x0, double y0, double x1, double y1, double left, double top, double right, double bottom)
    {
        var grid = Grid(LabelBox.Segment(x0, y0, x1, y1, 0));

        await Assert.That(grid.Overlaps(new LabelBox(left, top, right, bottom, 1), -1)).IsTrue();
    }

    [Test]
    public async Task Two_Sets_Of_Obstacles_As_One_Hold_Both_And_Change_With_Either()
    {
        var first = new Obstacles(new LabelBox(0, 0, 10, 10, 0));
        var second = new Obstacles(new LabelBox(100, 0, 110, 10, 1));
        var both = new BothObstacles(first, second);
        var grid = Grid();

        both.AddObstaclesTo(grid);

        await Assert.That(grid.Obstacles.ToArray()).IsEquivalentTo([first.Box, second.Box]);
        long version = both.ObstacleVersion;
        first.ObstacleVersion++;
        await Assert.That(both.ObstacleVersion).IsNotEqualTo(version);
        version = both.ObstacleVersion;
        second.ObstacleVersion++;
        await Assert.That(both.ObstacleVersion).IsNotEqualTo(version);
        version = both.ObstacleVersion;
        first.ObstacleVersion++;
        second.ObstacleVersion++;
        await Assert.That(both.ObstacleVersion).IsNotEqualTo(version);
    }

    private sealed class Obstacles(LabelBox box) : IVersionedObstacles
    {
        public LabelBox Box => box;
        public long ObstacleVersion { get; set; }
        public void AddObstaclesTo(LabelGrid grid) => grid.Add(box);
    }
}
