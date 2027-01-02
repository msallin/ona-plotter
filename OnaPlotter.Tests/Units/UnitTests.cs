using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="Unit"/>: conversions, symbols and digits.</summary>
public class UnitTests
{
    public static IEnumerable<Func<(Unit Unit, string Symbol, string Name, double Si, double Value)>> Known()
    {
        // One of the unit's own reference values each, computed by hand.
        yield return () => (Unit.Knots, "kn", "knots", 10, 19.4384);
        yield return () => (Unit.MetersPerSecond, "m/s", "metres per second", 10, 10);
        yield return () => (Unit.KilometersPerHour, "km/h", "kilometres per hour", 10, 36);
        yield return () => (Unit.MilesPerHour, "mph", "miles per hour", 4.4704, 10);
        yield return () => (Unit.Meters, "m", "metres", 3, 3);
        yield return () => (Unit.Feet, "ft", "feet", 3.048, 10);
        yield return () => (Unit.Fathoms, "fm", "fathoms", 18.288, 10);
        yield return () => (Unit.NauticalMiles, "nm", "nautical miles", 18520, 10);
        yield return () => (Unit.Kilometers, "km", "kilometres", 10_000, 10);
        yield return () => (Unit.Miles, "mi", "miles", 16_093.44, 10);
        yield return () => (Unit.Hectopascals, "hPa", "hectopascals", 101_325, 1013.25);
        yield return () => (Unit.InchesOfMercury, "inHg", "inches of mercury", 101_325, 29.9212);
        yield return () => (Unit.MillimetersOfMercury, "mmHg", "millimetres of mercury", 101_325, 760);
    }

    [Test]
    [MethodDataSource(nameof(Known))]
    public async Task ConvertsBothWays_AndKnowsItsSymbolAndName(Unit unit, string symbol, string name, double si, double value)
    {
        await Assert.That((unit.Symbol, unit.Name)).IsEqualTo((symbol, name));
        await Assert.That(unit.FromSi(si)).IsEqualTo(value).Within(value * 1e-5);
        await Assert.That(unit.ToSi(unit.FromSi(si))).IsEqualTo(si).Within(si * 1e-12);
        await Assert.That(unit.ToSi((double?)null)).IsNull();
    }

    [Test]
    public async Task To_TheSameUnit_IsTheVerySameNumber()
    {
        // A stored limit shown in its own unit must not even lose its last bit.
        double odd = 0.1 + 0.2;
        await Assert.That(BitConverter.DoubleToInt64Bits(Unit.NauticalMiles.To(Unit.NauticalMiles, odd)))
            .IsEqualTo(BitConverter.DoubleToInt64Bits(odd));
        await Assert.That(Unit.NauticalMiles.To(Unit.Kilometers, 0.5)).IsEqualTo(0.926).Within(1e-12);
    }

    public static IEnumerable<Func<(Unit Unit, double? Si, string Text)>> Readings()
    {
        yield return () => (Unit.Knots, 5, "9.7");
        yield return () => (Unit.Knots, 0, "0.0");
        yield return () => (Unit.Meters, 12.345, "12.3");
        yield return () => (Unit.Feet, 3, "9.8");
        yield return () => (Unit.Fathoms, 3, "1.6");
        // A distance has two decimals below ten.
        yield return () => (Unit.NauticalMiles, 1852, "1.00");
        yield return () => (Unit.NauticalMiles, 37_040, "20.0");
        yield return () => (Unit.Miles, 1852, "1.15");
        yield return () => (Unit.Hectopascals, 101_320, "1013");
        yield return () => (Unit.InchesOfMercury, 101_325, "29.92");
        yield return () => (Unit.Meters, null, "--");
        yield return () => (Unit.Meters, double.NaN, "--");
        yield return () => (Unit.Meters, double.PositiveInfinity, "--");
    }

    [Test]
    [MethodDataSource(nameof(Readings))]
    public async Task Text_HasTheDigitsOfTheUnit(Unit unit, double? si, string text) =>
        await Assert.That(unit.Text(si)).IsEqualTo(text);

    [Test]
    public async Task Text_WithGivenDecimals()
    {
        await Assert.That(Unit.Feet.Text(20, 0)).IsEqualTo("66");
        await Assert.That(Unit.Knots.Text(2.5, 2)).IsEqualTo("4.86");
        await Assert.That(Unit.Feet.Text(null, 0)).IsEqualTo("--");
        await Assert.That(Unit.Feet.Text(double.NegativeInfinity, 0)).IsEqualTo("--");
    }

    [Test]
    public async Task Brief_HasNoTrailingZeros()
    {
        await Assert.That(Unit.NauticalMiles.Brief(463)).IsEqualTo("0.25");
        await Assert.That(Unit.Kilometers.Brief(463)).IsEqualTo("0.46");
        await Assert.That(Unit.Meters.Brief(50)).IsEqualTo("50");
        await Assert.That(Unit.Feet.Brief(5)).IsEqualTo("16.4");
        // A distance below ten is rounded to two decimals.
        await Assert.That(Unit.NauticalMiles.Brief(476)).IsEqualTo("0.26");
        // A unit of whole figures has no decimals to trim, and shows none.
        await Assert.That(Unit.Hectopascals.Brief(101_325)).IsEqualTo("1013");
    }
}
