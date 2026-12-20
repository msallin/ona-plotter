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

    /// <summary>A label steps this far along its radius per try while it
    /// dodges another label.</summary>
    private const double DodgeStep = 1;

    /// <summary>Upper bound on dodge steps; three stacked labels need about
    /// 40 px.</summary>
    private const int MaxDodgeSteps = 64;

    /// <summary>Axis-aligned text box in SVG user units.</summary>
    public readonly record struct Box(double Left, double Top, double Right, double Bottom)
    {
        /// <summary>True when the boxes come closer than <paramref name="gap"/>.</summary>
        public bool Intersects(in Box other, double gap) =>
            Left < other.Right + gap && other.Left < Right + gap
            && Top < other.Bottom + gap && other.Top < Bottom + gap;
    }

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
        double rad = screenDeg * Math.PI / 180.0;
        double sin = Math.Sin(rad);
        double cos = Math.Cos(rad);
        double halfWidth = WidthEm(text, bold) * fontSize / 2;
        double halfHeight = fontSize * HalfCapHeightEm;
        double extent = Math.Abs(sin) * halfWidth + Math.Abs(cos) * halfHeight;
        double step = inside ? -DodgeStep : DodgeStep;
        double r = inside ? edgeRadius - extent : edgeRadius + extent;
        for (int i = 0; i < MaxDodgeSteps && HitsAny(cx + sin * r, cy - cos * r, halfWidth, halfHeight, avoid); i++)
            r += step;
        return (cx + sin * r, cy - cos * r);
    }

    /// <summary>The box of <paramref name="text"/> centred on
    /// (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static Box BoxAt(double x, double y, string text, double fontSize, bool bold)
    {
        double halfWidth = WidthEm(text, bold) * fontSize / 2;
        double halfHeight = fontSize * HalfCapHeightEm;
        return new Box(x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight);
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

    /// <summary>Moves a label centred on <paramref name="at"/> sideways,
    /// keeping its height: for each box in <paramref name="obstacles"/>, in
    /// order, that the label comes within <see cref="ClearanceGap"/> of, it
    /// goes to that box's nearer side. For fixed chrome a label would
    /// otherwise print over; the caller keeps the obstacles far enough
    /// apart that clearing one never lands the label on another.</summary>
    public static (double X, double Y) ShiftClearSideways((double X, double Y) at,
        string text, double fontSize, bool bold, ReadOnlySpan<Box> obstacles)
    {
        double halfWidth = WidthEm(text, bold) * fontSize / 2;
        double halfHeight = fontSize * HalfCapHeightEm;
        double x = at.X;
        foreach (ref readonly var obstacle in obstacles)
        {
            var box = new Box(x - halfWidth, at.Y - halfHeight, x + halfWidth, at.Y + halfHeight);
            if (!box.Intersects(obstacle, ClearanceGap)) continue;
            x = x < (obstacle.Left + obstacle.Right) / 2
                ? obstacle.Left - ClearanceGap - halfWidth
                : obstacle.Right + ClearanceGap + halfWidth;
        }
        return (x, at.Y);
    }

    /// <summary>Estimated advance width of <paramref name="text"/> in ems.</summary>
    public static double WidthEm(string text, bool bold)
    {
        double em = 0;
        foreach (char c in text) em += GlyphEm(c, bold);
        return em;
    }

    private static bool HitsAny(double x, double y, double halfWidth, double halfHeight, ReadOnlySpan<Box> avoid)
    {
        var box = new Box(x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight);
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
