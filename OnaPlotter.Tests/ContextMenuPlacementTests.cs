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
    [Arguments(120, 100, 800, "left:min(120px, 100cqi - var(--ctx-width, 0px));top:100px;--ctx-room:calc(100cqb - 100px - var(--panel-bottom) - 8px)")]
    // a phone in landscape, pressed near the bar
    [Arguments(200, 300, 342, "left:min(200px, 100cqi - var(--ctx-width, 0px));bottom:42px;--ctx-room:calc(300px - var(--hud-edge))")]
    public async Task Opens_Toward_The_Larger_Half(int x, int y, int height, string expected)
    {
        var style = ContextMenuPlacement.Style(x, y, height);
        await Assert.That(style).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0, 400, 800, "left:min(0px, 100cqi - var(--ctx-width, 0px));top:400px;")] // the exact middle
    [Arguments(10, 500, 0, "left:min(10px, 100cqi - var(--ctx-width, 0px));top:500px;")] // height not known yet
    [Arguments(10, 500, -1, "left:min(10px, 100cqi - var(--ctx-width, 0px));top:500px;")]
    [Arguments(10, 900, 800, "left:min(10px, 100cqi - var(--ctx-width, 0px));bottom:0px;")] // a stale height after a resize
    [Arguments(-5, -3, 800, "left:min(0px, 100cqi - var(--ctx-width, 0px));top:0px;")]
    public async Task Edge_Cases_Stay_On_The_Map(int x, int y, int height, string expectedStart)
    {
        var style = ContextMenuPlacement.Style(x, y, height);
        await Assert.That(style).StartsWith(expectedStart);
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
            await Assert.That(style).StartsWith("left:min(12.3px, 100cqi - var(--ctx-width, 0px));top:56.8px;");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
