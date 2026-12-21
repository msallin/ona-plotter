using Bunit;
using OnaPlotter.Components.Shared;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for <see cref="DirectionValue"/>, the one Razor renderer of
/// a direction with its T / M.
/// </summary>
public class DirectionValueTests
{
    [Test]
    public async Task Reading_RendersDegreesAndTheReferenceInTheUnitClass()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<DirectionValue>(p => p
            .Add(x => x.Reading, new DirectionReading(100 * Math.PI / 180, NorthReference.Magnetic))
            .Add(x => x.UnitClass, "dash-unit"));
        await Assert.That(cut.Markup.Trim()).IsEqualTo("100°<span class=\"dash-unit\">M</span>");
    }

    [Test]
    public async Task DefaultUnitClass_IsTheHudUnit()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<DirectionValue>(p => p
            .Add(x => x.Reading, new DirectionReading(0, NorthReference.True)));
        await Assert.That(cut.Find(".hud-unit").TextContent).IsEqualTo("T");
    }

    [Test]
    public async Task NoReading_IsDashesWithoutASuffix()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<DirectionValue>(p => p.Add(x => x.Reading, null));
        await Assert.That(cut.Markup.Trim()).IsEqualTo("--°");
    }
}
