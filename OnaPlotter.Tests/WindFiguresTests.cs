using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class WindFiguresTests
{
    // Light air keeps the floor of 2 kn, a fresh wind takes 40 % of the mean.
    [Test]
    [Arguments(2.0, 3.0, false)]
    [Arguments(2.01, 3.0, true)]
    [Arguments(8.0, 20.0, false)]
    [Arguments(8.01, 20.0, true)]
    public async Task AGust_IsHigh_AboveItsLimit(double gust, double mean, bool high) =>
        await Assert.That(WindFigures.GustIsHigh(gust, mean)).IsEqualTo(high);

    [Test]
    [Arguments(2.5, 5.0, false)]
    [Arguments(2.51, 5.0, true)]
    [Arguments(6.0, 20.0, false)]
    [Arguments(6.01, 20.0, true)]
    public async Task TheVariability_IsHigh_AboveItsLimit(double sigma, double mean, bool high) =>
        await Assert.That(WindFigures.VariabilityIsHigh(sigma, mean)).IsEqualTo(high);

    [Test]
    [Arguments(0.0, ShiftDirection.Steady, ShiftStrength.Weak)]
    [Arguments(-0.49, ShiftDirection.Steady, ShiftStrength.Weak)]
    [Arguments(0.5, ShiftDirection.Veering, ShiftStrength.Weak)]
    [Arguments(-0.5, ShiftDirection.Backing, ShiftStrength.Weak)]
    [Arguments(0.99, ShiftDirection.Veering, ShiftStrength.Weak)]
    [Arguments(1.0, ShiftDirection.Veering, ShiftStrength.Mid)]
    [Arguments(-2.99, ShiftDirection.Backing, ShiftStrength.Mid)]
    [Arguments(3.0, ShiftDirection.Veering, ShiftStrength.Strong)]
    [Arguments(-3.0, ShiftDirection.Backing, ShiftStrength.Strong)]
    public async Task AShift_IsGraded_BySizeAndSide(double rate, ShiftDirection direction, ShiftStrength strength) =>
        await Assert.That(ShiftTrend.From(rate)).IsEqualTo(new ShiftTrend(direction, strength));
}
