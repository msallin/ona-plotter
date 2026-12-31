using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="PopupPlacement"/>: a popup opens above its anchor with the
/// tip's point the gap away, flips below without room above, takes the
/// roomier side when neither fits, stays inside the padded viewport and out
/// of the HUD bands (the bands given up only when the box cannot fit
/// between them), slides its tip to stay on the anchor and hides it once the
/// box left the anchor; an anchor jittering about the flip point keeps its
/// side; a tooltip sits right of its anchor, left without
/// room; every box lands on whole pixels.
/// </summary>
public class PopupPlacementTests
{
    private const double W = 1000, H = 800;
    private const double Pad = PopupPlacement.PadPx, Tip = PopupPlacement.TipPx;

    private static readonly HudBands None = new();

    // Bands over the whole width.
    private static HudBands Full(double top, double bottom) => Bands((0, 0, W, top), (2, 0, W, bottom));

    private static HudBands Bands(params (int Slot, double Left, double Right, double Depth)[] bands)
    {
        var numbers = new double[HudBands.Count * HudBands.Stride];
        foreach (var (slot, left, right, depth) in bands)
            (numbers[slot * 3], numbers[slot * 3 + 1], numbers[slot * 3 + 2]) = (left, right, depth);
        var hud = new HudBands();
        hud.Set(numbers);
        return hud;
    }

    private static PopupBox Popup(double x, double y, double w = 200, double h = 100, double gap = 1,
        HudBands? hud = null, PopupSide? previous = null) =>
        PopupPlacement.Popup(new ScreenPoint(x, y), gap, w, h, W, H, hud ?? None, previous);

    [Test]
    public async Task A_Popup_Opens_Above_Its_Anchor_Centred_With_The_Tip_On_It()
    {
        var box = Popup(500, 400);

        await Assert.That(box).IsEqualTo(new PopupBox(400, 400 - 1 - Tip - 100, 100, PopupSide.Above));
    }

    [Test]
    public async Task Without_Room_Above_It_Opens_Below_With_The_Tip_On_Top()
    {
        var box = Popup(500, 60);

        await Assert.That(box).IsEqualTo(new PopupBox(400, 60 + 1 + Tip, 100, PopupSide.Below));
    }

    [Test]
    public async Task The_Hud_Bands_Count_As_No_Room()
    {
        // Room above in the viewport, but under the top band.
        var box = Popup(500, 200, hud: Full(top: 120, bottom: 0));
        await Assert.That(box.Side).IsEqualTo(PopupSide.Below);

        // No room above, and the bottom band alone takes the room below:
        // the box stays between the bands, off its anchor.
        await Assert.That(Popup(500, 200, h: 300).Side).IsEqualTo(PopupSide.Below);
        var banded = Popup(500, 200, h: 300, hud: Full(top: 0, bottom: 320));
        await Assert.That(banded.Side).IsEqualTo(PopupSide.Below | PopupSide.TipHidden);
        await Assert.That(banded.Y).IsEqualTo(H - Pad - 320 - 300);
    }

    [Test]
    public async Task An_Attached_Box_Keeps_Its_Side_Until_It_Misses_The_Room_By_More_Than_The_Flip_Margin()
    {
        // The anchor whose box just fits above the top edge.
        const double fits = Pad + 100 + Tip + 1;

        // New, a box a little short of room opens below; one that was above
        // stays there, in the padding, still on its anchor.
        await Assert.That(Popup(500, fits - 5).Side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(500, fits - 5, previous: PopupSide.Above))
            .IsEqualTo(new PopupBox(400, Pad - 5, 100, PopupSide.Above));
        await Assert.That(Popup(500, fits - PopupPlacement.FlipPx - 1, previous: PopupSide.Above).Side)
            .IsEqualTo(PopupSide.Below);

        // Below, it goes back once it fits above, no earlier.
        await Assert.That(Popup(500, fits - 1, previous: PopupSide.Below).Side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(500, fits, previous: PopupSide.Below).Side).IsEqualTo(PopupSide.Above);
    }

