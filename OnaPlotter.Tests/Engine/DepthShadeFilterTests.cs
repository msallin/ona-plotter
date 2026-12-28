using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>Whatever the chart filter's sliders say, the depth shades of an
/// electronic chart keep their order and stay apart.</summary>
public class DepthShadeFilterTests
{
    // The sliders of the Charts section.
    private const int SliderMin = 50, SliderMax = 150, SliderStep = 5;

    private static double Luminance(string css)
    {
        static double Linear(string hex)
        {
            double s = byte.Parse(hex, NumberStyles.HexNumber) / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(css[1..3]) + 0.7152 * Linear(css[3..5]) + 0.0722 * Linear(css[5..7]);
    }

    // The four water shades, from the deepest.
    private static double[] WaterBrightness(S57Rig rig) =>
        [.. rig.Charts.DepthShades.Skip(1).Take(4).Reverse().Select(s => Luminance(s.Color))];

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task Every_Slider_Setting_Keeps_The_Depth_Shades_In_Order_And_Apart(bool light, bool night)
    {
        var rig = new S57Rig();
        rig.Bridge.LightTheme = light;
        rig.Host.Theme.Refresh();
        rig.Host.Theme.SetNight(night);
        // The deeper the water, the brighter only on the light theme.
        bool deepIsBright = light && !night;
        var fused = new List<string>();

        for (int contrast = SliderMin; contrast <= SliderMax; contrast += SliderStep)
        for (int saturation = SliderMin; saturation <= SliderMax; saturation += SliderStep)
        for (int brightness = SliderMin; brightness <= SliderMax; brightness += SliderStep)
        {
            rig.Charts.SetChartFilter(new ChartFilter(contrast, saturation, brightness));
            var water = WaterBrightness(rig);
            for (int i = 1; i < water.Length; i++)
            {
                double deeper = water[i - 1], shallower = water[i];
                double apart = (Math.Max(deeper, shallower) + 0.05) / (Math.Min(deeper, shallower) + 0.05);
                // The night filter leaves little between the shades as they
                // are; a helm who dims the chart below that keeps the order.
                double least = !night ? 1.08 : contrast >= 100 && brightness >= 100 ? 1.04 : 1;
                if (deeper > shallower != deepIsBright || apart < least)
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
