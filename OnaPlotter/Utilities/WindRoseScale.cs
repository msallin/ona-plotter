namespace OnaPlotter.Utilities;

/// <summary>
/// The wind rose's drawing space: a square SVG with the bow (or north) up,
/// where the distance from the centre is the speed in knots.
/// </summary>
public static class WindRoseScale
{
    public const int Size = 420;
    public const double Center = Size / 2.0;
    public const double MaxRadius = 170;
    public const int RingCount = 5;

    /// <summary>Speed at the outer ring; anything faster is drawn on it.</summary>
    public const double MaxSpeedKn = 30;

    // The viridis map at its quarters; between two stops a straight line looks
    // the same as the full table at the size of a dot.
    private static readonly (double Stop, int R, int G, int B)[] s_viridis =
    [
        (0.00,  68,   1,  84), // dark purple
        (0.25,  59,  82, 139), // blue
        (0.50,  33, 145, 140), // teal
        (0.75,  94, 201,  98), // green
        (1.00, 253, 231,  37), // yellow
    ];

    /// <summary>The stops of the speed colours as an SVG gradient takes
    /// them, for the legend.</summary>
    public static readonly IReadOnlyList<(string Offset, string Color)> LegendStops =
        [.. s_viridis.Select(s => (FormattableString.Invariant($"{s.Stop * 100}%"), SpeedColor(s.Stop)))];

    /// <summary>Where a speed lies on the scale, from 0 to 1.</summary>
    private static double Fraction(double speedKn) => Math.Min(speedKn / MaxSpeedKn, 1.0);

    public static double RadiusOf(double speedKn) => Fraction(speedKn) * MaxRadius;

    /// <summary>A speed on the scale in whole units of
    /// <paramref name="unit"/>. The rings stay where they are.</summary>
    public static string Label(double speedKn, Unit unit) => unit.Text(Unit.Knots.ToSi(speedKn), 0);

    /// <param name="angleRad">Clockwise from up.</param>
    /// <param name="radius">From the centre, in SVG units.</param>
    public static (double X, double Y) At(double angleRad, double radius)
        => Dial.PointRad(Center, Center, angleRad, radius);

    /// <summary>A text of the rose or its legend as markup. It takes a style
    /// fill, so that <paramref name="fill"/> can be a CSS var() token.</summary>
    public static string Text(double x, double y, string content, string fill, int fontSize,
        string? fontWeight = null, string anchor = "middle")
        => SvgText.Element(x, y, content, styleFill: fill, fontSize: fontSize, fontWeight: fontWeight,
            anchor: anchor, coordFormat: null);

    /// <summary>The dot the rose draws for a wind sample.</summary>
    public static WindDot Dot(ApparentWindSample sample)
    {
        double speedKn = Unit.Knots.FromSi(sample.SpeedMs);
        var (x, y) = At(sample.AngleRad, RadiusOf(speedKn));
        return new WindDot(x, y, SpeedColor(Fraction(speedKn)));
    }

    /// <summary>The colour of a fraction of the scale, from 0 to 1. Viridis:
    /// ordered in lightness, so it survives colour-deficient eyes and
    /// glare.</summary>
    public static string SpeedColor(double frac)
    {
        frac = Math.Clamp(frac, 0, 1);
        int i = 0;
        // The last stop is 1, which no fraction passes.
        while (frac > s_viridis[i + 1].Stop) i++;
        var a = s_viridis[i];
        var b = s_viridis[i + 1];
        double t = (frac - a.Stop) / (b.Stop - a.Stop);
        int r = (int)(a.R + t * (b.R - a.R));
        int g = (int)(a.G + t * (b.G - a.G));
        int bl = (int)(a.B + t * (b.B - a.B));
        return $"rgb({r},{g},{bl})";
    }
}

/// <summary>A wind sample in the rose's drawing space.</summary>
public readonly record struct WindDot(double X, double Y, string Color);
