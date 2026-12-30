using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class RainRadarOpacityTests
{
    [Test]
    [Arguments(0.0, 0.05)]
    [Arguments(-0.5, 0.05)]
    [Arguments(0.04, 0.05)]
    [Arguments(0.05, 0.05)]
    [Arguments(0.5, 0.5)]
    [Arguments(0.95, 0.95)]
    [Arguments(0.96, 0.95)]
    [Arguments(1.0, 0.95)]
    [Arguments(2.5, 0.95)]
    public async Task ClampFraction(double fraction, double expected) =>
        await Assert.That(RainRadarOpacity.ClampFraction(fraction)).IsEqualTo(expected);

    [Test]
    [Arguments(-100, 0.05)]
    [Arguments(0, 0.05)] // not 0.0
    [Arguments(5, 0.05)]
    [Arguments(50, 0.5)]
    [Arguments(95, 0.95)]
    [Arguments(150, 0.95)]
    public async Task PercentToFraction_ClampsFirst(int percent, double expected) =>
        await Assert.That(RainRadarOpacity.PercentToFraction(percent)).IsEqualTo(expected);

    [Test]
    [Arguments(0.0, 5)]
    [Arguments(0.05, 5)]
    [Arguments(0.574, 57)]
    [Arguments(0.576, 58)]
    [Arguments(0.95, 95)]
    [Arguments(2.5, 95)]
    public async Task FractionToPercent(double fraction, int expected) =>
        await Assert.That(RainRadarOpacity.FractionToPercent(fraction)).IsEqualTo(expected);
}