    [Test]
    public async Task An_Anchor_Jittering_Sideways_By_A_Hud_Card_Does_Not_Flip_The_Box()
    {
        // A box 200 px wide right of a corner card that takes its room above;
        // it just clears the card's padding with its anchor at x = clears.
        var hud = Bands((0, 0, 300, 150));
        const double clears = 300 + Pad + 100;

        await Assert.That(Popup(clears, 200, hud: hud).Side).IsEqualTo(PopupSide.Above);
        await Assert.That(Popup(clears - 1, 200, hud: hud).Side).IsEqualTo(PopupSide.Below);

        var side = PopupSide.Above;
        foreach (double dx in (double[])[-1, 0, -1, 1, -5, 0])
        {
            var box = Popup(clears + dx, 200, hud: hud, previous: side);
            await Assert.That(box).IsEqualTo(new PopupBox(clears + dx - 100, 200 - 1 - Tip - 100, 100, PopupSide.Above));
            side = box.Side;
        }

        // Clearly beside the card's edge it goes below, and back once clear.
        side = Popup(clears - PopupPlacement.FlipPx - 1, 200, hud: hud, previous: side).Side;
        await Assert.That(side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(clears - 1, 200, hud: hud, previous: side).Side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(clears, 200, hud: hud, previous: side).Side).IsEqualTo(PopupSide.Above);
    }

    [Test]
    public async Task A_Box_Below_Keeps_Its_Place_When_The_Room_There_Runs_A_Little_Short()
    {
        // 700 px tall: no room above; it just fits below at this anchor.
        const double fits = H - Pad - 700 - Tip - 1;

        await Assert.That(Popup(500, fits, h: 700).Side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(500, fits + 5, h: 700, previous: PopupSide.Below))
            .IsEqualTo(new PopupBox(400, H - Pad - 700 + 5, 100, PopupSide.Below));
        await Assert.That(Popup(500, fits + PopupPlacement.FlipPx + 1, h: 700, previous: PopupSide.Below).Side)
            .IsEqualTo(PopupSide.Below | PopupSide.TipHidden);
    }

    [Test]
    public async Task With_Room_On_Neither_Side_It_Changes_Sides_Only_For_Clearly_More_Room()
    {
        // At the middle both sides are equally short; 2 px off it, the box
        // stays where it was, 4 px (8 px of difference) off it changes.
        const PopupSide above = PopupSide.Above | PopupSide.TipHidden, below = PopupSide.Below | PopupSide.TipHidden;

        await Assert.That(Popup(500, H / 2, h: 700).Side).IsEqualTo(above);
        await Assert.That(Popup(500, H / 2 - 2, h: 700, previous: above).Side).IsEqualTo(above);
        await Assert.That(Popup(500, H / 2 + 2, h: 700, previous: below).Side).IsEqualTo(below);
        await Assert.That(Popup(500, H / 2 - 4, h: 700, previous: above).Side).IsEqualTo(below);
        await Assert.That(Popup(500, H / 2 + 4, h: 700, previous: below).Side).IsEqualTo(above);
    }

    [Test]
    public async Task With_Room_On_Neither_Side_It_Takes_The_Roomier_One_And_Hides_The_Tip()
    {
        // 700 px tall in an 800 px chart, anchor a little above the middle:
        // more room below, kept inside the padded viewport.
        var box = Popup(500, 350, h: 700);

        await Assert.That(box.Side).IsEqualTo(PopupSide.Below | PopupSide.TipHidden);
        await Assert.That(box.Y).IsEqualTo(H - Pad - 700);
    }

    [Test]
    public async Task A_Box_Taller_Than_The_Room_Between_The_Bands_Gives_The_Bands_Up()
    {
        var hud = Full(top: 300, bottom: 300);
        var box = Popup(500, 500, h: 300, hud: hud);

        // 200 px between the bands: the whole padded viewport is used.
        await Assert.That(Popup(500, H + 400, h: 300, hud: hud).Y).IsEqualTo(H - Pad - 300);
        await Assert.That(box.Y).IsEqualTo(500 - 1 - Tip - 300);
        await Assert.That(box.Side).IsEqualTo(PopupSide.Above);
    }

