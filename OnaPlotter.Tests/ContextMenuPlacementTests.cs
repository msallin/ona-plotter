using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Long-press menu placement: opens toward the larger half of the map
/// so its items stay reachable on a landscape phone.
/// </summary>
public class ContextMenuPlacementTests
{
    [Test]
    public async Task UpperHalf_Opens_Downward_From_The_Press()
    {
        var style = ContextMenuPlacement.Style(120, 100, 800);
        await Assert.That(style).IsEqualTo(
            "left:120px;top:100px;--ctx-room:calc(100cqb - 100px - var(--panel-bottom) - 8px)");
    }

    [Test]
    public async Task LowerHalf_Opens_Upward_Above_The_Press()
    {
        // Phone in landscape: 342 px of chart, long-press near the bar.
        var style = ContextMenuPlacement.Style(200, 300, 342);
        await Assert.That(style).IsEqualTo(
            "left:200px;bottom:42px;--ctx-room:calc(300px - var(--hud-edge))");
    }

    [Test]
    public async Task ExactMiddle_Opens_Downward()
    {
        var style = ContextMenuPlacement.Style(0, 400, 800);
        await Assert.That(style).StartsWith("left:0px;top:400px;");
    }

    [Test]
    public async Task UnknownHeight_Falls_Back_To_Downward()
    {
        var style = ContextMenuPlacement.Style(10, 500, 0);
        await Assert.That(style).StartsWith("left:10px;top:500px;");
    }

    [Test]
    public async Task NegativeHeight_Falls_Back_To_Downward()
    {
        var style = ContextMenuPlacement.Style(10, 500, -1);
        await Assert.That(style).StartsWith("left:10px;top:500px;");
    }

    [Test]
    public async Task Press_Below_The_Map_Clamps_Bottom_To_Zero()
    {
        // Stale height after a resize: the press lies past the bottom edge.
        var style = ContextMenuPlacement.Style(10, 900, 800);
        await Assert.That(style).StartsWith("left:10px;bottom:0px;");
    }

    [Test]
    public async Task Negative_Coordinates_Clamp_To_Zero()
    {
        var style = ContextMenuPlacement.Style(-5, -3, 800);
        await Assert.That(style).StartsWith("left:0px;top:0px;");
    }

    [Test]
    public async Task Fractions_Use_Invariant_Decimal_Point()
    {
        // A comma decimal (de-CH helm) would make the CSS invalid.
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var style = ContextMenuPlacement.Style(12.34, 56.78, 800);
            await Assert.That(style).StartsWith("left:12.3px;top:56.8px;");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
