using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class WeatherOpacityTests
{
    [Test]
    public async Task PercentAndFractionConstants_AgreeAtBoundaries()
    {
        // Behavioural pin: the integer min / max constants must
        // round-trip through PercentToFraction to the fraction
        // floor / ceiling. If any of MinFraction / MaxFraction /
        // MinPercent / MaxPercent drifts in isolation, this fails.
        // Done via PercentToFraction (a runtime call) rather than
        // direct constant compare so TUnit doesn't flag a constant-
        // vs-constant tautology.
        await Assert.That(WeatherOpacity.PercentToFraction(WeatherOpacity.MinPercent))
            .IsEqualTo(WeatherOpacity.MinFraction);
        await Assert.That(WeatherOpacity.PercentToFraction(WeatherOpacity.MaxPercent))
            .IsEqualTo(WeatherOpacity.MaxFraction);
    }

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
        await Assert.That(WeatherOpacity.ClampFraction(fraction)).IsEqualTo(expected);

    [Test]
    [Arguments(-50, 5)]
    [Arguments(0, 5)]
    [Arguments(4, 5)]
    [Arguments(96, 95)]
    [Arguments(100, 95)]
    [Arguments(200, 95)]
    public async Task ClampPercent_OutOfRange(int percent, int expected) =>
        await Assert.That(WeatherOpacity.ClampPercent(percent)).IsEqualTo(expected);

    [Test]
    [Arguments(-100, 0.05)]
    [Arguments(0, 0.05)] // not 0.0
    [Arguments(5, 0.05)]
    [Arguments(50, 0.5)]
    [Arguments(95, 0.95)]
    [Arguments(150, 0.95)]
    public async Task PercentToFraction_ClampsFirst(int percent, double expected) =>
        await Assert.That(WeatherOpacity.PercentToFraction(percent)).IsEqualTo(expected);
}
