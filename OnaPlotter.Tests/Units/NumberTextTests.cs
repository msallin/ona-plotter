using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="NumberText"/>: a number is read as typed or not at
/// all.</summary>
public class NumberTextTests
{
    [Test]
    [Arguments("0", 0.0)]
    [Arguments("10.5", 10.5)]
    [Arguments(" 10,5 ", 10.5)]
    [Arguments("-2,25", -2.25)]
    [Arguments("+3", 3.0)]
    [Arguments(".5", 0.5)]
    [Arguments("0,125", 0.125)]
    [Arguments("1.500", 1.5)]
    [Arguments("1500,125", 1500.125)]
    public async Task Reads(string text, double expected)
    {
        await Assert.That(NumberText.TryParse(text, out double value)).IsTrue();
        await Assert.That(value).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("-")]
    [Arguments(",")]
    [Arguments(",5")]
    [Arguments("5,")]
    [Arguments("abc")]
    [Arguments("10 ft")]
    [Arguments("1e3")]
    [Arguments("NaN")]
    [Arguments("Infinity")]
    // One and a half, or fifteen hundred.
    [Arguments("1,500")]
    [Arguments("100,500")]
    [Arguments("-12,000")]
    [Arguments("1,234.5")]
    [Arguments("1,234,567")]
    [Arguments("1.234,5")]
    public async Task Refuses(string? text) =>
        await Assert.That(NumberText.TryParse(text, out _)).IsFalse();

    [Test]
    [Arguments("12,5", true)]
    [Arguments(" -80,63417 ", true)]
    [Arguments("x,5", false)]
    [Arguments("5,x", false)]
    public async Task ADecimalComma_HasDigitsOnBothSides(string text, bool isOne) =>
        await Assert.That(NumberText.IsDecimalComma(text)).IsEqualTo(isOne);
}
