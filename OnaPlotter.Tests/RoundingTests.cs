using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary><see cref="Rounding"/>: JS's ties.</summary>
public class RoundingTests
{
    [Test]
    [Arguments(2.5, 3.0)]
    [Arguments(-2.5, -2.0)]
    [Arguments(0.5, 1.0)]
    [Arguments(-0.5, 0.0)]
    [Arguments(0.49999999999999994, 0.0)]   // floor(x + 0.5) would give 1
    [Arguments(1.4999999999999998, 1.0)]
    [Arguments(-7.396, -7.0)]
    [Arguments(4503599627370497.0, 4503599627370497.0)]
    public async Task HalfUp_RoundsHalvesTowardsPlusInfinity(double x, double expected)
    {
        await Assert.That(Rounding.HalfUp(x)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(2.5, 0, 3.0)]
    [Arguments(3.5, 0, 4.0)]
    [Arguments(0.25, 1, 0.3)]
    [Arguments(0.125, 2, 0.13)]
    [Arguments(0.15, 1, 0.15)] // a hair below the tie: left to print "0.1"
    [Arguments(0.2, 1, 0.2)]
    public async Task ToFixed_LiftsAnExactTie(double x, int decimals, double expected)
    {
        await Assert.That(Rounding.ToFixed(x, decimals)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(3)]
    public async Task ToFixed_TakesNoOtherDecimals(int decimals)
    {
        await Assert.That(() => Rounding.ToFixed(1, decimals)).Throws<ArgumentOutOfRangeException>();
    }
}
