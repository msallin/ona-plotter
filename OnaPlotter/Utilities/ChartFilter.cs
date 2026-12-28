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

    /// <summary>Upper bound for contrast + saturation. Past 200 the
    /// chart oversaturates into clown-paint colours that hide the
    /// printed ink rather than enhance it.</summary>
    public const int MaxContrastSaturation = 200;

    /// <summary>Upper bound for brightness. Past 150 the chart blooms
    /// out and the depth contours fade - the opposite of helpful in
    /// daylight.</summary>
    public const int MaxBrightness = 150;

    /// <summary>Default for every channel (identity, no filter).</summary>
    public const int DefaultPercent = 100;

    /// <summary>Charts as they are.</summary>
    public static ChartFilter None => new(DefaultPercent, DefaultPercent, DefaultPercent);

    /// <summary>The filter with every channel in its supported range.</summary>
    public ChartFilter Clamped() =>
        new(ClampContrastSaturation(Contrast), ClampContrastSaturation(Saturation), ClampBrightness(Brightness));

    /// <summary>The filter as the base charts take it while an electronic
    /// chart is drawn: contrast and brightness go no higher than
    /// <see cref="DefaultPercent"/>. Above it, pale depth shades clip to the
    /// same colour.</summary>
    public ChartFilter CappedForDepths() =>
        this with { Contrast = Math.Min(Contrast, DefaultPercent), Brightness = Math.Min(Brightness, DefaultPercent) };

    /// <summary>Clamp a contrast OR saturation slider value into the
    /// supported range.</summary>
    public static int ClampContrastSaturation(int value)
    {
        if (value < MinPercent) return MinPercent;
        if (value > MaxContrastSaturation) return MaxContrastSaturation;
        return value;
    }

    /// <summary>Clamp a brightness slider value into the supported range.</summary>
    public static int ClampBrightness(int value)
    {
        if (value < MinPercent) return MinPercent;
        if (value > MaxBrightness) return MaxBrightness;
        return value;
    }
}
