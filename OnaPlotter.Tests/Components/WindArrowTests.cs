using Bunit;
using OnaPlotter.Components.Weather;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the forecast tables' wind arrow: a fixed-size SVG turned by the
/// "from" direction about its centre, in the cell's ink, with the
/// direction as its accessible name, and nothing for an unknown direction.
/// </summary>
public class WindArrowTests
{
    private static IRenderedComponent<WindArrow> Render(BunitContext ctx, int? fromDeg) =>
        ctx.Render<WindArrow>(p => p.Add(x => x.FromDeg, fromDeg));

    [Test]
    [Arguments(0)]     // north: points down the screen
    [Arguments(45)]
    [Arguments(90)]    // east: points west
    [Arguments(180)]
    [Arguments(230)]   // south-west, the usual Atlantic wind
    [Arguments(270)]
    [Arguments(359)]
    public async Task Direction_RotatesTheArrowAboutTheCentre(int fromDeg)
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, fromDeg);

        var svg = cut.Find("svg.wx-arrow");
        // A square box centred on the origin the rotation turns about.
        await Assert.That(svg.GetAttribute("viewBox")).IsEqualTo("-12 -12 24 24");
        var polygon = cut.Find("svg.wx-arrow polygon");
        await Assert.That(polygon.GetAttribute("transform")).IsEqualTo($"rotate({fromDeg})");
        await Assert.That(polygon.GetAttribute("fill")).IsEqualTo("currentColor");
        await Assert.That(cut.Find("svg.wx-arrow title").TextContent).IsEqualTo($"from {fromDeg:000}°T");
        // No font glyph left to spill out of a narrow inline box.
        await Assert.That(cut.Markup).DoesNotContain("↓");
    }

    [Test]
    public async Task NoDirection_DrawsNothing()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, null);

        await Assert.That(cut.Markup.Trim()).IsEmpty();
    }
}