    [Test]
    public async Task At_The_Edge_The_Box_Stays_In_The_Viewport_And_The_Tip_Slides_To_The_Anchor()
    {
        var left = Popup(60, 400);
        await Assert.That(left.X).IsEqualTo(Pad);
        await Assert.That(left.TipX).IsEqualTo(60 - Pad);
        await Assert.That(left.Side).IsEqualTo(PopupSide.Above);

        var right = Popup(W - 50, 400);
        await Assert.That(right.X).IsEqualTo(W - Pad - 200);
        await Assert.That(right.TipX).IsEqualTo(W - 50 - (W - Pad - 200));
    }

    [Test]
    public async Task An_Anchor_Off_Screen_Keeps_The_Box_In_View_Without_Its_Tip()
    {
        var offLeft = Popup(-300, 400);
        await Assert.That(offLeft.X).IsEqualTo(Pad);
        await Assert.That(offLeft.TipX).IsEqualTo(PopupPlacement.TipInsetPx);
        await Assert.That(offLeft.Side.HasFlag(PopupSide.TipHidden)).IsTrue();

        var offBottom = Popup(500, H + 400);
        await Assert.That(offBottom.Y).IsEqualTo(H - Pad - 100);
        await Assert.That(offBottom.Side.HasFlag(PopupSide.TipHidden)).IsTrue();
    }

    [Test]
    public async Task A_Box_Wider_Than_The_Chart_Starts_At_Its_Left()
    {
        var box = PopupPlacement.Popup(new ScreenPoint(150, 400), 1, 400, 100, 300, H, None);

        await Assert.That(box.X).IsEqualTo(Pad);
        await Assert.That(box.TipX).IsEqualTo(142);
    }

    [Test]
    public async Task Boxes_Land_On_Whole_Pixels()
    {
        var box = Popup(500.4, 400.6, w: 201.3, h: 99.7);

        await Assert.That(box.X).IsEqualTo(Math.Round(box.X));
        await Assert.That(box.Y).IsEqualTo(Math.Round(box.Y));
        await Assert.That(box.TipX).IsEqualTo(Math.Round(box.TipX));
    }

    [Test]
    public async Task Auto_Pan_Moves_The_View_Until_The_Popup_Fits_Above_Its_Anchor()
    {
        // Fits: no pan.
        await Assert.That(PopupPlacement.AutoPan(new ScreenPoint(500, 400), 1, 200, 100, W, H, None))
            .IsEqualTo(new ScreenPoint(0, 0));

        // Under the top band: the view moves up (the chart down) by what is
        // missing; right of the edge, right by what sticks out.
        var pan = PopupPlacement.AutoPan(new ScreenPoint(950, 200), 1, 200, 100, W, H, Full(top: 150, bottom: 0));
        await Assert.That(pan).IsEqualTo(new ScreenPoint(950 + 100 - (W - Pad), 200 - 1 - Tip - 100 - (150 + Pad)));

        // The anchor under the bottom band: the view moves down.
        var down = PopupPlacement.AutoPan(new ScreenPoint(500, 760), 1, 200, 100, W, H, Full(top: 0, bottom: 100));
        await Assert.That(down).IsEqualTo(new ScreenPoint(0, 760 - (H - Pad - 100)));

        // Taller than the room: its top wins.
        var tall = PopupPlacement.AutoPan(new ScreenPoint(500, 400), 1, 200, 900, W, H, None);
        await Assert.That(tall.Y).IsEqualTo(400 - 1 - Tip - 900 - Pad);
    }

    [Test]
    public async Task A_Tooltip_Sits_Right_Of_Its_Anchor_Or_Left_Without_Room()
    {
        var right = PopupPlacement.Tooltip(new ScreenPoint(300, 400), 16, 120, 40, W, H, None);
        await Assert.That(right).IsEqualTo(new PopupBox(316, 380, 0, PopupSide.Above));

        var left = PopupPlacement.Tooltip(new ScreenPoint(950, 400), 16, 120, 40, W, H, None);
        await Assert.That(left).IsEqualTo(new PopupBox(950 - 16 - 120, 380, 0, PopupSide.Left));

        var bottom = PopupPlacement.Tooltip(new ScreenPoint(300, H - 5), 16, 120, 40, W, H, None);
        await Assert.That(bottom.Y).IsEqualTo(H - Pad - 40);

        var top = PopupPlacement.Tooltip(new ScreenPoint(300, 10), 16, 120, 40, W, H, Full(50, 0));
        await Assert.That(top.Y).IsEqualTo(50 + Pad);
    }

