using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the chart-upscale (overzoom) helper.
/// </summary>
public class ChartUpscaleTests
{
    [Test]
    [Arguments(-1, 0)]
    [Arguments(0, 0)]
    [Arguments(5, 5)]
    [Arguments(6, 5)]
    public async Task ClampLevels_KeepsToTheRange(int levels, int expected) =>
        await Assert.That(ChartUpscale.ClampLevels(levels)).IsEqualTo(expected);

    [Test]
    public async Task Effective_DisabledMaster_ReturnsZero() =>
        await Assert.That(ChartUpscale.Effective(false, 5)).IsEqualTo(0);

    [Test]
    public async Task MapMaxZoom_ReachesTopOfUpscaleBand()
    {
        // The map's zoom cap must cover the native pyramid plus the
        // largest level the clamp lets through, or the helm is stopped
        // before the overzoom band.
        int topOfBand = ChartUpscale.NativeMaxZoom + ChartUpscale.Effective(true, int.MaxValue);
        await Assert.That(topOfBand).IsEqualTo(ChartUpscale.MapMaxZoom);
    }
}
