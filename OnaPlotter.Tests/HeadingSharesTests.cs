using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public sealed class HeadingSharesTests
{
    private static TrackPoint Fix(double? course, double? heading = null) =>
        new(TestClock.FixedUtcNow, 47, 8, 4, course * Math.PI / 180, heading * Math.PI / 180, null, null, null);

    [Test]
    public async Task Without_A_Direction_There_Are_No_Shares()
    {
        await Assert.That(HeadingShares.From([])).IsEmpty();
        await Assert.That(HeadingShares.From([Fix(null), Fix(double.NaN)])).IsEmpty();
    }

    [Test]
    public async Task The_Course_Counts_And_The_Heading_Only_Where_There_Is_None()
    {
        var shares = HeadingShares.From([Fix(90, heading: 180), Fix(null, heading: 270), Fix(null), Fix(91)]);

        await Assert.That(shares.Select(s => s.Label)).IsEquivalentTo(["N", "NE", "E", "SE", "S", "SW", "W", "NW"]);
        await Assert.That(shares.Where(s => s.Count > 0).Select(s => (s.Label, s.Count)))
            .IsEquivalentTo([("E", 2), ("W", 1)]);
        await Assert.That(shares.Where(s => s.Count > 0).Select(s => s.SharePct)).IsEquivalentTo([200.0 / 3, 100.0 / 3]);
    }

    [Test]
    [Arguments(22.4, "N")]
    [Arguments(22.6, "NE")]
    [Arguments(67.6, "E")]
    [Arguments(337.4, "NW")]
    [Arguments(337.6, "N")]
    [Arguments(-10, "N")]
    public async Task A_Direction_Counts_For_The_Nearest_Point(double degrees, string point) =>
        await Assert.That(HeadingShares.From([Fix(degrees)]).Single(s => s.Count == 1).Label).IsEqualTo(point);
}
