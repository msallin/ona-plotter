using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class TackHeadingsTests
{
    [Test]
    [Arguments(0.0, 45.0, -45.0, 45.0)]
    [Arguments(0.0, -45.0, -45.0, 45.0)]   // the wind on the port side names the same two tacks
    [Arguments(40.0, 45.0, -5.0, 85.0)]
    [Arguments(200.0, 0.0, 200.0, 200.0)]  // head to wind
    [Arguments(200.0, 180.0, 20.0, 380.0)] // dead run: one heading, not brought into 0..360
    public async Task From_PutsStarboardLeftOfTheWind_AndPortRight(double twd, double twa,
        double starboard, double port)
    {
        await Assert.That(TackHeadings.From(twd, twa)).IsEqualTo(new TackHeadings(starboard, port));
    }
}
