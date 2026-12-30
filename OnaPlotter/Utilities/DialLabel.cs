namespace OnaPlotter.Utilities;

/// <summary>
/// Places screen-upright text around a round dial so the text box keeps the
/// same gap to a ring at every angle. A label centred at a fixed radius
/// does not: an upright "330" is wide and short, so beside the dial its
/// width points at the ring and it sits much closer than the same label at
/// the top, where only its half height does. Here the centre moves along
/// the radius by the box's extent in that direction (its support distance,
/// <c>|sin| * halfWidth + |cos| * halfHeight</c>), so the box's support
/// line lands on <c>edgeRadius</c> whatever the angle and its corners stay
/// within a pixel of the ring.
/// <para>
/// Angles are degrees clockwise from screen-up; the text is expected to be
/// drawn centred (<c>text-anchor="middle"</c>, <c>dominant-baseline="central"</c>).
/// </para>
/// <para>
/// The width is estimated per glyph class, in ems, from the widest face the
/// dials' font stack resolves to (DejaVu Sans, the Linux fallback after
/// Helvetica Neue and Arial; Helvetica and Arial run up to a fifth narrower,
/// a third for narrow lower case). Erring wide means a label clears its
/// ring and its neighbours on every platform, at the cost of a pixel or two
/// of extra gap where the narrower faces load.
/// </para>
/// </summary>
public static class DialLabel
{
    /// <summary>Half of the cap height (0.72 to 0.73 em across the font
    /// stack). Dial labels are capitals, digits and short lower-case words
    /// without descenders, and a central baseline puts the em box's middle,
    /// within 0.02 em of the cap band's middle, on the anchor.</summary>
    public const double HalfCapHeightEm = 0.365;

    /// <summary>Space kept between a dodging label and what it dodges.</summary>
    public const double ClearanceGap = 2;

    /// <summary>Extra space a sideways shift leaves past
    /// <see cref="ClearanceGap"/>, far below a pixel. The shift puts the box
    /// edge at the obstacle's edge plus the gap, and the clearance check adds
    /// the gap to the obstacle's edge again; where that sum has no exact
    /// binary form the two can round apart, and a clear candidate would read
    /// as a hit.</summary>
    internal const double ShiftMargin = 0.01;

    /// <summary>A label steps this far along its radius per try while it
    /// dodges another label.</summary>
    private const double DodgeStep = 1;

    /// <summary>Upper bound on dodge steps, radial and tangential; three
    /// stacked labels need about 40 px.</summary>
    private const int MaxDodgeSteps = 64;

    /// <summary>Which side of an obstacle a label moves to: the one it is
    /// nearer to, or one of its own while it is within
    /// <see cref="OwnSideWithin"/> of the obstacle's middle. There the nearer
    /// side changes with the noise of the instruments, and the label would
    /// jump from one side to the other.</summary>
    public enum Side { Nearer, Left, Right }

    /// <summary>See <see cref="Side"/>.</summary>
    private const double OwnSideWithin = 15;

    /// <summary>Axis-aligned text box in SVG user units.</summary>
    public readonly record struct Box(double Left, double Top, double Right, double Bottom)
    {
        /// <summary>True when the boxes come closer than <paramref name="gap"/>.</summary>
        public bool Intersects(in Box other, double gap) =>
            Left < other.Right + gap && other.Left < Right + gap
            && Top < other.Bottom + gap && other.Top < Bottom + gap;
    }

    private static Box Centred(double x, double y, double halfWidth, double halfHeight) =>
        new(x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight);

    private static (double Width, double Height) HalfExtent(string text, double fontSize, bool bold) =>
        (WidthEm(text, bold) * fontSize / 2, fontSize * HalfCapHeightEm);

    /// <summary>The box's extent from its centre along a ray, its support
    /// distance (see the class).</summary>
    private static double Support(double sin, double cos, double halfWidth, double halfHeight) =>
        Math.Abs(sin) * halfWidth + Math.Abs(cos) * halfHeight;

    /// <summary>Centre for <paramref name="text"/> drawn at
    /// <paramref name="fontSize"/> px (<paramref name="bold"/> for weight
    /// 600 and up) so its box touches the circle of
    /// <paramref name="edgeRadius"/> around (<paramref name="cx"/>,
    /// <paramref name="cy"/>) from the inside (<paramref name="inside"/>)
    /// or from the outside.</summary>
    public static (double X, double Y) Place(double cx, double cy, double screenDeg,
        double edgeRadius, string text, double fontSize, bool bold, bool inside) =>
        Place(cx, cy, screenDeg, edgeRadius, text, fontSize, bold, inside, []);

