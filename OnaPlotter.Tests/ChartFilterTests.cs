using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The ranges of the chart filter the helm tunes from the Layers
/// panel: a bad stored value must not make the chart unreadable.</summary>
public class ChartFilterTests
{
    [Test]
    public async Task ClampContrastSaturation_BelowFloor_ClampsUp()
    {
        await Assert.That(ChartFilter.ClampContrastSaturation(0)).IsEqualTo(50);
        await Assert.That(ChartFilter.ClampContrastSaturation(-100)).IsEqualTo(50);
        await Assert.That(ChartFilter.ClampContrastSaturation(49)).IsEqualTo(50);
    }

    [Test]
    public async Task ClampContrastSaturation_AboveCeiling_ClampsDown()
    {
        await Assert.That(ChartFilter.ClampContrastSaturation(201)).IsEqualTo(200);
        await Assert.That(ChartFilter.ClampContrastSaturation(int.MaxValue)).IsEqualTo(200);
    }

    [Test]
    public async Task ClampContrastSaturation_InRange_KeepsValue()
    {
        await Assert.That(ChartFilter.ClampContrastSaturation(50)).IsEqualTo(50);
        await Assert.That(ChartFilter.ClampContrastSaturation(100)).IsEqualTo(100);
        await Assert.That(ChartFilter.ClampContrastSaturation(130)).IsEqualTo(130);
        await Assert.That(ChartFilter.ClampContrastSaturation(200)).IsEqualTo(200);
    }

    [Test]
    public async Task ClampBrightness_RangePinned()
    {
        await Assert.That(ChartFilter.ClampBrightness(40)).IsEqualTo(50);
        await Assert.That(ChartFilter.ClampBrightness(50)).IsEqualTo(50);
        await Assert.That(ChartFilter.ClampBrightness(120)).IsEqualTo(120);
        await Assert.That(ChartFilter.ClampBrightness(150)).IsEqualTo(150);
        await Assert.That(ChartFilter.ClampBrightness(200)).IsEqualTo(150);
    }

    [Test]
    public async Task Clamped_Puts_Every_Channel_In_Its_Range()
    {
        await Assert.That(new ChartFilter(130, 110, 95).Clamped()).IsEqualTo(new ChartFilter(130, 110, 95));
        await Assert.That(new ChartFilter(-5, 9999, 9999).Clamped()).IsEqualTo(new ChartFilter(50, 200, 150));
    }
}
