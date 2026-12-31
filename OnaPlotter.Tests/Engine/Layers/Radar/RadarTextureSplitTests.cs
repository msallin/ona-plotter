using OnaPlotter.Engine.Layers.Radar;

namespace OnaPlotter.Tests.Engine.Layers.Radar;

public class RadarTextureSplitTests
{
    [Test]
    public async Task Rows_That_Do_Not_Share_Out_Evenly_Leave_The_Last_Part_The_Remainder()
    {
        await Assert.That(RadarTextureSplit.TryFor(4097, 2048, out var split)).IsTrue();

        await Assert.That((split.Parts, split.RowsIn(0), split.RowsIn(1), split.RowsIn(2))).IsEqualTo((3, 1366, 1366, 1365));
    }
}
