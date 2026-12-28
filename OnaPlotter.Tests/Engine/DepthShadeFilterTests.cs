using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.ColorMath;

namespace OnaPlotter.Tests.Engine;

/// <summary>Whatever the chart filter's sliders say, the depth shades of an
/// electronic chart keep their order and stay apart: by day by their contrast,
/// at night, where the shades are too dark for a ratio to say much, by their
/// OKLab difference.</summary>
public class DepthShadeFilterTests
{
    // The sliders of the Charts section.
    private const int SliderMin = 50, SliderMax = 150, SliderStep = 5;

    private static Rgba Parse(string css) => new(
        byte.Parse(css.AsSpan(1, 2), NumberStyles.HexNumber), byte.Parse(css.AsSpan(3, 2), NumberStyles.HexNumber),
        byte.Parse(css.AsSpan(5, 2), NumberStyles.HexNumber), 255);

    // The four water shades, from the deepest.
    private static Rgba[] WaterShades(S57Rig rig) =>
        [.. rig.Charts.DepthShades.Skip(1).Take(4).Reverse().Select(s => Parse(s.Color))];

    [Test]
    [Arguments(ChartThemeKind.Light)]
    [Arguments(ChartThemeKind.HighContrast)]
    [Arguments(ChartThemeKind.Dark)]
    [Arguments(ChartThemeKind.Night)]
    public async Task Every_Slider_Setting_Keeps_The_Depth_Shades_In_Order_And_Apart(ChartThemeKind look)
    {
        bool night = look == ChartThemeKind.Night;
        bool light = look is ChartThemeKind.Light or ChartThemeKind.HighContrast;
        var rig = new S57Rig();
        rig.Bridge.LightTheme = light;
        rig.Bridge.HighContrastTheme = look == ChartThemeKind.HighContrast;
        rig.Host.Theme.Refresh();
        rig.Host.Theme.SetNight(night);
        // The deeper the water, the brighter only on the light theme.
        bool deepIsBright = light;
        var fused = new List<string>();

        for (int contrast = SliderMin; contrast <= SliderMax; contrast += SliderStep)
        for (int saturation = SliderMin; saturation <= SliderMax; saturation += SliderStep)
        for (int brightness = SliderMin; brightness <= SliderMax; brightness += SliderStep)
        {
            rig.Charts.SetChartFilter(new ChartFilter(contrast, saturation, brightness));
            var water = WaterShades(rig);
            await Assert.That(water.Length).IsEqualTo(4);
            for (int i = 1; i < water.Length; i++)
            {
                Rgba deeper = water[i - 1], shallower = water[i];
                double apart = night ? Difference(deeper, shallower) : Contrast(deeper, shallower);
                double least = night ? 2 : 1.08;
                if (Luminance(deeper) > Luminance(shallower) != deepIsBright || apart < least)
                    fused.Add($"{contrast}/{saturation}/{brightness}: step {i}, {apart:F3}");
            }
        }

        await Assert.That(fused).IsEmpty();
    }

    [Test]
    public async Task The_Limit_Is_On_The_Base_Charts_Only_And_Ends_With_The_Electronic_Chart()
    {
        var rig = new S57Rig();
        var boosted = new ChartFilter(150, 130, 150);
        rig.Charts.SetChartFilter(boosted);
        rig.Settle();

        await Assert.That(Slot(rig, SceneSlot.BaseCharts)).IsEquivalentTo(Chain(c => c.Saturate(1.3)), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Slot(rig, SceneSlot.ChartOverlays)).IsEquivalentTo(
            Chain(c => c.Contrast(1.5).Saturate(1.3).Brightness(1.5)), TUnit.Assertions.Enums.CollectionOrdering.Matching);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(Slot(rig, SceneSlot.BaseCharts)).IsEquivalentTo(Slot(rig, SceneSlot.ChartOverlays), TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // And back with it.
        rig.Add("enc");
        rig.Settle();
        await Assert.That(Slot(rig, SceneSlot.BaseCharts)).IsEquivalentTo(Chain(c => c.Saturate(1.3)), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private static float[] Slot(S57Rig rig, SceneSlot slot) => rig.Bridge.SlotMatrices[slot];

    private static float[] Chain(Action<ColorChain> build)
    {
        var chain = new ColorChain();
        build(chain);
        var floats = new float[chain.Length];
        chain.CopyTo(floats);
        return floats;
    }
}
