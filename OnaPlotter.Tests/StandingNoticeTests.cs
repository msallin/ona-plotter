using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class StandingNoticeTests
{
    [Test]
    public async Task A_Notice_Names_Five_And_Counts_The_Rest()
    {
        await Assert.That(StandingNotice.List(["A", "B", "C", "D", "E"])).IsEqualTo("A, B, C, D, E");
        await Assert.That(StandingNotice.List(["A", "B", "C", "D", "E", "F", "G"]))
            .IsEqualTo("A, B, C, D, E and 2 more");
    }
}
