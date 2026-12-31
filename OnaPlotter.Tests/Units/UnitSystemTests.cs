using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="UnitSystem"/>: the readings that take two units.</summary>
public class UnitSystemTests
{
    private static readonly UnitSystem Nautical = UnitSystem.NauticalMetric;
    private static readonly UnitSystem Feet = UnitSystem.NauticalImperialUs;

    [Test]
    [Arguments(0.0, "0", "m")]
    [Arguments(500.0, "500", "m")]
    [Arguments(999.4, "999", "m")]
    [Arguments(999.6, "0.54", "nm")]
    [Arguments(1000.0, "0.54", "nm")]
    [Arguments(1852.0, "1.00", "nm")]
    [Arguments(18520.0, "10.00", "nm")]
    public async Task NearOrFar_MetresUnder1000_ThenMiles(double m, string magnitude, string unit)
    {
        await Assert.That(Nautical.NearOrFar(m)).IsEqualTo(new DistanceText(magnitude, unit));
        await Assert.That(Nautical.NearOrFar(m).ToString()).IsEqualTo(magnitude + " " + unit);
    }

    [Test]
    public async Task NearOrFar_InFeet_TurnsToMilesAtTheSamePlace()
    {
        await Assert.That(Feet.NearOrFar(500).ToString()).IsEqualTo("1640 ft");
        await Assert.That(Feet.NearOrFar(999.4).ToString()).IsEqualTo("3279 ft");
        await Assert.That(Feet.NearOrFar(1000).ToString()).IsEqualTo("0.54 nm");
        await Assert.That(UnitSystem.Metric.NearOrFar(1000).ToString()).IsEqualTo("1.00 km");
    }

    [Test]
    [Arguments(null)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Missing_DashesWithoutAUnit(double? m)
    {
        await Assert.That(Nautical.NearOrFar(m).ToString()).IsEqualTo("--");
        await Assert.That(Nautical.Xte(m).ToString()).IsEqualTo("--");
    }

    [Test]
    [Arguments(296.0, "296 m STBD")]
    [Arguments(-50.0, "50 m PORT")]
    [Arguments(1852.0, "1.00 nm STBD")]
    [Arguments(-3704.0, "2.00 nm PORT")]
    [Arguments(0.0, "0 m")]
    [Arguments(0.3, "0 m")]
    [Arguments(-0.3, "0 m")]
    public async Task Xte_MagnitudeUnitSide(double m, string text) =>
        await Assert.That(Nautical.Xte(m).ToString()).IsEqualTo(text);

    [Test]
    public async Task Xte_InFeet_HasASideAsSoonAsItHasAFigure()
    {
        await Assert.That(Feet.Xte(0.3).ToString()).IsEqualTo("1 ft STBD");
        await Assert.That(Feet.Xte(-0.1).ToString()).IsEqualTo("0 ft");
    }

    [Test]
    [Arguments(9_999.4, "9,999 m²", "107,633 ft²")]
    [Arguments(10_000.0, "1.0 ha", "2.5 ac")]
    [Arguments(999_999.0, "100.0 ha", "247.1 ac")]
    [Arguments(1_000_000.0, "1.00 km²", "0.29 nm²")]
    [Arguments(3_429_904.0, "3.43 km²", "1.00 nm²")]
    public async Task Area_InMetricAndInFeet(double squareMeters, string metric, string feet)
    {
        await Assert.That(Nautical.Area(squareMeters)).IsEqualTo(metric);
        await Assert.That(Feet.Area(squareMeters)).IsEqualTo(feet);
    }

    [Test]
    public async Task Heights_FollowTheDepth_ButAreNeverInFathoms()
    {
        await Assert.That(Feet.Height).IsEqualTo(Unit.Feet);
        await Assert.That((Feet with { Depth = Unit.Fathoms }).Height).IsEqualTo(Unit.Feet);
        await Assert.That((Nautical with { Depth = Unit.Feet }).Height).IsEqualTo(Unit.Feet);
    }

    [Test]
    public async Task Ashore_IsInKilometresOnANauticalMetricBoat_ElseInItsDistances()
    {
        await Assert.That(Nautical.Ashore).IsEqualTo(Unit.Kilometers);
        await Assert.That(Feet.Ashore).IsEqualTo(Unit.NauticalMiles);
        await Assert.That(UnitSystem.ImperialUk.Ashore).IsEqualTo(Unit.Miles);
    }

    [Test]
    [Arguments(50.0, "50 m")]
    [Arguments(185.1, "185 m")]
    [Arguments(0.1 * 1852, "0.1 nm")]
    [Arguments(463.0, "0.25 nm")]
    public async Task CpaLimit_IsALengthBelowATenthOfAMile(double meters, string text) =>
        await Assert.That(Nautical.CpaLimit(meters)).IsEqualTo(text);

    [Test]
    [Arguments(0.4, "0.4")]
    [Arguments(9.9, "9.9")]
    [Arguments(10.0, "10")]
    [Arguments(50.0, "50")]
    public async Task Radius_HasADecimalBelowTen(double meters, string text) =>
        await Assert.That(Nautical.Radius(meters)).IsEqualTo(text);
}
