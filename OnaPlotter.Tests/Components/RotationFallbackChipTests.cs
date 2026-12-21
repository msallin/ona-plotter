using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the chip that says a course-up / head-up chart is
/// showing north up: nothing while the chart turns as asked, otherwise a
/// status line naming what is missing (the orientation switch itself is
/// out of sight in the More menu).
/// </summary>
public class RotationFallbackChipTests
{
    [Test]
    public async Task None_RendersNothing()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<RotationFallbackChip>(p => p.Add(x => x.Fallback, ChartRotationFallback.None));
        await Assert.That(cut.Markup.Trim()).IsEmpty();
    }

    [Test]
    [Arguments(ChartRotationFallback.NoTrueHeading, "no true heading", "Head-up needs a true heading")]
    [Arguments(ChartRotationFallback.NoTrueCourse, "no true COG", "Course-up needs a true COG")]
    [Arguments(ChartRotationFallback.HeadingStale, "heading stale", "Head-up needs a live heading")]
    [Arguments(ChartRotationFallback.PositionStale, "position stale", "Course-up needs a live position fix")]
    public async Task Fallback_SaysNorthUpAndWhy(ChartRotationFallback fallback, string detail, string tooltipStart)
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<RotationFallbackChip>(p => p.Add(x => x.Fallback, fallback));
        var chip = cut.Find(".rotation-fallback-chip");

        // A status line in the safety-chip frame, not a button.
        await Assert.That(chip.TagName).IsEqualTo("DIV");
        await Assert.That(chip.GetAttribute("role")).IsEqualTo("status");
        await Assert.That(chip.ClassList.Contains("harbor-chip")).IsTrue();
        await Assert.That(cut.Find(".harbor-chip-label").TextContent).IsEqualTo("North up");
        await Assert.That(cut.Find(".harbor-chip-detail").TextContent).IsEqualTo(detail);
        // The tooltip names the paths that would fix it.
        await Assert.That(chip.GetAttribute("title")!).StartsWith(tooltipStart);
        if (fallback is ChartRotationFallback.NoTrueHeading or ChartRotationFallback.NoTrueCourse)
            await Assert.That(chip.GetAttribute("title")!).Contains("navigation.magneticVariation");
    }

    [Test]
    public async Task UndefinedFallback_Throws()
    {
        await Assert.That(() => RotationFallbackChip.Detail((ChartRotationFallback)9))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RotationFallbackChip.Tooltip((ChartRotationFallback)9))
            .Throws<ArgumentOutOfRangeException>();
    }
}
