using System.Globalization;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Charts;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="IChartLayers.DepthShades"/>: the legend's colours are what
/// the chart shows.</summary>
public class DepthShadesTests
{
    private static Rgba Parse(string css) => new(
        byte.Parse(css.AsSpan(1, 2), NumberStyles.HexNumber), byte.Parse(css.AsSpan(3, 2), NumberStyles.HexNumber),
        byte.Parse(css.AsSpan(5, 2), NumberStyles.HexNumber), 255);

    [Test]
    public async Task There_Are_None_Without_An_Electronic_Chart()
    {
        var rig = new S57Rig(chart: false);
        rig.Settle();
        await Assert.That(rig.Charts.DepthShades).IsEmpty();

        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Charts.DepthShades).IsNotEmpty();

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(rig.Charts.DepthShades).IsEmpty();
    }

    [Test]
    public async Task The_Steps_Go_From_What_Dries_To_The_Deepest_And_Then_Unsurveyed()
    {
        var shades = new S57Rig().Charts.DepthShades;

        await Assert.That(shades.Select(s => (s.Kind, s.FromM))).IsEquivalentTo(new (DepthShadeKind, double?)[]
        {
            (DepthShadeKind.Dries, null), (DepthShadeKind.Depth, 0),
            (DepthShadeKind.Depth, S57Style.ShallowFromM), (DepthShadeKind.Depth, S57Style.MediumFromM),
            (DepthShadeKind.Depth, S57Style.DeepFromM), (DepthShadeKind.Unsurveyed, null),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(ChartThemeKind.Light)]
    [Arguments(ChartThemeKind.HighContrast)]
    [Arguments(ChartThemeKind.Dark)]
    [Arguments(ChartThemeKind.Night)]
    public async Task A_Swatch_Has_The_Colour_The_Screen_Shows(ChartThemeKind look)
    {
        bool night = look == ChartThemeKind.Night;
        var rig = new S57Rig();
        rig.Bridge.LightTheme = look == ChartThemeKind.Light;
        rig.Bridge.HighContrastTheme = look == ChartThemeKind.HighContrast;
        rig.Host.Theme.Refresh();
        rig.Host.Theme.SetNight(night);
        var filter = new ChartFilter(120, 80, 90);
        rig.Charts.SetChartFilter(filter);
        rig.Settle();

        var palette = S57Style.Chart.PaletteOf(look);
        var sent = rig.Bridge.SlotMatrices[SceneSlot.BaseCharts];
        foreach (var (shade, color) in rig.Charts.DepthShades.Zip(new[]
        {
            S57Color.Drying, S57Color.VeryShallow, S57Color.Shallow, S57Color.Medium, S57Color.Deep, S57Color.Unsurveyed,
        }))
        {
            var from = palette[(byte)color];
            var expected = ColorChainTests.Shader(sent, sent.Length, [from.R / 255.0, from.G / 255.0, from.B / 255.0]);
            var seen = Parse(shade.Color);
            // The renderer is sent floats: a channel may round one step apart.
            foreach (var (channel, want) in new int[] { seen.R, seen.G, seen.B }.Zip(expected))
                await Assert.That(Math.Abs(channel - want * 255)).IsLessThanOrEqualTo(1);
        }
    }

    [Test]
    public async Task The_List_Is_Made_Again_Only_When_The_Theme_Or_The_Filter_Changes()
    {
        var rig = new S57Rig();
        var first = rig.Charts.DepthShades;
        await Assert.That(rig.Charts.DepthShades).IsSameReferenceAs(first);

        rig.Charts.SetChartFilter(new ChartFilter(100, 100, 50));
        var dimmed = rig.Charts.DepthShades;
        await Assert.That(dimmed[4].Color).IsNotEqualTo(first[4].Color);

        rig.Host.Theme.SetNight(true);
        await Assert.That(rig.Charts.DepthShades[4].Color).IsNotEqualTo(dimmed[4].Color);
    }

    // An electronic chart laid over the vector base map: that brings the look's
    // palette under the filter, and with it other limits.
    [Test]
    public async Task The_List_Is_Made_Again_When_The_Limits_Of_The_Filter_Change()
    {
        var rig = new S57Rig(chart: false);
        rig.Bridge.LightTheme = true;
        rig.Host.Theme.Refresh();
        rig.Charts.SetChartFilter(new ChartFilter(50, 100, 100));
        rig.Charts.AddChartLayer(new ChartSource("enc", "https://enc/{z}/{x}/{y}", 9, 13, null, 0, "", true, S57Style.Id));
        var alone = rig.Charts.DepthShades;

        rig.Add("base", OsmBaseStyle.Id);

        await Assert.That(rig.Charts.DepthShades[4].Color).IsNotEqualTo(alone[4].Color);
    }
}
