using OnaPlotter.Engine;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>The HUD as a followed boat sees it: what is free of it, which free
/// part it stays with, and whether something lies over the boat.</summary>
public class HudBoxesTests
{
    // A 1000 x 800 chart with a card in the top left corner.
    private static HudBoxes Card(double bottom)
    {
        var hud = new HudBoxes();
        hud.Set([1000, 800, 0, 0, 300, bottom]);
        return hud;
    }

    [Test]
    public async Task Nothing_Is_Covered_Until_The_Hud_Is_Measured()
    {
        var hud = new HudBoxes();
        await Assert.That(hud.Covered).IsEqualTo(default(FitInsets));
        await Assert.That(hud.IsFor(0, 0)).IsFalse();
        await Assert.That(hud.Covers(new ScreenPoint(10, 10), 20)).IsFalse();
        // The page found no chart to measure.
        hud.Set([]);
        await Assert.That(hud.IsFor(0, 0)).IsFalse();
    }

    [Test]
    [Arguments(1000.6, 799.5, true)]
    [Arguments(800, 1000, false)]
    public async Task A_Measurement_Is_For_The_Chart_It_Was_Made_On(double width, double height, bool same)
        => await Assert.That(Card(500).IsFor(width, height)).IsEqualTo(same);

    [Test]
    [Arguments(319, 100, true)]
    [Arguments(321, 100, false)]
    [Arguments(100, 519, true)]
    [Arguments(100, 521, false)]
    public async Task What_Reaches_Within_The_Reach_Covers_The_Point(double x, double y, bool covered)
        => await Assert.That(Card(500).Covers(new ScreenPoint(x, y), 20)).IsEqualTo(covered);

    [Test]
    public async Task A_Free_Part_That_Is_Still_Free_Stays_Until_Another_Is_Clearly_Larger()
    {
        // Beside the card 700 x 800, below it 1000 x 300.
        var hud = Card(500);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(300, 0, 0, 0));
        // Below it 1000 x 600: a little more, and the boat stays.
        hud.Set([1000, 800, 0, 0, 300, 200]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(300, 0, 0, 0));
        // 1000 x 720.
        hud.Set([1000, 800, 0, 0, 300, 80]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 80, 0, 0));
        // A banner reaches into it: beside or below, it is what is free now.
        hud.Set([1000, 800, 0, 0, 300, 80, 0, 0, 1000, 120]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 120, 0, 0));
    }

    [Test]
    public async Task Once_The_Hud_Is_Still_The_Free_Part_Grows_Where_It_Is()
    {
        var hud = Card(500);
        // The card 20 px wider for a moment, a stale badge.
        hud.Set([1000, 800, 0, 0, 320, 500]);
        hud.Set([1000, 800, 0, 0, 300, 500]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(320, 0, 0, 0));
        await Assert.That(hud.CanSettle).IsTrue();
        hud.Settle();
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(300, 0, 0, 0));

        // A little more room elsewhere is not worth a move.
        hud.Set([1000, 800, 0, 0, 300, 200]);
        await Assert.That(hud.CanSettle).IsFalse();
        hud.Settle();
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(300, 0, 0, 0));
    }

    [Test]
    public async Task A_Chart_Of_Another_Size_Starts_Anew()
    {
        var hud = Card(500);
        hud.Set([1010, 800, 0, 0, 300, 200]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 200, 0, 0));
    }

    [Test]
    [Arguments(95, 0)]
    [Arguments(96, 304)]
    public async Task A_Free_Part_Too_Small_For_The_Boat_Counts_As_None(double free, double top)
    {
        // A phone held flat, cards over all but a strip.
        var hud = new HudBoxes();
        hud.Set([800, 400, 0, 0, 800, 400 - free]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, top, 0, 0));
    }
}
