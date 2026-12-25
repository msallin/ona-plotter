using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the AIS palette: the C# side is the source of truth for
/// ship-type -> colour and ship-type -> glyph category. The
/// chart reads these off the push payload, so a regression here is
/// immediately visible on the chart.
/// </summary>
public class AisPaletteTests
{
    // --- ShipTypeColor ---

    public static IEnumerable<Func<(string, Rgba)>> KnownColors()
    {
        yield return () => ("Cargo", AisPalette.Cargo);
        yield return () => ("Cargo ship, Hazardous category A", AisPalette.Cargo);
        yield return () => ("Tanker", AisPalette.Tanker);
        yield return () => ("Passenger ship", AisPalette.Passenger);
        yield return () => ("Fishing", AisPalette.Fishing);
        yield return () => ("Sailing", AisPalette.Sailing);
        yield return () => ("Pleasure craft", AisPalette.Pleasure);
        yield return () => ("Tug", AisPalette.Tug);
        yield return () => ("Military ops", AisPalette.Military);
        yield return () => ("SAR", AisPalette.Sar);
    }

    [Test]
    [MethodDataSource(nameof(KnownColors))]
    public async Task ShipTypeColor_KnownTypes(string shipType, Rgba expected)
        => await Assert.That(AisPalette.ShipTypeColor(shipType)).IsEqualTo(expected);

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("Unknown experimental kite-ship")]
    public async Task ShipTypeColor_UnknownOrEmpty_ReturnsDefault(string? shipType)
        => await Assert.That(AisPalette.ShipTypeColor(shipType)).IsEqualTo(AisPalette.Default);

    // --- ShipTypeCategory (glyph bucket) ---

    [Test]
    [Arguments("Sailing", ShipCategory.Sail)]
    [Arguments("Pleasure craft", ShipCategory.Sail)]
    [Arguments("Fishing", ShipCategory.Fish)]
    [Arguments("Cargo", ShipCategory.Commercial)]
    [Arguments("Tanker", ShipCategory.Commercial)]
    [Arguments("Passenger", ShipCategory.Commercial)]
    [Arguments("Tug", ShipCategory.Commercial)]
    [Arguments("Military", ShipCategory.Service)]
    [Arguments("SAR", ShipCategory.Service)]
    public async Task ShipTypeCategory_KnownTypes(string shipType, ShipCategory expected)
        => await Assert.That(AisPalette.ShipTypeCategory(shipType)).IsEqualTo(expected);

    [Test]
    public async Task ShipTypeCategory_Unknown_ReturnsNone()
    {
        await Assert.That(AisPalette.ShipTypeCategory(null)).IsEqualTo(ShipCategory.None);
        await Assert.That(AisPalette.ShipTypeCategory("")).IsEqualTo(ShipCategory.None);
        await Assert.That(AisPalette.ShipTypeCategory("Dredger")).IsEqualTo(ShipCategory.None);
    }
}
