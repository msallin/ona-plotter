namespace OnaPlotter.Utilities;

/// <summary>
/// The ramp a track is coloured by, over speed over ground: from the slow
/// colour (stopped) through the middle one at 4 knots to the fast one at 8
/// knots and more. The three colours are the chart theme's
/// (<see cref="SlowToken"/>, <see cref="MidToken"/>,
/// <see cref="FastToken"/>; tokens.css), which night mode redefines; track
/// renderers group points by <see cref="SpeedBuckets.Bucket"/> and colour
/// each run by its bucket's lower bound.
/// </summary>
public static class SpeedColor
{
    public const string SlowToken = "var(--map-speed-slow, #3b82f6)";
    public const string MidToken = "var(--map-speed-mid, #22c55e)";
    public const string FastToken = "var(--map-speed-fast, #eab308)";

    /// <summary>The knots at which the ramp has its middle colour, and from
    /// which on it has its fast one.</summary>
    private const double MidKnots = 4, FastKnots = 8;

    /// <summary>Where a speed in m/s is on the ramp: between the slow and the
    /// middle colour, or (<c>Upper</c>) between the middle and the fast one,
    /// and how far, 0 to 1.</summary>
    public static (bool Upper, double Fraction) RampAt(double sogMs)
    {
        double kn = sogMs * Unit.MsToKnots;
        return kn < MidKnots
            ? (false, Math.Max(0, kn / MidKnots))
            : (true, Math.Min((kn - MidKnots) / (FastKnots - MidKnots), 1));
    }
}
