using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

public class ChartPositionTests
{
    [Test]
    [Arguments(5, 7, 6, 8, true)]
    [Arguments(5, 7, 7, 8, true)]
    [Arguments(5, 7, 1, 9, true)]
    [Arguments(5, 7, 8, 9, false)]
    [Arguments(5, 7, 1, 4, false)]
    // The view goes on past 180, as a chart does.
    [Arguments(179, 181, -179.5, -179.5, true)]
    [Arguments(179, 181, -178, -177, false)]
    [Arguments(-181, -179, 179.5, 179.5, true)]
    [Arguments(725, 727, 6, 6, true)]
    // West of the one is east of the other: written with the jump.
    [Arguments(179, -179, -179.5, -179.5, true)]
    [Arguments(179, -179, 0, 0, false)]
    [Arguments(-180, -179.5, 179, -179, true)]
    [Arguments(-179, -178, 170, -178.5, true)]
    // All the way round.
    [Arguments(-200, 200, 0, 0, true)]
    [Arguments(5, 7, -180, 180, true)]
    public async Task LongitudesOverlap_HoweverTheyAreWritten(
        double west, double east, double otherWest, double otherEast, bool expected)
    {
        await Assert.That(ChartPosition.LongitudesOverlap(west, east, otherWest, otherEast)).IsEqualTo(expected);
        await Assert.That(ChartPosition.LongitudesOverlap(otherWest, otherEast, west, east)).IsEqualTo(expected);
    }
}
