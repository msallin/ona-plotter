using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>
/// The range parser shared by the <c>/state</c> body and the
/// <c>radars.*.controls.range</c> stream values: whole metres from a
/// JSON number or numeric string, null for anything that isn't a
/// positive metre count fitting an int.
/// </summary>
public class RadarWireTests
{
    // --- ParseRangeMetres ---------------------------------------------

    private static JsonElement Value(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Test]
    [Arguments("1852", 1852)]
    [Arguments("\"1852\"", 1852)]
    [Arguments("1851.6", 1852)]
    [Arguments("\"1851.4\"", 1851)]
    [Arguments("1", 1)]
    [Arguments("0.6", 1)]
    [Arguments("2147483647", int.MaxValue)]
    [Arguments("\"  926 \"", 926)]
    public async Task ParseRangeMetres_PositiveMetres(string json, int expected)
    {
        await Assert.That(RadarWire.ParseRangeMetres(Value(json))).IsEqualTo(expected);
    }

    [Test]
    [Arguments("0")]
    [Arguments("0.4")]
    [Arguments("-1")]
    [Arguments("-2147483648")]
    [Arguments("2147483648")]
    [Arguments("1e400")]
    [Arguments("\"far\"")]
    [Arguments("\"\"")]
    [Arguments("\"NaN\"")]
    [Arguments("\"Infinity\"")]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("{ \"m\": 1852 }")]
    public async Task ParseRangeMetres_NotAPositiveMetreCount_IsNull(string json)
    {
        await Assert.That(RadarWire.ParseRangeMetres(Value(json))).IsNull();
    }

    [Test]
    [Arguments(1852.0, 1852)]
    [Arguments(0.6, 1)]
    [Arguments(2147483647.0, int.MaxValue)]
    public async Task RangeMetres_RoundsToWholeMetres(double metres, int expected)
    {
        await Assert.That(RadarWire.RangeMetres(metres)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(0.49)]
    [Arguments(-1852.0)]
    [Arguments(2147483648.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task RangeMetres_NotAPositiveMetreCount_IsNull(double metres)
    {
        await Assert.That(RadarWire.RangeMetres(metres)).IsNull();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("1 852")]
    [Arguments("NaN")]
    [Arguments("Infinity")]
    public async Task ReadNumber_UnparseableString_IsNull(string? text)
    {
        await Assert.That(RadarWire.ReadNumber(text)).IsNull();
    }
}
