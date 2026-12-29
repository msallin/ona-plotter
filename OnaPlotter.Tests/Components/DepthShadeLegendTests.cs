using OnaPlotter.Engine.Render;
using AngleSharp.Dom;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The legend of the depths of an electronic chart, under its row in
/// Layers and in the map legend.</summary>
public class DepthShadeLegendTests
{
    private static readonly DepthShade[] Shades =
    [
        new(DepthShadeKind.Dries, null, "#94bf96"), new(DepthShadeKind.Depth, 0, "#72b2e4"),
        new(DepthShadeKind.Depth, 1.8f, "#a3cfef"), new(DepthShadeKind.Unsurveyed, null, "#a3adb6"),
    ];

    private static SignalkChart S57(string id) => new()
    {
        Identifier = id, Name = id, Type = "S-57", Format = "pbf", Url = $"https://tile.example/{id}/{{z}}/{{x}}/{{y}}",
    };

    [Test]
    [Arguments("m", "from 1.8 m")]
    [Arguments("ft", "from 5.9 ft")]
    [Arguments("fm", "from 0.9 fm")]
    public async Task Each_Step_Is_Named_In_The_Helms_Unit_Beside_Its_Colour(string symbol, string third)
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.NauticalMetric with { Depth = new[] { Unit.Meters, Unit.Feet, Unit.Fathoms }.First(u => u.Symbol == symbol) });
        var cut = ctx.Render<DepthShadeLegend>(p => p.Add(x => x.Shades, Shades));

        var rows = cut.FindAll("li").Select(li => li.TextContent.Trim()).ToArray();
        await Assert.That(rows).IsEquivalentTo(new[]
        {
            "dries", $"from 0.0 {symbol}, or depth unknown", third, "unsurveyed",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(cut.FindAll(".depth-swatch")[2].GetAttribute("style")).IsEqualTo("background: #a3cfef");
    }

    [Test]
    public async Task Layers_Shows_It_Once_Under_The_First_Electronic_Chart_That_Is_On()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, [S57("off"), S57("a"), S57("b")])
            .Add(x => x.Enabled, ["a", "b"])
            .Add(x => x.DepthShades, Shades));
        cut.Find(".section-toggle").Click();

        var legends = cut.FindAll(".chart-depth-legend");
        await Assert.That(legends.Count).IsEqualTo(1);
        // The name alone: the rest of a row's text has an "a" in every chart's.
        var name = legends[0].PreviousElementSibling!.QuerySelector(".chart-name")!.ChildNodes.OfType<IText>()
            .Select(t => t.Text.Trim()).Single(t => t.Length > 0);
        await Assert.That(name).IsEqualTo("a");
    }

    [Test]
    public async Task Layers_Shows_None_Without_An_Electronic_Chart()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<ChartsSection>(p => p.Add(x => x.Charts, [S57("a")]).Add(x => x.Enabled, []));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.FindAll(".depth-legend")).IsEmpty();
    }

    [Test]
    [Arguments("m", "A 1 with a small lowered 8 is 1.8 m.")]
    [Arguments("ft", "A 5 with a small lowered 9 is 5.9 ft.")]
    [Arguments("fm", "0.9 is 0.9 fm.")]
    public async Task The_Map_Legend_Explains_The_Shades_And_Symbols_While_A_Chart_Is_On(string symbol, string sounding)
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.NauticalMetric with { Depth = new[] { Unit.Meters, Unit.Feet, Unit.Fathoms }.First(u => u.Symbol == symbol) });
        var cut = ctx.Render<LegendOverlay>(p => p.Add(x => x.DepthShades, Shades).Add(x => x.Limits, CpaZones.Coastal).Add(x => x.OnDismiss, () => { }));

        var section = cut.Find(".legend-s57");
        await Assert.That(section.TextContent).Contains(sounding);
        await Assert.That(section.TextContent).Contains("Depth over a hazard");
        await Assert.That(section.TextContent).Contains("Light");
        await Assert.That(section.TextContent.ToLowerInvariant()).DoesNotContain("safe");
    }

    [Test]
    public async Task The_Map_Legend_Says_Nothing_Of_Depths_Without_One()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<LegendOverlay>(p => p.Add(x => x.Limits, CpaZones.Coastal).Add(x => x.OnDismiss, () => { }));

        await Assert.That(cut.FindAll(".legend-s57")).IsEmpty();
    }

    [Test]
    [Arguments(ChartThemeKind.Light, "light")]
    [Arguments(ChartThemeKind.HighContrast, "high-contrast")]
    [Arguments(ChartThemeKind.Night, "night")]
    public async Task The_Map_Legends_Swatches_Take_The_Colours_Of_The_Charts_Look(ChartThemeKind look, string name)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<LegendOverlay>(p => p.Add(x => x.DepthShades, Shades).Add(x => x.Look, look).Add(x => x.Limits, CpaZones.Coastal).Add(x => x.OnDismiss, () => { }));

        var lists = cut.FindAll(".legend-list");
        await Assert.That(lists.Count).IsEqualTo(2);
        foreach (var list in lists)
            await Assert.That(list.GetAttribute("data-chart-theme")).IsEqualTo(name);
    }
}
