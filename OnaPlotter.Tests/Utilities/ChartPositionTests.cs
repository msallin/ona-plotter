using OnaPlotter.Engine;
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

    // Twice round the world: each point goes on from the one before.
    [Test]
    public async Task A_Line_That_Winds_Round_The_World_More_Than_Once_Stays_In_One_Piece()
    {
        double[] written = [0, 170, -20, 150, -40, 130, -60, 110];
        double[][] line = [.. written.Select(lon => new double[] { 0, lon })];

        ChartPosition.JoinAcrossAntimeridian(line);

        await Assert.That(line.Select(p => p[1])).IsEquivalentTo(
            new double[] { 0, 170, 340, 510, 680, 850, 1020, 1190 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0, 0, true)]
    [Arguments(90, 180, true)]
    [Arguments(-90, -180, true)]
    [Arguments(90.001, 0, false)]
    [Arguments(-90.001, 0, false)]
    [Arguments(0, 180.001, false)]
    [Arguments(0, -180.001, false)]
    [Arguments(double.NaN, 0, false)]
    [Arguments(0, double.NaN, false)]
    [Arguments(double.PositiveInfinity, 0, false)]
    [Arguments(0, double.NegativeInfinity, false)]
    public async Task IsOnGlobe_NumbersWithinNinetyAndHalfATurn(double lat, double lon, bool expected)
    {
        await Assert.That(ChartPosition.IsOnGlobe(lat, lon)).IsEqualTo(expected);
    }

    [Test]
    // A chart of Fiji, 25 to 10 degrees south and across the antimeridian.
    [Arguments(-19, 176, -17, 179, true)]
    [Arguments(-19, -179, -17, -176, true)]
    [Arguments(-19, 179, -17, 181, true)]
    [Arguments(-19, 0, -17, 5, false)]
    [Arguments(-9, 176, -5, 179, false)]
    [Arguments(-40, 176, -26, 179, false)]
    [Arguments(-10, 176, -5, 179, true)] // on its edge
    [Arguments(-40, 176, -25, 179, true)]
    public async Task BoxesOverlap_In_Both_Directions(double south, double west, double north, double east, bool expected)
    {
        var chart = new GeoBounds(South: -25, West: 170, North: -10, East: -170);
        var view = new GeoBounds(south, west, north, east);

        await Assert.That(ChartPosition.BoxesOverlap(chart, view)).IsEqualTo(expected);
        await Assert.That(ChartPosition.BoxesOverlap(view, chart)).IsEqualTo(expected);
    }
}