    /// <summary>As <see cref="Place(double, double, double, double, string, double, bool, bool)"/>,
    /// then, while the box comes within <see cref="ClearanceGap"/> of any
    /// box in <paramref name="avoid"/>, steps further from the ring along
    /// the same radius (inward for an inside label, outward otherwise), so
    /// the label keeps its angle and stacks beside the one it meets.</summary>
    public static (double X, double Y) Place(double cx, double cy, double screenDeg,
        double edgeRadius, string text, double fontSize, bool bold, bool inside,
        ReadOnlySpan<Box> avoid)
    {
        double rad = screenDeg * GeoMath.DegToRad;
        double sin = Math.Sin(rad);
        double cos = Math.Cos(rad);
        var (halfWidth, halfHeight) = HalfExtent(text, fontSize, bold);
        double extent = Support(sin, cos, halfWidth, halfHeight);
        double step = inside ? -DodgeStep : DodgeStep;
        double r = inside ? edgeRadius - extent : edgeRadius + extent;
        for (int i = 0; i < MaxDodgeSteps && HitsAny(Centred(cx + sin * r, cy - cos * r, halfWidth, halfHeight), avoid); i++)
            r += step;
        return (cx + sin * r, cy - cos * r);
    }

    /// <summary>The box of <paramref name="text"/> centred on
    /// (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static Box BoxAt(double x, double y, string text, double fontSize, bool bold)
    {
        var (halfWidth, halfHeight) = HalfExtent(text, fontSize, bold);
        return Centred(x, y, halfWidth, halfHeight);
    }

    /// <summary>The box of <paramref name="text"/> drawn centred on
    /// <paramref name="x"/> with its baseline at <paramref name="baselineY"/>
    /// (no central baseline): from the cap line down to the baseline.
    /// <paramref name="letterSpacingEm"/> adds CSS letter-spacing after
    /// every glyph.</summary>
    public static Box BoxOnBaseline(double x, double baselineY, string text, double fontSize, bool bold,
        double letterSpacingEm = 0)
    {
        double halfWidth = (WidthEm(text, bold) + letterSpacingEm * text.Length) * fontSize / 2;
        return new Box(x - halfWidth, baselineY - 2 * HalfCapHeightEm * fontSize, x + halfWidth, baselineY);
    }

    /// <summary>The x of a label centred on (<paramref name="x"/>,
    /// <paramref name="y"/>) moved sideways: for each box in
    /// <paramref name="obstacles"/>, in order, that the label comes within
    /// <see cref="ClearanceGap"/> of, it goes to the box's side that
    /// <paramref name="side"/> says. The caller checks that clearing one did
    /// not land it on another.</summary>
    private static double ShiftSideways(double x, double y, double halfWidth, double halfHeight,
        ReadOnlySpan<Box> obstacles, Side side)
    {
        foreach (ref readonly var obstacle in obstacles)
        {
            if (!Centred(x, y, halfWidth, halfHeight).Intersects(obstacle, ClearanceGap)) continue;
            double fromMiddle = x - (obstacle.Left + obstacle.Right) / 2;
            bool left = side == Side.Nearer || Math.Abs(fromMiddle) > OwnSideWithin
                ? fromMiddle < 0
                : side == Side.Left;
            x = left
                ? obstacle.Left - ClearanceGap - ShiftMargin - halfWidth
                : obstacle.Right + ClearanceGap + ShiftMargin + halfWidth;
        }
        return x;
    }

    private static bool Fits(in Box box, double cx, double cy,
        ReadOnlySpan<Box> chrome, ReadOnlySpan<Box> placed, in Box viewport, double minRadius)
    {
        if (!Within(box, viewport)) return false;
        // Nearest point of the box to the centre.
        double dx = Math.Max(Math.Max(box.Left - cx, cx - box.Right), 0);
        double dy = Math.Max(Math.Max(box.Top - cy, cy - box.Bottom), 0);
        if (dx * dx + dy * dy < minRadius * minRadius) return false;
        return !HitsAny(box, chrome) && !HitsAny(box, placed);
    }

    private static bool Within(in Box box, in Box viewport) =>
        box.Left >= viewport.Left && box.Top >= viewport.Top
        && box.Right <= viewport.Right && box.Bottom <= viewport.Bottom;

