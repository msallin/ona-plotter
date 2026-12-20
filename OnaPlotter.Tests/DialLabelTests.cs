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
    [Arguments("tgt", true, 1.68)]
    [Arguments("", false, 0.0)]
    public async Task WidthEm_SumsGlyphClasses(string text, bool bold, double expected)
    {
        await Assert.That(DialLabel.WidthEm(text, bold)).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    public async Task WidthEm_BoldIsWiderForEveryClass()
    {
        foreach (string glyph in (string[])["0", "E", "W", "t", "g", "°"])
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
}
