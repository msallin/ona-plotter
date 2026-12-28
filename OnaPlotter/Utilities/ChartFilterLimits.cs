using OnaPlotter.Engine.Render;

namespace OnaPlotter.Utilities;

/// <summary>
/// How far the chart filter may go on the base charts, so that what is read
/// on them stays readable: pale depth shades clip to one colour when turned
/// up, and at night fuse when turned down; the dark inks of a light chart
/// vanish on a ground that is turned down. The helm's setting is stored as
/// set; only what is drawn is limited.
/// </summary>
/// <param name="MinContrast">The least contrast, percent.</param>
/// <param name="MaxContrast">The most contrast, percent.</param>
/// <param name="MinBrightness">The least brightness, percent.</param>
/// <param name="MaxBrightness">The most brightness, percent.</param>
public readonly record struct ChartFilterLimits(int MinContrast, int MaxContrast, int MinBrightness, int MaxBrightness)
{
    // A light chart's floor under its inks.
    private const int LightMinContrast = 75, LightMinBrightness = 85;

    // Below this the night filter leaves too little between the depth shades,
    // over the sliders' saturation.
    private const int NightDepthMinBrightness = 80;

    /// <summary>Everything the sliders' own range allows.</summary>
    public static ChartFilterLimits None => new(ChartFilter.MinPercent, ChartFilter.MaxContrastSaturation,
        ChartFilter.MinPercent, ChartFilter.MaxBrightness);

    /// <summary>The limits in the look <paramref name="look"/>.</summary>
    /// <param name="look">The look of the chart.</param>
    /// <param name="depths">An electronic chart, with depth shades, is among the base charts.</param>
    /// <param name="palettes">A chart drawn in the look's colours (a vector chart) is among them.</param>
    public static ChartFilterLimits For(ChartThemeKind look, bool depths, bool palettes)
    {
        var limits = None;
        if (palettes && look is ChartThemeKind.Light or ChartThemeKind.HighContrast)
            limits = limits with { MinContrast = LightMinContrast, MinBrightness = LightMinBrightness };
        if (!depths) return limits;
        limits = limits with { MaxContrast = ChartFilter.DefaultPercent, MaxBrightness = ChartFilter.DefaultPercent };
        // At night less contrast only brings the deep water up to the shallow.
        return look == ChartThemeKind.Night
            ? limits with { MinContrast = ChartFilter.DefaultPercent, MinBrightness = NightDepthMinBrightness }
            : limits;
    }

    /// <summary>The filter as the base charts take it.</summary>
    public ChartFilter Apply(ChartFilter filter) => filter with
    {
        Contrast = Math.Clamp(filter.Contrast, MinContrast, MaxContrast),
        Brightness = Math.Clamp(filter.Brightness, MinBrightness, MaxBrightness),
    };
}
