using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Tests.Engine.Layers.Regions;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary><see cref="SlotColorFilters"/>: when the base charts' chain is
/// composed anew, and within which limits. Which slot takes what is in
/// ChartLayersTests.</summary>
public class SlotColorFiltersTests
{
    // Less contrast and brightness than some looks take.
    private static readonly ChartFilter Faint = new(50, 100, 50);

    private static float[] Chain(ChartFilter filter, bool night = false)
    {
        var chain = new ColorChain().Contrast(filter.Contrast / 100.0).Saturate(filter.Saturation / 100.0).Brightness(filter.Brightness / 100.0);
        if (night) SlotColorFilters.AppendNight(chain);
        var floats = new float[ColorMatrixLayout.MaxLength];
        return floats[..chain.CopyTo(floats)];
    }

    private static (AnnotationRig Rig, SlotColorFilters Filters) Filtered(ChartThemeChoice choice)
    {
        var rig = new AnnotationRig();
        rig.Host.Theme.SetChoice(choice);
        var filters = new SlotColorFilters(rig.Host, nightWash: false);
        filters.FollowTheme();
        filters.SetFilter(Faint);
        return (rig, filters);
    }

    private static async Task Base(AnnotationRig rig, float[] chain) =>
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(chain, CollectionOrdering.Matching);

    [Test]
    public async Task Another_Look_Has_Its_Own_Limits()
    {
        var (rig, filters) = Filtered(ChartThemeChoice.Dark);
        filters.SetContent(depths: false, palettes: true);
        await Base(rig, Chain(Faint));

        rig.Host.Theme.SetChoice(ChartThemeChoice.Light);
        filters.FollowTheme();
        await Base(rig, Chain(new ChartFilter(75, 100, 85)));
    }

    [Test]
    public async Task What_Is_Among_The_Charts_Counts_Each_By_Itself()
    {
        var (rig, filters) = Filtered(ChartThemeChoice.Light);
        await Base(rig, Chain(Faint));

        filters.SetContent(depths: false, palettes: true);
        await Base(rig, Chain(new ChartFilter(75, 100, 85)));

        filters.SetContent(depths: false, palettes: false);
        filters.SetFilter(new ChartFilter(150, 100, 100));
        await Base(rig, Chain(new ChartFilter(150, 100, 100)));

        // Depth shades take no more contrast than the chart was made with.
        filters.SetContent(depths: true, palettes: false);
        await Base(rig, Chain(ChartFilter.None));
    }

    [Test]
    public async Task At_Night_The_Limits_Are_The_Nights()
    {
        var (rig, filters) = Filtered(ChartThemeChoice.Light);
        filters.SetContent(depths: true, palettes: false);
        var color = new Rgba(100, 150, 200, 255);
        var night = ChartFilterLimits.For(ChartThemeKind.Night, depths: true, palettes: false).Apply(Faint);
        var expected = SlotColorFilters.AppendNight(new ColorChain()
            .Contrast(night.Contrast / 100.0).Saturate(night.Saturation / 100.0).Brightness(night.Brightness / 100.0)).Apply(color);

        // Asked for before the chart is in night mode.
        await Assert.That(filters.OnBaseChart(color, night: true)).IsEqualTo(expected);

        rig.Host.Theme.SetNight(true);
        filters.FollowTheme();
        await Base(rig, Chain(night, night: true));

        // By day again, the slots follow at the next frame and not before.
        rig.Host.Theme.SetNight(false);
        filters.SetFilter(Faint);
        await Base(rig, Chain(night, night: true));
    }
}
