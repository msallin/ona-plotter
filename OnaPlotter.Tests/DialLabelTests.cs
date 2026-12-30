using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Pins how upright dial labels sit against a ring: the nearest
/// edge of the text box lands on the ring at every angle, whatever the
/// label's width.</summary>
public class DialLabelTests
{
    private const double Cx = 250;
    private const double Cy = 250;
    private const double Tolerance = 1e-9;

    private static double HalfWidth(string text, double fontSize, bool bold = false) =>
        DialLabel.WidthEm(text, bold) * fontSize / 2;

    private static double HalfHeight(double fontSize) => fontSize * DialLabel.HalfCapHeightEm;

    [Test]
    [Arguments("330", false, 1.92)]
    [Arguments("N", true, 0.84)]
    [Arguments("W", true, 1.11)]
    [Arguments("AWD", true, 2.79)]
    [Arguments("tgt", true, 1.70)]
    [Arguments("", false, 0.0)]
    [Arguments("5°", false, 1.14)]
    [Arguments("·+", false, 1.56)]
    [Arguments("·", true, 0.84)]
    [Arguments(":_{", false, 2.34)]
    public async Task WidthEm_SumsGlyphClasses(string text, bool bold, double expected)
    {
        await Assert.That(DialLabel.WidthEm(text, bold)).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    public async Task WidthEm_BoldIsWiderForEveryClass()
    {
        foreach (string glyph in (string[])["0", "E", "W", "t", "g", ".", "-"])
            await Assert.That(DialLabel.WidthEm(glyph, bold: true))
                .IsGreaterThan(DialLabel.WidthEm(glyph, bold: false));
    }

    [Test]
    public async Task Top_Inside_ClearsByHalfHeight()
    {
        var (x, y) = DialLabel.Place(Cx, Cy, 0, 100, "330", 10, bold: false, inside: true);

        await Assert.That(x).IsEqualTo(Cx).Within(Tolerance);
        await Assert.That(y).IsEqualTo(Cy - (100 - HalfHeight(10))).Within(Tolerance);
    }

    [Test]
    public async Task Right_Outside_ClearsByHalfWidth()
    {
        var (x, y) = DialLabel.Place(Cx, Cy, 90, 100, "330", 10, bold: false, inside: false);

        await Assert.That(x).IsEqualTo(Cx + 100 + HalfWidth("330", 10)).Within(Tolerance);
        await Assert.That(y).IsEqualTo(Cy).Within(Tolerance);
    }

    [Test]
    public async Task Bottom_Inside_IsBelowCentre()
    {
        var (x, y) = DialLabel.Place(Cx, Cy, 180, 100, "S", 13, bold: true, inside: true);

        await Assert.That(x).IsEqualTo(Cx).Within(Tolerance);
        await Assert.That(y).IsEqualTo(Cy + 100 - HalfHeight(13)).Within(Tolerance);
    }

    [Test]
    public async Task Left_Inside_WideLabelMovesFurtherIn()
    {
        var (narrowX, _) = DialLabel.Place(Cx, Cy, 270, 100, "N", 10, bold: false, inside: true);
        var (wideX, _) = DialLabel.Place(Cx, Cy, 270, 100, "300", 10, bold: false, inside: true);

        await Assert.That(narrowX).IsEqualTo(Cx - 100 + HalfWidth("N", 10)).Within(Tolerance);
        await Assert.That(wideX).IsEqualTo(Cx - 100 + HalfWidth("300", 10)).Within(Tolerance);
    }

    [Test]
    public async Task Angle_WrapsAroundTheCircle()
    {
        var a = DialLabel.Place(Cx, Cy, -30, 120, "TWD", 10, bold: true, inside: false);
        var b = DialLabel.Place(Cx, Cy, 330, 120, "TWD", 10, bold: true, inside: false);

        await Assert.That(a.X).IsEqualTo(b.X).Within(1e-6);
        await Assert.That(a.Y).IsEqualTo(b.Y).Within(1e-6);
    }

    /// <summary>Measured along the radius from the box's corners, the
    /// outermost corner of an inside label and the innermost corner of an
    /// outside label sit on the edge radius at every whole degree, for
    /// narrow and wide labels.</summary>
    [Test]
    [Arguments("N", 13.0, true, true)]
    [Arguments("W", 13.0, true, true)]
    [Arguments("330", 10.0, false, true)]
    [Arguments("TWD", 10.0, true, false)]
    [Arguments("tgt", 8.0, true, true)]
    public async Task BoxEdge_TouchesRing_AtEveryAngle(string text, double fontSize, bool bold, bool inside)
    {
        const double edge = 160;
        double hw = HalfWidth(text, fontSize, bold);
        double hh = HalfHeight(fontSize);
        for (int deg = 0; deg < 360; deg++)
        {
            var (x, y) = DialLabel.Place(Cx, Cy, deg, edge, text, fontSize, bold, inside);
            double rad = deg * Math.PI / 180.0;
            double ux = Math.Sin(rad);
            double uy = -Math.Cos(rad);
            double furthest = double.MinValue;
            double nearest = double.MaxValue;
            foreach (double sx in (double[])[-1, 1])
            foreach (double sy in (double[])[-1, 1])
            {
                double along = (x + sx * hw - Cx) * ux + (y + sy * hh - Cy) * uy;
                furthest = Math.Max(furthest, along);
                nearest = Math.Min(nearest, along);
            }

            await Assert.That(inside ? furthest : nearest).IsEqualTo(edge).Within(1e-9);
            // The centre stays on the ray at the label's angle.
            double perpendicular = (x - Cx) * -uy + (y - Cy) * ux;
            await Assert.That(perpendicular).IsEqualTo(0).Within(1e-9);
        }
    }

    [Test]
    public async Task Box_Intersects_HonoursTheGap()
    {
        var a = new DialLabel.Box(0, 0, 10, 10);

        await Assert.That(a.Intersects(new DialLabel.Box(11, 0, 20, 10), 0)).IsFalse();
        await Assert.That(a.Intersects(new DialLabel.Box(11, 0, 20, 10), 2)).IsTrue();
        await Assert.That(a.Intersects(new DialLabel.Box(0, 13, 10, 20), 2)).IsFalse();
        await Assert.That(a.Intersects(new DialLabel.Box(5, 5, 6, 6), 0)).IsTrue();
    }

    [Test]
    public async Task BoxAt_IsCentredOnTheAnchor()
    {
        var box = DialLabel.BoxAt(100, 50, "330", 10, bold: false);

        await Assert.That(box.Left).IsEqualTo(100 - HalfWidth("330", 10)).Within(Tolerance);
        await Assert.That(box.Right).IsEqualTo(100 + HalfWidth("330", 10)).Within(Tolerance);
        await Assert.That(box.Top).IsEqualTo(50 - HalfHeight(10)).Within(Tolerance);
        await Assert.That(box.Bottom).IsEqualTo(50 + HalfHeight(10)).Within(Tolerance);
    }

    [Test]
    public async Task Place_WithNothingInTheWay_MatchesPlainPlacement()
    {
        var far = new DialLabel.Box(0, 0, 5, 5);
        var plain = DialLabel.Place(Cx, Cy, 40, 150, "tgt", 8, bold: true, inside: true);
        var dodged = DialLabel.Place(Cx, Cy, 40, 150, "tgt", 8, bold: true, inside: true, [far]);

        await Assert.That(dodged).IsEqualTo(plain);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Place_StepsAwayFromTheRing_UntilClear(bool inside)
    {
        // A label already sitting where the new one would go, same angle.
        var (ox, oy) = DialLabel.Place(Cx, Cy, 160, 150, "AWD", 10, bold: true, inside);
        var occupied = DialLabel.BoxAt(ox, oy, "AWD", 10, bold: true);

        var (x, y) = DialLabel.Place(Cx, Cy, 160, 150, "tgt", 8, bold: true, inside, [occupied]);
        var box = DialLabel.BoxAt(x, y, "tgt", 8, bold: true);

        await Assert.That(box.Intersects(occupied, DialLabel.ClearanceGap)).IsFalse();
        // Same angle, further from the ring: inward inside, outward outside.
        double r = Math.Sqrt((x - Cx) * (x - Cx) + (y - Cy) * (y - Cy));
        double rOther = Math.Sqrt((ox - Cx) * (ox - Cx) + (oy - Cy) * (oy - Cy));
        await Assert.That(inside ? r < rOther : r > rOther).IsTrue();
        await Assert.That(Math.Atan2(x - Cx, Cy - y) * 180 / Math.PI).IsEqualTo(160).Within(1e-6);
        // At most one step past clear.
        var (bx, by) = (Cx + (x - Cx) * (r + (inside ? 1 : -1)) / r, Cy + (y - Cy) * (r + (inside ? 1 : -1)) / r);
        await Assert.That(DialLabel.BoxAt(bx, by, "tgt", 8, bold: true).Intersects(occupied, DialLabel.ClearanceGap)).IsTrue();
    }

    [Test]
    public async Task Place_WithNoRoomAtAll_GivesUp_AFewStepsOut()
    {
        var everywhere = new DialLabel.Box(-1000, -1000, 1000, 1000);
        var plain = DialLabel.Place(Cx, Cy, 0, 100, "330", 10, bold: false, inside: false);

        var (x, y) = DialLabel.Place(Cx, Cy, 0, 100, "330", 10, bold: false, inside: false, [everywhere]);

        await Assert.That(x).IsEqualTo(plain.X).Within(Tolerance);
        await Assert.That(plain.Y - y).IsEqualTo(64).Within(Tolerance);
    }

    [Test]
    public async Task Place_StacksPastSeveralBoxes()
    {
        var (sx, sy) = DialLabel.Place(Cx, Cy, 180, 203, "S", 11, bold: true, inside: false);
        var s = DialLabel.BoxAt(sx, sy, "S", 11, bold: true);
        var (px, py) = DialLabel.Place(Cx, Cy, 180, 203, "P", 11, bold: true, inside: false, [s]);
        var p = DialLabel.BoxAt(px, py, "P", 11, bold: true);
        var (tx, ty) = DialLabel.Place(Cx, Cy, 180, 210, "TWD", 10, bold: true, inside: false, [s, p]);
        var t = DialLabel.BoxAt(tx, ty, "TWD", 10, bold: true);

        await Assert.That(p.Intersects(s, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(t.Intersects(s, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(t.Intersects(p, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(sy < py && py < ty).IsTrue();
    }

    [Test]
    public async Task BoxOnBaseline_StandsOnTheBaseline_WithLetterSpacing()
    {
        var box = DialLabel.BoxOnBaseline(70, 84, "TWS knots", 10, bold: false, letterSpacingEm: 0.05);
        double halfWidth = (DialLabel.WidthEm("TWS knots", false) + 0.05 * 9) * 10 / 2;

        await Assert.That(box.Left).IsEqualTo(70 - halfWidth).Within(Tolerance);
        await Assert.That(box.Right).IsEqualTo(70 + halfWidth).Within(Tolerance);
        await Assert.That(box.Top).IsEqualTo(84 - 2 * HalfHeight(10)).Within(Tolerance);
        await Assert.That(box.Bottom).IsEqualTo(84);
    }

    [Test]
    [Arguments(" ", 0.32, 0.38)]
    [Arguments(".", 0.32, 0.38)]
    [Arguments("-", 0.37, 0.42)]
    [Arguments("°", 0.5, 0.5)]
    public async Task WidthEm_Punctuation(string glyph, double book, double bold)
    {
        await Assert.That(DialLabel.WidthEm(glyph, bold: false)).IsEqualTo(book).Within(1e-9);
        await Assert.That(DialLabel.WidthEm(glyph, bold: true)).IsEqualTo(bold).Within(1e-9);
    }

    private static readonly DialLabel.Box View = new(0, 0, 500, 500);

    private static bool Inside(DialLabel.Box b, DialLabel.Box v) =>
        b.Left >= v.Left && b.Top >= v.Top && b.Right <= v.Right && b.Bottom <= v.Bottom;

    private static double NearestRadius(DialLabel.Box b)
    {
        double dx = Math.Max(Math.Max(b.Left - Cx, Cx - b.Right), 0);
        double dy = Math.Max(Math.Max(b.Top - Cy, Cy - b.Bottom), 0);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    [Test]
    public async Task PlaceOutside_WithNothingInTheWay_MatchesPlainPlacement()
    {
        var plain = DialLabel.Place(Cx, Cy, 130, 210, "TWD", 10, bold: true, inside: false);
        var outside = DialLabel.PlaceOutside(Cx, Cy, 130, 210, "TWD", 10, bold: true, [], [], View, 197);

        await Assert.That(outside).IsEqualTo(plain);
    }

    /// <summary>Three labels on one ray at the dial's right edge: the
    /// outward stack would leave the view box, so the last one moves along
    /// the ring instead; all stay inside, clear of each other and of the
    /// ring.</summary>
    [Test]
    [Arguments(90.0)]
    [Arguments(270.0)]
    public async Task PlaceOutside_StackAtTheSide_StaysInsideTheViewBox(double deg)
    {
        var s = Placed(deg, 203, "S", 11, []);
        var p = Placed(deg, 203, "P", 11, [s]);
        var t = Placed(deg, 210, "TWD", 10, [s, p]);

        foreach (var b in (DialLabel.Box[])[s, p, t])
        {
            await Assert.That(Inside(b, View)).IsTrue();
            await Assert.That(NearestRadius(b)).IsGreaterThanOrEqualTo(197);
        }
        await Assert.That(p.Intersects(s, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(t.Intersects(s, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(t.Intersects(p, DialLabel.ClearanceGap)).IsFalse();
        // The tangent walk ran: TWD sits above or below the S / P row.
        await Assert.That(t.Top >= p.Bottom + DialLabel.ClearanceGap || t.Bottom <= p.Top - DialLabel.ClearanceGap).IsTrue();
    }

    /// <summary>Chrome beside the dial's right edge: moving off it sideways
    /// would put the label inside the ring, so that candidate is refused
    /// and a position along the ring wins.</summary>
    [Test]
    public async Task PlaceOutside_RefusesACandidateInsideTheRing()
    {
        var chrome = new DialLabel.Box(455, 238, 500, 262);
        var (x, y) = DialLabel.PlaceOutside(Cx, Cy, 90, 203, "S", 11, bold: true, [chrome], [], View, 197);
        var box = DialLabel.BoxAt(x, y, "S", 11, bold: true);

        await Assert.That(box.Intersects(chrome, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(NearestRadius(box)).IsGreaterThanOrEqualTo(197);
        await Assert.That(Inside(box, View)).IsTrue();
        // Sideways off the chrome alone would have crossed the ring.
        double besideX = chrome.Left - DialLabel.ClearanceGap - DialLabel.ShiftMargin - HalfWidth("S", 11, bold: true);
        await Assert.That(NearestRadius(DialLabel.BoxAt(besideX, Cy, "S", 11, bold: true))).IsLessThan(197);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(90.0)]
    [Arguments(135.0)]
    [Arguments(250.0)]
    public async Task RayBox_BoundsTheMarksCorners(double deg)
    {
        var box = DialLabel.RayBox(Cx, Cy, deg, 180, 200, 3);
        double rad = deg * Math.PI / 180;
        double sin = Math.Sin(rad), cos = Math.Cos(rad);
        foreach (double r in (double[])[180, 200])
        foreach (double w in (double[])[-3, 3])
        {
            double x = Cx + sin * r + cos * w;
            double y = Cy - cos * r + sin * w;
            await Assert.That(x).IsBetween(box.Left - 1e-9, box.Right + 1e-9);
            await Assert.That(y).IsBetween(box.Top - 1e-9, box.Bottom + 1e-9);
        }
        // Tight: some corner reaches each side.
        double[] xs = [.. ((double[])[180, 200]).SelectMany(r => ((double[])[-3, 3]).Select(w => Cx + sin * r + cos * w))];
        double[] ys = [.. ((double[])[180, 200]).SelectMany(r => ((double[])[-3, 3]).Select(w => Cy - cos * r + sin * w))];
        await Assert.That(xs.Min()).IsEqualTo(box.Left).Within(1e-9);
        await Assert.That(xs.Max()).IsEqualTo(box.Right).Within(1e-9);
        await Assert.That(ys.Min()).IsEqualTo(box.Top).Within(1e-9);
        await Assert.That(ys.Max()).IsEqualTo(box.Bottom).Within(1e-9);
    }

    /// <summary>Three labels on the top ray, where the HDG pill sits: each
    /// moves beside the pill and beside the labels before it.</summary>
    [Test]
    public async Task PlaceOutside_StackUnderThePill_LinesUpBesideIt()
    {
        var pill = new DialLabel.Box(207, 2, 293, 44);
        var s = Placed(0, 203, "S", 11, [], pill);
        var p = Placed(0, 203, "P", 11, [s], pill);
        var t = Placed(0, 210, "TWD", 10, [s, p], pill);

        foreach (var b in (DialLabel.Box[])[s, p, t])
        {
            await Assert.That(b.Intersects(pill, DialLabel.ClearanceGap)).IsFalse();
            await Assert.That(Inside(b, View)).IsTrue();
        }
        await Assert.That(p.Intersects(s, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(t.Intersects(s, DialLabel.ClearanceGap)).IsFalse();
        await Assert.That(t.Intersects(p, DialLabel.ClearanceGap)).IsFalse();
    }

    /// <summary>A label just left or right of the pill's middle goes to the
    /// side it is nearer to, at its height.</summary>
    [Test]
    [Arguments(-2.0)]
    [Arguments(2.0)]
    public async Task PlaceOutside_UnderThePill_GoesToTheNearerSide(double deg)
    {
        var pill = new DialLabel.Box(207, 2, 293, 44);
        var touching = DialLabel.Place(Cx, Cy, deg, 210, "TWD", 10, bold: true, inside: false);

        var box = Placed(deg, 210, "TWD", 10, [], pill);

        await Assert.That((box.Top + box.Bottom) / 2).IsEqualTo(touching.Y).Within(1e-9);
        if (deg < 0)
            await Assert.That(box.Right).IsEqualTo(pill.Left - DialLabel.ClearanceGap - DialLabel.ShiftMargin).Within(1e-9);
        else
            await Assert.That(box.Left).IsEqualTo(pill.Right + DialLabel.ClearanceGap + DialLabel.ShiftMargin).Within(1e-9);
    }

    /// <summary>A label with a side of its own takes it while it is close to
    /// the pill's middle (here 207 px up, so 4 degrees is 14.8 px and 4.5
    /// degrees 16.6 px), and the nearer side beyond that.</summary>
    [Test]
    [Arguments(DialLabel.Side.Left, 4.0, true)]
    [Arguments(DialLabel.Side.Left, 4.5, false)]
    [Arguments(DialLabel.Side.Left, -4.5, true)]
    [Arguments(DialLabel.Side.Right, -4.0, false)]
    [Arguments(DialLabel.Side.Right, -4.5, true)]
    [Arguments(DialLabel.Side.Right, 4.5, false)]
    public async Task PlaceOutside_UnderThePill_TakesItsOwnSide_NearTheMiddle(DialLabel.Side side, double deg, bool left)
    {
        var pill = new DialLabel.Box(207, 2, 293, 44);

        var (x, _) = DialLabel.PlaceOutside(Cx, Cy, deg, 203, "S", 11, bold: true, [pill], [], View, 197, side);

        await Assert.That(x < pill.Left).IsEqualTo(left);
        await Assert.That(x > pill.Right).IsEqualTo(!left);
    }

    /// <summary>Two rows centred on one x, as in a corner readout: beside
    /// the narrow row the label would still meet the wide one, which moves it
    /// again.</summary>
    [Test]
    public async Task PlaceOutside_ClearsASecondObstacle_StillMetAfterTheFirstShift()
    {
        var narrow = new DialLabel.Box(240, 28, 260, 36);
        var wide = new DialLabel.Box(220, 38, 280, 46);
        var touching = DialLabel.Place(Cx, Cy, 2, 210, "TWD", 10, bold: true, inside: false);
        double pastNarrow = narrow.Right + DialLabel.ClearanceGap + DialLabel.ShiftMargin + HalfWidth("TWD", 10, bold: true);
        await Assert.That(DialLabel.BoxAt(pastNarrow, touching.Y, "TWD", 10, bold: true).Intersects(wide, DialLabel.ClearanceGap)).IsTrue();

        var (x, y) = DialLabel.PlaceOutside(Cx, Cy, 2, 210, "TWD", 10, bold: true, [narrow, wide], [], View, 197);
        var box = DialLabel.BoxAt(x, y, "TWD", 10, bold: true);

        await Assert.That(y).IsEqualTo(touching.Y).Within(1e-9);
        await Assert.That(box.Left).IsEqualTo(wide.Right + DialLabel.ClearanceGap + DialLabel.ShiftMargin).Within(1e-9);
        await Assert.That(box.Intersects(narrow, DialLabel.ClearanceGap)).IsFalse();
    }

    [Test]
    public async Task PlaceOutside_NothingFits_ReturnsTheTouchingPosition()
    {
        var tiny = new DialLabel.Box(0, 0, 10, 10);
        var plain = DialLabel.Place(Cx, Cy, 45, 210, "TWD", 10, bold: true, inside: false);

        await Assert.That(DialLabel.PlaceOutside(Cx, Cy, 45, 210, "TWD", 10, bold: true, [], [], tiny, 197))
            .IsEqualTo(plain);
    }

    private static DialLabel.Box Placed(double deg, double edge, string text, double fontSize,
        DialLabel.Box[] placed, DialLabel.Box? chrome = null)
    {
        DialLabel.Box[] fixedChrome = chrome is { } c ? [c] : [];
        var (x, y) = DialLabel.PlaceOutside(Cx, Cy, deg, edge, text, fontSize, bold: true, fixedChrome, placed, View, 197);
        return DialLabel.BoxAt(x, y, text, fontSize, bold: true);
    }

    /// <summary>A label shifted beside an obstacle whose edge has no exact
    /// binary form (118.6) is accepted at once: the shift leaves it a
    /// sub-pixel margin past the gap, so the clearance check, which adds
    /// the gap to that edge again, never rounds the clear candidate into a
    /// hit and sends the search further out along the ray.</summary>
    [Test]
    public async Task PlaceOutside_AcceptsASidewaysShift_PastAnUnrepresentableEdge()
    {
        // TWD at 10 px, bottom left of the dial, meeting a readout row to
        // its left; the ring bound is lowered so only the row decides.
        var row = new DialLabel.Box(60, 415, 118.6, 425);
        var (baseX, baseY) = DialLabel.Place(Cx, Cy, 220, 210, "TWD", 10, bold: true, inside: false);
        await Assert.That(DialLabel.BoxAt(baseX, baseY, "TWD", 10, bold: true).Intersects(row, DialLabel.ClearanceGap)).IsTrue();

        var (x, y) = DialLabel.PlaceOutside(Cx, Cy, 220, 210, "TWD", 10, bold: true, [row], [], View, 150);
        var box = DialLabel.BoxAt(x, y, "TWD", 10, bold: true);

        // Step 0: same height as the touching position, moved sideways only.
        await Assert.That(y).IsEqualTo(baseY);
        await Assert.That(box.Left - (row.Right + DialLabel.ClearanceGap)).IsBetween(0, DialLabel.ShiftMargin + 1e-9);
        await Assert.That(box.Intersects(row, DialLabel.ClearanceGap)).IsFalse();
    }
}