    [Test]
    public async Task A_Band_Counts_Only_Over_The_Boxs_Own_X_Range()
    {
        // A card stack in the top-left corner, 200 px wide and 150 deep; the
        // control bar over the middle of the bottom.
        var hud = Bands((0, 8, 200, 150), (5, 300, 700, 90));

        await Assert.That(Popup(100, 200, hud: hud).Side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(500, 200, hud: hud).Side).IsEqualTo(PopupSide.Above);
        // Off screen below: the bar lifts the box over it, the corner does not.
        await Assert.That(Popup(500, H + 400, hud: hud).Y).IsEqualTo(H - Pad - 90 - 100);
        await Assert.That(Popup(880, H + 400, hud: hud).Y).IsEqualTo(H - Pad - 100);
    }

    [Test]
    public async Task A_Hud_Band_Within_The_Padding_Of_A_Box_Counts()
    {
        await Assert.That(Popup(500, 200, hud: Bands((1, 600 + Pad - 1, 900, 150))).Side).IsEqualTo(PopupSide.Below);
        await Assert.That(Popup(500, 200, hud: Bands((1, 600 + Pad, 900, 150))).Side).IsEqualTo(PopupSide.Above);
    }

    [Test]
    public async Task Bands_Say_Whether_They_Changed_And_Take_No_Wrong_Number()
    {
        var hud = new HudBands();
        var numbers = new double[HudBands.Count * HudBands.Stride];
        await Assert.That(hud.Set(numbers)).IsFalse();
        (numbers[1], numbers[2]) = (100, 40);
        await Assert.That(hud.Set(numbers)).IsTrue();
        await Assert.That(hud.Set(numbers)).IsFalse();
        await Assert.That(hud.Over(0, 50)).IsEqualTo(new ViewInsets(40, 0));

        numbers[2] = double.NaN;
        await Assert.That(hud.Set(numbers)).IsTrue();
        await Assert.That(hud.Over(0, 50)).IsEqualTo(default(ViewInsets));
        await Assert.That(() => hud.Set(new double[3])).Throws<ArgumentException>();
    }

    [Test]
    public async Task Half_A_Pixel_Short_Of_Room_Still_Counts_As_Fitting()
    {
        await Assert.That(Popup(500, Pad + 100 + Tip + 1 - 0.5).Side).IsEqualTo(PopupSide.Above);

        // Below, against a box that had left its anchor above: 96 px there,
        // and the whole height, or half a pixel less, below.
        const PopupSide above = PopupSide.Above | PopupSide.TipHidden;
        const double anchor = Pad + 96 + Tip + 1;
        foreach (double room in (double[])[100, 99.5])
        {
            var box = PopupPlacement.Popup(new ScreenPoint(500, anchor), 1, 200, 100, W, anchor + 1 + Tip + room + Pad, None, above);
            await Assert.That(box.Side).IsEqualTo(PopupSide.Below).Because($"{room} px below");
        }
    }

    [Test]
    public async Task A_Tip_Half_A_Pixel_Off_Its_Anchor_Is_Still_Shown()
    {
        var box = Popup(Pad + PopupPlacement.TipInsetPx - 0.5, 400);

        await Assert.That(box.Side).IsEqualTo(PopupSide.Above);
    }

    [Test]
    public async Task Auto_Pan_Brings_A_Box_Just_Past_The_Padding_Inside_It()
    {
        await Assert.That(Pan(W - 104, 400)).IsEqualTo(new ScreenPoint(4, 0));
    }

    [Test]
    public async Task Auto_Pan_Shows_The_Left_Of_A_Box_Wider_Than_The_Chart()
    {
        var pan = PopupPlacement.AutoPan(new ScreenPoint(500, 400), 1, 1200, 100, W, H, None);

        await Assert.That(pan.X).IsEqualTo(-100 - Pad);
    }

    // The box the tests below pan and place: 200 by 100, its tip 1 px off the anchor.
    private static ScreenPoint Pan(double x, double y, HudBands? hud = null) =>
        PopupPlacement.AutoPan(new ScreenPoint(x, y), 1, 200, 100, W, H, hud ?? None);

