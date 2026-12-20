namespace OnaPlotter.Utilities;

/// <summary>
/// Places screen-upright text around a round dial so the text box keeps the
/// same gap to a ring at every angle. A label centred at a fixed radius
/// does not: an upright "330" is wide and short, so beside the dial its
/// width points at the ring and it sits much closer than the same label at
/// the top, where only its half height does. Here the centre moves along
/// the radius by the box's extent in that direction (its support distance,
/// <c>|sin| * halfWidth + |cos| * halfHeight</c>), so the nearest edge of
/// the box lands on <c>edgeRadius</c> whatever the angle.
/// <para>
/// Angles are degrees clockwise from screen-up; the text is expected to be
/// drawn centred (<c>text-anchor="middle"</c>, <c>dominant-baseline="central"</c>).
/// </para>
/// <para>
/// The width is estimated per glyph class, in ems, from the widest face the
/// dials' font stack resolves to (DejaVu Sans, the Linux fallback after
/// Helvetica Neue and Arial; Helvetica and Arial run 5 to 15 % narrower).
/// Erring wide means a label clears its ring on every platform, at the cost
/// of a pixel or two of extra gap where the narrower faces load.
/// </para>
/// </summary>
public static class DialLabel
{
    /// <summary>Half of the cap height (0.72 to 0.73 em across the font
    /// stack). Dial labels are capitals, digits and short lower-case words
    /// without descenders, and a central baseline puts the em box's middle,
    /// within 0.02 em of the cap band's middle, on the anchor.</summary>
    public const double HalfCapHeightEm = 0.365;

    /// <summary>Centre for <paramref name="text"/> drawn at
    /// <paramref name="fontSize"/> px (<paramref name="bold"/> for weight
    /// 600 and up) so its box touches the circle of
    /// <paramref name="edgeRadius"/> around (<paramref name="cx"/>,
    /// <paramref name="cy"/>) from the inside (<paramref name="inside"/>)
    /// or from the outside.</summary>
    public static (double X, double Y) Place(double cx, double cy, double screenDeg,
        double edgeRadius, string text, double fontSize, bool bold, bool inside)
    {
        double rad = screenDeg * Math.PI / 180.0;
        double sin = Math.Sin(rad);
        double cos = Math.Cos(rad);
        double halfWidth = WidthEm(text, bold) * fontSize / 2;
        double halfHeight = fontSize * HalfCapHeightEm;
        double extent = Math.Abs(sin) * halfWidth + Math.Abs(cos) * halfHeight;
        double r = inside ? edgeRadius - extent : edgeRadius + extent;
        return (cx + sin * r, cy - cos * r);
    }

    /// <summary>Estimated advance width of <paramref name="text"/> in ems.</summary>
    public static double WidthEm(string text, bool bold)
    {
        double em = 0;
        foreach (char c in text) em += GlyphEm(c, bold);
        return em;
    }

    // DejaVu Sans advances, rounded up within each class: digits 0.636 /
    // 0.696 (book / bold), capitals up to 0.77 / 0.84 (D, N) with W and M
    // apart at 1.0 / 1.11, narrow lower case (t, i, l, f, r, j) up to
    // 0.40 / 0.48, other lower case up to 0.64 / 0.72.
    private static double GlyphEm(char c, bool bold) => c switch
    {
        >= '0' and <= '9' => bold ? 0.70 : 0.64,
        'W' or 'M' => bold ? 1.11 : 1.00,
        >= 'A' and <= 'Z' => bold ? 0.84 : 0.78,
        't' or 'i' or 'l' or 'f' or 'r' or 'j' => bold ? 0.48 : 0.40,
        >= 'a' and <= 'z' => bold ? 0.72 : 0.64,
        _ => bold ? 0.84 : 0.78,
    };
}