    /// <summary>
    /// Places a label outside the ring at <paramref name="screenDeg"/>, clear
    /// of fixed <paramref name="chrome"/> (the HDG pill, corner readouts) and
    /// of the labels already <paramref name="placed"/>, inside
    /// <paramref name="viewport"/> and no nearer the centre than
    /// <paramref name="minRadius"/> (the ring). Candidates, first fit wins:
    /// the touching position (<see cref="Place(double, double, double, double, string, double, bool, bool)"/>),
    /// then one step further out at a time; each candidate first moves
    /// sideways, to the side that <paramref name="side"/> says, off any
    /// chrome and then off any placed label it meets (a label at the top
    /// moves beside the pill rather than under it). When the outward
    /// stack leaves the viewport (three labels on one ray at the dial's side),
    /// it walks along the tangent from the touching position, alternating
    /// sides. If nothing fits, the touching position is returned.
    /// </summary>
    public static (double X, double Y) PlaceOutside(double cx, double cy, double screenDeg,
        double edgeRadius, string text, double fontSize, bool bold,
        ReadOnlySpan<Box> chrome, ReadOnlySpan<Box> placed, in Box viewport, double minRadius,
        Side side = Side.Nearer)
    {
        double rad = screenDeg * GeoMath.DegToRad;
        double sin = Math.Sin(rad);
        double cos = Math.Cos(rad);
        var (halfWidth, halfHeight) = HalfExtent(text, fontSize, bold);
        double r0 = edgeRadius + Support(sin, cos, halfWidth, halfHeight);
        double baseX = cx + sin * r0;
        double baseY = cy - cos * r0;

        for (int i = 0; i < MaxDodgeSteps; i++)
        {
            double r = r0 + i * DodgeStep;
            double x = cx + sin * r;
            double y = cy - cos * r;
            if (!Within(Centred(x, y, halfWidth, halfHeight), viewport))
                break;
            double moved = Beside(x, y, chrome, placed);
            if (Fits(Centred(moved, y, halfWidth, halfHeight), cx, cy, chrome, placed, viewport, minRadius))
                return (moved, y);
        }
        // Tangent at the touching position, clockwise: (cos, sin).
        for (int d = 1; d <= MaxDodgeSteps; d++)
        {
            for (int turn = 1; turn >= -1; turn -= 2)
            {
                double x = baseX + cos * d * turn;
                double y = baseY + sin * d * turn;
                double moved = Beside(x, y, chrome, placed);
                if (Fits(Centred(moved, y, halfWidth, halfHeight), cx, cy, chrome, placed, viewport, minRadius))
                    return (moved, y);
            }
        }
        return (baseX, baseY);

        double Beside(double x, double y, ReadOnlySpan<Box> chrome, ReadOnlySpan<Box> placed) =>
            ShiftSideways(ShiftSideways(x, y, halfWidth, halfHeight, chrome, side), y, halfWidth, halfHeight, placed, side);
    }

    /// <summary>Axis-aligned bounds of a mark drawn along the ray at
    /// <paramref name="screenDeg"/> from <paramref name="innerRadius"/> to
    /// <paramref name="outerRadius"/>, <paramref name="halfWidth"/> either
    /// side of the ray (a tick, or an arrow's bounding rectangle), so a
    /// label can keep clear of it.</summary>
    public static Box RayBox(double cx, double cy, double screenDeg,
        double innerRadius, double outerRadius, double halfWidth)
    {
        double rad = screenDeg * GeoMath.DegToRad;
        double sin = Math.Sin(rad);
        double cos = Math.Cos(rad);
        // Corners at r * (sin, -cos) +/- halfWidth * (cos, sin).
        double wx = Math.Abs(cos) * halfWidth;
        double wy = Math.Abs(sin) * halfWidth;
        double x1 = cx + sin * innerRadius, x2 = cx + sin * outerRadius;
        double y1 = cy - cos * innerRadius, y2 = cy - cos * outerRadius;
        return new Box(Math.Min(x1, x2) - wx, Math.Min(y1, y2) - wy, Math.Max(x1, x2) + wx, Math.Max(y1, y2) + wy);
    }

    /// <summary>Estimated advance width of <paramref name="text"/> in ems.</summary>
    public static double WidthEm(string text, bool bold)
    {
        double em = 0;
        foreach (char c in text) em += GlyphEm(c, bold);
        return em;
    }

    private static bool HitsAny(in Box box, ReadOnlySpan<Box> avoid)
    {
        foreach (ref readonly var other in avoid)
            if (box.Intersects(other, ClearanceGap)) return true;
        return false;
    }

    // DejaVu Sans advances, rounded up within each class: digits 0.636 /
    // 0.693 (book / bold), capitals up to 0.772 / 0.833 (D, N) with W and M
    // apart at 0.991 / 1.105, narrow lower case (t, i, l, f, r, j) up to
    // 0.395 / 0.482, other lower case up to 0.632 / 0.719, space and full
    // stop 0.318 / 0.380, hyphen 0.361 / 0.415, degree sign 0.5 / 0.5.
    private static double GlyphEm(char c, bool bold) => c switch
    {
        >= '0' and <= '9' => bold ? 0.70 : 0.64,
        'W' or 'M' => bold ? 1.11 : 1.00,
        >= 'A' and <= 'Z' => bold ? 0.84 : 0.78,
        't' or 'i' or 'l' or 'f' or 'r' or 'j' => bold ? 0.49 : 0.40,
        ' ' or '.' => bold ? 0.38 : 0.32,
        '-' => bold ? 0.42 : 0.37,
        '°' => 0.5,
        >= 'a' and <= 'z' => bold ? 0.72 : 0.64,
        _ => bold ? 0.84 : 0.78,
    };
}
