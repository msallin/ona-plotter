using Bunit;
using OnaPlotter.Components.Shared;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the empty state of the wind rose and SailSteer: the
/// feed's diagnosis comes before the page's own message.
/// </summary>
public class InstrumentEmptyStateTests
{
    [Test]
    [Arguments(false, false, "No Signal K feed")]
    [Arguments(false, true, "No Signal K feed")]
    [Arguments(true, true, "Signal K feed stale")]
    [Arguments(true, false, "Awaiting wind sensor")]
    public async Task Names_The_Missing_Layer(bool connected, bool stale, string title)
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<InstrumentEmptyState>(p => p
            .Add(x => x.Connected, connected)
            .Add(x => x.Stale, stale)
            .Add(x => x.LiveTitle, "Awaiting wind sensor")
            .Add(x => x.LiveDetail, "Check the sensor."));

        await Assert.That(cut.Find("[role=status] strong").TextContent).IsEqualTo(title);
        await Assert.That(cut.Find("[role=status]").TextContent.Contains("Check the sensor."))
            .IsEqualTo(connected && !stale);
    }
}