    [Test]
    public async Task Auto_Pan_Looks_At_The_Bands_Where_The_Pan_Sideways_Leaves_The_Box()
    {
        // A card in the top-left corner: a box left of the view comes back
        // under it, so the view moves for its height too.
        var pan = Pan(0, 150, Bands((0, 0, 100, 200)));

        await Assert.That(pan).IsEqualTo(new ScreenPoint(-100 - Pad, 150 - 1 - Tip - 100 - (200 + Pad)));
    }

    [Test]
    public async Task A_Tooltip_Changes_Sides_Only_When_The_Right_Runs_Out_And_The_Left_Has_Room()
    {
        static PopupBox Tooltip(double x) => PopupPlacement.Tooltip(new ScreenPoint(x, 400), 16, 120, 40, W, H, None);

        // Up to the padding it stays right of its anchor.
        await Assert.That(Tooltip(W - Pad - 120 - 16).Side).IsEqualTo(PopupSide.Above);
        await Assert.That(Tooltip(W - Pad - 120 - 15).Side).IsEqualTo(PopupSide.Left);

        // A chart too narrow for either side: right of it, pushed back in.
        static PopupBox Narrow(double x) => PopupPlacement.Tooltip(new ScreenPoint(x, 400), 16, 120, 40, 200, H, None);
        await Assert.That(Narrow(Pad + 120 + 16)).IsEqualTo(new PopupBox(Pad, 380, 0, PopupSide.Left));
        await Assert.That(Narrow(Pad + 120 + 15)).IsEqualTo(new PopupBox(200 - Pad - 120, 380, 0, PopupSide.Above));
    }

    [Test]
    public async Task The_Tip_Of_A_Narrow_Box_Stays_In_Its_Middle()
    {
        var box = Popup(2, 400, w: 30);

        await Assert.That(box.TipX).IsEqualTo(15);
        await Assert.That(box.Side.HasFlag(PopupSide.TipHidden)).IsTrue();
    }

    [Test]
    public async Task The_Tip_Stops_Short_Of_The_Box_Corners()
    {
        var box = Popup(W - 9, 400);

        await Assert.That(box.TipX).IsEqualTo(200 - PopupPlacement.TipInsetPx);
    }

    [Test]
    public async Task A_Box_Exactly_As_Tall_As_The_Room_Between_The_Bands_Keeps_Out_Of_Them()
    {
        var box = Popup(500, H + 400, h: H - 2 * Pad - 200, hud: Full(top: 100, bottom: 100));

        await Assert.That(box.Y).IsEqualTo(100 + Pad);
    }

    /// <summary>Whatever its height against the room (just under it, equal,
    /// within a tip of it) and wherever its anchor, a popup that can fit
    /// between the bounds sits on its anchor, tip shown, once the auto-pan
    /// ran: the pan and the place decide on the same bounds.</summary>
    [Test]
    [Arguments(120.0, 100.0)]
    [Arguments(0.0, 0.0)]
    public async Task After_An_Auto_Pan_A_Popup_That_Fits_Is_On_Its_Anchor(double top, double bottom)
    {
        var hud = Bands((0, 0, W / 2, top), (3, W / 2, W, bottom), (4, 200, 400, bottom / 2));
        foreach (double h in (double[])[80.5, H - 2 * Pad - top - bottom - Tip, H - 2 * Pad - top - bottom - 1,
            H - 2 * Pad - top - bottom, H - 2 * Pad - 60])
        foreach (double x in (double[])[-40.3, 30.7, 333.3, 512.1, 990.9])
        foreach (double y in (double[])[-20.4, 40.6, 300.2, 610.9, 799.7])
        {
            var anchor = new ScreenPoint(x, y);
            var pan = PopupPlacement.AutoPan(anchor, 9, 230.4, h, W, H, hud);
            var after = PopupPlacement.Popup(new ScreenPoint(x - pan.X, y - pan.Y), 9, 230.4, h, W, H, hud);
            await Assert.That(after.Side).IsEqualTo(PopupSide.Above).Because($"{h} px high at {x}, {y}");
        }
    }
}
