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

    public static double RadiusOf(double speedKn) => Math.Min(speedKn / MaxSpeedKn, 1.0) * MaxRadius;

    /// <summary>A speed on the scale in whole units of
    /// <paramref name="unit"/>. The rings stay where they are.</summary>
    public static string Label(double speedKn, Unit unit) => unit.Text(Unit.Knots.ToSi(speedKn), 0);

    /// <param name="angleRad">Clockwise from up.</param>
    /// <param name="radius">From the centre, in SVG units.</param>
    public static (double X, double Y) At(double angleRad, double radius)
        => Dial.PointRad(Center, Center, angleRad, radius);

    /// <summary>One wind sample as the dot the rose draws for it.</summary>
    public static WindDot Dot(DateTime time, double angleRad, double speedKn)
    {
        var (x, y) = At(angleRad, RadiusOf(speedKn));
        return new WindDot(time, x, y, SpeedColor(Math.Min(speedKn / MaxSpeedKn, 1.0)));
    }

    /// <summary>
    /// Maps a 0..1 fraction to a viridis colour (purple -> blue ->
    /// teal -> green -> yellow) rather than a blue->yellow->red
    /// ramp, which (a) fails for ~8% of male sailors with deutera-
    /// nomaly in the yellow-green band, and (b) washes out under
    /// polarised sunglasses where yellow disappears. Viridis is
    /// perceptually uniform in lightness so it preserves ordering
    /// under both colour-deficient vision and bright sun.
    /// </summary>
    public static string SpeedColor(double frac)
    {
        frac = Math.Clamp(frac, 0, 1);
        // Five-stop viridis approximation - the canonical 256-step
        // matplotlib colormap is overkill for a polar-rose dot scatter,
        // and linear interpolation between stops at 0 / 0.25 / 0.5 /
        // 0.75 / 1.0 is indistinguishable to the eye from the full
        // table at the dot size we render.
        ReadOnlySpan<(double Stop, int R, int G, int B)> stops = stackalloc (double, int, int, int)[]
        {
            (0.00,  68,   1,  84),  // dark purple
            (0.25,  59,  82, 139),  // blue
            (0.50,  33, 145, 140),  // teal
            (0.75,  94, 201,  98),  // green
            (1.00, 253, 231,  37),  // yellow
        };
        int i = 0;
        while (i < stops.Length - 1 && frac > stops[i + 1].Stop) i++;
        var a = stops[i];
        var b = i + 1 < stops.Length ? stops[i + 1] : a;
        double span = b.Stop - a.Stop;
        double t = span > 1e-6 ? (frac - a.Stop) / span : 0;
        int r = (int)(a.R + t * (b.R - a.R));
        int g = (int)(a.G + t * (b.G - a.G));
        int bl = (int)(a.B + t * (b.B - a.B));
        return $"rgb({r},{g},{bl})";
    }
}

/// <summary>A wind sample in the rose's drawing space.</summary>
/// <param name="Time">The sample's UTC time.</param>
public readonly record struct WindDot(DateTime Time, double X, double Y, string Color);
