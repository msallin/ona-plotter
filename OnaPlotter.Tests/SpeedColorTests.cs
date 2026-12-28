using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The speed ramp of a track: where a speed lies between the three
/// colours of the theme.</summary>
public class SpeedColorTests
{
    private static double Ms(double knots) => knots / Format.MsToKnots;

    [Test]
    [Arguments(0, false, 0.0)]
    [Arguments(2, false, 0.5)]
    [Arguments(3, false, 0.75)]
    [Arguments(5, true, 0.25)]
    [Arguments(6, true, 0.5)]
    [Arguments(8, true, 1.0)]
    [Arguments(30, true, 1.0)]
    public async Task A_Speed_Lies_On_The_Ramp(double knots, bool upper, double fraction)
    {
        var (onUpper, at) = SpeedColor.RampAt(Ms(knots));

        await Assert.That(onUpper).IsEqualTo(upper);
        await Assert.That(at).IsEqualTo(fraction).Within(1e-9);
    }

    [Test]
    public async Task A_Speed_Below_Zero_Is_Stopped()
    {
        await Assert.That(SpeedColor.RampAt(-1)).IsEqualTo((false, 0.0));
    }
}
