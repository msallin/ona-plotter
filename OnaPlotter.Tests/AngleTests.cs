using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class AngleTests
{
    [Test]
    [Arguments(0.0, 0.0, 0.0)]
    [Arguments(1e-15, 1e-15, 0.0)]
    [Arguments(-1e-15, 0.0, 0.0)]
    [Arguments(-90.0, 270.0, -90.0)]
    [Arguments(180.0, 180.0, 180.0)]
    [Arguments(-180.0, 180.0, 180.0)]
    [Arguments(180.5, 180.5, -179.5)]
    [Arguments(181.0, 181.0, -179.0)]
    [Arguments(-358.0, 2.0, 2.0)]
    [Arguments(730.0, 10.0, 10.0)]
    [Arguments(-180.5, 179.5, 179.5)]
    [Arguments(360.0, 0.0, 0.0)]
    [Arguments(-360.0, 0.0, 0.0)]
    [Arguments(540.0, 180.0, 180.0)]
    [Arguments(-540.0, 180.0, 180.0)]
    [Arguments(-725.0, 355.0, -5.0)]
    [Arguments(1e9, 280.0, -80.0)]
    [Arguments(-1e9, 80.0, 80.0)]
    [Arguments(double.NaN, double.NaN, double.NaN)]
    [Arguments(double.PositiveInfinity, double.NaN, double.NaN)]
    public async Task Wrap_StaysInItsRange(double deg, double in360, double in180)
    {
        await Assert.That(Angle.Wrap360(deg)).IsEqualTo(in360);
        await Assert.That(Angle.Wrap180(deg)).IsEqualTo(in180);
    }

    [Test]
    [Arguments(350.0, 10.0, 20.0)]
    [Arguments(10.0, 350.0, -20.0)]
    [Arguments(0.0, 180.0, 180.0)]
    [Arguments(180.0, 0.0, 180.0)]
    [Arguments(-5.0, 370.0, 15.0)]
    public async Task Delta_IsTheShortWayRound(double from, double to, double expected)
    {
        await Assert.That(Angle.Delta(from, to)).IsEqualTo(expected);
    }

    [Test]
    public async Task Delta_OfConvertedRadians_IsNotOverTheTurn()
    {
        // 43 degrees comes back from radians a hair over 43.
        double to = 43 * GeoMath.DegToRad * 180.0 / Math.PI;
        await Assert.That(to - 13).IsGreaterThan(30.0);
        await Assert.That(Angle.Delta(13, to)).IsEqualTo(30.0);
    }
}
