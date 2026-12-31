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
    [Arguments(1001, 800, true)]
    [Arguments(1000, 801, true)]
    [Arguments(800, 1000, false)]
    public async Task A_Measurement_Is_For_The_Chart_It_Was_Made_On(double width, double height, bool same)
        => await Assert.That(Card(500).IsFor(width, height)).IsEqualTo(same);

    [Test]
    [Arguments(319, 100, true)]
    [Arguments(321, 100, false)]
    [Arguments(100, 519, true)]
    [Arguments(100, 521, false)]
    // From the right and from below.
    [Arguments(319, 519, true)]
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
    public async Task A_Free_Part_Exactly_That_Much_Larger_Takes_The_Place()
    {
        // Beside the card 640 x 800, then below it 1000 x 640: 1.25 times it.
        var hud = new HudBoxes();
        hud.Set([1000, 800, 0, 0, 360, 500]);
        hud.Set([1000, 800, 0, 0, 360, 160]);

        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 160, 0, 0));
    }

    // The area is what is left of the chart, whichever edges are covered.
    [Test]
    public async Task A_Free_Part_Under_A_Card_At_The_Right_Or_The_Bottom_Is_Measured_By_What_Is_Left()
    {
        var hud = new HudBoxes();
        hud.Set([1000, 800, 700, 0, 1000, 800]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 0, 300, 0));
        // The card goes to the bottom: 1000 x 700 is exactly 1.25 times 700 x 800.
        hud.Set([1000, 800, 0, 700, 1000, 800]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 0, 0, 100));
        // And back to the right, where 700 x 800 is smaller: it stays.
        hud.Set([1000, 800, 900, 700, 1000, 800]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 0, 0, 100));
    }

    // A card on the point's right.
    [Test]
    public async Task What_Lies_Beside_The_Point_Within_The_Reach_Covers_It()
    {
        var hud = new HudBoxes();
        hud.Set([1000, 800, 500, 300, 600, 500]);

        await Assert.That(hud.Covers(new ScreenPoint(490, 400), 20)).IsTrue();
        await Assert.That(hud.Covers(new ScreenPoint(550, 290), 20)).IsTrue();
        await Assert.That(hud.Covers(new ScreenPoint(470, 400), 20)).IsFalse();
    }

    [Test]
    public async Task Once_The_Hud_Is_Still_The_Free_Part_Grows_Where_It_Is()
    {
        var hud = Card(500);
        // The card 20 px wider for a moment, a stale badge.
        hud.Set([1000, 800, 0, 0, 320, 500]);
        hud.Set([1000, 800, 0, 0, 300, 500]);
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(320, 0, 0, 0));
        hud.Settle();
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(300, 0, 0, 0));

        // A little more room elsewhere is not worth a move.
        hud.Set([1000, 800, 0, 0, 300, 200]);
        hud.Settle();
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(300, 0, 0, 0));
    }

    [Test]
    public async Task A_Larger_Part_That_Does_Not_Hold_The_One_The_Boat_Is_In_Waits_For_It_To_Go()
    {
        // Below the card 1000 x 600; then the card narrows and 900 x 800 beside it is larger.
        var hud = new HudBoxes();
        hud.Set([1000, 800, 0, 0, 300, 200]);
        hud.Set([1000, 800, 0, 0, 100, 200]);

        hud.Settle();
        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 200, 0, 0));
    }

    [Test]
    public async Task A_Card_Lower_Down_Gives_The_Room_Above_It()
    {
        var hud = new HudBoxes();
        hud.Set([1000, 800, 0, 500, 1000, 800]);
        // 1000 x 700 after 1000 x 500.
        hud.Set([1000, 800, 0, 700, 1000, 800]);

        await Assert.That(hud.Covered).IsEqualTo(new FitInsets(0, 0, 0, 100));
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
