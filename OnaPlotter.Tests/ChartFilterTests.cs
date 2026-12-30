using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The ranges of the chart filter the helm tunes from the Layers
/// panel: a bad stored value must not make the chart unreadable.</summary>
public class ChartFilterTests
{
    [Test]
    [Arguments(int.MinValue, 50)]
    [Arguments(49, 50)]
    [Arguments(50, 50)]
    [Arguments(150, 150)]
    [Arguments(151, 150)]
    [Arguments(int.MaxValue, 150)]
    public async Task Clamp(int percent, int expected) =>
        await Assert.That(ChartFilter.Clamp(percent)).IsEqualTo(expected);

    [Test]
    public async Task Clamped_Puts_Every_Channel_In_Its_Range()
    {
        await Assert.That(new ChartFilter(130, 110, 95).Clamped()).IsEqualTo(new ChartFilter(130, 110, 95));
        await Assert.That(new ChartFilter(-5, 9999, 9999).Clamped()).IsEqualTo(new ChartFilter(50, 150, 150));
    }
}
