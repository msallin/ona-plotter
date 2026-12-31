using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

public sealed class PolarPlotTests
{
    [Test]
    public async Task WithoutAPolar_ThereIsNoPlot() =>
        await Assert.That(PolarPlot.From([], _ => [])).IsNull();

    [Test]
    public async Task AngleAndSpeed_BecomeAPointOnEachSide()
    {
        var plot = PolarPlot.From([8], _ => [(90, 4.0), (180, 2.0)])!;

        var curve = plot.Curves.Single();
        await Assert.That(plot.MaxKn).IsEqualTo(4);
        await Assert.That(curve.TwsKn).IsEqualTo(8);
        await Assert.That(curve.Starboard).IsEqualTo("150.0,-0.0 0.0,75.0");
        await Assert.That(curve.Port).IsEqualTo("-150.0,-0.0 -0.0,75.0");
    }

    [Test]
    [Arguments(0.0, 2)]
    [Arguments(1.0, 2)]
    [Arguments(6.0, 6)]
    [Arguments(6.1, 8)]
    public async Task TheOuterRing_IsTheNextEvenKnot(double fastest, int ring) =>
        await Assert.That(PolarPlot.From([8], _ => [(90, fastest)])!.MaxKn).IsEqualTo(ring);

    [Test]
    public async Task OfManyWindSpeeds_FiveAreDrawn_AndTheRingsHoldThemAll()
    {
        // 8 kn has no curve of its own and is the fastest.
        var plot = PolarPlot.From([6, 8, 10, 12, 14, 16, 20], tws => [(90, tws == 8 ? 11 : 5)])!;

        await Assert.That(string.Join(" ", plot.Curves.Select(c => c.TwsKn))).IsEqualTo("6 10 12 14 20");
        await Assert.That(plot.Curves.Select(c => c.Color).Distinct().Count()).IsEqualTo(5);
        await Assert.That(plot.Curves.All(c => c.Color.StartsWith('#'))).IsTrue();
        await Assert.That(plot.MaxKn).IsEqualTo(12);
    }
}
