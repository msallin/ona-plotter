using OnaPlotter.Engine;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="TileCoverage"/>: the points of a tile no area
/// covers.</summary>
public class TileCoverageTests
{
    private static ulong[] Gaps(TileCoverage coverage)
    {
        var gaps = new ulong[TileCoverage.Side];
        Array.Fill(gaps, 0x5555UL);
        coverage.CopyGapsTo(gaps);
        return gaps;
    }

    [Test]
    public async Task A_Covered_Tile_Has_No_Gaps()
    {
        var coverage = new TileCoverage();
        coverage.CoverAll();

        await Assert.That(coverage.HasGaps).IsFalse();
        await Assert.That(Gaps(coverage).All(row => row == 0)).IsTrue();
    }

    // Rows of 64 units each: the area reaches from row 10 to 20, and the side
    // that closes it runs up its west.
    [Test]
    public async Task An_Area_Covers_The_Rows_It_Reaches_And_No_Other()
    {
        var coverage = new TileCoverage();
        coverage.Add([new WorldPoint(0, 640), new WorldPoint(4096, 640), new WorldPoint(4096, 1280), new WorldPoint(0, 1280)], [], 4096);

        var gaps = Gaps(coverage);

        await Assert.That(gaps[9]).IsEqualTo(ulong.MaxValue);
        await Assert.That(gaps.Skip(10).Take(10).All(row => row == 0)).IsTrue();
        await Assert.That(gaps[20]).IsEqualTo(ulong.MaxValue);
    }
}
