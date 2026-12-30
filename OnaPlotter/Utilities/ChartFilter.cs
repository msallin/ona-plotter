namespace OnaPlotter.Utilities;

/// <summary>
/// The chart-display filter (contrast / saturation / brightness, whole
/// percentages) the helm tunes from the layers panel. Raster chart
/// PNGs sometimes wash out at noon or look muddy on a sunlit screen;
/// the helm boosts contrast + saturation to read them.
/// </summary>
/// <param name="Contrast">Contrast, percent.</param>
/// <param name="Saturation">Saturation, percent.</param>
/// <param name="Brightness">Brightness, percent.</param>
public readonly record struct ChartFilter(int Contrast, int Saturation, int Brightness)
{
    /// <summary>Lower bound for every channel. Below 50 the chart
    /// reads as a smear and the helm can't tell apart chart features
    /// from background noise - worse than the default washout.</summary>
    public const int MinPercent = 50;

    /// <summary>Upper bound for every channel. Past 150 the chart blooms out:
    /// colours run into one another and the depth contours fade.</summary>
    public const int MaxPercent = 150;

    /// <summary>Default for every channel (identity, no filter).</summary>
    public const int DefaultPercent = 100;

    /// <summary>Charts as they are.</summary>
    public static ChartFilter None => new(DefaultPercent, DefaultPercent, DefaultPercent);

    /// <summary>The filter with every channel in its supported range.</summary>
    public ChartFilter Clamped() => new(Clamp(Contrast), Clamp(Saturation), Clamp(Brightness));

    /// <summary>One channel in its supported range.</summary>
    public static int Clamp(int percent) => Math.Clamp(percent, MinPercent, MaxPercent);
}
