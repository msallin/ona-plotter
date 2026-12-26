using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="Figure"/>: rounded in the unit it is read in.</summary>
public class FigureTests
{
    [Test]
    public async Task IsRoundedInTheUnitShown_AndWrittenWithItsDecimals()
    {
        // 50 m: hundredths of a mile would make 56 m of it, 0.06 km.
        var figure = Figure.Of(50 / 1852.0, Unit.NauticalMiles, Unit.Kilometers, 2)!.Value;
        await Assert.That(figure).IsEqualTo(new Figure(0.05, Unit.Kilometers, 2));
        await Assert.That(Figure.Of(0.125, Unit.NauticalMiles, Unit.NauticalMiles, 2)!.Value.Number).IsEqualTo("0.13");
        await Assert.That(Figure.Of(3, Unit.Knots, Unit.Knots, 1)!.Value.Number).IsEqualTo("3.0");
    }

    [Test]
    [Arguments(null)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task NoFiniteNumber_IsNone(double? value) =>
        await Assert.That(Figure.Of(value, Unit.Knots, Unit.Knots, 1)).IsNull();
}
