using Bunit;
using OnaPlotter.Components.Pages;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

public sealed class HelpColregsTests
{
    [Test]
    [Arguments(false, "slower than 0.5 kn)")]
    [Arguments(true, "slower than 0.6 mph)")]
    public async Task TheSpeedOfAStoppedVessel_IsInTheHelmsUnit(bool imperial, string told)
    {
        await using var ctx = new BunitContext();
        ctx.ShowIn(imperial ? UnitSystem.ImperialUs : UnitSystem.NauticalMetric);

        var cut = ctx.Render<HelpColregs>();

        string rules = string.Join(' ', cut.Find("article").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        await Assert.That(rules).Contains(told);
    }
}
